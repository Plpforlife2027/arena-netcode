using System.Net;
using System.Threading.RateLimiting;
using Arena.Api;
using Arena.Api.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.HttpOverrides;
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

// Slows guessing and mass sign-ups from one address.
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

// Online, visitors come through an HTTPS proxy, so every request would seem to
// come from one address and share one rate limit. The proxy adds the visitor's
// real address to X-Forwarded-For. Anyone can send that header, so believe it
// only from the proxy itself (Proxy:Address), and only the entry it added.
if (app.Configuration["Proxy:Address"] is { Length: > 0 } proxy)
{
    var forwarded = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor, ForwardLimit = 1 };
    forwarded.KnownIPNetworks.Clear();
    forwarded.KnownProxies.Clear();
    forwarded.KnownProxies.Add(IPAddress.Parse(proxy)); // A wrong setting stops the service here, not silently.
    app.UseForwardedHeaders(forwarded);
}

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
