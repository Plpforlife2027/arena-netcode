using System.Diagnostics;
using System.Runtime.InteropServices;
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
//
// Match results: --api http://localhost:5080 plus the environment variable
// ARENA_SERVER_KEY (the same as the web service's) sends every finished
// match to the web service.
//
// Matchmaking: add --matchmaking, and the server checks in with the web
// service's matchmaker every 2 seconds and only lets in players it sends
// here. --address is where players should connect (this PC by default);
// --name is how it's listed.

const string Usage = "Usage: Arena.Server [port] [--public] [--login-required] [--api http://host:5080] [--match-seconds 180] [--matchmaking [--name Arena-1] [--address 127.0.0.1]]";
int port = 9050;
bool allowRemote = false;
bool loginRequired = false;
string? apiUrl = null;
int matchSeconds = 180;
bool matchmaking = false;
string? serverName = null;
string address = "127.0.0.1";
for (int i = 0; i < args.Length; i++)
{
    string arg = args[i];
    if (arg == "--public") allowRemote = true;
    else if (arg == "--match-seconds" && i + 1 < args.Length && int.TryParse(args[++i], out int s) && s is >= 10 and <= 3600) matchSeconds = s;
    else if (arg == "--api" && i + 1 < args.Length && Uri.TryCreate(args[++i], UriKind.Absolute, out var api)) apiUrl = api.ToString();
    else if (arg == "--login-required") loginRequired = true;
    else if (arg == "--matchmaking") matchmaking = true;
    else if (arg == "--name" && i + 1 < args.Length && args[i + 1].Length is > 0 and <= 32) serverName = args[++i];
    else if (arg == "--address" && i + 1 < args.Length && Uri.CheckHostName(args[i + 1]) != UriHostNameType.Unknown) address = args[++i];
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

if (matchmaking && (apiUrl is null || tokenKey is null))
{
    Console.Error.WriteLine("--matchmaking needs --api and ARENA_TOKEN_KEY: matched players log in.");
    return 1;
}

var rules = new JoinRules { TokenKey = tokenKey, AllowGuests = !loginRequired && !matchmaking, MatchmakingOnly = matchmaking };

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true; // Let the loop finish cleanly instead of killing the process.
    stop.Cancel();
};
// Docker and Linux services ask a program to stop with SIGTERM, not Ctrl+C.
// Treat it the same, so results still waiting to be reported go out first.
using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, signal =>
{
    signal.Cancel = true;
    stop.Cancel();
});

// On its own thread: printing can block, and the game must not wait for it.
using var log = new ServerLog(Console.Out);
void Log(string message) => log.Write(message);

var world = new World();
using var transport = new LiteNetTransport();
HttpMatchReporter? reporter = null;
if (apiUrl is not null)
{
    string? serverKey = Environment.GetEnvironmentVariable("ARENA_SERVER_KEY");
    if (string.IsNullOrWhiteSpace(serverKey))
    {
        Console.Error.WriteLine("--api needs ARENA_SERVER_KEY, the key the web service expects from game servers.");
        return 1;
    }
    reporter = new HttpMatchReporter(new HttpClient { BaseAddress = new Uri(apiUrl), Timeout = TimeSpan.FromSeconds(10) }, serverKey, Log);
}

var matchRules = new MatchRules { MatchTicks = matchSeconds * GameConstants.TickRate };
var server = new GameServer(world, transport, Log, rules, matchRules, reporter);
transport.Attach(server);
transport.Start(port, allowRemote);

MatchmakingHeartbeat? heartbeat = null;
if (matchmaking)
{
    var identity = new MatchmakingHeartbeat.Identity(serverName ?? $"Arena-{transport.Port}", address, transport.Port, GameConstants.MaxPlayers);
    heartbeat = new MatchmakingHeartbeat(new HttpClient { BaseAddress = new Uri(apiUrl!), Timeout = TimeSpan.FromSeconds(5) },
        Environment.GetEnvironmentVariable("ARENA_SERVER_KEY")!, identity, server, Log);
}

var ticker = new FixedTicker(GameConstants.TickDelta);
var clock = Stopwatch.StartNew();
var lastTime = clock.Elapsed;
long lastReportTick = 0;
var lastReport = clock.Elapsed;

Log($"Arena server on UDP port {transport.Port} ({(allowRemote ? "open to the network" : "this PC only")}), " +
    $"{GameConstants.TickRate} ticks per second. " +
    (tokenKey is null ? "No ARENA_TOKEN_KEY, so everyone joins as a guest. " : matchmaking ? "Matched players only. " : loginRequired ? "Logged-in players only. " : "Accounts on; guests allowed. ") +
    (reporter is null ? "Match results are not reported (no --api). " : $"Match results go to {apiUrl}. ") +
    (heartbeat is null ? "" : $"Matchmaking on, as {address}:{transport.Port}. ") +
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
if (heartbeat is not null)
    await heartbeat.DisposeAsync();
if (reporter is not null)
    await reporter.DisposeAsync(); // Let reports still waiting go out.
return 0;
