using System.Threading.RateLimiting;
using Arena.Api;
using Arena.Api.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

// The web service for everything outside a match: accounts, matchmaking,
// match results, ratings and the leaderboard. Players use it through HTTP; the
// game server trusts the tokens it signs without calling it.

var builder = WebApplication.CreateBuilder(args);

// The game server reads its signing key from ARENA_TOKEN_KEY; accept the same
// variable here, so one setting keeps the two in step.
if (string.IsNullOrEmpty(builder.Configuration["Auth:TokenKey"]) &&
    Environment.GetEnvironmentVariable("ARENA_TOKEN_KEY") is { Length: > 0 } sharedKey)
    builder.Configuration["Auth:TokenKey"] = sharedKey;
if (string.IsNullOrEmpty(builder.Configuration["Auth:ServerKey"]) &&
    Environment.GetEnvironmentVariable("ARENA_SERVER_KEY") is { Length: > 0 } serverKey)
    builder.Configuration["Auth:ServerKey"] = serverKey;

builder.Services.AddOptions<AuthOptions>().BindConfiguration(AuthOptions.Section);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(sp => new PasswordHasher(sp.GetRequiredService<IOptions<AuthOptions>>().Value.PasswordIterations));
builder.Services.AddSingleton<TokenService>();
builder.Services.AddSingleton<LoginThrottle>();
builder.Services.AddOptions<MatchmakingOptions>().BindConfiguration(MatchmakingOptions.Section);
builder.Services.AddSingleton<Matchmaker>();
builder.Services.AddHostedService<MatchmakerLoop>();

// Read the connection string when the database is first used, not now, so
// tests and Docker can supply their own (ConnectionStrings__Arena). The
// password isn't in appsettings.json: it comes from that variable, or from
// PostgreSQL's own password file (pgpass.conf) on a developer's PC.
builder.Services.AddDbContext<ArenaDb>((services, options) =>
    options.UseNpgsql(services.GetRequiredService<IConfiguration>().GetConnectionString("Arena")));

builder.Services.AddAuthentication(TokenAuthenticationHandler.SchemeName)
    .AddScheme<AuthenticationSchemeOptions, TokenAuthenticationHandler>(TokenAuthenticationHandler.SchemeName, null);
builder.Services.AddAuthorization();

// The stats site (site/, a React app) runs on another address, so browsers
// only let it read answers from here if this service says so (CORS). It may
// only read: GET requests, no cookies or log-in headers. The addresses come
// from Cors:AllowedOrigins; by default the React dev server on this PC.
string[] siteOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? ["http://localhost:5173"];
builder.Services.AddCors(cors => cors.AddPolicy("StatsSite", policy =>
    policy.WithOrigins(siteOrigins).WithMethods("GET").WithHeaders("Accept")));

// Errors come back as standard JSON "problem details".
builder.Services.AddProblemDetails();

// Slows guessing and mass sign-ups from one address. (Behind a proxy every
// request would share the proxy's address; step 4 deals with that.)
builder.Services.AddRateLimiter(limiter =>
{
    limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    limiter.AddPolicy(AccountEndpoints.RateLimitPolicy, context =>
    {
        int perMinute = context.RequestServices.GetRequiredService<IOptions<AuthOptions>>().Value.RequestsPerMinutePerAddress;
        return RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = perMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
    });
});

var app = builder.Build();

// Fail now, not at the first log-in, if the signing key is missing or bad.
app.Services.GetRequiredService<TokenService>();

// Bring the database up to date: runs the migrations (Data/Migrations) it
// hasn't had yet, and makes the database if there is none. Data is kept.
using (var scope = app.Services.CreateScope())
    scope.ServiceProvider.GetRequiredService<ArenaDb>().Database.Migrate();

app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseCors("StatsSite");
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.MapAccountEndpoints();
app.MapMatchEndpoints();
app.MapMatchmakingEndpoints();
app.MapLeaderboardEndpoints();

app.Run();

/// <summary>Visible to the tests, which start the whole service in memory.</summary>
public partial class Program;
