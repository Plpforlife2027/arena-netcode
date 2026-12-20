using System.Globalization;
using System.Security.Claims;
using Arena.Api.Data;

namespace Arena.Api;

/// <summary>What a game server says each time it checks in (every 2 seconds).</summary>
public sealed record ServerHeartbeat(string? Name, string? Address, int Port, int MaxPlayers, string? Phase, List<int>? AccountIds, int GuestCount);

/// <summary>The answer: the accounts it should hold seats for.</summary>
public sealed record HeartbeatReply(List<int> ReservedAccountIds);

/// <summary>
/// Matchmaking over HTTP. Players: POST /queue to search, GET /queue about
/// once a second until it says "matched" with a server, DELETE /queue to stop.
/// Game servers: POST /servers/heartbeat (server key) to say they're alive.
/// </summary>
public static class MatchmakingEndpoints
{
    private const int MaxListed = 64;

    public static void MapMatchmakingEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/queue", Join).RequireAuthorization();
        app.MapGet("/queue", Status).RequireAuthorization();
        app.MapDelete("/queue", Leave).RequireAuthorization();
        app.MapGet("/servers", (Matchmaker matchmaker) => Results.Ok(matchmaker.Servers()));
        app.MapPost("/servers/heartbeat", Heartbeat).AddEndpointFilter(MatchEndpoints.RequireServerKey);
    }

    private static int AccountId(ClaimsPrincipal user) =>
        int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!, CultureInfo.InvariantCulture);

    /// <summary>Starts searching with the player's current rating, so they meet players near their level.</summary>
    private static async Task<IResult> Join(ClaimsPrincipal user, Matchmaker matchmaker, ArenaDb db)
    {
        int id = AccountId(user);
        var account = await db.Accounts.FindAsync(id);
        if (account is null)
            return Results.Unauthorized(); // A valid token for an account that no longer exists.
        matchmaker.Enqueue(id, account.Rating);
        return Results.Ok(matchmaker.Status(id));
    }

    private static IResult Status(ClaimsPrincipal user, Matchmaker matchmaker) =>
        Results.Ok(matchmaker.Status(AccountId(user)));

    private static IResult Leave(ClaimsPrincipal user, Matchmaker matchmaker)
    {
        matchmaker.Leave(AccountId(user));
        return Results.NoContent();
    }

    private static IResult Heartbeat(ServerHeartbeat beat, Matchmaker matchmaker)
    {
        var ids = beat.AccountIds ?? [];
        string? problem =
            string.IsNullOrWhiteSpace(beat.Name) || beat.Name.Length > 32 ? "Name must be 1 to 32 characters." :
            string.IsNullOrWhiteSpace(beat.Address) || beat.Address.Length > 253 || Uri.CheckHostName(beat.Address) == UriHostNameType.Unknown ? "Address must be a host name or IP address." :
            beat.Port is < 1 or > 65535 ? "Port is out of range." :
            beat.MaxPlayers is < 1 or > MaxListed ? "Max players is out of range." :
            ids.Count > MaxListed || beat.GuestCount is < 0 or > MaxListed ? "Too many players." :
            string.IsNullOrWhiteSpace(beat.Phase) || beat.Phase.Length > 16 ? "Phase is missing." :
            null;
        if (problem != null)
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: problem);

        var reserved = matchmaker.Heartbeat(beat.Name!, beat.Address!, beat.Port, beat.MaxPlayers, beat.Phase!, ids.Distinct().ToList(), beat.GuestCount);
        return Results.Ok(new HeartbeatReply(reserved));
    }
}
