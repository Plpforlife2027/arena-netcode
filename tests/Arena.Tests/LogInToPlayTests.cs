using System.Diagnostics;
using System.Net.Http.Json;
using Arena.Api;
using Arena.Client;
using Arena.Server;
using Arena.Shared;
using Arena.Shared.Protocol;

namespace Arena.Tests;

/// <summary>
/// The whole path: log in to the web service, then join a game server over
/// real UDP with the token. The two only share the signing key; the game
/// server never calls the web service.
/// </summary>
[Collection(RealNetworkCollection.Name)]
public sealed class LogInToPlayTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private readonly ApiFactory _api = new();
    private readonly HttpClient _http;
    private readonly LiteNetTransport _transport = new();
    private readonly GameServer _server;
    private readonly List<ArenaClient> _clients = [];
    private readonly List<string> _serverLog = [];

    public LogInToPlayTests()
    {
        _http = _api.CreateClient();
        var rules = new JoinRules
        {
            TokenKey = Convert.FromBase64String(ApiFactory.TestKey),
            AllowGuests = false,
            UnixNow = () => _api.Clock.Now.ToUnixTimeSeconds(),
        };
        _server = new GameServer(new World(), _transport, _serverLog.Add, rules);
        _transport.Attach(_server);
        _transport.Start(0);
    }

    public void Dispose()
    {
        foreach (var client in _clients)
            client.Dispose();
        _transport.Dispose();
        _api.Dispose();
    }

    private async Task<string> SignUpAndLogIn(string username)
    {
        var credentials = new { username, password = "a long password" };
        (await _http.PostAsJsonAsync("/accounts", credentials)).EnsureSuccessStatusCode();
        var response = await _http.PostAsJsonAsync("/sessions", credentials);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<SessionView>())!.Token;
    }

    private ArenaClient Connect(string token = "")
    {
        var client = new ArenaClient();
        _clients.Add(client);
        client.Connect("127.0.0.1", _transport.Port, token);
        return client;
    }

    private void RunUntil(Func<bool> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        var last = clock.Elapsed;
        var ticker = new FixedTicker(GameConstants.TickDelta);
        while (clock.Elapsed < Timeout)
        {
            var now = clock.Elapsed;
            float dt = (float)(now - last).TotalSeconds;
            last = now;

            _transport.Poll();
            _server.Update(ticker.Advance(dt));
            foreach (var client in _clients)
                client.Update(dt, InputFlags.None);

            if (condition())
                return;
            Thread.Sleep(5);
        }

        Assert.Fail($"Timed out waiting for: {what}");
    }

    [Fact]
    public async Task LoggedInPlayers_SeeEachOthersUsernames()
    {
        var benny = Connect(await SignUpAndLogIn("Benny"));
        var ana = Connect(await SignUpAndLogIn("Ana"));

        RunUntil(() => benny.Names.Count == 2 && ana.Names.Count == 2, "both names known on both screens");

        Assert.Equal("Benny", ana.NameOf(benny.LocalPlayerId!.Value));
        Assert.Equal("Ana", benny.NameOf(ana.LocalPlayerId!.Value));
        Assert.Equal("Benny", benny.NameOf(benny.LocalPlayerId!.Value));
        Assert.Contains(_serverLog, line => line.Contains("joined as Benny"));
    }

    [Fact]
    public void WithoutLoggingIn_TheServerSaysToLogIn()
    {
        var guest = Connect();

        RunUntil(() => guest.Status == ClientStatus.Rejected, "rejected");
        Assert.Equal(RejectReason.LoginRequired, guest.RejectReason);
        Assert.Equal("This server needs you to log in.", guest.DisconnectReason);
    }

    [Fact]
    public async Task AnExpiredLogIn_IsTurnedAway()
    {
        string token = await SignUpAndLogIn("Benny");
        _api.Clock.Advance(TimeSpan.FromHours(1));

        var client = Connect(token);
        RunUntil(() => client.Status == ClientStatus.Rejected, "rejected");
        Assert.Equal(RejectReason.BadToken, client.RejectReason);
    }

    [Fact]
    public async Task LoggingInFromASecondGame_MovesYouThere()
    {
        string token = await SignUpAndLogIn("Benny");
        var first = Connect(token);
        RunUntil(() => first.Status == ClientStatus.Joined, "first joined");

        var second = Connect(token);
        RunUntil(() => second.Status == ClientStatus.Joined && first.Status == ClientStatus.Rejected, "second takes over");

        Assert.Equal(RejectReason.LoggedInElsewhere, first.RejectReason);
        Assert.Single(_server.World.Players);
    }
}
