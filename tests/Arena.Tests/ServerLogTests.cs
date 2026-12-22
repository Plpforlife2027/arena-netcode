using System.Diagnostics;
using Arena.Server;

namespace Arena.Tests;

public class ServerLogTests
{
    /// <summary>An output that nobody reads until <see cref="Open"/> is set.</summary>
    private sealed class StuckOutput : StringWriter
    {
        public ManualResetEventSlim Open { get; } = new();
        public override void WriteLine(string? value)
        {
            Open.Wait();
            base.WriteLine(value);
        }
    }

    [Fact]
    public void LinesAreWritten_InOrder_AndNoneAreLostAtTheEnd()
    {
        var output = new StringWriter();
        using (var log = new ServerLog(output))
        {
            for (int i = 0; i < 500; i++)
                log.Write($"line {i}");
        }

        var lines = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(Enumerable.Range(0, 500).Select(i => $"line {i}"), lines.Select(l => l[9..])); // After "HH:mm:ss ".
    }

    [Fact]
    public async Task AStuckOutput_NeverHoldsUpTheGame_AndTheLogSaysWhatWasLost()
    {
        var output = new StuckOutput();
        const int written = ServerLog.MaxWaiting * 3;
        using (var log = new ServerLog(output))
        {
            // Would never get past the first lines if writing waited for the output.
            var writing = Task.Run(() => { for (int i = 0; i < written; i++) log.Write("hello"); });
            try { await writing.WaitAsync(TimeSpan.FromSeconds(10)); }
            finally { output.Open.Set(); }
        }

        var lines = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        int kept = lines.Count(l => l.EndsWith("hello"));
        Assert.InRange(kept, ServerLog.MaxWaiting, ServerLog.MaxWaiting + 1); // One may already be on its way out.
        Assert.Contains(lines, l => l.Contains($"({written - kept} log lines dropped"));
    }

    [Fact]
    public void Closing_GivesUpOnAStuckOutput()
    {
        var output = new StuckOutput();
        var log = new ServerLog(output);
        log.Write("hello");

        var clock = Stopwatch.StartNew();
        log.Dispose();

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(8), $"took {clock.Elapsed}");
        output.Open.Set();
    }
}
