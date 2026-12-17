using System.Diagnostics;
using Arena.Server;
using Arena.Shared;

// Step 1, parts 1-2: the server runs the game loop on its own.
// Networking arrives in part 4; until then this proves the loop keeps time.

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true; // Let the loop finish cleanly instead of killing the process.
    stop.Cancel();
};

var world = new World();
var ticker = new FixedTicker(GameConstants.TickDelta);
var clock = Stopwatch.StartNew();
var lastTime = clock.Elapsed;
long lastReportTick = 0;
var lastReport = clock.Elapsed;

Console.WriteLine($"Arena server running at {GameConstants.TickRate} ticks per second. Press Ctrl+C to stop.");

while (!stop.IsCancellationRequested)
{
    var now = clock.Elapsed;
    int steps = ticker.Advance((now - lastTime).TotalSeconds);
    lastTime = now;

    for (int i = 0; i < steps; i++)
        world.Step();

    if (now - lastReport >= TimeSpan.FromSeconds(5))
    {
        double rate = (world.Tick - lastReportTick) / (now - lastReport).TotalSeconds;
        Console.WriteLine($"tick {world.Tick,6} | {rate,5:F1} ticks/s | players {world.Players.Count} | dropped {ticker.DroppedSteps}");
        lastReportTick = world.Tick;
        lastReport = now;
    }

    // Sleep until the next step is due instead of spinning the CPU at 100%.
    var wait = TimeSpan.FromSeconds(ticker.SecondsUntilNextStep);
    if (wait > TimeSpan.FromMilliseconds(1))
    {
        try { await Task.Delay(wait, stop.Token); }
        catch (OperationCanceledException) { }
    }
}

Console.WriteLine($"Server stopped after {world.Tick} ticks.");
