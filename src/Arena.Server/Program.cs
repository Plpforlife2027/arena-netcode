using System.Diagnostics;
using Arena.Server;
using Arena.Shared;
using Arena.Shared.Auth;

// Usage: Arena.Server [port] [--public] [--login-required]
// By default it listens on UDP port 9050, for connections from this PC only.
//
// Accounts: set the environment variable ARENA_TOKEN_KEY to the same base64
// key as the web service, and players who logged in appear under their
// usernames. Without it, everyone joins as a guest. --login-required turns
// guests away.

const string Usage = "Usage: Arena.Server [port] [--public] [--login-required]";
int port = 9050;
bool allowRemote = false;
bool loginRequired = false;
foreach (var arg in args)
{
    if (arg == "--public") allowRemote = true;
    else if (arg == "--login-required") loginRequired = true;
    else if (int.TryParse(arg, out int p) && p is > 0 and < 65536) port = p;
    else
    {
        Console.Error.WriteLine($"Unknown argument '{arg}'. {Usage}");
        return 1;
    }
}

byte[]? tokenKey = null;
string? keyText = Environment.GetEnvironmentVariable("ARENA_TOKEN_KEY");
if (!string.IsNullOrWhiteSpace(keyText))
{
    try { tokenKey = Convert.FromBase64String(keyText); }
    catch (FormatException) { }

    if (tokenKey is null || tokenKey.Length < AccessToken.MinKeyBytes)
    {
        Console.Error.WriteLine($"ARENA_TOKEN_KEY must be base64 for at least {AccessToken.MinKeyBytes} bytes.");
        return 1;
    }
}
else if (loginRequired)
{
    Console.Error.WriteLine("--login-required needs ARENA_TOKEN_KEY, or nobody could join.");
    return 1;
}

var rules = new JoinRules { TokenKey = tokenKey, AllowGuests = !loginRequired };

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true; // Let the loop finish cleanly instead of killing the process.
    stop.Cancel();
};

void Log(string message) => Console.WriteLine($"{DateTime.Now:HH:mm:ss} {message}");

var world = new World();
using var transport = new LiteNetTransport();
var server = new GameServer(world, transport, Log, rules);
transport.Attach(server);
transport.Start(port, allowRemote);

var ticker = new FixedTicker(GameConstants.TickDelta);
var clock = Stopwatch.StartNew();
var lastTime = clock.Elapsed;
long lastReportTick = 0;
var lastReport = clock.Elapsed;

Log($"Arena server on UDP port {transport.Port} ({(allowRemote ? "open to the network" : "this PC only")}), " +
    $"{GameConstants.TickRate} ticks per second. " +
    (tokenKey is null ? "No ARENA_TOKEN_KEY, so everyone joins as a guest. " : loginRequired ? "Logged-in players only. " : "Accounts on; guests allowed. ") +
    "Press Ctrl+C to stop.");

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
