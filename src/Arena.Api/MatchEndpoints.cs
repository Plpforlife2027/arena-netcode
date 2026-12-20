using System.Security.Cryptography;
using System.Text;
using Arena.Api.Data;
using Arena.Shared.Auth;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Arena.Api;

public sealed record MatchReportPlayer(int AccountId, int Kills, int Deaths, bool LeftEarly);
public sealed record MatchReport(Guid Id, DateTimeOffset StartedAt, DateTimeOffset EndedAt, int GuestCount, List<MatchReportPlayer>? Players);

public sealed record MatchPlayerView(int AccountId, string Username, int Kills, int Deaths, bool LeftEarly);
public sealed record MatchView(Guid Id, DateTime StartedAtUtc, DateTime EndedAtUtc, int GuestCount, List<MatchPlayerView> Players);
public sealed record PlayerMatchView(Guid MatchId, DateTime EndedAtUtc, int Kills, int Deaths, bool LeftEarly);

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
    /// POST /matches: stores a finished match. 201 when new; 200 when this match
    /// was already stored (the game server retried), so retrying is always safe.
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

        if (await db.Matches.AnyAsync(m => m.Id == report.Id))
            return Results.Ok(await LoadView(db, report.Id));

        var ids = players.Select(p => p.AccountId).ToList();
        int known = await db.Accounts.CountAsync(a => ids.Contains(a.Id));
        if (known != ids.Count)
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "The report names an account that doesn't exist.");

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
            }).ToList(),
        });

        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            // Two copies of the same report arrived at once; the other one won.
            db.ChangeTracker.Clear();
            if (await db.Matches.AnyAsync(m => m.Id == report.Id))
                return Results.Ok(await LoadView(db, report.Id));
            throw;
        }

        return Results.Created($"/matches/{report.Id}", await LoadView(db, report.Id));
    }

    /// <summary>GET /matches/{id}: one match, best score first.</summary>
    private static async Task<IResult> Get(Guid id, ArenaDb db) =>
        await LoadView(db, id) is MatchView view ? Results.Ok(view) : Results.NotFound();

    /// <summary>GET /matches?limit=20: the newest matches.</summary>
    private static async Task<IResult> Recent(ArenaDb db, int limit = 20)
    {
        var ids = await db.Matches
            .OrderByDescending(m => m.EndedAtUtc)
            .Take(Math.Clamp(limit, 1, 50))
            .Select(m => m.Id)
            .ToListAsync();

        var views = new List<MatchView>();
        foreach (var id in ids)
            views.Add((await LoadView(db, id))!);
        return Results.Ok(views);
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
            .Select(x => new PlayerMatchView(x.p.MatchId, x.EndedAtUtc, x.p.Kills, x.p.Deaths, x.p.LeftEarly))
            .ToListAsync();

        // Make sure the time is marked as UTC, as everywhere else.
        return Results.Ok(matches.Select(m => m with { EndedAtUtc = DateTime.SpecifyKind(m.EndedAtUtc, DateTimeKind.Utc) }));
    }

    private static async Task<MatchView?> LoadView(ArenaDb db, Guid id)
    {
        var match = await db.Matches
            .Include(m => m.Players).ThenInclude(p => p.Account)
            .AsNoTracking()
            .SingleOrDefaultAsync(m => m.Id == id);
        if (match is null)
            return null;

        var players = match.Players
            .OrderByDescending(p => p.Kills).ThenBy(p => p.Deaths)
            .Select(p => new MatchPlayerView(p.AccountId, p.Account!.Username, p.Kills, p.Deaths, p.LeftEarly))
            .ToList();
        return new MatchView(match.Id, match.StartedAtUtc, match.EndedAtUtc, match.GuestCount, players);
    }
}
