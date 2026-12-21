using Arena.Shared;
using Arena.Shared.Protocol;

namespace Arena.Server;

/// <summary>How long matches and the results screen last.</summary>
public sealed class MatchRules
{
    public int MinPlayers { get; init; } = 2;
    public int MatchTicks { get; init; } = 3 * 60 * GameConstants.TickRate;
    public int ResultsTicks { get; init; } = 10 * GameConstants.TickRate;

    /// <summary>
    /// A match that ends early because players left, before this much play
    /// (30 s), isn't rated or stored: a few seconds say nothing about skill.
    /// A match that runs its full time always counts, however short.
    /// </summary>
    public int MinRatedTicks { get; init; } = 30 * GameConstants.TickRate;

    public static MatchRules Default { get; } = new();
}

/// <summary>One player's line in a finished match.</summary>
public sealed record PlayerResult(int PlayerId, int? AccountId, string Name, int Kills, int Deaths, bool LeftEarly)
{
    public bool IsGuest => AccountId is null;
}

/// <summary>
/// A finished match, as reported to the web service. The id is made here, so
/// sending the same report twice (a retry) can't count the match twice.
/// </summary>
public sealed record MatchResult(Guid Id, DateTimeOffset StartedAt, DateTimeOffset EndedAt, IReadOnlyList<PlayerResult> Players)
{
    /// <summary>False for a match that ended early, too soon to count: shown to players, not reported.</summary>
    public bool Rated { get; init; } = true;

    /// <summary>Best first: most kills, then fewest deaths.</summary>
    public IEnumerable<PlayerResult> Ranked => Players.OrderByDescending(p => p.Kills).ThenBy(p => p.Deaths);
}

/// <summary>
/// Runs matches: waits for enough players, plays for a fixed time, shows the
/// results, then starts again. Everyone who took part is in the results,
/// including players who left early, so quitting can't hide a loss.
/// </summary>
public sealed class MatchDirector(World world, MatchRules? rules = null, Func<DateTimeOffset>? clock = null)
{
    private sealed class Participant(int? accountId, string name)
    {
        public int? AccountId { get; } = accountId;
        public string Name { get; } = name;
        public int Kills { get; set; }
        public int Deaths { get; set; }
        public bool Left { get; set; }
    }

    private readonly MatchRules _rules = rules ?? MatchRules.Default;
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly Dictionary<int, (int? AccountId, string Name)> _identities = new();
    private readonly Dictionary<int, Participant> _participants = new();
    private DateTimeOffset _startedAt;
    private long _startedAtTick;

    public MatchPhase Phase { get; private set; } = MatchPhase.Waiting;

    /// <summary>
    /// While set, a waiting server doesn't start a match even with enough
    /// players: a matchmaking server waits for the rest of its group.
    /// </summary>
    public bool HoldStart { get; set; }

    /// <summary>The tick the current phase ends on (0 while waiting).</summary>
    public long PhaseEndsAtTick { get; private set; }

    public MatchState State => new(Phase, (uint)PhaseEndsAtTick);

    /// <summary>A player joined the server. Joining mid-match takes part from now.</summary>
    public void PlayerJoined(int playerId, int? accountId, string name)
    {
        _identities[playerId] = (accountId, name);
        if (Phase == MatchPhase.Playing)
            _participants[playerId] = new Participant(accountId, name);
    }

    /// <summary>A player left. Call before removing them from the world, so their score is kept.</summary>
    public void PlayerLeaving(int playerId)
    {
        _identities.Remove(playerId);
        if (Phase == MatchPhase.Playing && _participants.TryGetValue(playerId, out var participant))
        {
            CopyScore(playerId, participant);
            participant.Left = true;
        }
    }

    /// <summary>
    /// Call after each world step. Returns true when the phase changed; a
    /// finished match is then in <paramref name="finished"/>.
    /// </summary>
    public bool AfterStep(out MatchResult? finished)
    {
        finished = null;
        int players = world.Players.Count;

        switch (Phase)
        {
            case MatchPhase.Waiting when players >= _rules.MinPlayers && !HoldStart:
                StartMatch();
                return true;

            case MatchPhase.Playing when world.Tick >= PhaseEndsAtTick || players < _rules.MinPlayers:
                // Time's up, or everyone else left so there's nobody to play.
                finished = EndMatch();
                return true;

            case MatchPhase.Over when world.Tick >= PhaseEndsAtTick:
                world.ShootingAllowed = true;
                if (players >= _rules.MinPlayers)
                    StartMatch();
                else
                {
                    Phase = MatchPhase.Waiting;
                    PhaseEndsAtTick = 0;
                }
                return true;

            default:
                return false;
        }
    }

    private void StartMatch()
    {
        world.ResetForNewMatch();
        _participants.Clear();
        foreach (var player in world.Players)
        {
            var (accountId, name) = _identities.TryGetValue(player.Id, out var who) ? who : (null, $"Player {player.Id}");
            _participants[player.Id] = new Participant(accountId, name);
        }

        _startedAt = _clock();
        _startedAtTick = world.Tick;
        Phase = MatchPhase.Playing;
        PhaseEndsAtTick = world.Tick + _rules.MatchTicks;
    }

    private MatchResult EndMatch()
    {
        foreach (var (playerId, participant) in _participants)
        {
            if (!participant.Left)
                CopyScore(playerId, participant);
        }

        bool endedEarly = world.Tick < PhaseEndsAtTick;
        bool tooShort = endedEarly && world.Tick - _startedAtTick < _rules.MinRatedTicks;

        world.ShootingAllowed = false;
        Phase = MatchPhase.Over;
        PhaseEndsAtTick = world.Tick + _rules.ResultsTicks;

        var players = _participants
            .Select(p => new PlayerResult(p.Key, p.Value.AccountId, p.Value.Name, p.Value.Kills, p.Value.Deaths, p.Value.Left))
            .ToList();
        return new MatchResult(Guid.NewGuid(), _startedAt, _clock(), players) { Rated = !tooShort };
    }

    private void CopyScore(int playerId, Participant participant)
    {
        var player = world.Players.FirstOrDefault(p => p.Id == playerId);
        if (player is null)
            return;
        participant.Kills = player.Kills;
        participant.Deaths = player.Deaths;
    }
}

/// <summary>Where finished matches go. The game server must never wait on this.</summary>
public interface IMatchReporter
{
    void Report(MatchResult result);
}
