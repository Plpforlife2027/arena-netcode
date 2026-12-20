using Arena.Shared;
using Microsoft.Extensions.Options;

namespace Arena.Api;

public sealed class MatchmakingOptions
{
    public const string Section = "Matchmaking";

    public int MinPlayers { get; set; } = 2;
    public int MaxPlayers { get; set; } = GameConstants.MaxPlayers;

    /// <summary>With fewer than a full group, wait this long for more before starting with what there is.</summary>
    public double FillWaitSeconds { get; set; } = 5;

    /// <summary>A game server that hasn't checked in for this long is taken off the list.</summary>
    public double ServerTimeoutSeconds { get; set; } = 10;

    /// <summary>How long a seat is held for a matched player who hasn't joined yet.</summary>
    public double ReservationSeconds { get; set; } = 30;

    /// <summary>A searching player who stops asking for news (closed the game) is dropped after this.</summary>
    public double QueueTimeoutSeconds { get; set; } = 15;

    /// <summary>
    /// Players are grouped with others whose rating is within this much of the
    /// longest-waiting player's. The range grows the longer they wait, so a
    /// player nobody is close to still gets a game eventually.
    /// </summary>
    public double StartingRatingRange { get; set; } = 100;

    public double RatingRangeGrowthPerSecond { get; set; } = 25;
}

public sealed record ServerView(string Name, string Address, int Port, int Players, int MaxPlayers, string Phase);

/// <summary>"searching", "matched" (go to Address:Port) or "none" (not in the queue).</summary>
public sealed record QueueStatus(string State, double WaitedSeconds, int PlayersSearching, string? ServerName, string? Address, int Port);

/// <summary>
/// The matchmaker: who is searching, which game servers are alive, and who
/// was sent where.
///
/// A player's path: searching → placed in a group on an empty server → the
/// server confirms it is holding their seat (its next check-in) → "matched",
/// and the game connects → the server reports them as present.
///
/// It all lives in memory: every state lasts seconds, so a restart only means
/// players search again. One lock guards everything; the work per call is tiny.
/// </summary>
public sealed class Matchmaker(IOptions<MatchmakingOptions> options, TimeProvider time)
{
    private sealed class GameServerEntry(string address, int port)
    {
        public string Name { get; set; } = "";
        public string Address { get; } = address;
        public int Port { get; } = port;
        public int MaxPlayers { get; set; }
        public string Phase { get; set; } = "";
        public int PlayerCount { get; set; }
        public DateTimeOffset LastSeen { get; set; }

        /// <summary>Matched players who haven't arrived yet, and until when their seat is held.</summary>
        public Dictionary<int, DateTimeOffset> Reserved { get; } = [];

        /// <summary>A group goes to an empty server, so its match starts fair, from zero.</summary>
        public bool IsFree => PlayerCount == 0 && Reserved.Count == 0;
    }

    private sealed class Searcher(int accountId, double rating, DateTimeOffset since)
    {
        public int AccountId { get; } = accountId;
        public double Rating { get; } = rating;
        public DateTimeOffset Since { get; } = since;
        public DateTimeOffset LastAsked { get; set; } = since;
    }

    private sealed class Placement(GameServerEntry server, double rating)
    {
        public GameServerEntry Server { get; } = server;
        public double Rating { get; } = rating;

        /// <summary>The server has said it's holding the seat, so the player can go.</summary>
        public bool Confirmed { get; set; }
    }

    private readonly MatchmakingOptions _options = options.Value;
    private readonly object _lock = new();
    private readonly Dictionary<string, GameServerEntry> _servers = [];
    private readonly Dictionary<int, Searcher> _searching = [];
    private readonly Dictionary<int, Placement> _placed = [];

    /// <summary>Groups formed so far, for logs and tests.</summary>
    public int GroupsFormed { get; private set; }

    /// <summary>
    /// A game server checking in with who is on it. Returns the accounts it
    /// should hold seats for (and let in).
    /// </summary>
    public List<int> Heartbeat(string name, string address, int port, int maxPlayers, string phase, IReadOnlyCollection<int> accountIds, int guestCount)
    {
        var now = time.GetUtcNow();
        lock (_lock)
        {
            string key = $"{address}:{port}";
            if (!_servers.TryGetValue(key, out var server))
                _servers[key] = server = new GameServerEntry(address, port);

            server.Name = name;
            server.MaxPlayers = maxPlayers;
            server.Phase = phase;
            server.PlayerCount = accountIds.Count + guestCount;
            server.LastSeen = now;

            // Players who have arrived are done with matchmaking.
            foreach (int arrived in accountIds)
            {
                if (server.Reserved.Remove(arrived))
                    _placed.Remove(arrived);
            }

            foreach (int waiting in server.Reserved.Keys)
                _placed[waiting].Confirmed = true;

            return server.Reserved.Keys.ToList();
        }
    }

    /// <summary>Starts searching, or keeps searching. Searching again forgets an earlier placement.</summary>
    public void Enqueue(int accountId, double rating)
    {
        var now = time.GetUtcNow();
        lock (_lock)
        {
            Unplace(accountId);
            if (_searching.TryGetValue(accountId, out var already))
                already.LastAsked = now;
            else
                _searching[accountId] = new Searcher(accountId, rating, now);
        }
    }

    public void Leave(int accountId)
    {
        lock (_lock)
        {
            _searching.Remove(accountId);
            Unplace(accountId);
        }
    }

    /// <summary>What this player should do now. Asking also shows they're still there.</summary>
    public QueueStatus Status(int accountId)
    {
        var now = time.GetUtcNow();
        lock (_lock)
        {
            if (_placed.TryGetValue(accountId, out var placed))
            {
                return placed.Confirmed
                    ? new QueueStatus("matched", 0, _searching.Count, placed.Server.Name, placed.Server.Address, placed.Server.Port)
                    : new QueueStatus("searching", 0, _searching.Count, null, null, 0); // Found; the server hasn't confirmed yet.
            }

            if (_searching.TryGetValue(accountId, out var searcher))
            {
                searcher.LastAsked = now;
                return new QueueStatus("searching", (now - searcher.Since).TotalSeconds, _searching.Count, null, null, 0);
            }

            return new QueueStatus("none", 0, _searching.Count, null, null, 0);
        }
    }

    public List<ServerView> Servers()
    {
        lock (_lock)
        {
            return _servers.Values
                .OrderBy(s => s.Name, StringComparer.Ordinal)
                .Select(s => new ServerView(s.Name, s.Address, s.Port, s.PlayerCount, s.MaxPlayers, s.Phase))
                .ToList();
        }
    }

    /// <summary>Run a few times a second: tidies up, then forms any groups it can.</summary>
    public void Tick()
    {
        var now = time.GetUtcNow();
        lock (_lock)
        {
            ForgetTheGone(now);
            FormGroups(now);
        }
    }

    private void Unplace(int accountId)
    {
        if (_placed.Remove(accountId, out var placed))
            placed.Server.Reserved.Remove(accountId);
    }

    private void ForgetTheGone(DateTimeOffset now)
    {
        // A server that stopped checking in has probably crashed. Its waiting
        // players search again, from the back of the queue's order (they've
        // only waited seconds).
        foreach (var (key, server) in _servers.Where(s => now - s.Value.LastSeen > TimeSpan.FromSeconds(_options.ServerTimeoutSeconds)).ToList())
        {
            _servers.Remove(key);
            foreach (int accountId in server.Reserved.Keys)
            {
                var placed = _placed[accountId];
                _placed.Remove(accountId);
                _searching[accountId] = new Searcher(accountId, placed.Rating, now);
            }
        }

        // Seats held too long: the player never came.
        foreach (var server in _servers.Values)
        {
            foreach (var (accountId, _) in server.Reserved.Where(r => r.Value <= now).ToList())
                Unplace(accountId);
        }

        // Searchers who stopped asking: the game was closed.
        foreach (var gone in _searching.Values.Where(s => now - s.LastAsked > TimeSpan.FromSeconds(_options.QueueTimeoutSeconds)).ToList())
            _searching.Remove(gone.AccountId);
    }

    private void FormGroups(DateTimeOffset now)
    {
        // Longest-waiting first: each sets the rating range for its group.
        foreach (var anchor in _searching.Values.OrderBy(s => s.Since).ThenBy(s => s.AccountId).ToList())
        {
            if (!_searching.ContainsKey(anchor.AccountId))
                continue; // Already placed this tick.

            double waited = (now - anchor.Since).TotalSeconds;
            double range = _options.StartingRatingRange + _options.RatingRangeGrowthPerSecond * waited;

            var group = _searching.Values
                .Where(s => Math.Abs(s.Rating - anchor.Rating) <= range)
                .OrderBy(s => s.Since).ThenBy(s => s.AccountId)
                .Take(_options.MaxPlayers)
                .ToList();

            bool full = group.Count >= _options.MaxPlayers;
            bool waitedLongEnough = group.Count >= _options.MinPlayers && waited >= _options.FillWaitSeconds;
            if (!full && !waitedLongEnough)
                continue;

            var server = _servers.Values
                .Where(s => s.IsFree && s.MaxPlayers >= group.Count)
                .OrderBy(s => s.Name, StringComparer.Ordinal)
                .FirstOrDefault();
            if (server is null)
                return; // No free server: everyone keeps waiting.

            var holdUntil = now + TimeSpan.FromSeconds(_options.ReservationSeconds);
            foreach (var searcher in group)
            {
                _searching.Remove(searcher.AccountId);
                server.Reserved[searcher.AccountId] = holdUntil;
                _placed[searcher.AccountId] = new Placement(server, searcher.Rating);
            }
            GroupsFormed++;
        }
    }
}

/// <summary>Runs <see cref="Matchmaker.Tick"/> four times a second while the service runs.</summary>
public sealed class MatchmakerLoop(Matchmaker matchmaker) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
                matchmaker.Tick();
        }
        catch (OperationCanceledException) { }
    }
}
