using Arena.Shared.Auth;
using Microsoft.EntityFrameworkCore;

namespace Arena.Api.Data;

public sealed class Account
{
    public int Id { get; set; }

    /// <summary>As the player typed it, for display.</summary>
    public required string Username { get; set; }

    /// <summary>Upper-cased, with a unique index, so names can't differ only by case.</summary>
    public required string NormalizedUsername { get; set; }

    /// <summary>Salted PBKDF2 hash (see <see cref="PasswordHasher"/>). The password itself is never stored.</summary>
    public required string PasswordHash { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    /// <summary>Elo rating (see <see cref="Arena.Api.Elo"/>); moves after every match with another logged-in player.</summary>
    public double Rating { get; set; } = Arena.Api.Elo.StartingRating;
}

/// <summary>A finished match, as reported by a game server.</summary>
public sealed class Match
{
    /// <summary>Chosen by the game server, so a repeated report is recognised.</summary>
    public Guid Id { get; set; }

    public DateTime StartedAtUtc { get; set; }
    public DateTime EndedAtUtc { get; set; }

    /// <summary>Guests have no account, so they are only counted.</summary>
    public int GuestCount { get; set; }

    public List<MatchPlayer> Players { get; set; } = [];
}

/// <summary>One logged-in player's score in one match.</summary>
public sealed class MatchPlayer
{
    public int Id { get; set; }
    public Guid MatchId { get; set; }
    public int AccountId { get; set; }
    public Account? Account { get; set; }
    public int Kills { get; set; }
    public int Deaths { get; set; }
    public bool LeftEarly { get; set; }

    /// <summary>The rating before and after this match, kept so a player's history can show the change.</summary>
    public double RatingBefore { get; set; }
    public double RatingAfter { get; set; }
}

/// <summary>
/// The database, through Entity Framework Core. SQLite for now (one file, no
/// install); switching to PostgreSQL later is a change of provider in Program.cs.
/// </summary>
public sealed class ArenaDb(DbContextOptions<ArenaDb> options) : DbContext(options)
{
    public DbSet<Account> Accounts => Set<Account>();
    public DbSet<Match> Matches => Set<Match>();
    public DbSet<MatchPlayer> MatchPlayers => Set<MatchPlayer>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<Account>(account =>
        {
            account.Property(a => a.Username).HasMaxLength(AccountRules.UsernameMaxLength);
            account.Property(a => a.NormalizedUsername).HasMaxLength(AccountRules.UsernameMaxLength);
            account.Property(a => a.PasswordHash).HasMaxLength(200);

            // SQLite stores times without a time zone; say they are UTC when read back.
            account.Property(a => a.CreatedAtUtc)
                .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

            // The database itself refuses a second account with the same name,
            // even if two sign-ups race each other.
            account.HasIndex(a => a.NormalizedUsername).IsUnique();

            account.HasIndex(a => a.Rating); // The leaderboard.
        });

        var utc = new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTime, DateTime>(
            v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        model.Entity<Match>(match =>
        {
            match.Property(m => m.StartedAtUtc).HasConversion(utc);
            match.Property(m => m.EndedAtUtc).HasConversion(utc);
            match.HasIndex(m => m.EndedAtUtc); // Newest matches first.
            match.HasMany(m => m.Players).WithOne().HasForeignKey(p => p.MatchId);
        });

        model.Entity<MatchPlayer>(player =>
        {
            // One line per account per match, and a fast "this player's matches" lookup.
            player.HasIndex(p => new { p.MatchId, p.AccountId }).IsUnique();
            player.HasIndex(p => p.AccountId);
            player.HasOne(p => p.Account).WithMany().HasForeignKey(p => p.AccountId);
        });
    }
}
