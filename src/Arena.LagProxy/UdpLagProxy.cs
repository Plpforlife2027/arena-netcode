using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Arena.LagProxy;

/// <summary>How bad to make the connection.</summary>
/// <param name="PingMs">Extra round-trip time; half is added in each direction.</param>
/// <param name="JitterMs">Each packet's delay varies randomly by up to this much either way, which can reorder packets.</param>
/// <param name="LossPercent">Chance that any packet, in either direction, is silently dropped.</param>
public sealed record LagSettings(int PingMs = 100, int JitterMs = 0, double LossPercent = 0)
{
    public void Validate()
    {
        if (PingMs < 0) throw new ArgumentOutOfRangeException(nameof(PingMs), "Ping can't be negative.");
        if (JitterMs < 0) throw new ArgumentOutOfRangeException(nameof(JitterMs), "Jitter can't be negative.");
        if (LossPercent is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(LossPercent), "Loss must be 0 to 100.");
    }
}

/// <summary>
/// A UDP middleman that makes a fast local connection behave like a bad
/// internet one. Clients connect to the proxy instead of the server; every
/// packet is held for a while, or dropped, before being passed on.
///
///   client  &lt;-->  proxy (delay, jitter, loss)  &lt;-->  server
///
/// It works at the packet level, so neither side needs any changes, and
/// LiteNetLib's own resending of reliable messages is tested for real.
/// </summary>
public sealed class UdpLagProxy : IDisposable
{
    private readonly IPEndPoint _server;
    private readonly LagSettings _settings;
    private readonly UdpClient _front;
    private readonly ConcurrentDictionary<IPEndPoint, Session> _sessions = new();
    private readonly PriorityQueue<PendingPacket, long> _pending = new();
    private readonly object _pendingLock = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly CancellationTokenSource _stop = new();
    private readonly Random _random;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Thread _sender;
    private readonly PreciseTimer? _precise = PreciseTimer.TryCreate();
    private bool _raisedTimerResolution;

    private long _forwarded;
    private long _dropped;

    public UdpLagProxy(IPEndPoint server, LagSettings settings, int listenPort = 0, int? seed = null)
    {
        settings.Validate();
        _server = server;
        _settings = settings;
        _random = seed is int s ? new Random(s) : new Random();

        _front = CreateSocket(new IPEndPoint(IPAddress.Loopback, listenPort));
        _sender = new Thread(SendDuePackets) { IsBackground = true, Name = "UdpLagProxy sender" };
    }

    /// <summary>The port clients should connect to.</summary>
    public int Port => ((IPEndPoint)_front.Client.LocalEndPoint!).Port;

    public LagSettings Settings => _settings;
    public long PacketsForwarded => Interlocked.Read(ref _forwarded);
    public long PacketsDropped => Interlocked.Read(ref _dropped);
    public int ClientCount => _sessions.Count;

    public void Start()
    {
        // Windows normally wakes sleeping threads only every ~15.6 ms, which
        // would blur the delays. If the precise timer isn't available, fall
        // back to asking for 1 ms resolution (which Windows may ignore for
        // processes without a visible window).
        if (_precise is null && OperatingSystem.IsWindows())
            _raisedTimerResolution = TimeBeginPeriod(1) == 0;

        _sender.Start();
        _ = Task.Run(() => ReceiveFromClients(_stop.Token));
    }

    // ---------- Receiving ----------

    private async Task ReceiveFromClients(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            UdpReceiveResult received;
            try { received = await _front.ReceiveAsync(stop); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { continue; } // A client vanished; keep serving the rest.

            var session = _sessions.GetOrAdd(received.RemoteEndPoint, StartSession);
            Schedule(received.Buffer, session.Back, _server);
        }
    }

    private Session StartSession(IPEndPoint client)
    {
        // Each client gets its own socket toward the server, so the server
        // sees them as different players and replies can be routed back.
        var back = CreateSocket(new IPEndPoint(IPAddress.Loopback, 0));
        var session = new Session(client, back);
        _ = Task.Run(() => ReceiveFromServer(session, _stop.Token));
        return session;
    }

    private async Task ReceiveFromServer(Session session, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            UdpReceiveResult received;
            try { received = await session.Back.ReceiveAsync(stop); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { continue; }

            if (received.RemoteEndPoint.Equals(_server))
                Schedule(received.Buffer, _front, session.Client);
        }
    }

    // ---------- Delaying ----------

    private void Schedule(byte[] data, UdpClient via, IPEndPoint to)
    {
        double delayMs;
        lock (_random)
        {
            if (_random.NextDouble() * 100 < _settings.LossPercent)
            {
                Interlocked.Increment(ref _dropped);
                return;
            }

            double jitter = _settings.JitterMs == 0 ? 0 : (_random.NextDouble() * 2 - 1) * _settings.JitterMs;
            delayMs = Math.Max(0, _settings.PingMs / 2.0 + jitter);
        }

        long due = _clock.ElapsedTicks + (long)(delayMs * Stopwatch.Frequency / 1000);
        lock (_pendingLock)
            _pending.Enqueue(new PendingPacket(data, via, to), due);
        _wake.Set();
    }

    private void SendDuePackets()
    {
        while (!_stop.IsCancellationRequested)
        {
            int waitMs = Timeout.Infinite;

            while (true)
            {
                PendingPacket packet;
                lock (_pendingLock)
                {
                    if (!_pending.TryPeek(out packet, out long due))
                        break;

                    long remaining = due - _clock.ElapsedTicks;
                    if (remaining > 0)
                    {
                        waitMs = (int)Math.Max(1, remaining * 1000 / Stopwatch.Frequency);
                        break;
                    }

                    _pending.Dequeue();
                }

                try
                {
                    packet.Via.Send(packet.Data, packet.Data.Length, packet.To);
                    Interlocked.Increment(ref _forwarded);
                }
                catch (SocketException) { }
                catch (ObjectDisposedException) { return; }
            }

            WaitForNextPacket(waitMs);
        }
    }

    /// <summary>
    /// Sleeps until a packet is due or a new one arrives. A normal wait on
    /// Windows can oversleep by up to ~15 ms, which would add noticeable fake
    /// lag on top of what was asked for, so we use a high-resolution timer.
    /// </summary>
    private void WaitForNextPacket(int waitMs)
    {
        if (waitMs == Timeout.Infinite || _precise is null)
        {
            _wake.WaitOne(waitMs);
            return;
        }

        _precise.Arm(TimeSpan.FromMilliseconds(waitMs));
        WaitHandle.WaitAny([_wake, _precise]);
    }

    // ---------- Setup and cleanup ----------

    private static UdpClient CreateSocket(IPEndPoint bindTo)
    {
        var socket = new UdpClient(bindTo);

        // On Windows, an "unreachable" reply to an earlier packet makes the
        // next receive throw. For a proxy that's noise: turn it off.
        if (OperatingSystem.IsWindows())
        {
            const int SIO_UDP_CONNRESET = -1744830452;
            socket.Client.IOControl(SIO_UDP_CONNRESET, [0, 0, 0, 0], null);
        }

        return socket;
    }

    public void Dispose()
    {
        _stop.Cancel();
        _wake.Set();
        _front.Dispose();
        foreach (var session in _sessions.Values)
            session.Back.Dispose();
        if (_sender.IsAlive)
            _sender.Join(TimeSpan.FromSeconds(1));
        if (_raisedTimerResolution)
            TimeEndPeriod(1);
        _precise?.Dispose();
        _wake.Dispose();
        _stop.Dispose();
    }

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint milliseconds);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint milliseconds);

    private sealed class Session(IPEndPoint client, UdpClient back)
    {
        public IPEndPoint Client { get; } = client;
        public UdpClient Back { get; } = back;
    }

    private readonly record struct PendingPacket(byte[] Data, UdpClient Via, IPEndPoint To);
}
