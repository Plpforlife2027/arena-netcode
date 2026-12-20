namespace Arena.Server;

/// <summary>Who the game server lets in.</summary>
public sealed class JoinRules
{
    /// <summary>
    /// The key the web service signs tokens with. The game server checks a
    /// token's signature itself, so it never has to call the web service or
    /// the database while players join. Null means no accounts: everyone
    /// plays as a guest.
    /// </summary>
    public byte[]? TokenKey { get; init; }

    /// <summary>With a key set: whether players without a token may still join as guests.</summary>
    public bool AllowGuests { get; init; } = true;

    /// <summary>The clock for token expiry; tests replace it.</summary>
    public Func<long> UnixNow { get; init; } = () => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    /// <summary>
    /// Matchmaking servers only let in players the matchmaker sent there (see
    /// <see cref="GameServer.OfferReservations"/>). No guests.
    /// </summary>
    public bool MatchmakingOnly { get; init; }

    /// <summary>No accounts: anyone can join, as "Guest N".</summary>
    public static JoinRules GuestsOnly { get; } = new();
}
