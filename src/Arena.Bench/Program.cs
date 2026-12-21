using System.Diagnostics;
using System.Net.Http.Json;
using Arena.Api;
using Arena.Api.Data;
using Arena.Shared.Auth;
using Microsoft.EntityFrameworkCore;

// Measures the web service (src/Arena.Api) while it runs for real.
//
//   seed --db "Host=localhost;Username=arena;Database=arena_bench" [--players 10000] [--matches 50000]
//       Fills a new database with players and rated matches, written
//       directly (no web requests). Then start the web service on it.
//   read --api URL --path /leaderboard [--seconds 10] [--concurrency 8]
//       Asks for one page over and over: requests a second, and how long each took.
//   reports --api URL --players N [--seconds 10] [--concurrency 8]
//       Sends finished matches as a game server would (needs ARENA_SERVER_KEY).
//   matchmaking --api URL --players N [--rounds 10] [--group 4]
//       Players search together until told where to go (needs ARENA_TOKEN_KEY,
//       and a game server started with --matchmaking).

if (args.Length == 0)
    return Usage();

var options = Options.Parse(args.Skip(1));
try
{
    return args[0] switch
    {
        "seed" => await Seed(options),
        "read" => await Read(options),
        "reports" => await Reports(options),
        "matchmaking" => await Matchmaking(options),
        _ => Usage(),
    };
}
catch (BenchException e)
{
    Console.Error.WriteLine(e.Message);
    return 1;
}

static int Usage()
{
    Console.Error.WriteLine("Usage: Arena.Bench seed|read|reports|matchmaking [options]; see the top of Program.cs.");
    return 1;
}

// ---------- seed ----------

static async Task<int> Seed(Options o)
{
    string db = o.Text("db");
    int players = o.Number("players", 10_000);
    int matches = o.Number("matches", 50_000);

    var clock = Stopwatch.StartNew();
    var random = new Random(1);
    var options = new DbContextOptionsBuilder<ArenaDb>().UseNpgsql(db).Options;

    await using (var context = new ArenaDb(options))
    {
        // Never fill a database that is already there: it could be the real one.
        if (await context.Database.CanConnectAsync())
            throw new BenchException("That database already exists; pick a new name.");
        await context.Database.MigrateAsync();
        var created = DateTime.UtcNow.AddDays(-30);
        // Nobody can log in as these: the hash isn't a real one.
        context.Accounts.AddRange(Enumerable.Range(1, players).Select(i => new Account
        {
            Username = $"bench_{i}",
            NormalizedUsername = $"BENCH_{i}",
            PasswordHash = "bench-account-no-login",
            CreatedAtUtc = created,
        }));
        await context.SaveChangesAsync();
    }

    // Each player has a hidden skill; better players tend to place higher, so
    // ratings spread out the way they would in real play.
    double[] skill = Enumerable.Range(0, players + 1).Select(_ => random.NextDouble()).ToArray();
    double[] rating = Enumerable.Repeat(Elo.StartingRating, players + 1).ToArray();
    var time = DateTime.UtcNow.AddDays(-20);

    for (int done = 0; done < matches; done += 2000)
    {
        await using var context = new ArenaDb(options);
        context.ChangeTracker.AutoDetectChangesEnabled = false;

        for (int m = done; m < Math.Min(matches, done + 2000); m++)
        {
            var ids = new HashSet<int>();
            while (ids.Count < 4)
                ids.Add(random.Next(1, players + 1));

            var placed = ids.Select(id => (Id: id, Score: skill[id] + random.NextDouble())).OrderByDescending(p => p.Score).ToList();
            var lines = placed.Select((p, place) => new Elo.Player(p.Id, rating[p.Id], Kills: 12 - 3 * place, Deaths: 3 + place, LeftEarly: false)).ToList();
            var after = Elo.Rate(lines);

            time = time.AddSeconds(30);
            context.Matches.Add(new Match
            {
                Id = Guid.NewGuid(),
                StartedAtUtc = time.AddMinutes(-3),
                EndedAtUtc = time,
                Players = lines.Select(l => new MatchPlayer
                {
                    AccountId = l.AccountId,
                    Kills = l.Kills,
                    Deaths = l.Deaths,
                    RatingBefore = l.Rating,
                    RatingAfter = after[l.AccountId],
                }).ToList(),
            });
            foreach (var (id, r) in after)
                rating[id] = r;
        }
        await context.SaveChangesAsync();
    }

    await using (var context = new ArenaDb(options))
    {
        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            for (int id = 1; id <= players; id++)
                await context.Accounts.Where(a => a.Id == id).ExecuteUpdateAsync(s => s.SetProperty(a => a.Rating, rating[id]));
            await transaction.CommitAsync();
        }

        // What PostgreSQL does by itself within minutes in normal use: count
        // what is in the tables, so it picks good plans.
        await context.Database.ExecuteSqlRawAsync("VACUUM ANALYZE");
    }

    Console.WriteLine($"Seeded {players} players and {matches} matches in {clock.Elapsed.TotalSeconds:F0} s.");
    return 0;
}

// ---------- read ----------

static async Task<int> Read(Options o)
{
    using var http = new HttpClient { BaseAddress = new Uri(o.Text("api")) };
    string path = o.Text("path");
    var result = await Hammer(o.Number("seconds", 10), o.Number("concurrency", 8), async _ =>
    {
        using var response = await http.GetAsync(path);
        await response.Content.ReadAsByteArrayAsync();
        return response.IsSuccessStatusCode;
    });
    result.Print($"GET {path}");
    return 0;
}

// ---------- reports ----------

static async Task<int> Reports(Options o)
{
    string key = Environment.GetEnvironmentVariable("ARENA_SERVER_KEY") ?? throw new BenchException("Set ARENA_SERVER_KEY.");
    int players = o.Number("players", 0);
    if (players < 4)
        throw new BenchException("--players: how many accounts exist (ids 1 to N), at least 4.");

    using var http = new HttpClient { BaseAddress = new Uri(o.Text("api")) };
    http.DefaultRequestHeaders.Add(MatchEndpoints.ServerKeyHeader, key);

    var result = await Hammer(o.Number("seconds", 10), o.Number("concurrency", 8), async random =>
    {
        var ids = new HashSet<int>();
        while (ids.Count < 4)
            ids.Add(random.Next(1, players + 1));
        var now = DateTimeOffset.UtcNow;
        var report = new MatchReport(Guid.NewGuid(), now.AddMinutes(-3), now, 0,
            ids.Select((id, place) => new MatchReportPlayer(id, 12 - 3 * place, 3 + place, false)).ToList());
        using var response = await http.PostAsJsonAsync("/matches", report);
        return response.IsSuccessStatusCode;
    });
    result.Print("POST /matches (store and rate a 4-player match)");
    return 0;
}

// ---------- matchmaking ----------

static async Task<int> Matchmaking(Options o)
{
    string keyText = Environment.GetEnvironmentVariable("ARENA_TOKEN_KEY") ?? throw new BenchException("Set ARENA_TOKEN_KEY.");
    byte[] key = Convert.FromBase64String(keyText);
    int players = o.Number("players", 0);
    int group = o.Number("group", 4);
    int rounds = o.Number("rounds", 10);
    if (players < group)
        throw new BenchException($"--players: how many accounts exist (ids 1 to N), at least {group}.");

    using var http = new HttpClient { BaseAddress = new Uri(o.Text("api")) };
    var waits = new List<double>();
    var random = new Random(2);

    for (int round = 0; round < rounds; round++)
    {
        var ids = new HashSet<int>();
        while (ids.Count < group)
            ids.Add(random.Next(1, players + 1));

        // Tokens made here with the shared key, as the web service would sign them.
        long expires = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
        var searchers = ids.Select(id => (Id: id, Token: AccessToken.Create(new TokenClaims(id, $"bench_{id}", expires), key))).ToList();

        HttpRequestMessage Request(HttpMethod method, string token)
        {
            var request = new HttpRequestMessage(method, "/queue");
            request.Headers.Authorization = new("Bearer", token);
            return request;
        }

        var started = Stopwatch.StartNew();
        foreach (var s in searchers)
            (await http.SendAsync(Request(HttpMethod.Post, s.Token))).EnsureSuccessStatusCode();

        // Ask every 20 ms (the game asks once a second; finer here to time it well).
        var matchedAt = new Dictionary<int, double>();
        while (matchedAt.Count < group)
        {
            if (started.Elapsed > TimeSpan.FromSeconds(30))
                throw new BenchException("Nobody was matched in 30 s. Is a game server running with --matchmaking?");
            foreach (var s in searchers.Where(s => !matchedAt.ContainsKey(s.Id)))
            {
                var status = await (await http.SendAsync(Request(HttpMethod.Get, s.Token))).Content.ReadFromJsonAsync<QueueStatus>();
                if (status!.State == "matched")
                    matchedAt[s.Id] = started.Elapsed.TotalMilliseconds;
            }
            await Task.Delay(20);
        }
        waits.AddRange(matchedAt.Values);

        // Give the seats back, so the server is free for the next round.
        foreach (var s in searchers)
            await http.SendAsync(Request(HttpMethod.Delete, s.Token));
        var ratings = new List<int>();
        foreach (var s in searchers)
            ratings.Add((await http.GetFromJsonAsync<RatingOnly>($"/accounts/bench_{s.Id}"))!.Rating);
        Console.WriteLine($"round {round + 1}: all {group} matched within {matchedAt.Values.Max():F0} ms (ratings {ratings.Min()}–{ratings.Max()}, {ratings.Max() - ratings.Min()} apart)");
        await Task.Delay(random.Next(500, 2500)); // Start rounds at different points of the server's check-in cycle.
    }

    var sorted = waits.Order().ToList();
    Console.WriteLine($"Find match to \"matched\", {group} players searching together, {rounds} rounds: " +
                      $"median {Percentile(sorted, 50):F0} ms, p95 {Percentile(sorted, 95):F0} ms, max {sorted[^1]:F0} ms");
    return 0;
}

// ---------- shared ----------

/// <summary>Runs <paramref name="concurrency"/> loops doing one request each, for a while.</summary>
static async Task<Result> Hammer(int seconds, int concurrency, Func<Random, Task<bool>> once)
{
    var latencies = new List<double>[concurrency];
    int failures = 0;
    var clock = Stopwatch.StartNew();
    var end = TimeSpan.FromSeconds(seconds);

    await Task.WhenAll(Enumerable.Range(0, concurrency).Select(async worker =>
    {
        var random = new Random(worker);
        var mine = latencies[worker] = [];
        while (clock.Elapsed < end)
        {
            var started = clock.Elapsed;
            bool ok;
            try { ok = await once(random); }
            catch (HttpRequestException) { ok = false; }
            mine.Add((clock.Elapsed - started).TotalMilliseconds);
            if (!ok) Interlocked.Increment(ref failures);
        }
    }));

    var all = latencies.SelectMany(l => l).Order().ToList();
    return new Result(all.Count / clock.Elapsed.TotalSeconds, all, failures, concurrency);
}

static double Percentile(List<double> sorted, double p) =>
    sorted.Count == 0 ? 0 : sorted[Math.Min(sorted.Count - 1, (int)Math.Ceiling(p / 100 * sorted.Count) - 1)];

sealed record Result(double PerSecond, List<double> SortedMs, int Failures, int Concurrency)
{
    public void Print(string what) =>
        Console.WriteLine($"{what}, {Concurrency} at a time: {PerSecond:F0}/s, " +
                          $"median {P(50):F1} ms, p95 {P(95):F1} ms, p99 {P(99):F1} ms, {SortedMs.Count} requests, {Failures} failed");

    private double P(double p) => SortedMs.Count == 0 ? 0 : SortedMs[Math.Min(SortedMs.Count - 1, (int)Math.Ceiling(p / 100 * SortedMs.Count) - 1)];
}

sealed record RatingOnly(int Rating);

sealed class BenchException(string message) : Exception(message);

/// <summary>--name value pairs.</summary>
sealed class Options(Dictionary<string, string> values)
{
    public static Options Parse(IEnumerable<string> args)
    {
        var list = args.ToList();
        var values = new Dictionary<string, string>();
        for (int i = 0; i + 1 < list.Count; i += 2)
        {
            if (!list[i].StartsWith("--"))
                throw new BenchException($"Expected --name value, got '{list[i]}'.");
            values[list[i][2..]] = list[i + 1];
        }
        return new Options(values);
    }

    public string Text(string name) => values.TryGetValue(name, out var v) ? v : throw new BenchException($"--{name} is needed.");

    public int Number(string name, int fallback) =>
        values.TryGetValue(name, out var v) ? (int.TryParse(v, out int n) && n > 0 ? n : throw new BenchException($"--{name} must be a positive number.")) : fallback;
}
