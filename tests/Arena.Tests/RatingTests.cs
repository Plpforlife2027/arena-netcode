using System.Net.Http.Headers;
using System.Net.Http.Json;
using Arena.Api;
using Microsoft.Extensions.DependencyInjection;

namespace Arena.Tests;

/// <summary>The rating maths on its own.</summary>
public class EloTests
{
    private static Elo.Player P(int id, double rating, int kills, int deaths = 0, bool left = false) =>
        new(id, rating, kills, deaths, left);

    [Fact]
    public void EqualPlayers_TheWinnerTakesHalfOfK()
    {
        var after = Elo.Rate([P(1, 1000, 5), P(2, 1000, 3)]);
        Assert.Equal(1016, after[1], 6);
        Assert.Equal(984, after[2], 6);
    }

    [Fact]
    public void AFavouriteWinning_GainsLittle_AnUpsetGainsALot()
    {
        // 400 points apart: the favourite is expected to win 10 times in 11.
        Assert.Equal(10.0 / 11, Elo.Expected(1400, 1000), 9);

        var expected = Elo.Rate([P(1, 1400, 5), P(2, 1000, 3)]);
        var upset = Elo.Rate([P(1, 1400, 3), P(2, 1000, 5)]);

        Assert.Equal(1400 + 32.0 / 11, expected[1], 6);
        Assert.Equal(1000 + 32.0 * 10 / 11, upset[2], 6);
    }

    [Fact]
    public void ADrawBetweenEquals_ChangesNothing()
    {
        var after = Elo.Rate([P(1, 1000, 4, 2), P(2, 1000, 4, 2)]);
        Assert.Equal(1000, after[1], 9);
        Assert.Equal(1000, after[2], 9);
    }

    [Fact]
    public void FewerDeaths_BreaksATieInKills()
    {
        Assert.Equal(1, Elo.Outcome(P(1, 1000, 4, 1), P(2, 1000, 4, 3)));
    }

    [Fact]
    public void LeavingEarly_LosesToEveryoneWhoStayed_WhateverTheScore()
    {
        Assert.Equal(0, Elo.Outcome(P(1, 1000, 9, 0, left: true), P(2, 1000, 0, 9)));
        Assert.Equal(1, Elo.Outcome(P(1, 1000, 1, 0, left: true), P(2, 1000, 0, 0, left: true))); // Both left: the score decides.
    }

    [Fact]
    public void FourEqualPlayers_FirstGainsWhatLastLoses_AndOneMatchMovesAsMuchAsADuel()
    {
        var after = Elo.Rate([P(1, 1000, 9), P(2, 1000, 6), P(3, 1000, 3), P(4, 1000, 0)]);

        Assert.Equal(1016, after[1], 6);
        Assert.Equal(1000 + 16.0 / 3, after[2], 6);
        Assert.Equal(1000 - 16.0 / 3, after[3], 6);
        Assert.Equal(984, after[4], 6);
    }

    [Fact]
    public void RatingsAlwaysAddUpToTheSameTotal()
    {
        var random = new Random(5);
        for (int match = 0; match < 1000; match++)
        {
            var players = Enumerable.Range(1, random.Next(2, 5))
                .Select(id => P(id, random.Next(600, 1800), random.Next(0, 10), random.Next(0, 10), random.Next(5) == 0))
                .ToList();

            var after = Elo.Rate(players);

            Assert.Equal(players.Sum(p => p.Rating), after.Values.Sum(), 6);
            Assert.All(players, p => Assert.InRange(after[p.AccountId] - p.Rating, -Elo.K, Elo.K));
        }
    }

    [Fact]
    public void APlayerAlone_KeepsTheirRating()
    {
        Assert.Equal(1234, Elo.Rate([P(1, 1234, 7)])[1]);
    }
}

/// <summary>Ratings through the web service: stored with each match, shown, ranked, and used by the matchmaker.</summary>
[Collection(RealNetworkCollection.Name)]
public class RatingApiTests : IDisposable
{
    private readonly ApiFactory _api = new();
    private readonly HttpClient _http;
    private readonly HttpClient _server;
    private readonly DateTimeOffset _start = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);

    public RatingApiTests()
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

    /// <summary>Reports a match where players placed in the order given.</summary>
    private Task<HttpResponseMessage> Report(Guid id, params int[] bestFirst) =>
        _server.PostAsJsonAsync("/matches", new
        {
            id,
            startedAt = _start,
            endedAt = _start.AddMinutes(3),
            guestCount = 0,
            players = bestFirst.Select((accountId, place) => new { accountId, kills = 10 - place, deaths = place, leftEarly = false }),
        });

    private async Task<int> RatingOf(string username) =>
        (await _http.GetFromJsonAsync<ProfileView>($"/accounts/{username}"))!.Rating;

    [Fact]
    public async Task NewPlayers_Start_At1000_AndAMatchMovesBothRatings()
    {
        int benny = await SignUp("Benny");
        int ana = await SignUp("Ana");
        Assert.Equal(1000, await RatingOf("Benny"));

        var id = Guid.NewGuid();
        await Report(id, benny, ana);

        Assert.Equal((1016, 984), (await RatingOf("Benny"), await RatingOf("Ana")));

        var match = await _http.GetFromJsonAsync<MatchView>($"/matches/{id}");
        Assert.Equal([(1016, 16), (984, -16)], match!.Players.Select(p => (p.RatingAfter, p.RatingChange)));

        var history = await _http.GetFromJsonAsync<List<PlayerMatchView>>("/accounts/Ana/matches");
        Assert.Equal(-16, Assert.Single(history!).RatingChange);
    }

    [Fact]
    public async Task ARetriedReport_IsNotRatedTwice()
    {
        int benny = await SignUp("Benny");
        int ana = await SignUp("Ana");
        var id = Guid.NewGuid();

        await Report(id, benny, ana);
        await Report(id, benny, ana);

        Assert.Equal(1016, await RatingOf("Benny"));
    }

    [Fact]
    public async Task ARefusedReport_ChangesNoRating()
    {
        int benny = await SignUp("Benny");
        var response = await Report(Guid.NewGuid(), benny, 9999);

        Assert.Equal(System.Net.HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(1000, await RatingOf("Benny"));
    }

    [Fact]
    public async Task ManyMatchesAtOnce_LoseNoRatingChange()
    {
        int benny = await SignUp("Benny");
        int ana = await SignUp("Ana");

        // Ten matches arriving together, Benny winning each. Stored one by
        // one, the result is the same as ten matches in a row.
        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Report(Guid.NewGuid(), benny, ana)));

        double expectedBenny = 1000, expectedAna = 1000;
        for (int i = 0; i < 10; i++)
        {
            var after = Elo.Rate([new(1, expectedBenny, 1, 0, false), new(2, expectedAna, 0, 1, false)]);
            (expectedBenny, expectedAna) = (after[1], after[2]);
        }

        Assert.Equal(MatchEndpoints.Shown(expectedBenny), await RatingOf("Benny"));
        Assert.Equal(MatchEndpoints.Shown(expectedAna), await RatingOf("Ana"));
        Assert.Equal(2000, await RatingOf("Benny") + await RatingOf("Ana"));
    }

    [Fact]
    public async Task TheLeaderboard_RanksByRating_AndOnlyListsPlayersWhoHavePlayed()
    {
        int benny = await SignUp("Benny");
        int ana = await SignUp("Ana");
        int cyd = await SignUp("Cyd");
        await SignUp("Newbie");

        await Report(Guid.NewGuid(), ana, benny, cyd);
        await Report(Guid.NewGuid(), ana, cyd, benny);

        var board = (await _http.GetFromJsonAsync<List<LeaderboardRow>>("/leaderboard"))!;
        Assert.Equal(["Ana", "Cyd", "Benny"], board.Select(r => r.Username));
        Assert.Equal([1, 2, 3], board.Select(r => r.Rank));
        Assert.All(board, r => Assert.Equal(2, r.MatchesPlayed));
        Assert.Equal((20, 0), (board[0].Kills, board[0].Deaths)); // First twice: 10 kills, 0 deaths each time.
        Assert.True(board[0].Rating > board[1].Rating && board[1].Rating > board[2].Rating);

        var top = await _http.GetFromJsonAsync<List<LeaderboardRow>>("/leaderboard?limit=1");
        Assert.Equal("Ana", Assert.Single(top!).Username);
    }

    [Fact]
    public async Task TheMatchmaker_UsesEachPlayersRating()
    {
        // Two strong players and two new ones search together: they're
        // grouped by level, not by who searched first.
        var ids = new Dictionary<string, int>();
        foreach (var name in new[] { "Strong1", "New1", "Strong2", "New2" })
            ids[name] = await SignUp(name);
        _api.WithDb(db =>
        {
            db.Accounts.Find(ids["Strong1"])!.Rating = 1600;
            db.Accounts.Find(ids["Strong2"])!.Rating = 1580;
            return db.SaveChanges();
        });

        var server = _api.CreateClient();
        server.DefaultRequestHeaders.Add(MatchEndpoints.ServerKeyHeader, ApiFactory.TestServerKey);
        object Beat(int port) => new { name = $"Arena-{port}", address = "127.0.0.1", port, maxPlayers = 4, phase = "Waiting", accountIds = Array.Empty<int>(), guestCount = 0 };
        await server.PostAsJsonAsync("/servers/heartbeat", Beat(9050));
        await server.PostAsJsonAsync("/servers/heartbeat", Beat(9051));

        foreach (var name in ids.Keys)
        {
            var login = await _http.PostAsJsonAsync("/sessions", new { username = name, password = "a long password" });
            var player = _api.CreateClient();
            player.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await login.Content.ReadFromJsonAsync<SessionView>())!.Token);
            await player.PostAsync("/queue", null);
        }

        _api.Clock.Advance(TimeSpan.FromSeconds(6));
        _api.Services.GetRequiredService<Matchmaker>().Tick();

        async Task<List<int>> Seats(int port) =>
            (await (await server.PostAsJsonAsync("/servers/heartbeat", Beat(port))).Content.ReadFromJsonAsync<HeartbeatReply>())!.ReservedAccountIds;

        static string Group(IEnumerable<int> accounts) => string.Join(",", accounts.Order());
        var groups = new[] { Group(await Seats(9050)), Group(await Seats(9051)) };
        Assert.Contains(Group([ids["Strong1"], ids["Strong2"]]), groups);
        Assert.Contains(Group([ids["New1"], ids["New2"]]), groups);
    }
}
