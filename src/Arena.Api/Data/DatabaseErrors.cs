using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Arena.Api.Data;

public static class DatabaseErrors
{
    /// <summary>
    /// The save broke a unique rule (a name or id is already there), as
    /// opposed to, say, a lost connection.
    /// </summary>
    public static bool IsDuplicate(this DbUpdateException error) =>
        error.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };
}
