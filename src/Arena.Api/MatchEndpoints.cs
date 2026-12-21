using System.Security.Cryptography;
using System.Text;
using Arena.Api.Data;
using Arena.Shared.Auth;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Arena.Api;

public sealed record MatchReportPlayer(int AccountId, int Kills, int Deaths, bool LeftEarly);
public sealed record MatchReport(Guid Id, DateTimeOffset StartedAt, DateTimeOffset EndedAt, int GuestCount, List<MatchReportPlayer>? Players);

public sealed record MatchPlayerView(int AccountId, string Username, int Kills, int Deaths, bool LeftEarly, int RatingAfter, int RatingChange);
public sealed record MatchView(Guid Id, DateTime StartedAtUtc, DateTime EndedAtUtc, int GuestCount, List<MatchPlayerView> Players);
public sealed record PlayerMatchView(Guid MatchId, DateTime EndedAtUtc, int Kills, int Deaths, bool LeftEarly, int RatingAfter, int RatingChange);

/// <summary>Match results: game servers report them; anyone can read them.</summary>
public static class MatchEndpoints
{
    public const string ServerKeyHeader = "X-Server-Key";

    /// <summary>Generous limits that still stop nonsense from being stored.</summary>
    private static readonly TimeSpan LongestMatch = TimeSpan.FromHours(1);
    private const int MaxPlayersInReport = 32;
    private const int MaxScore = 10_000;

    public static void MapMatchEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/matches", Report).AddEndpointFilter(RequireServerKey);
        app.MapGet("/matches", Recent);
        app.MapGet("/matches/{id:guid}", Get);
        app.MapGet("/accounts/{username}/matches", ForPlayer);
    }

    /// <summary>
    /// Only game servers may report results: they send the shared server key.
    /// Both sides are hashed before comparing, so the comparison takes the same
    /// time whatever is sent, and keys of any length compare safely.
    /// </summary>
    internal static async ValueTask<object?> RequireServerKey(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        string? expected = http.RequestServices.GetRequiredService<IOptions<AuthOptions>>().Value.ServerKey;
        string? sent = http.Request.Headers[ServerKeyHeader];

        if (string.IsNullOrEmpty(expected) || string.IsNullOrEmpty(sent) ||
            !CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(expected)), SHA256.HashData(Encoding.UTF8.GetBytes(sent))))
        {
            if (string.IsNullOrEmpty(expected))
                http.RequestServices.GetRequiredService<ILogger<MatchReport>>()
                    .LogWarning("A match report was refused because Auth:ServerKey (ARENA_SERVER_KEY) isn't set.");
            return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Only game servers can report matches.");
        }

        return await next(context);
    }

    /// <summary>
    /// POST /matches: stores a finished match and updates ratings. 201 when
    /// new; 200 when this match was already stored (the game server retried),
    /// so retrying is always safe and never rates a match twice.
    /// </summary>
    private static async Task<IResult> Report(MatchReport report, ArenaDb db)
    {
        var players = report.Players ?? [];
        string? problem =
            report.Id == Guid.Empty ? "Match id is missing." :
            report.EndedAt < report.StartedAt ? "The match ends before it starts." :
            report.EndedAt - report.StartedAt > LongestMatch ? "The match is longer than an hour." :
            report.GuestCount is < 0 or > MaxPlayersInReport ? "Guest count is out of range." :
            players.Count > MaxPlayersInReport ? "Too many players." :
            players.Any(p => p.Kills is < 0 or > MaxScore || p.Deaths is < 0 or > MaxScore) ? "A score is out of range." :
            players.Select(p => p.AccountId).Distinct().Count() != players.Count ? "An account appears twice." :
            null;
        if (problem != null)
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: problem);

        // Ratings are read, changed and written back. Two matches stored at the
        // same moment could both read a player's old rating, and one change
        // would be lost. So this match first locks its players' rows (FOR
        // UPDATE): a match sharing a player waits until this one is saved,
        // and matches with other players don't wait at all. Always locking in
        // id order means two matches can never each hold a row the other needs.
        var ids = players.Select(p => p.AccountId).ToArray();
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            var accounts = await db.Accounts
                .FromSql($"""SELECT * FROM "Accounts" WHERE "Id" = ANY({ids}) ORDER BY "Id" FOR UPDATE""")
                .ToDictionaryAsync(a => a.Id);

            // Checked after locking: another copy of this report may just have finished.
            if (await db.Matches.AnyAsync(m => m.Id == report.Id))
                return Results.Ok(await LoadView(db, report.Id));
            if (accounts.Count != ids.Length)
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "The report names an account that doesn't exist.");

            var after = Elo.Rate(players.Select(p => new Elo.Player(p.AccountId, accounts[p.AccountId].Rating, p.Kills, p.Deaths, p.LeftEarly)).ToList());

            db.Matches.Add(new Match
            {
                Id = report.Id,
                StartedAtUtc = report.StartedAt.UtcDateTime,
                EndedAtUtc = report.EndedAt.UtcDateTime,
                GuestCount = report.GuestCount,
                Players = players.Select(p => new MatchPlayer
                {
                    AccountId = p.AccountId,
                    Kills = p.Kills,
                    Deaths = p.Deaths,
                    LeftEarly = p.LeftEarly,
                    RatingBefore = accounts[p.AccountId].Rating,
                    RatingAfter = after[p.AccountId],
                }).ToList(),
            });
            foreach (var (id, rating) in after)
                accounts[id].Rating = rating;

            // The match and the new ratings are stored together or not at all.
            try
            {
                await db.SaveChangesAsync();
                await transaction.CommitAsync();
            }
            catch (DbUpdateException e) when (e.IsDuplicate())
            {
                // A copy with no players in common to wait for (all guests) got there first.
                await transaction.RollbackAsync();
                return Results.Ok(await LoadView(db, report.Id));
            }
        }

        return Results.Created($"/matches/{report.Id}", await LoadView(db, report.Id));
    }

    /// <summary>GET /matches/{id}: one match, best score first.</summary>
    private static async Task<IResult> Get(Guid id, ArenaDb db) =>
        (await LoadViews(db, [id])).SingleOrDefault() is MatchView view ? Results.Ok(view) : Results.NotFound();

    /// <summary>GET /matches?limit=20: the newest matches.</summary>
    private static async Task<IResult> Recent(ArenaDb db, int limit = 20)
    {
        var ids = await db.Matches
            .OrderByDescending(m => m.EndedAtUtc)
            .Take(Math.Clamp(limit, 1, 50))
            .Select(m => m.Id)
            .ToListAsync();
        return Results.Ok(await LoadViews(db, ids));
    }

    /// <summary>GET /accounts/{username}/matches?limit=20: one player's newest matches.</summary>
    private static async Task<IResult> ForPlayer(string username, ArenaDb db, int limit = 20)
    {
        if (AccountRules.UsernameProblem(username) != null)
            return Results.NotFound();

        string normalized = AccountRules.Normalize(username);
        var account = await db.Accounts.SingleOrDefaultAsync(a => a.NormalizedUsername == normalized);
        if (account is null)
            return Results.NotFound();

        var matches = await db.MatchPlayers
            .Where(p => p.AccountId == account.Id)
            .Join(db.Matches, p => p.MatchId, m => m.Id, (p, m) => new { p, m.EndedAtUtc })
            .OrderByDescending(x => x.EndedAtUtc)
            .Take(Math.Clamp(limit, 1, 50))
            .Select(x => new { x.p.MatchId, x.EndedAtUtc, x.p.Kills, x.p.Deaths, x.p.LeftEarly, x.p.RatingBefore, x.p.RatingAfter })
            .ToListAsync();

        return Results.Ok(matches.Select(m => new PlayerMatchView(m.MatchId, m.EndedAtUtc,
            m.Kills, m.Deaths, m.LeftEarly, Shown(m.RatingAfter), Change(m.RatingBefore, m.RatingAfter))));
    }

    /// <summary>Ratings are kept exact but shown as whole numbers.</summary>
    public static int Shown(double rating) => (int)Math.Round(rating, MidpointRounding.AwayFromZero);

    /// <summary>The change as shown, so the shown ratings always add up.</summary>
    public static int Change(double before, double after) => Shown(after) - Shown(before);

    /// <summary>
    /// Matches with their players, in the order of <paramref name="ids"/>.
    /// Two plain queries that read only what is shown. (Asking EF Core to
    /// Include players and accounts made SQLite, used then, join every line of
    /// every match before picking these: 145 ms a match with 50,000 stored.)
    /// </summary>
    private static async Task<MatchView> LoadView(ArenaDb db, Guid id) => (await LoadViews(db, [id])).Single();

    private static async Task<List<MatchView>> LoadViews(ArenaDb db, List<Guid> ids)
    {
        if (ids.Count == 0)
            return [];

        var matches = await db.Matches
            .AsNoTracking()
            .Where(m => ids.Contains(m.Id))
            .ToDictionaryAsync(m => m.Id);

        var players = (await db.MatchPlayers
            .Where(p => ids.Contains(p.MatchId))
            .Select(p => new { p.MatchId, p.AccountId, p.Account!.Username, p.Kills, p.Deaths, p.LeftEarly, p.RatingBefore, p.RatingAfter })
            .ToListAsync())
            .ToLookup(p => p.MatchId);

        return ids.Where(matches.ContainsKey).Select(id =>
        {
            var match = matches[id];
            var lines = players[id]
                .OrderByDescending(p => p.Kills).ThenBy(p => p.Deaths)
                .Select(p => new MatchPlayerView(p.AccountId, p.Username, p.Kills, p.Deaths, p.LeftEarly,
                    Shown(p.RatingAfter), Change(p.RatingBefore, p.RatingAfter)))
                .ToList();
            return new MatchView(match.Id, match.StartedAtUtc, match.EndedAtUtc, match.GuestCount, lines);
        }).ToList();
    }
}
