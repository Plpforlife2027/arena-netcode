namespace Arena.Api;

/// <summary>
/// Elo ratings for matches with more than two players.
///
/// Elo was made for one-on-one games: if A is rated 400 above B, A is
/// expected to win 10 times out of 11; after the game each player's rating
/// moves by K × (what happened − what was expected). A surprise moves ratings
/// a lot, an expected result hardly at all.
///
/// A free-for-all match of n players is treated as every pair of players
/// having played each other: the one placed higher "won" that pair. Each
/// player's changes from their n − 1 pairs are averaged, so a match moves a
/// rating about as much as one duel would, however many players there were.
///
/// Every pair gives one player exactly what it takes from the other, so the
/// ratings in a match always add up to the same total before and after.
/// </summary>
public static class Elo
{
    public const double StartingRating = 1000;

    /// <summary>The most one match can move a rating (a certain win lost, or a certain loss won).</summary>
    public const double K = 32;

    public sealed record Player(int AccountId, double Rating, int Kills, int Deaths, bool LeftEarly);

    /// <summary>The chance that a player rated <paramref name="rating"/> beats one rated <paramref name="opponent"/>.</summary>
    public static double Expected(double rating, double opponent) =>
        1.0 / (1.0 + Math.Pow(10, (opponent - rating) / 400.0));

    /// <summary>
    /// How a pair came out for <paramref name="a"/>: 1 a win, 0.5 a draw, 0 a loss.
    /// Leaving early loses to anyone who stayed, whatever the score was:
    /// otherwise leaving while ahead would protect a rating.
    /// </summary>
    public static double Outcome(Player a, Player b)
    {
        if (a.LeftEarly != b.LeftEarly)
            return a.LeftEarly ? 0 : 1;
        if (a.Kills != b.Kills)
            return a.Kills > b.Kills ? 1 : 0;
        if (a.Deaths != b.Deaths)
            return a.Deaths < b.Deaths ? 1 : 0;
        return 0.5;
    }

    /// <summary>Everyone's new rating after a match, by account id. With fewer than two players nothing changes.</summary>
    public static Dictionary<int, double> Rate(IReadOnlyList<Player> players)
    {
        var after = new Dictionary<int, double>();
        foreach (var a in players)
        {
            double surprise = 0;
            foreach (var b in players)
            {
                if (!ReferenceEquals(a, b))
                    surprise += Outcome(a, b) - Expected(a.Rating, b.Rating);
            }

            after[a.AccountId] = players.Count < 2 ? a.Rating : a.Rating + K * surprise / (players.Count - 1);
        }
        return after;
    }
}
