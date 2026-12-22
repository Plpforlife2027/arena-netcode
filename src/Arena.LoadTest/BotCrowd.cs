using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Arena.LoadTest;

/// <summary>
/// Runs many bots at about 100 frames a second, spread over a few threads.
/// It watches itself too: if the bots run late, their numbers say nothing
/// about the server.
/// </summary>
public sealed class BotCrowd : IDisposable
{
    private readonly List<Thread> _threads = [];
    private readonly object[] _locks;
    private readonly double[] _worstFrame;
    private volatile bool _stop;
    private volatile Exception? _failure;

    public BotCrowd(IReadOnlyList<Bot> bots, int threads)
    {
        // Windows normally wakes sleeping threads every 15.6 ms; ask for 1 ms.
        // Only for this program: the game servers keep their normal timing.
        if (OperatingSystem.IsWindows())
            timeBeginPeriod(1);

        threads = Math.Clamp(threads, 1, bots.Count);
        _locks = Enumerable.Range(0, threads).Select(_ => new object()).ToArray();
        _worstFrame = new double[threads];
        for (int t = 0; t < threads; t++)
        {
            int index = t;
            var mine = bots.Where((_, i) => i % _locks.Length == index).ToList();
            var thread = new Thread(() => Run(index, mine)) { IsBackground = true, Name = $"bots {index}" };
            _threads.Add(thread);
            thread.Start();
        }
    }

    /// <summary>The longest a bot waited between two of its frames, in ms, since the last call.</summary>
    public double TakeWorstFrame()
    {
        double worst = 0;
        Between(() => { worst = _worstFrame.Max(); Array.Clear(_worstFrame); });
        return worst;
    }

    /// <summary>Runs something while no bot is in the middle of a frame.</summary>
    public void Between(Action action)
    {
        if (_failure is not null)
            throw new InvalidOperationException("A bot failed.", _failure);
        foreach (object l in _locks) Monitor.Enter(l);
        try { action(); }
        finally { foreach (object l in _locks) Monitor.Exit(l); }
    }

    private void Run(int index, List<Bot> bots)
    {
        try
        {
            var clock = Stopwatch.StartNew();
            var last = clock.Elapsed;
            while (!_stop)
            {
                lock (_locks[index])
                {
                    var now = clock.Elapsed;
                    float dt = (float)(now - last).TotalSeconds;
                    last = now;
                    _worstFrame[index] = Math.Max(_worstFrame[index], dt * 1000);
                    foreach (var bot in bots)
                        bot.Frame(dt);
                }
                var spare = TimeSpan.FromMilliseconds(10) - (clock.Elapsed - last);
                Thread.Sleep(spare > TimeSpan.FromMilliseconds(1) ? spare : TimeSpan.FromMilliseconds(1));
            }
        }
        catch (Exception e) { _failure = e; }
    }

    public void Dispose()
    {
        _stop = true;
        foreach (var thread in _threads)
            thread.Join();
        if (OperatingSystem.IsWindows())
            timeEndPeriod(1);
    }

    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint ms);
}
