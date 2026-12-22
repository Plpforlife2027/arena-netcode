using Arena.Api.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Arena.Tests;

/// <summary>
/// Real PostgreSQL databases for tests, so locks and errors behave as they do
/// in production. The migrations run once, into a template; each test then gets
/// its own copy, which PostgreSQL makes in a fraction of a second.
/// The server is this PC's unless ARENA_TEST_DB says otherwise; its login must
/// be allowed to create databases.
/// </summary>
public static class TestDatabase
{
    private static readonly string Server =
        Environment.GetEnvironmentVariable("ARENA_TEST_DB") is { Length: > 0 } set ? set : "Host=localhost;Username=arena";

    /// <summary>Starts every test database's name, with the hour the run began, so old ones can be recognised.</summary>
    public static readonly string Prefix = $"arena_test_{DateTime.UtcNow:yyyyMMddHH}_";

    private static readonly Lazy<string> Template = new(MakeTemplate);

    public static string ConnectionString(string name) =>
        new NpgsqlConnectionStringBuilder(Server) { Database = name, MaxPoolSize = 20 }.ConnectionString;

    /// <summary>Makes an empty, migrated database, unless this name already exists.</summary>
    public static string Create(string name)
    {
        string template = Template.Value;
        if (!Exists(name))
            Execute($"CREATE DATABASE \"{name}\" TEMPLATE \"{template}\"");
        return ConnectionString(name);
    }

    public static void Drop(string name)
    {
        NpgsqlConnection.ClearPool(new NpgsqlConnection(ConnectionString(name)));
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                Execute($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)");
                return;
            }
            // PostgreSQL's own cleanup (autovacuum) can be in there for a moment,
            // and only an administrator may stop that. Wait for it to finish.
            catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.InsufficientPrivilege && attempt < 50)
            {
                Thread.Sleep(100);
            }
        }
    }

    private static string MakeTemplate()
    {
        DropLeftovers();
        string name = $"{Prefix}{Guid.NewGuid():N}_t";
        string connectionString = ConnectionString(name);
        using (var db = new ArenaDb(new DbContextOptionsBuilder<ArenaDb>().UseNpgsql(connectionString).Options))
            db.Database.Migrate();

        // A database can only be copied while nobody is connected to it.
        NpgsqlConnection.ClearPool(new NpgsqlConnection(connectionString));
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Drop(name);
        return name;
    }

    /// <summary>A run that was stopped halfway couldn't tidy up; do it here, once it's hours old.</summary>
    private static void DropLeftovers()
    {
        var names = new List<string>();
        using (var connection = Open())
        using (var command = new NpgsqlCommand("SELECT datname FROM pg_database WHERE datname ~ '^arena_test_[0-9]{10}_'", connection))
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                names.Add(reader.GetString(0));

        string old = $"arena_test_{DateTime.UtcNow.AddHours(-3):yyyyMMddHH}_";
        foreach (string name in names.Where(n => string.CompareOrdinal(n[..old.Length], old) < 0))
            Drop(name);
    }

    private static bool Exists(string name)
    {
        using var connection = Open();
        using var command = new NpgsqlCommand("SELECT count(*) FROM pg_database WHERE datname = $1", connection) { Parameters = { new() { Value = name } } };
        return (long)command.ExecuteScalar()! > 0;
    }

    private static void Execute(string sql)
    {
        using var connection = Open();
        using var command = new NpgsqlCommand(sql, connection);
        command.ExecuteNonQuery();
    }

    private static NpgsqlConnection Open()
    {
        var connection = new NpgsqlConnection(ConnectionString("postgres"));
        connection.Open();
        return connection;
    }
}
