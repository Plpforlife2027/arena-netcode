using System.Diagnostics;
using Arena.Server;
using Arena.Shared;

// Usage: Arena.Server [port] [--public]
// By default it listens on UDP port 9050, for connections from this PC only.

int port = 9050;
bool allowRemote = false;
foreach (var arg in args)
{
    if (arg == "--public") allowRemote = true;
    else if (int.TryParse(arg, out int p) && p is > 0 and < 65536) port = p;
    else
    {
        Console.Error.WriteLine($"Unknown argument '{arg}'. Usage: Arena.Server [port] [--public]");
        return 1;
    }
}

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true; // Let the loop finish cleanly instead of killing the process.
    stop.Cancel();
};

void Log(string message) => Console.WriteLine($"{DateTime.Now:HH:mm:ss} {message}");

var world = new World();
using var transport = new LiteNetTransport();
var server = new GameServer(world, transport, Log);
transport.Attach(server);
transport.Start(port, allowRemote);

var ticker = new FixedTicker(GameConstants.TickDelta);
var clock = Stopwatch.StartNew();
var lastTime = clock.Elapsed;
long lastReportTick = 0;
var lastReport = clock.Elapsed;

Log($"Arena server on UDP port {transport.Port} ({(allowRemote ? "open to the network" : "this PC only")}), " +
    $"{GameConstants.TickRate} ticks per second. Press Ctrl+C to stop.");

while (!stop.IsCancellationRequested)
{
    transport.Poll();

    var now = clock.Elapsed;
    server.Update(ticker.Advance((now - lastTime).TotalSeconds));
    lastTime = now;

    if (now - lastReport >= TimeSpan.FromSeconds(30))
    {
        double rate = (world.Tick - lastReportTick) / (now - lastReport).TotalSeconds;
        Log($"tick {world.Tick} | {rate:F1} ticks/s | players {world.Players.Count} | dropped steps {ticker.DroppedSteps}");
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

Log($"Server stopped after {world.Tick} ticks.");
return 0;
