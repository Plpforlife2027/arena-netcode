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
}

/// <summary>
/// The database, through Entity Framework Core. SQLite for now (one file, no
/// install); switching to PostgreSQL later is a change of provider in Program.cs.
/// </summary>
public sealed class ArenaDb(DbContextOptions<ArenaDb> options) : DbContext(options)
{
    public DbSet<Account> Accounts => Set<Account>();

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
        });
    }
}
