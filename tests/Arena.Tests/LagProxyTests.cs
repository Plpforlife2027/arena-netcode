using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Arena.LagProxy;

namespace Arena.Tests;

/// <summary>Checks the lag proxy itself, using a plain UDP echo server behind it.</summary>
[Collection(RealNetworkCollection.Name)]
public sealed class LagProxyTests : IDisposable
{
    private readonly UdpClient _echo = new(new IPEndPoint(IPAddress.Loopback, 0));
    private readonly CancellationTokenSource _stop = new();
    private readonly List<IDisposable> _cleanup = [];

    public LagProxyTests()
    {
        _ = Task.Run(async () =>
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    var r = await _echo.ReceiveAsync(_stop.Token);
                    await _echo.SendAsync(r.Buffer, r.RemoteEndPoint, _stop.Token);
                }
                catch (OperationCanceledException) { return; }
                catch (SocketException) { }
            }
        });
    }

    private UdpLagProxy StartProxy(LagSettings settings)
    {
        var proxy = new UdpLagProxy((IPEndPoint)_echo.Client.LocalEndPoint!, settings, seed: 1);
        proxy.Start();
        _cleanup.Add(proxy);
        return proxy;
    }

    private UdpClient NewClient(UdpLagProxy proxy)
    {
        var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        client.Connect(IPAddress.Loopback, proxy.Port);
        client.Client.ReceiveTimeout = 2000;
        _cleanup.Add(client);
        return client;
    }

    /// <summary>Sends one packet and times how long its echo takes, in ms (or null if it never came back).</summary>
    private static double? RoundTrip(UdpClient client, byte id)
    {
        var clock = Stopwatch.StartNew();
        client.Send([id], 1);
        try
        {
            IPEndPoint? from = null;
            while (true)
            {
                byte[] reply = client.Receive(ref from);
                if (reply[0] == id)
                    return clock.Elapsed.TotalMilliseconds;
            }
        }
        catch (SocketException) { return null; }
    }

    [Fact]
    public void AddsTheRequestedPing()
    {
        var client = NewClient(StartProxy(new LagSettings(PingMs: 100)));
        var times = Enumerable.Range(0, 15).Select(i => RoundTrip(client, (byte)i)!.Value).Order().ToList();

        Assert.True(times[0] >= 99, $"fastest {times[0]:F1} ms");
        Assert.True(times[times.Count / 2] <= 110, $"median {times[times.Count / 2]:F1} ms");
    }

    [Fact]
    public void Jitter_VariesTheDelay_WithinLimits()
    {
        var client = NewClient(StartProxy(new LagSettings(PingMs: 60, JitterMs: 20)));
        var times = Enumerable.Range(0, 30).Select(i => RoundTrip(client, (byte)i)!.Value).ToList();

        // Each way is 30 ± 20 ms, so a round trip is 20..100 ms.
        Assert.All(times, t => Assert.InRange(t, 19, 110));
        Assert.True(times.Max() - times.Min() > 15, "delays didn't vary");
    }

    [Fact]
    public void Loss_DropsAboutTheRequestedShare_InEachDirection()
    {
        var proxy = StartProxy(new LagSettings(PingMs: 0, LossPercent: 20));
        var client = NewClient(proxy);
        client.Client.ReceiveTimeout = 300;

        // Spread out, as a game's packets are. All at once, they overflow the
        // sockets' buffers (small on Linux), and the system drops them too.
        const int sent = 2000;
        var sending = Task.Run(() =>
        {
            for (int i = 0; i < sent; i++)
            {
                client.Send([(byte)i], 1);
                if (i % 20 == 19) Thread.Sleep(1);
            }
        });

        int received = 0;
        try
        {
            IPEndPoint? from = null;
            while (true) { client.Receive(ref from); received++; }
        }
        catch (SocketException) { } // Timed out: nothing more coming.
        Assert.True(sending.IsCompletedSuccessfully, "stopped listening before everything was sent");

        // Survives both directions: 0.8 x 0.8 = 64%.
        double share = (double)received / sent;
        Assert.InRange(share, 0.58, 0.70);
    }

    [Fact]
    public void TwoClients_EachGetTheirOwnReplies()
    {
        var proxy = StartProxy(new LagSettings(PingMs: 20));
        var a = NewClient(proxy);
        var b = NewClient(proxy);

        Assert.NotNull(RoundTrip(a, 1));
        Assert.NotNull(RoundTrip(b, 2));
        Assert.Equal(2, proxy.ClientCount);
    }

    [Theory]
    [InlineData(-1, 0, 0)]
    [InlineData(0, -1, 0)]
    [InlineData(0, 0, 101)]
    public void BadSettings_AreRefused(int ping, int jitter, double loss)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new LagSettings(ping, jitter, loss).Validate());
    }

    public void Dispose()
    {
        foreach (var item in _cleanup)
            item.Dispose();
        _stop.Cancel();
        _echo.Dispose();
    }
}
