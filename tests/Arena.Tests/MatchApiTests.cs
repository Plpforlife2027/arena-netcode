using System.Net;
using System.Net.Http.Json;
using Arena.Api;
using Arena.Server;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Arena.Tests;

[Collection(RealNetworkCollection.Name)] // Starts the web service; see ApiTests.
public class MatchApiTests : IDisposable
{
    private readonly ApiFactory _api = new();
    private readonly HttpClient _http;
    private readonly HttpClient _server;
    private readonly DateTimeOffset _start = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);

    public MatchApiTests()
    {
        _http = _api.CreateClient();
        _server = _api.CreateClient();
        _server.DefaultRequestHeaders.Add(MatchEndpoints.ServerKeyHeader, ApiFactory.TestServerKey);
    }

    public void Dispose() => _api.Dispose();

    private async Task<int> SignUp(string username)
    {
        var response = await _http.PostAsJsonAsync("/accounts", new { username, password = "a long password" });
        return (await response.Content.ReadFromJsonAsync<AccountView>())!.Id;
    }

    private object Report(Guid id, params object[] players) => new
    {
        id,
        startedAt = _start,
        endedAt = _start.AddMinutes(3),
        guestCount = 1,
        players,
    };

    private static object Line(int accountId, int kills, int deaths, bool leftEarly = false) =>
        new { accountId, kills, deaths, leftEarly };

    [Fact]
    public async Task GameServer_ReportsAMatch_AndAnyoneCanReadIt()
    {
        int benny = await SignUp("Benny");
        int ana = await SignUp("Ana");
        var id = Guid.NewGuid();

        var response = await _server.PostAsJsonAsync("/matches", Report(id, Line(ana, 1, 3, leftEarly: true), Line(benny, 5, 1)));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var match = await _http.GetFromJsonAsync<MatchView>($"/matches/{id}");
        Assert.Equal(["Benny", "Ana"], match!.Players.Select(p => p.Username)); // Best first.
        Assert.True(match.Players[1].LeftEarly);
        Assert.Equal(1, match.GuestCount);
        Assert.Equal(_start.UtcDateTime, match.StartedAtUtc);
        Assert.Equal(DateTimeKind.Utc, match.EndedAtUtc.Kind);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("wrong key")]
    [InlineData("game server key for tests onl")]
    public async Task WithoutTheServerKey_ReportsAreRefused(string? key)
    {
        int benny = await SignUp("Benny");
        var request = new HttpRequestMessage(HttpMethod.Post, "/matches") { Content = JsonContent.Create(Report(Guid.NewGuid(), Line(benny, 99, 0))) };
        if (key != null)
            request.Headers.Add(MatchEndpoints.ServerKeyHeader, key);

        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(request)).StatusCode);
        Assert.Empty((await _http.GetFromJsonAsync<List<MatchView>>("/matches"))!);
    }

    [Fact]
    public async Task WithNoServerKeyConfigured_AllReportsAreRefused()
    {
        using var api = new ApiFactory(serverKey: null);
        var http = api.CreateClient();
        http.DefaultRequestHeaders.Add(MatchEndpoints.ServerKeyHeader, "anything");

        Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsJsonAsync("/matches", Report(Guid.NewGuid()))).StatusCode);
    }

    [Fact]
    public async Task SendingTheSameReportAgain_DoesntCountItTwice()
    {
        int benny = await SignUp("Benny");
        var report = Report(Guid.NewGuid(), Line(benny, 2, 1));

        Assert.Equal(HttpStatusCode.Created, (await _server.PostAsJsonAsync("/matches", report)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _server.PostAsJsonAsync("/matches", report)).StatusCode);

        var profile = await _http.GetFromJsonAsync<ProfileView>("/accounts/Benny");
        Assert.Equal((1, 2, 1), (profile!.MatchesPlayed, profile.Kills, profile.Deaths));
    }

    [Fact]
    public async Task TenCopiesArrivingAtOnce_StoreOneMatch()
    {
        int benny = await SignUp("Benny");
        var report = Report(Guid.NewGuid(), Line(benny, 2, 1));

        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => _server.PostAsJsonAsync("/matches", report)));

        Assert.All(responses, r => Assert.True(r.IsSuccessStatusCode, r.StatusCode.ToString()));
        Assert.Single((await _http.GetFromJsonAsync<List<MatchView>>("/matches"))!);
    }

    [Fact]
    public async Task BadReports_AreRefused_WithTheReason()
    {
        int benny = await SignUp("Benny");

        async Task<string> Refusal(object report)
        {
            var response = await _server.PostAsJsonAsync("/matches", report);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            return await response.Content.ReadAsStringAsync();
        }

        Assert.Contains("doesn't exist", await Refusal(Report(Guid.NewGuid(), Line(9999, 1, 1))));
        Assert.Contains("twice", await Refusal(Report(Guid.NewGuid(), Line(benny, 1, 1), Line(benny, 2, 2))));
        Assert.Contains("out of range", await Refusal(Report(Guid.NewGuid(), Line(benny, -1, 0))));
        Assert.Contains("missing", await Refusal(Report(Guid.Empty, Line(benny, 1, 1))));
        Assert.Contains("ends before", await Refusal(new { id = Guid.NewGuid(), startedAt = _start, endedAt = _start.AddSeconds(-1), guestCount = 0, players = Array.Empty<object>() }));
        Assert.Contains("longer than", await Refusal(new { id = Guid.NewGuid(), startedAt = _start, endedAt = _start.AddHours(2), guestCount = 0, players = Array.Empty<object>() }));

        Assert.Empty((await _http.GetFromJsonAsync<List<MatchView>>("/matches"))!);
    }

    [Fact]
    public async Task APlayersPage_ShowsTheirMatches_NewestFirst_AndTotals()
    {
        int benny = await SignUp("Benny");
        int ana = await SignUp("Ana");
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await _server.PostAsJsonAsync("/matches", Report(first, Line(benny, 3, 2), Line(ana, 2, 3)));
        await _server.PostAsJsonAsync("/matches", new
        {
            id = second, startedAt = _start.AddMinutes(5), endedAt = _start.AddMinutes(8), guestCount = 0,
            players = new[] { Line(benny, 4, 0) },
        });

        var matches = await _http.GetFromJsonAsync<List<PlayerMatchView>>("/accounts/benny/matches");
        Assert.Equal([second, first], matches!.Select(m => m.MatchId));
        Assert.Equal(DateTimeKind.Utc, matches![0].EndedAtUtc.Kind);

        var profile = await _http.GetFromJsonAsync<ProfileView>("/accounts/Benny");
        Assert.Equal((2, 7, 2), (profile!.MatchesPlayed, profile.Kills, profile.Deaths));

        var anaProfile = await _http.GetFromJsonAsync<ProfileView>("/accounts/Ana");
        Assert.Equal((1, 2, 3), (anaProfile!.MatchesPlayed, anaProfile.Kills, anaProfile.Deaths));

        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync("/accounts/Nobody/matches")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync($"/matches/{Guid.NewGuid()}")).StatusCode);
    }
}

/// <summary>Fails the first few requests, as a web service that is down for a moment would.</summary>
internal sealed class FlakyHandler(int failures, HttpMessageHandler inner) : DelegatingHandler(inner)
{
    public int Calls { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        return Calls <= failures
            ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))
            : base.SendAsync(request, cancellationToken);
    }
}

[Collection(RealNetworkCollection.Name)]
public class MatchReporterTests : IDisposable
{
    private static readonly TimeSpan[] QuickRetries = [TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10)];

    private readonly ApiFactory _api = new();
    private readonly List<string> _log = [];

    public void Dispose() => _api.Dispose();

    private async Task<int> SignUp(string username)
    {
        var response = await _api.CreateClient().PostAsJsonAsync("/accounts", new { username, password = "a long password" });
        return (await response.Content.ReadFromJsonAsync<AccountView>())!.Id;
    }

    private HttpClient ClientWith(int failures, out FlakyHandler handler)
    {
        handler = new FlakyHandler(failures, _api.Server.CreateHandler());
        return new HttpClient(handler) { BaseAddress = _api.Server.BaseAddress };
    }

    private static MatchResult Result(params PlayerResult[] players) =>
        new(Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(-3), DateTimeOffset.UtcNow, players);

    private static async Task WaitFor(Func<bool> condition)
    {
        for (int i = 0; i < 500 && !condition(); i++)
            await Task.Delay(10);
        Assert.True(condition(), "timed out");
    }

    [Fact]
    public async Task AReportedMatch_IsStored_WithGuestsOnlyCounted()
    {
        int benny = await SignUp("Benny");
        await using var reporter = new HttpMatchReporter(ClientWith(0, out _), ApiFactory.TestServerKey, _log.Add, QuickRetries);

        var result = Result(new PlayerResult(1, benny, "Benny", 3, 1, false), new PlayerResult(2, null, "Guest 2", 1, 3, false));
        reporter.Report(result);
        await WaitFor(() => reporter.Sent == 1);

        var match = await _api.CreateClient().GetFromJsonAsync<MatchView>($"/matches/{result.Id}");
        Assert.Equal("Benny", Assert.Single(match!.Players).Username);
        Assert.Equal(1, match.GuestCount);
    }

    [Fact]
    public async Task WhileTheServiceIsDown_ItRetries_ThenSucceeds()
    {
        int benny = await SignUp("Benny");
        await using var reporter = new HttpMatchReporter(ClientWith(2, out var handler), ApiFactory.TestServerKey, _log.Add, QuickRetries);

        reporter.Report(Result(new PlayerResult(1, benny, "Benny", 3, 1, false)));
        await WaitFor(() => reporter.Sent == 1);

        Assert.Equal(3, handler.Calls);
        Assert.Contains(_log, line => line.Contains("after 2 retries"));
    }

    [Fact]
    public async Task IfTheServiceStaysDown_ItGivesUpAfterTheLastRetry()
    {
        await using var reporter = new HttpMatchReporter(ClientWith(100, out var handler), ApiFactory.TestServerKey, _log.Add, QuickRetries);

        reporter.Report(Result());
        await WaitFor(() => reporter.Failed == 1);

        Assert.Equal(QuickRetries.Length + 1, handler.Calls);
        Assert.Contains(_log, line => line.Contains("giving up"));
    }

    [Fact]
    public async Task AWrongKey_IsNotRetried()
    {
        await using var reporter = new HttpMatchReporter(ClientWith(0, out var handler), "wrong key", _log.Add, QuickRetries);

        reporter.Report(Result());
        await WaitFor(() => reporter.Failed == 1);

        Assert.Equal(1, handler.Calls);
        Assert.Contains(_log, line => line.Contains("not retrying"));
    }

    [Fact]
    public async Task Report_ReturnsAtOnce_EvenWhenTheServiceIsSlow()
    {
        var slow = new HttpClient(new SlowHandler()) { BaseAddress = new Uri("http://localhost/") };
        await using var reporter = new HttpMatchReporter(slow, "key", _log.Add, []);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 50; i++)
            reporter.Report(Result());
        Assert.True(clock.ElapsedMilliseconds < 50, $"took {clock.ElapsedMilliseconds} ms");
    }

    private sealed class SlowHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}

/// <summary>The SQL that match pages send to the database.</summary>
[Collection(RealNetworkCollection.Name)] // Starts the web service; see ApiTests.
public class MatchQueryTests : IDisposable
{
    /// <summary>Keeps the text of every SQL command the web service runs.</summary>
    private sealed class SqlRecorder : ILoggerProvider, ILogger
    {
        public readonly List<string> Commands = [];

        public ILogger CreateLogger(string category) =>
            category == "Microsoft.EntityFrameworkCore.Database.Command" ? this : NullLogger.Instance;

        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> format)
        {
            lock (Commands) Commands.Add(format(state, exception));
        }

        public bool IsEnabled(LogLevel level) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Dispose() { }
    }

    private readonly SqlRecorder _sql = new();
    private readonly ApiFactory _api = new(extraSettings: new()
    {
        ["Logging:LogLevel:Microsoft.EntityFrameworkCore.Database.Command"] = "Information",
    });
    private readonly WebApplicationFactory<Program> _logged;

    public MatchQueryTests() =>
        _logged = _api.WithWebHostBuilder(b => b.ConfigureLogging(l => l.AddProvider(_sql)));

    public void Dispose()
    {
        _logged.Dispose();
        _api.Dispose();
    }

    [Fact]
    public async Task MatchPages_NeverReadPasswordHashes()
    {
        var http = _logged.CreateClient();
        var server = _logged.CreateClient();
        server.DefaultRequestHeaders.Add(MatchEndpoints.ServerKeyHeader, ApiFactory.TestServerKey);

        var ids = new List<int>();
        foreach (var name in new[] { "Ann", "Bob", "Cat" })
        {
            var made = await http.PostAsJsonAsync("/accounts", new { username = name, password = "a long password" });
            ids.Add((await made.Content.ReadFromJsonAsync<AccountView>())!.Id);
        }
        var start = DateTimeOffset.UtcNow.AddMinutes(-3);
        var matchIds = new List<Guid>();
        for (int i = 0; i < 3; i++)
        {
            var id = Guid.NewGuid();
            matchIds.Add(id);
            var report = new { id, startedAt = start.AddSeconds(i), endedAt = start.AddMinutes(3).AddSeconds(i), guestCount = 0,
                players = ids.Select((a, place) => new { accountId = a, kills = 5 - place, deaths = place, leftEarly = false }) };
            (await server.PostAsJsonAsync("/matches", report)).EnsureSuccessStatusCode();
        }

        lock (_sql.Commands) _sql.Commands.Clear();
        var one = await http.GetFromJsonAsync<MatchView>($"/matches/{matchIds[0]}");
        var recent = await http.GetFromJsonAsync<List<MatchView>>("/matches");

        // Still the right answers: best first, newest first.
        Assert.Equal(["Ann", "Bob", "Cat"], one!.Players.Select(p => p.Username));
        Assert.Equal(matchIds.AsEnumerable().Reverse(), recent!.Select(m => m.Id));
        Assert.All(recent!, m => Assert.Equal(3, m.Players.Count));

        // And only what the pages show is read. (Loading players with
        // Include read whole accounts, and was 360 times slower; see docs/how-it-works.md.)
        string[] commands;
        lock (_sql.Commands) commands = _sql.Commands.ToArray();
        Assert.NotEmpty(commands);
        Assert.DoesNotContain(commands, c => c.Contains("PasswordHash"));
    }
}
