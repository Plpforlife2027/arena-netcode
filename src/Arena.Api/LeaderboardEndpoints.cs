using Arena.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Arena.Api;

public sealed record LeaderboardRow(int Rank, string Username, int Rating, int MatchesPlayed, int Kills, int Deaths);

public static class LeaderboardEndpoints
{
    public static void MapLeaderboardEndpoints(this IEndpointRouteBuilder app) =>
        app.MapGet("/leaderboard", Leaderboard);

    /// <summary>
    /// GET /leaderboard?limit=20: the best-rated players. Only players with at
    /// least one match are listed: a new account's 1000 says nothing yet.
    /// Equal ratings are ordered by who signed up first, so the order is stable.
    /// </summary>
    private static async Task<IResult> Leaderboard(ArenaDb db, int limit = 20)
    {
        var top = await db.Accounts
            .Where(a => db.MatchPlayers.Any(p => p.AccountId == a.Id))
            .OrderByDescending(a => a.Rating).ThenBy(a => a.Id)
            .Take(Math.Clamp(limit, 1, 100))
            .Select(a => new
            {
                a.Username,
                a.Rating,
                Matches = db.MatchPlayers.Count(p => p.AccountId == a.Id),
                Kills = db.MatchPlayers.Where(p => p.AccountId == a.Id).Sum(p => p.Kills),
                Deaths = db.MatchPlayers.Where(p => p.AccountId == a.Id).Sum(p => p.Deaths),
            })
            .AsNoTracking()
            .ToListAsync();

        return Results.Ok(top.Select((row, i) =>
            new LeaderboardRow(i + 1, row.Username, MatchEndpoints.Shown(row.Rating), row.Matches, row.Kills, row.Deaths)));
    }
}
