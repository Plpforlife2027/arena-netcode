using System.Threading.Channels;

namespace Arena.Server;

/// <summary>
/// Writes log lines from a thread of its own, so the game never waits for
/// them. Printing can take any amount of time: when nobody reads the output
/// fast enough, or someone selects text in the server's window, it blocks,
/// and would freeze the match. If too many lines are waiting, new ones are
/// dropped, and the log says how many.
/// </summary>
public sealed class ServerLog : IDisposable
{
    /// <summary>Lines that may wait to be written before new ones are dropped.</summary>
    public const int MaxWaiting = 1000;

    private readonly Channel<string> _lines = Channel.CreateBounded<string>(
        new BoundedChannelOptions(MaxWaiting) { SingleReader = true });
    private readonly TextWriter _output;
    private readonly Thread _writer;
    private long _dropped;

    public ServerLog(TextWriter output)
    {
        _output = output;
        _writer = new Thread(WriteLines) { IsBackground = true, Name = "log" };
        _writer.Start();
    }

    /// <summary>Queues a line, with the time now. Never waits; safe from any thread.</summary>
    public void Write(string message)
    {
        if (!_lines.Writer.TryWrite($"{DateTime.Now:HH:mm:ss} {message}"))
            Interlocked.Increment(ref _dropped);
    }

    private void WriteLines()
    {
        try
        {
            while (_lines.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
            {
                while (_lines.Reader.TryRead(out string? line))
                    _output.WriteLine(line);

                long dropped = Interlocked.Exchange(ref _dropped, 0);
                if (dropped > 0)
                    _output.WriteLine($"{DateTime.Now:HH:mm:ss} ({dropped} log lines dropped: the output couldn't keep up)");
            }
        }
        catch (IOException) { } // Nobody is listening any more. The game goes on.
    }

    /// <summary>Writes what is still waiting, but gives up after 2 seconds.</summary>
    public void Dispose()
    {
        _lines.Writer.TryComplete();
        _writer.Join(TimeSpan.FromSeconds(2));
    }
}
