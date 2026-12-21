using System.Net;
using System.Net.Http.Json;
using Arena.Api;
using Arena.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Arena.Tests;

/// <summary>What PostgreSQL itself takes care of: the tables' versions, and locking players while a match is stored.</summary>
[Collection(RealNetworkCollection.Name)] // Starts the web service; see ApiTests.
public class DatabaseTests : IDisposable
{
    private readonly ApiFactory _api = new();
    private readonly HttpClient _server;
    private readonly DateTimeOffset _start = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);

    public DatabaseTests()
    {
        _server = _api.CreateClient();
        _server.DefaultRequestHeaders.Add(MatchEndpoints.ServerKeyHeader, ApiFactory.TestServerKey);
    }

    public void Dispose() => _api.Dispose();

    private async Task<int[]> SignUp(params string[] names)
    {
        var ids = new List<int>();
        foreach (string username in names)
        {
            var response = await _server.PostAsJsonAsync("/accounts", new { username, password = "a long password" });
            ids.Add((await response.Content.ReadFromJsonAsync<AccountView>())!.Id);
        }
        return ids.ToArray();
    }

    private Task<HttpResponseMessage> Report(params int[] bestFirst) => Report(Guid.NewGuid(), 0, bestFirst);

    private Task<HttpResponseMessage> Report(Guid id, int guestCount, params int[] bestFirst) =>
        _server.PostAsJsonAsync("/matches", new
        {
            id,
            startedAt = _start,
            endedAt = _start.AddMinutes(3),
            guestCount,
            players = bestFirst.Select((accountId, place) => new { accountId, kills = 10 - place, deaths = place, leftEarly = false }),
        });

    [Fact]
    public void TheMigrations_MatchTheCode() =>
        Assert.False(_api.WithDb(db => db.Database.HasPendingModelChanges()),
            "The tables in ArenaDb.cs changed without a migration; see the comment on ArenaDb.");

    [Fact]
    public async Task AMatch_WaitsOnlyForMatchesWithTheSamePlayers()
    {
        int[] ids = await SignUp("Ann", "Bob", "Cat", "Dan");

        // Stand in for another match being stored right now, with Ann in it.
        using var scope = _api.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ArenaDb>();
        await using var other = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlAsync($"""SELECT 1 FROM "Accounts" WHERE "Id" = {ids[0]} FOR UPDATE""");

        var withAnn = Report(ids[0], ids[1]);
        var withoutAnn = Report(ids[2], ids[3]);

        Assert.Equal(HttpStatusCode.Created, (await withoutAnn.WaitAsync(TimeSpan.FromSeconds(10))).StatusCode);
        await Task.Delay(200);
        Assert.False(withAnn.IsCompleted);

        await other.CommitAsync();
        Assert.Equal(HttpStatusCode.Created, (await withAnn.WaitAsync(TimeSpan.FromSeconds(10))).StatusCode);
    }

    [Fact]
    public async Task OverlappingMatchesInAnyOrder_NeverBlockEachOther_OrLosePoints()
    {
        int[] ids = await SignUp("Ann", "Bob", "Cat", "Dan");

        // Every pairing, listed both ways round, all at once.
        var pairs = from a in ids from b in ids where a != b select Report(a, b);
        var responses = await Task.WhenAll(pairs.Concat(from a in ids from b in ids where a != b select Report(b, a)));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.Created, r.StatusCode));
        Assert.Equal(4000, _api.WithDb(db => db.Accounts.Sum(a => a.Rating)), 6);

        // Each match started from the rating the player's previous one left.
        var lines = _api.WithDb(db => db.MatchPlayers.AsNoTracking().ToList());
        foreach (var player in lines.GroupBy(l => l.AccountId))
            Assert.Equal(player.Select(l => l.RatingBefore).Append(_api.WithDb(db => db.Accounts.Single(a => a.Id == player.Key).Rating)).Order(),
                         player.Select(l => l.RatingAfter).Append(1000).Order());
    }

    [Fact]
    public async Task CopiesOfAnAllGuestMatch_StoreOneMatch()
    {
        // No accounts, so no rows to lock: the match id alone must stop a second copy.
        var id = Guid.NewGuid();
        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Report(id, guestCount: 2)));

        Assert.All(responses, r => Assert.True(r.IsSuccessStatusCode, r.StatusCode.ToString()));
        Assert.Equal(1, _api.WithDb(db => db.Matches.Count()));
    }
}
