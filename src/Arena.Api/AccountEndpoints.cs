using System.Globalization;
using System.Security.Claims;
using Arena.Api.Data;
using Arena.Shared.Auth;
using Microsoft.EntityFrameworkCore;

namespace Arena.Api;

public sealed record Credentials(string? Username, string? Password);
public sealed record AccountView(int Id, string Username, DateTime CreatedAtUtc);
public sealed record SessionView(string Token, DateTimeOffset ExpiresAt, int AccountId, string Username);
public sealed record ProfileView(int Id, string Username, DateTime CreatedAtUtc, int MatchesPlayed, int Kills, int Deaths, int Rating);

/// <summary>Sign-up, log-in and profiles.</summary>
public static class AccountEndpoints
{
    public const string RateLimitPolicy = "auth";

    private const string WrongLogin = "Wrong username or password.";

    public static void MapAccountEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/accounts", SignUp).RequireRateLimiting(RateLimitPolicy);
        app.MapPost("/sessions", LogIn).RequireRateLimiting(RateLimitPolicy);
        app.MapGet("/accounts/me", Me).RequireAuthorization();
        app.MapGet("/accounts/{username}", Profile);
    }

    /// <summary>POST /accounts: makes an account. 201, or 400 (bad input) or 409 (name taken).</summary>
    private static async Task<IResult> SignUp(Credentials body, ArenaDb db, PasswordHasher hasher, TimeProvider time)
    {
        var problems = new Dictionary<string, string[]>();
        if (AccountRules.UsernameProblem(body.Username) is string usernameProblem)
            problems["username"] = [usernameProblem];
        if (AccountRules.PasswordProblem(body.Password) is string passwordProblem)
            problems["password"] = [passwordProblem];
        if (problems.Count > 0)
            return Results.ValidationProblem(problems);

        string normalized = AccountRules.Normalize(body.Username!);
        if (await db.Accounts.AnyAsync(a => a.NormalizedUsername == normalized))
            return UsernameTaken();

        var account = new Account
        {
            Username = body.Username!,
            NormalizedUsername = normalized,
            PasswordHash = hasher.Hash(body.Password!),
            CreatedAtUtc = time.GetUtcNow().UtcDateTime,
        };
        db.Accounts.Add(account);

        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException e) when (e.IsDuplicate())
        {
            // Someone took the name between our check and the save; the unique index caught it.
            return UsernameTaken();
        }

        return Results.Created($"/accounts/{account.Username}", ToView(account));
    }

    /// <summary>POST /sessions: logs in. 200 with a token, 401 if wrong, 429 if locked.</summary>
    private static async Task<IResult> LogIn(Credentials body, ArenaDb db, PasswordHasher hasher, TokenService tokens, LoginThrottle throttle)
    {
        // Same answer for a bad username, an unknown one and a wrong password,
        // so the response never tells a guesser which names exist.
        if (AccountRules.UsernameProblem(body.Username) != null || body.Password is null ||
            body.Password.Length > AccountRules.PasswordMaxLength)
            return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: WrongLogin);

        string normalized = AccountRules.Normalize(body.Username!);
        if (throttle.LockedFor(normalized) is TimeSpan wait)
        {
            int seconds = (int)Math.Ceiling(wait.TotalSeconds);
            return Results.Problem(statusCode: StatusCodes.Status429TooManyRequests,
                title: "Too many wrong passwords. Try again later.",
                extensions: new Dictionary<string, object?> { ["retryAfterSeconds"] = seconds });
        }

        var account = await db.Accounts.SingleOrDefaultAsync(a => a.NormalizedUsername == normalized);
        bool ok;
        bool needsRehash = false;
        if (account is null)
        {
            // Hash anyway, so an unknown name takes as long as a known one and
            // timing doesn't reveal which names exist.
            hasher.VerifyNothing(body.Password);
            ok = false;
        }
        else
        {
            ok = hasher.Verify(body.Password, account.PasswordHash, out needsRehash);
        }

        if (!ok)
        {
            throttle.RecordFailure(normalized);
            return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: WrongLogin);
        }

        throttle.RecordSuccess(normalized);
        if (needsRehash)
        {
            account!.PasswordHash = hasher.Hash(body.Password);
            await db.SaveChangesAsync();
        }

        var (token, expiresAt) = tokens.Issue(account!);
        return Results.Ok(new SessionView(token, expiresAt, account!.Id, account.Username));
    }

    /// <summary>GET /accounts/me: the logged-in player's account. Needs a token.</summary>
    private static async Task<IResult> Me(ClaimsPrincipal user, ArenaDb db)
    {
        int id = int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!, CultureInfo.InvariantCulture);
        var account = await db.Accounts.FindAsync(id);

        // A valid token for an account that no longer exists.
        return account is null ? Results.Unauthorized() : Results.Ok(ToView(account));
    }

    /// <summary>GET /accounts/{username}: anyone's public profile, with match totals.</summary>
    private static async Task<IResult> Profile(string username, ArenaDb db)
    {
        if (AccountRules.UsernameProblem(username) != null)
            return Results.NotFound();

        string normalized = AccountRules.Normalize(username);
        var account = await db.Accounts.SingleOrDefaultAsync(a => a.NormalizedUsername == normalized);
        if (account is null)
            return Results.NotFound();

        // Totals over every match they played.
        var played = db.MatchPlayers.Where(p => p.AccountId == account.Id);
        return Results.Ok(new ProfileView(account.Id, account.Username, account.CreatedAtUtc,
            await played.CountAsync(), await played.SumAsync(p => p.Kills), await played.SumAsync(p => p.Deaths),
            MatchEndpoints.Shown(account.Rating)));
    }

    private static AccountView ToView(Account account) => new(account.Id, account.Username, account.CreatedAtUtc);

    private static IResult UsernameTaken() =>
        Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "That username is taken.");
}
