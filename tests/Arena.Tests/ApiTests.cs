using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Arena.Api;
using Arena.Api.Data;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Arena.Tests;

/// <summary>A clock the tests move by hand.</summary>
public sealed class ManualClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
    public void Advance(TimeSpan by) => Now += by;
}

/// <summary>
/// Runs the whole web service in memory (no network port) with its own
/// in-memory SQLite database and a hand-moved clock.
/// </summary>
public sealed class ApiFactory : WebApplicationFactory<Program>
{
    public const string TestKey = "dGhpcyBpcyBhIDMyIGJ5dGUgdGVzdCBrZXkgISEhISE="; // 32 bytes, tests only
    public const string TestServerKey = "game server key for tests only";

    private readonly SqliteConnection _keepAlive;
    private readonly Dictionary<string, string?> _settings;

    public ManualClock Clock { get; } = new();

    /// <param name="databaseName">Factories given the same name share a database.</param>
    public ApiFactory(string? databaseName = null, int iterations = 1000, int requestsPerMinute = 1000,
        string? tokenKey = TestKey, string environment = "Testing", string? serverKey = TestServerKey,
        Dictionary<string, string?>? extraSettings = null)
    {
        // An in-memory database lives while at least one connection to it is open.
        string connectionString = $"Data Source=file:{databaseName ?? Guid.NewGuid().ToString()}?mode=memory&cache=shared";
        _keepAlive = new SqliteConnection(connectionString);
        _keepAlive.Open();

        Environment = environment;
        _settings = new()
        {
            ["ConnectionStrings:Arena"] = connectionString,
            ["Auth:TokenKey"] = tokenKey,
            ["Auth:PasswordIterations"] = iterations.ToString(),
            ["Auth:RequestsPerMinutePerAddress"] = requestsPerMinute.ToString(),
            ["Auth:ServerKey"] = serverKey,
        };
        foreach (var (key, value) in extraSettings ?? [])
            _settings[key] = value;
    }

    public string Environment { get; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(Environment);
        foreach (var (key, value) in _settings)
            builder.UseSetting(key, value);
        builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(Clock));
    }

    public T WithDb<T>(Func<ArenaDb, T> read)
    {
        using var scope = Services.CreateScope();
        return read(scope.ServiceProvider.GetRequiredService<ArenaDb>());
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
            _keepAlive.Dispose();
    }
}

// Starting the service and hashing passwords uses a lot of CPU, which would
// skew the timing tests if they ran at the same moment.
[Collection(RealNetworkCollection.Name)]
public class ApiTests : IDisposable
{
    private readonly ApiFactory _api = new();
    private readonly HttpClient _http;

    public ApiTests() => _http = _api.CreateClient();

    public void Dispose() => _api.Dispose();

    private static Task<HttpResponseMessage> SignUp(HttpClient http, string username, string password) =>
        http.PostAsJsonAsync("/accounts", new { username, password });

    private static Task<HttpResponseMessage> LogIn(HttpClient http, string username, string password) =>
        http.PostAsJsonAsync("/sessions", new { username, password });

    private async Task<SessionView> SignUpAndLogIn(string username = "Benny", string password = "correct horse")
    {
        Assert.Equal(HttpStatusCode.Created, (await SignUp(_http, username, password)).StatusCode);
        var login = await LogIn(_http, username, password);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        return (await login.Content.ReadFromJsonAsync<SessionView>())!;
    }

    private async Task<HttpResponseMessage> GetMe(string? token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/accounts/me");
        if (token != null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await _http.SendAsync(request);
    }

    [Fact]
    public async Task SignUp_LogIn_ThenTheTokenProvesWhoYouAre()
    {
        var session = await SignUpAndLogIn();

        Assert.Equal("Benny", session.Username);
        Assert.Equal(_api.Clock.Now.AddHours(1), session.ExpiresAt);

        var me = await GetMe(session.Token);
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        var account = await me.Content.ReadFromJsonAsync<AccountView>();
        Assert.Equal(session.AccountId, account!.Id);
        Assert.Equal("Benny", account.Username);

        // Read back from the database, the time is still marked as UTC.
        Assert.Equal(DateTimeKind.Utc, account.CreatedAtUtc.Kind);
        Assert.Equal(_api.Clock.Now.UtcDateTime, account.CreatedAtUtc);
    }

    [Fact]
    public async Task Health_Answers()
    {
        Assert.Equal(HttpStatusCode.OK, (await _http.GetAsync("/health")).StatusCode);
    }

    [Theory]
    [InlineData("ab", "long enough password", "username")]
    [InlineData("bad name!", "long enough password", "username")]
    [InlineData("Benny", "short", "password")]
    [InlineData(null, null, "username")]
    public async Task SignUp_WithBadInput_SaysWhatIsWrong(string? username, string? password, string field)
    {
        var response = await _http.PostAsJsonAsync("/accounts", new { username, password });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(problem.RootElement.GetProperty("errors").TryGetProperty(field, out _));
        Assert.Equal(0, _api.WithDb(db => db.Accounts.Count()));
    }

    [Fact]
    public async Task SignUp_WithBrokenJson_IsABadRequest()
    {
        var response = await _http.PostAsync("/accounts", new StringContent("{not json", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task UsernamesDifferingOnlyByCase_CantBothExist()
    {
        Assert.Equal(HttpStatusCode.Created, (await SignUp(_http, "Benny", "password one")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await SignUp(_http, "bENNY", "password two")).StatusCode);

        // And either spelling logs in to the one account.
        Assert.Equal(HttpStatusCode.OK, (await LogIn(_http, "benny", "password one")).StatusCode);
    }

    [Fact]
    public async Task TwentySignUpsRacingForOneName_ExactlyOneWins()
    {
        var attempts = Enumerable.Range(0, 20).Select(i => SignUp(_api.CreateClient(), "Racer", $"password {i:00}"));
        var results = await Task.WhenAll(attempts);

        Assert.Equal(1, results.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.Equal(19, results.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        Assert.Equal(1, _api.WithDb(db => db.Accounts.Count()));
    }

    [Fact]
    public async Task PasswordIsStoredOnlyAsASaltedHash()
    {
        await SignUp(_http, "Benny", "my secret phrase");

        string stored = _api.WithDb(db => db.Accounts.Single().PasswordHash);
        Assert.StartsWith("pbkdf2-sha512$", stored);
        Assert.DoesNotContain("secret", stored);
    }

    [Fact]
    public async Task WrongPassword_AndUnknownName_GetTheSameAnswer()
    {
        await SignUp(_http, "Benny", "correct horse");

        var wrongPassword = await LogIn(_http, "Benny", "wrong horse");
        var unknownName = await LogIn(_http, "Nobody", "wrong horse");

        Assert.Equal(HttpStatusCode.Unauthorized, wrongPassword.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, unknownName.StatusCode);
        Assert.Equal(await WithoutTraceId(wrongPassword), await WithoutTraceId(unknownName));
    }

    /// <summary>Every response carries its own trace id for logs; everything else must match.</summary>
    private static async Task<string> WithoutTraceId(HttpResponseMessage response)
    {
        var body = System.Text.Json.Nodes.JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        Assert.True(body.Remove("traceId"));
        return body.ToJsonString();
    }

    [Fact]
    public async Task FiveWrongPasswords_LockTheAccountForFiveMinutes_EvenForTheRightPassword()
    {
        await SignUp(_http, "Benny", "correct horse");

        for (int i = 0; i < 4; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await LogIn(_http, "Benny", $"guess {i}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await LogIn(_http, "Benny", "guess 4")).StatusCode);

        var locked = await LogIn(_http, "Benny", "correct horse");
        Assert.Equal(HttpStatusCode.TooManyRequests, locked.StatusCode);
        Assert.Contains("retryAfterSeconds", await locked.Content.ReadAsStringAsync());

        _api.Clock.Advance(TimeSpan.FromMinutes(4.9));
        Assert.Equal(HttpStatusCode.TooManyRequests, (await LogIn(_http, "Benny", "correct horse")).StatusCode);

        _api.Clock.Advance(TimeSpan.FromMinutes(0.2));
        Assert.Equal(HttpStatusCode.OK, (await LogIn(_http, "Benny", "correct horse")).StatusCode);
    }

    [Fact]
    public async Task UnknownNames_LockToo_SoLockingDoesntRevealWhichNamesExist()
    {
        for (int i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await LogIn(_http, "Nobody", "guess")).StatusCode);

        Assert.Equal(HttpStatusCode.TooManyRequests, (await LogIn(_http, "Nobody", "guess")).StatusCode);
    }

    [Fact]
    public async Task ARightPassword_ResetsTheCountOfWrongOnes()
    {
        await SignUp(_http, "Benny", "correct horse");

        for (int round = 0; round < 3; round++)
        {
            for (int i = 0; i < 4; i++)
                await LogIn(_http, "Benny", "wrong");
            Assert.Equal(HttpStatusCode.OK, (await LogIn(_http, "Benny", "correct horse")).StatusCode);
        }
    }

    [Fact]
    public async Task LockingOneAccount_DoesntAffectOthers()
    {
        await SignUp(_http, "Benny", "correct horse");
        await SignUp(_http, "Other", "other password");

        for (int i = 0; i < 5; i++)
            await LogIn(_http, "Benny", "wrong");

        Assert.Equal(HttpStatusCode.OK, (await LogIn(_http, "Other", "other password")).StatusCode);
    }

    [Fact]
    public async Task Me_WithoutAValidToken_IsUnauthorized()
    {
        var session = await SignUpAndLogIn();
        string tampered = session.Token[..^2] + (session.Token[^2] == 'A' ? "B" : "A") + session.Token[^1];

        Assert.Equal(HttpStatusCode.Unauthorized, (await GetMe(null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetMe("not a token")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetMe(tampered)).StatusCode);
    }

    [Fact]
    public async Task Token_StopsWorkingAfterAnHour()
    {
        var session = await SignUpAndLogIn();

        _api.Clock.Advance(TimeSpan.FromMinutes(59));
        Assert.Equal(HttpStatusCode.OK, (await GetMe(session.Token)).StatusCode);

        _api.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetMe(session.Token)).StatusCode);
    }

    [Fact]
    public async Task TokenFromAServiceWithADifferentKey_IsRejected()
    {
        using var other = new ApiFactory(tokenKey: Convert.ToBase64String(new byte[32]));
        var otherHttp = other.CreateClient();
        await SignUp(otherHttp, "Benny", "correct horse");
        var session = (await (await LogIn(otherHttp, "Benny", "correct horse")).Content.ReadFromJsonAsync<SessionView>())!;

        await SignUp(_http, "Benny", "correct horse"); // Same name and id here, but our key didn't sign it.
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetMe(session.Token)).StatusCode);
    }

    [Fact]
    public async Task Profiles_ArePublic_AndFoundInAnyCase()
    {
        await SignUp(_http, "Benny", "correct horse");

        var found = await _http.GetFromJsonAsync<AccountView>("/accounts/bENNY");
        Assert.Equal("Benny", found!.Username);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync("/accounts/Nobody")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync("/accounts/x")).StatusCode);
    }

    [Fact]
    public async Task OneAddress_IsLimitedInHowFastItCanTry()
    {
        using var api = new ApiFactory(requestsPerMinute: 3);
        var http = api.CreateClient();

        for (int i = 0; i < 3; i++)
            Assert.NotEqual(HttpStatusCode.TooManyRequests, (await LogIn(http, "Benny", "wrong password")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await LogIn(http, "Benny", "wrong password")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await SignUp(http, "Benny", "password ok")).StatusCode);

        // Reading profiles isn't limited.
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/accounts/Benny")).StatusCode);
    }

    [Fact]
    public async Task RaisingTheRounds_UpgradesOldHashesAtTheNextLogIn()
    {
        string database = Guid.NewGuid().ToString();
        using var before = new ApiFactory(database, iterations: 1000);
        await SignUp(before.CreateClient(), "Benny", "correct horse");

        using var after = new ApiFactory(database, iterations: 2000);
        Assert.Equal(HttpStatusCode.OK, (await LogIn(after.CreateClient(), "Benny", "correct horse")).StatusCode);

        Assert.StartsWith("pbkdf2-sha512$2000$", after.WithDb(db => db.Accounts.Single().PasswordHash));
    }

    [Fact]
    public void OutsideDevelopment_AMissingKeyStopsTheServiceFromStarting()
    {
        using var api = new ApiFactory(tokenKey: null, environment: "Production");
        var error = Assert.Throws<InvalidOperationException>(() => api.CreateClient());
        Assert.Contains("TokenKey", error.Message);
    }
}
