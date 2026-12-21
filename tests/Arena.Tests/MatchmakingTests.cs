using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Arena.Api;
using Arena.Server;
using Arena.Shared;
using Arena.Shared.Auth;
using Arena.Shared.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Arena.Tests;

/// <summary>The matchmaker on its own, with a hand-moved clock.</summary>
public class MatchmakerTests
{
    private readonly ManualClock _clock = new();
    private readonly MatchmakingOptions _options = new();
    private readonly Matchmaker _mm;

    public MatchmakerTests() => _mm = new Matchmaker(Options.Create(_options), _clock);

    private List<int> Beat(string name, int port, params int[] present) =>
        _mm.Heartbeat(name, "127.0.0.1", port, GameConstants.MaxPlayers, "Waiting", present, 0);

    private void Wait(double seconds, params int[] stillAsking)
    {
        // Players keep asking once a second, as the game does.
        for (int s = 0; s < seconds; s++)
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            foreach (int id in stillAsking)
                _mm.Status(id);
            _mm.Tick();
        }
    }

    [Fact]
    public void TwoPlayers_WaitForMore_ThenGetAServer_OnceItConfirms()
    {
        Beat("A", 9050);
        _mm.Enqueue(1, 1000);
        _mm.Enqueue(2, 1000);

        Wait(_options.FillWaitSeconds - 1, 1, 2);
        Assert.Equal("searching", _mm.Status(1).State); // Still hoping for a full group.

        Wait(1, 1, 2);
        Assert.Equal("searching", _mm.Status(1).State); // Placed, but the server doesn't know yet.

        Assert.Equal([1, 2], Beat("A", 9050).Order());
        var status = _mm.Status(2);
        Assert.Equal(("matched", "A", "127.0.0.1", 9050), (status.State, status.ServerName, status.Address, status.Port));
    }

    [Fact]
    public void AFullGroup_GoesAtOnce()
    {
        Beat("A", 9050);
        for (int id = 1; id <= GameConstants.MaxPlayers; id++)
            _mm.Enqueue(id, 1000);

        _mm.Tick();

        Assert.Equal(GameConstants.MaxPlayers, Beat("A", 9050).Count);
    }

    [Fact]
    public void WithNoServer_EveryoneKeepsWaiting()
    {
        _mm.Enqueue(1, 1000);
        _mm.Enqueue(2, 1000);
        Wait(30, 1, 2);
        Assert.Equal("searching", _mm.Status(1).State);
        Assert.Equal(0, _mm.GroupsFormed);
    }

    [Fact]
    public void GroupsOnlyGoToEmptyServers_OnePerGroup()
    {
        Beat("A", 9050, present: 77); // Someone is playing here already.
        Beat("B", 9051);
        Beat("C", 9052);
        for (int id = 1; id <= GameConstants.MaxPlayers + 2; id++)
            _mm.Enqueue(id, 1000);

        Wait(_options.FillWaitSeconds, Enumerable.Range(1, 6).ToArray());

        Assert.Empty(Beat("A", 9050, present: 77));
        Assert.Equal([1, 2, 3, 4], Beat("B", 9051).Order()); // Longest-waiting first.
        Assert.Equal([5, 6], Beat("C", 9052).Order());
    }

    [Fact]
    public void ALonePlayer_IsNeverStartedAlone()
    {
        Beat("A", 9050);
        _mm.Enqueue(1, 1000);
        Wait(14, 1);
        Assert.Empty(Beat("A", 9050));
    }

    [Fact]
    public void FarApartRatings_WaitForEachOther_ButNotForever()
    {
        Beat("A", 9050);
        _mm.Enqueue(1, 1000);
        _mm.Enqueue(2, 1500);

        // The range starts at 100 and grows 25 a second: 500 apart takes 16 seconds.
        Wait(15, 1, 2);
        Assert.Empty(Beat("A", 9050));

        Wait(1, 1, 2);
        Assert.Equal(2, Beat("A", 9050).Count);
    }

    [Fact]
    public void CloseRatings_AreGroupedBeforeFarOnes()
    {
        Beat("A", 9050);
        Beat("B", 9051);
        _mm.Enqueue(1, 1000);
        _mm.Enqueue(2, 2000);
        _mm.Enqueue(3, 1050);
        _mm.Enqueue(4, 1990);

        Wait(_options.FillWaitSeconds, 1, 2, 3, 4);

        Assert.Equal([1, 3], Beat("A", 9050).Order());
        Assert.Equal([2, 4], Beat("B", 9051).Order());
    }

    [Fact]
    public void ArrivingPlayers_FinishMatchmaking_AndTheServerIsBusy()
    {
        Beat("A", 9050);
        _mm.Enqueue(1, 1000);
        _mm.Enqueue(2, 1000);
        Wait(_options.FillWaitSeconds, 1, 2);
        Beat("A", 9050);

        Assert.Equal([2], Beat("A", 9050, present: 1));
        Assert.Equal("none", _mm.Status(1).State); // Done: playing.
        Assert.Empty(Beat("A", 9050, present: [1, 2]));

        _mm.Enqueue(3, 1000);
        _mm.Enqueue(4, 1000);
        Wait(_options.FillWaitSeconds, 3, 4);
        Assert.Equal("searching", _mm.Status(3).State); // A is taken.
    }

    [Fact]
    public void ASeat_IsGivenUp_IfThePlayerNeverComes()
    {
        Beat("A", 9050);
        _mm.Enqueue(1, 1000);
        _mm.Enqueue(2, 1000);
        Wait(_options.FillWaitSeconds, 1, 2);
        Beat("A", 9050);

        for (int s = 0; s < _options.ReservationSeconds; s++) // The server stays up; nobody arrives.
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            Beat("A", 9050);
            _mm.Tick();
        }

        Assert.Empty(Beat("A", 9050));
        Assert.Equal("none", _mm.Status(1).State);
    }

    [Fact]
    public void WhenAServerGoesQuiet_ItsPlayersSearchAgain()
    {
        Beat("A", 9050);
        _mm.Enqueue(1, 1000);
        _mm.Enqueue(2, 1000);
        Wait(_options.FillWaitSeconds, 1, 2);
        Beat("A", 9050);

        Wait(_options.ServerTimeoutSeconds + 1, 1, 2); // A never checks in again.

        Assert.Empty(_mm.Servers());
        Assert.Equal("searching", _mm.Status(1).State);

        Beat("B", 9051);
        Wait(_options.FillWaitSeconds, 1, 2);
        Assert.Equal(2, Beat("B", 9051).Count);
    }

    [Fact]
    public void PlayersWhoStopAsking_AreDropped_AndCanLeave()
    {
        _mm.Enqueue(1, 1000);
        _mm.Enqueue(2, 1000);
        Wait(_options.QueueTimeoutSeconds + 1, 1); // 2 closed the game.

        Assert.Equal("none", _mm.Status(2).State);
        Assert.Equal(1, _mm.Status(1).PlayersSearching);

        _mm.Leave(1);
        Assert.Equal("none", _mm.Status(1).State);
    }

    [Fact]
    public void SearchingAgain_GivesUpTheOldSeat()
    {
        Beat("A", 9050);
        _mm.Enqueue(1, 1000);
        _mm.Enqueue(2, 1000);
        Wait(_options.FillWaitSeconds, 1, 2);

        _mm.Enqueue(1, 1000);

        Assert.Equal([2], Beat("A", 9050));
        Assert.Equal("searching", _mm.Status(1).State);
    }
}

/// <summary>Matchmaking through the web service, and a real game server checking in.</summary>
[Collection(RealNetworkCollection.Name)]
public class MatchmakingApiTests : IDisposable
{
    private readonly ApiFactory _api = new();

    public void Dispose() => _api.Dispose();

    private async Task<(int Id, HttpClient Http, string Token)> Player(string username)
    {
        var http = _api.CreateClient();
        var signUp = await http.PostAsJsonAsync("/accounts", new { username, password = "a long password" });
        int id = (await signUp.Content.ReadFromJsonAsync<AccountView>())!.Id;
        var login = await http.PostAsJsonAsync("/sessions", new { username, password = "a long password" });
        string token = (await login.Content.ReadFromJsonAsync<SessionView>())!.Token;
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return (id, http, token);
    }

    private HttpClient GameServerClient()
    {
        var http = _api.CreateClient();
        http.DefaultRequestHeaders.Add(MatchEndpoints.ServerKeyHeader, ApiFactory.TestServerKey);
        return http;
    }

    private static object Beat(int port = 9050, int[]? present = null, string name = "Arena-1", string address = "127.0.0.1") =>
        new { name, address, port, maxPlayers = 4, phase = "Waiting", accountIds = present ?? [], guestCount = 0 };

    [Fact]
    public async Task TheQueue_NeedsALogIn_AndCheckIns_NeedTheServerKey()
    {
        var anonymous = _api.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsync("/queue", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/queue")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync("/servers/heartbeat", Beat())).StatusCode);
        Assert.Empty((await anonymous.GetFromJsonAsync<List<ServerView>>("/servers"))!);
    }

    [Theory]
    [InlineData("", "127.0.0.1", 9050)]
    [InlineData("Arena-1", "not a host!", 9050)]
    [InlineData("Arena-1", "127.0.0.1", 0)]
    [InlineData("Arena-1", "127.0.0.1", 70000)]
    public async Task BadCheckIns_AreRefused(string name, string address, int port)
    {
        var response = await GameServerClient().PostAsJsonAsync("/servers/heartbeat", Beat(port, name: name, address: address));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task TwoPlayers_AreSentToTheSameServer()
    {
        var server = GameServerClient();
        await server.PostAsJsonAsync("/servers/heartbeat", Beat());
        var benny = await Player("Benny");
        var ana = await Player("Ana");

        Assert.Equal("searching", (await (await benny.Http.PostAsync("/queue", null)).Content.ReadFromJsonAsync<QueueStatus>())!.State);
        await ana.Http.PostAsync("/queue", null);

        _api.Clock.Advance(TimeSpan.FromSeconds(6));
        _api.Services.GetRequiredService<Matchmaker>().Tick();

        var reply = await (await server.PostAsJsonAsync("/servers/heartbeat", Beat())).Content.ReadFromJsonAsync<HeartbeatReply>();
        Assert.Equal([benny.Id, ana.Id], reply!.ReservedAccountIds.Order());

        foreach (var player in new[] { benny, ana })
        {
            var status = await player.Http.GetFromJsonAsync<QueueStatus>("/queue");
            Assert.Equal(("matched", "127.0.0.1", 9050), (status!.State, status.Address, status.Port));
        }

        var listed = Assert.Single((await _api.CreateClient().GetFromJsonAsync<List<ServerView>>("/servers"))!);
        Assert.Equal(("Arena-1", 0, 4), (listed.Name, listed.Players, listed.MaxPlayers));

        Assert.Equal(HttpStatusCode.NoContent, (await benny.Http.DeleteAsync("/queue")).StatusCode);
        Assert.Equal("none", (await benny.Http.GetFromJsonAsync<QueueStatus>("/queue"))!.State);
    }

    [Fact]
    public async Task AGameServer_ChecksIn_AndLetsInOnlyThePlayersSentToIt()
    {
        // A real game server (fake network) checking in with the web service in memory.
        var key = Convert.FromBase64String(ApiFactory.TestKey);
        var net = new FakeTransport();
        var game = new GameServer(new World(), net, rules: new JoinRules { TokenKey = key, AllowGuests = false, MatchmakingOnly = true });
        var http = new HttpClient(_api.Server.CreateHandler()) { BaseAddress = _api.Server.BaseAddress };
        await using var heartbeat = new MatchmakingHeartbeat(http, ApiFactory.TestServerKey,
            new MatchmakingHeartbeat.Identity("Arena-1", "127.0.0.1", 9050, 4), game, interval: TimeSpan.FromMilliseconds(20));

        var benny = await Player("Benny");
        var ana = await Player("Ana");
        var cyd = await Player("Cyd");
        await Until(() => heartbeat.Beats > 0);

        await benny.Http.PostAsync("/queue", null);
        await ana.Http.PostAsync("/queue", null);
        _api.Clock.Advance(TimeSpan.FromSeconds(6));
        _api.Services.GetRequiredService<Matchmaker>().Tick();

        // The game server learns of the seats at a check-in and holds them from its next update.
        await Until(() => { game.Update(0); return game.Reserved.Count == 2; });
        Assert.Equal("matched", (await benny.Http.GetFromJsonAsync<QueueStatus>("/queue"))!.State);

        void Join(int connection, string token)
        {
            game.OnConnected(connection);
            game.OnReceive(connection, Packets.Encode(new JoinRequest(Packets.ProtocolVersion, token)));
        }

        Join(1, benny.Token);
        Join(2, cyd.Token); // Didn't search: no seat.
        Join(3, "");        // A guest.
        Assert.Single(net.SentTo<Welcome>(1));
        Assert.Equal(RejectReason.NotReserved, Assert.IsType<JoinRejected>(net.Disconnected.Single(d => d.Connection == 2).Farewell).Reason);
        Assert.Equal(RejectReason.LoginRequired, Assert.IsType<JoinRejected>(net.Disconnected.Single(d => d.Connection == 3).Farewell).Reason);

        // Once the server reports Benny as here, the matchmaker is done with him.
        game.Update(1);
        Assert.Equal([benny.Id], game.Status.AccountIds);
        await Until(async () => (await benny.Http.GetFromJsonAsync<QueueStatus>("/queue"))!.State == "none");
        var listed = Assert.Single((await _api.CreateClient().GetFromJsonAsync<List<ServerView>>("/servers"))!);
        Assert.Equal(1, listed.Players);
    }

    private static Task Until(Func<bool> condition) => Until(() => Task.FromResult(condition()));

    private static async Task Until(Func<Task<bool>> condition)
    {
        for (int i = 0; i < 500; i++)
        {
            if (await condition())
                return;
            await Task.Delay(10);
        }
        Assert.Fail("timed out");
    }
}

/// <summary>Join rules on a matchmaking game server, without the web service.</summary>
public class MatchmakingJoinTests
{
    private static readonly byte[] Key = Encoding.UTF8.GetBytes("matchmaking join tests key 32 b!");
    private readonly FakeTransport _net = new();
    private readonly GameServer _server;

    public MatchmakingJoinTests() =>
        _server = new GameServer(new World(), _net, rules: new JoinRules { TokenKey = Key, AllowGuests = false, MatchmakingOnly = true, UnixNow = () => 1_800_000_000 });

    private void Join(int connection, int accountId)
    {
        _server.OnConnected(connection);
        string token = AccessToken.Create(new TokenClaims(accountId, $"Player{accountId}", 1_900_000_000), Key);
        _server.OnReceive(connection, Packets.Encode(new JoinRequest(Packets.ProtocolVersion, token)));
    }

    private RejectReason? Rejection(int connection) =>
        (_net.Disconnected.LastOrDefault(d => d.Connection == connection).Farewell as JoinRejected)?.Reason;

    [Fact]
    public void ReservationsTakeEffect_AtTheNextUpdate()
    {
        _server.OfferReservations([7]);
        Join(1, 7);
        Assert.Equal(RejectReason.NotReserved, Rejection(1));

        _server.Update(0);
        Join(2, 7);
        Assert.Single(_net.SentTo<Welcome>(2));
    }

    [Fact]
    public void APlayerAlreadyHere_CanReconnect_AfterTheirSeatIsReleased()
    {
        _server.OfferReservations([7]);
        _server.Update(0);
        Join(1, 7);

        _server.OfferReservations([]); // The matchmaker saw them arrive.
        _server.Update(1);
        Join(2, 7); // The game crashed and came back before the old connection timed out.

        Assert.Single(_net.SentTo<Welcome>(2));
        Assert.Equal(RejectReason.LoggedInElsewhere, Rejection(1));
    }

    [Fact]
    public void TheMatch_WaitsForTheWholeGroup()
    {
        _server.OfferReservations([7, 8, 9]);
        _server.Update(0);
        Join(1, 7);
        Join(2, 8);
        _server.Update(30);
        Assert.Equal(MatchPhase.Waiting, _server.Match.Phase); // 9 is still on the way.

        Join(3, 9);
        _server.Update(1);
        Assert.Equal(MatchPhase.Playing, _server.Match.Phase);
    }

    [Fact]
    public void TheMatch_StartsAnyway_IfSomeoneNeverComes()
    {
        _server.OfferReservations([7, 8, 9]);
        _server.Update(0);
        Join(1, 7);
        Join(2, 8);

        _server.Update(GameServer.GroupWaitTicks - 1);
        Assert.Equal(MatchPhase.Waiting, _server.Match.Phase);
        _server.Update(2);
        Assert.Equal(MatchPhase.Playing, _server.Match.Phase);
    }

    [Fact]
    public void Status_ListsAccountsAndGuests_AfterEachUpdate()
    {
        _server.OfferReservations([7, 8]);
        _server.Update(0);
        Join(1, 7);
        Join(2, 8);
        Assert.Empty(_server.Status.AccountIds); // Not published until the update.

        _server.Update(1);
        Assert.Equal([7, 8], _server.Status.AccountIds.Order());
        Assert.Equal(MatchPhase.Playing, _server.Status.Phase);
    }
}

/// <summary>What a game server logs when its check-ins fail.</summary>
public class MatchmakingHeartbeatLogTests
{
    /// <summary>Plays back a list of outcomes: an exception (can't connect) or a status code.</summary>
    private sealed class ScriptedHandler(params object[] outcomes) : HttpMessageHandler
    {
        private int _next;
        public int Calls => _next;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            object outcome = outcomes[Math.Min(_next++, outcomes.Length - 1)];
            return outcome is Exception e
                ? Task.FromException<HttpResponseMessage>(e)
                : Task.FromResult(new HttpResponseMessage((HttpStatusCode)outcome) { Content = JsonContent.Create(new { reservedAccountIds = Array.Empty<int>() }) });
        }
    }

    [Fact]
    public async Task EachDifferentProblem_IsLoggedOnce()
    {
        var handler = new ScriptedHandler(
            new HttpRequestException("down"), new HttpRequestException("down"), // The web service restarts...
            HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized,           // ...with a different server key...
            HttpStatusCode.OK);                                                 // ...then the right one.
        var log = new List<string>();
        var server = new GameServer(new World(), new FakeTransport());

        await using (var heartbeat = new MatchmakingHeartbeat(new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") }, "key",
            new MatchmakingHeartbeat.Identity("Arena-1", "127.0.0.1", 9050, 4), server, line => { lock (log) log.Add(line); }, TimeSpan.FromMilliseconds(10)))
        {
            for (int i = 0; i < 500 && heartbeat.Beats == 0; i++)
                await Task.Delay(10);
        }

        string[] lines;
        lock (log) lines = log.ToArray();
        Assert.Equal(
            ["can't reach the matchmaker (HttpRequestException); still trying",
             "the matchmaker refused this server's check-in (401)",
             "matchmaker reachable again"],
            lines);
    }
}
