using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Arena.Client;
using Arena.LoadTest;
using Arena.Shared;

// Bot players, using the real client code.
//
//   limit [--matches 10,50,100] [--seconds 15] [--processors 2]
//       How many matches can this machine run? Starts that many game servers,
//       fills each with 4 bots, and measures what the players would notice.
//       Stops at the first step that doesn't keep up. With --processors, the
//       servers share only that many logical processors, like a small rented
//       machine, and the bots get the others.
//   online --api URL [--players 8] [--timeout 90]
//       Plays one real match per 4 players through the web service: sign up,
//       log in, find a match, play it to the end, check the result was stored.

try
{
    var options = Options.Parse(args.Skip(1));
    return args.FirstOrDefault() switch
    {
        "limit" => await FindLimit(options),
        "online" => await PlayOnline(options),
        _ => throw new LoadTestException("Usage: Arena.LoadTest limit|online [options]; see the top of Program.cs."),
    };
}
catch (LoadTestException e)
{
    Console.Error.WriteLine(e.Message);
    return 1;
}

// ---------- limit ----------

static async Task<int> FindLimit(Options o)
{
    int[] steps = o.Text("matches", "10,25,50,100").Split(',').Select(int.Parse).ToArray();
    int seconds = o.Number("seconds", 15);
    int all = Environment.ProcessorCount, forServers = o.Number("processors", all);
    if (forServers > all || all > 62)
        throw new LoadTestException($"This machine has {all} logical processors (this test handles up to 62).");
    Console.WriteLine($"{Environment.ProcessorCount} logical processors, {seconds} s per step, {GameConstants.MaxPlayers} bots per match. {(forServers == all ? "Bots and servers share them all" : $"The servers get {forServers}, the bots the others")}.");
    Console.WriteLine("| Matches | Players | Slowest match | Unluckiest player's update gap: median / p99 / longest | Their frozen frames | Servers' CPU | Bots' CPU | Memory per server | Bots' worst frame | Keeps up |");
    Console.WriteLine("|---|---|---|---|---|---|---|---|---|---|");
    foreach (int matches in steps)
    {
        if (!await RunStep(matches, seconds, forServers))
            break;
    }
    return 0;
}

static async Task<bool> RunStep(int matches, int seconds, int processors)
{
    const int FirstPort = 30000;
    var servers = new List<Process>();
    var listening = new List<Task>();
    var bots = new List<Bot>();
    try
    {
        // On Windows, reading a program's output keeps a thread waiting, and each
        // server has two outputs. The thread pool would add those too slowly.
        ThreadPool.SetMinThreads(matches * 2 + 32, Environment.ProcessorCount);
        for (int i = 0; i < matches; i++)
        {
            var (server, ready) = StartServer(FirstPort + i);
            servers.Add(server);
            listening.Add(ready);
        }
        try { await Task.WhenAll(listening).WaitAsync(TimeSpan.FromSeconds(60)); }
        catch (TimeoutException) { throw new LoadTestException($"{listening.Count(l => !l.IsCompleted)} servers didn't start."); }

        for (int i = 0; i < matches * GameConstants.MaxPlayers; i++)
            bots.Add(new Bot(seed: i));
        using var crowd = new BotCrowd(bots, Environment.ProcessorCount / 2);
        foreach (var (match, number) in bots.Chunk(GameConstants.MaxPlayers).Select((m, n) => (m, n)))
        {
            // One match after the other, since real players don't all arrive in the same second.
            crowd.Between(() => Array.ForEach(match, b => b.Client.Connect("127.0.0.1", FirstPort + number)));
            await Task.Delay(50);
        }
        await WaitFor(crowd, () => bots.All(b => b.Client.Status == ClientStatus.Joined), 30,
            () => $"{bots.Count(b => b.Client.Status == ClientStatus.Joined)} of {bots.Count} bots joined; the first problem: " +
                  bots.First(b => b.Client.Status != ClientStatus.Joined).Client.DisconnectReason);

        var self = Process.GetCurrentProcess();
        // Let everyone play for a while first. .NET compiles code as it's used,
        // then again, better, once it's used a lot: about half a second of work
        // per server. Measured too early, that is most of what you'd see.
        await Task.Delay(TimeSpan.FromSeconds(20));
        if (processors < Environment.ProcessorCount)
        {
            long theirs = (1L << processors) - 1, everything = (1L << Environment.ProcessorCount) - 1;
            await Task.WhenAll(servers.Select(s => Restrict(s, theirs)).Append(Restrict(self, everything & ~theirs)));
        }
        await Task.Delay(3000);

        crowd.TakeWorstFrame();
        double Cpu() => servers.Sum(CpuTime.SecondsUsedBy);
        var (cpu, botCpu, clock) = (Cpu(), CpuTime.SecondsUsedBy(self), Stopwatch.StartNew());
        crowd.Between(() => bots.ForEach(b => b.StartMeasuring()));
        await Task.Delay(TimeSpan.FromSeconds(seconds));
        crowd.Between(() => bots.ForEach(b => b.StopMeasuring()));
        double elapsed = clock.Elapsed.TotalSeconds;
        // In processors: 1.0 is one of them busy all the time.
        double serverCores = (Cpu() - cpu) / elapsed, botCores = (CpuTime.SecondsUsedBy(self) - botCpu) / elapsed;
        double worstFrame = crowd.TakeWorstFrame();

        // Judge by the player who had it worst: an average hides one frozen match among many good ones.
        double At(double share) => bots.Max(b => b.Gaps[(int)((b.Gaps.Count - 1) * share)]);
        double slowest = bots.Min(b => b.TicksPerSecond);
        // The client draws others 100 ms in the past, so a longer gap is one a player can see.
        bool keepsUp = slowest >= GameConstants.TickRate * 0.98 && At(0.99) <= 100 &&
                       bots.All(b => b.Client.Status == ClientStatus.Joined);

        Console.WriteLine($"| {matches} | {bots.Count} | {slowest:F1} ticks/s | {At(0.5):F0} / {At(0.99):F0} / {At(1):F0} ms | {bots.Max(b => b.StarvedShare):P2} | " +
                          $"{serverCores:F2} | {botCores:F2} | {servers.Average(p => { p.Refresh(); return p.WorkingSet64; }) / 1048576:F0} MB | {worstFrame:F0} ms | {(keepsUp ? "yes" : "NO")} |");
        return keepsUp;
    }
    finally
    {
        bots.ForEach(b => b.Dispose());
        foreach (var server in servers)
        {
            try { server.Kill(); } catch (InvalidOperationException) { } // Already gone.
        }
        foreach (var server in servers)
        {
            server.WaitForExit(5000); // The next step needs its port.
            server.Dispose();
        }
    }
}

/// <summary>Lets a program run only on some processors: bit 0 is the first, bit 1 the second, and so on.</summary>
static async Task Restrict(Process process, long processors)
{
    if (OperatingSystem.IsWindows())
    {
        process.ProcessorAffinity = (nint)processors;
        return;
    }
    if (!OperatingSystem.IsLinux())
        throw new LoadTestException("--processors works on Windows and Linux only.");

    // On Linux, ProcessorAffinity restricts only the first of a program's threads. taskset -a does them all.
    using var taskset = Process.Start(new ProcessStartInfo("taskset", ["-a", "-p", $"{processors:x}", $"{process.Id}"]) { RedirectStandardOutput = true })!;
    await taskset.StandardOutput.ReadToEndAsync();
    await taskset.WaitForExitAsync();
    if (taskset.ExitCode != 0)
        throw new LoadTestException("taskset couldn't restrict a program to some processors.");
}

static (Process Server, Task Listening) StartServer(int port)
{
    var info = new ProcessStartInfo("dotnet", [Path.Combine(AppContext.BaseDirectory, "Arena.Server.dll"), $"{port}"])
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
    };
    var server = Process.Start(info)!;
    // Keep reading what it logs, or it would stop when the pipe is full.
    var listening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    server.OutputDataReceived += (_, line) => { if (line.Data?.Contains("Arena server on UDP port") == true) listening.TrySetResult(); };
    server.ErrorDataReceived += (_, line) => { if (line.Data is not null) Console.Error.WriteLine($"server {port}: {line.Data}"); };
    server.BeginOutputReadLine();
    server.BeginErrorReadLine();
    return (server, listening.Task);
}

// ---------- online ----------

static async Task<int> PlayOnline(Options o)
{
    using var http = new HttpClient { BaseAddress = new Uri(o.Text("api").TrimEnd('/') + "/") };
    int players = o.Number("players", 8);
    int timeout = o.Number("timeout", 90);
    string run = Guid.NewGuid().ToString("N")[..6];
    var bots = new List<Bot>();
    var seats = new List<(string Name, string Token)>();
    try
    {
        for (int i = 0; i < players; i++)
        {
            // Made-up accounts, with a password nobody needs to know.
            var login = new { username = $"bot_{run}_{i}", password = Guid.NewGuid().ToString("N") };
            (await http.PostAsJsonAsync("accounts", login)).EnsureSuccessStatusCode();
            var session = await (await http.PostAsJsonAsync("sessions", login)).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<Session>();
            seats.Add((login.username, session!.Token));
            bots.Add(new Bot(seed: i));
        }
        Console.WriteLine($"{players} bots signed up and logged in.");

        async Task<Ticket> Queue(HttpMethod method, string token)
        {
            using var request = new HttpRequestMessage(method, "queue");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await http.SendAsync(request);
            return (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<Ticket>())!;
        }

        using var crowd = new BotCrowd(bots, 2);
        await Task.WhenAll(seats.Select(async (seat, i) =>
        {
            var clock = Stopwatch.StartNew();
            var ticket = await Queue(HttpMethod.Post, seat.Token);
            while (ticket.State != "matched")
            {
                if (clock.Elapsed > TimeSpan.FromSeconds(30))
                    throw new LoadTestException($"{seat.Name} found no match in 30 s (state: {ticket.State}).");
                await Task.Delay(500);
                ticket = await Queue(HttpMethod.Get, seat.Token);
            }
            crowd.Between(() => bots[i].Client.Connect(ticket.Address!, ticket.Port!.Value, seat.Token));
        }));

        await WaitFor(crowd, () => bots.All(b => b.Client.Status == ClientStatus.Joined), 10,
            () => "Not everyone got in: " + string.Join("; ", bots.Select(b => b.Client.DisconnectReason ?? $"{b.Client.Status}")));
        Console.WriteLine("Everyone was matched and joined their game server.");
        crowd.Between(() => bots.ForEach(b => b.StartMeasuring()));

        await WaitFor(crowd, () => bots.All(b => b.Results is not null), timeout,
            () => $"{bots.Count(b => b.Results is null)} bots saw no match end within {timeout} s.");
        crowd.Between(() => bots.ForEach(b => b.StopMeasuring()));

        double slowest = bots.Min(b => b.TicksPerSecond);
        long shots = bots.Sum(b => b.Client.ShotsFired), hits = bots.Sum(b => b.Client.HitsConfirmed);
        Console.WriteLine($"Match over: {slowest:F1} ticks/s in the slowest match, {shots} shots, {hits} hits.");
        if (slowest < GameConstants.TickRate * 0.98 || hits == 0)
            throw new LoadTestException("The match didn't run as it should.");

        // The server reports the result just after telling the players.
        foreach (var (name, _) in seats)
        {
            var clock = Stopwatch.StartNew();
            while ((await http.GetFromJsonAsync<Profile>($"accounts/{name}"))!.MatchesPlayed != 1)
            {
                if (clock.Elapsed > TimeSpan.FromSeconds(10))
                    throw new LoadTestException($"{name}'s match wasn't stored.");
                await Task.Delay(200);
            }
        }
        Console.WriteLine("Every player's match was stored.");
        return 0;
    }
    finally { bots.ForEach(b => b.Dispose()); }
}

// ---------- shared ----------

static async Task WaitFor(BotCrowd crowd, Func<bool> done, int seconds, Func<string> problem)
{
    var clock = Stopwatch.StartNew();
    while (true)
    {
        bool ok = false;
        string message = "";
        bool late = clock.Elapsed > TimeSpan.FromSeconds(seconds);
        crowd.Between(() => { ok = done(); if (!ok && late) message = problem(); });
        if (ok) return;
        if (late) throw new LoadTestException(message);
        await Task.Delay(50);
    }
}

sealed record Session(string Token);
sealed record Ticket(string State, string? Address, int? Port);
sealed record Profile(int MatchesPlayed);

sealed class LoadTestException(string message) : Exception(message);

/// <summary>--name value pairs.</summary>
sealed class Options(Dictionary<string, string> values)
{
    public static Options Parse(IEnumerable<string> args)
    {
        var values = new Dictionary<string, string>();
        foreach (string[] pair in args.Chunk(2))
        {
            if (pair.Length != 2 || !pair[0].StartsWith("--"))
                throw new LoadTestException($"Expected --name value, got '{pair[0]}'.");
            values[pair[0][2..]] = pair[1];
        }
        return new Options(values);
    }

    public string Text(string name, string? fallback = null) =>
        values.TryGetValue(name, out var v) ? v : fallback ?? throw new LoadTestException($"--{name} is needed.");

    public int Number(string name, int fallback) =>
        !values.TryGetValue(name, out var v) ? fallback :
        int.TryParse(v, out int n) && n > 0 ? n : throw new LoadTestException($"--{name} must be a positive number.");
}
