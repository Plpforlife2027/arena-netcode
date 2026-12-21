using System.Net.Http.Json;

namespace Arena.Server;

/// <summary>
/// Checks in with the matchmaker every couple of seconds (POST
/// /servers/heartbeat): "I'm alive, this is who's here". The answer lists the
/// players the matchmaker has sent here, whose seats the server then holds.
///
/// It runs on its own task. It reads the server's published
/// <see cref="GameServer.Status"/> and hands reservations over with
/// <see cref="GameServer.OfferReservations"/>, both safe across threads, so
/// the game loop never waits on the network.
///
/// If the web service is unreachable, the server keeps playing and keeps the
/// last list it had; the matchmaker forgets the server after a few missed
/// check-ins and stops sending players there.
/// </summary>
public sealed class MatchmakingHeartbeat : IAsyncDisposable
{
    public sealed record Identity(string Name, string Address, int Port, int MaxPlayers);

    private sealed record Beat(string Name, string Address, int Port, int MaxPlayers, string Phase, IReadOnlyList<int> AccountIds, int GuestCount);
    private sealed record Reply(List<int>? ReservedAccountIds);

    private readonly HttpClient _http;
    private readonly string _serverKey;
    private readonly Identity _identity;
    private readonly GameServer _server;
    private readonly Action<string> _log;
    private readonly TimeSpan _interval;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private int _beats;
    private string? _lastProblem;

    /// <param name="http">With its BaseAddress set to the web service.</param>
    public MatchmakingHeartbeat(HttpClient http, string serverKey, Identity identity, GameServer server, Action<string>? log = null, TimeSpan? interval = null)
    {
        _http = http;
        _serverKey = serverKey;
        _identity = identity;
        _server = server;
        _log = log ?? (_ => { });
        _interval = interval ?? TimeSpan.FromSeconds(2);
        _loop = Task.Run(Loop);
    }

    /// <summary>Check-ins the web service answered.</summary>
    public int Beats => Volatile.Read(ref _beats);

    private async Task Loop()
    {
        using var timer = new PeriodicTimer(_interval);
        do
        {
            await BeatOnce();
        }
        while (await WaitForNext(timer));
    }

    private async Task<bool> WaitForNext(PeriodicTimer timer)
    {
        try { return await timer.WaitForNextTickAsync(_stop.Token); }
        catch (OperationCanceledException) { return false; }
    }

    private async Task BeatOnce()
    {
        var status = _server.Status;
        var beat = new Beat(_identity.Name, _identity.Address, _identity.Port, _identity.MaxPlayers,
            status.Phase.ToString(), status.AccountIds, status.GuestCount);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "servers/heartbeat") { Content = JsonContent.Create(beat) };
            request.Headers.Add(HttpMatchReporter.ServerKeyHeader, _serverKey);
            using var response = await _http.SendAsync(request, _stop.Token);
            if (!response.IsSuccessStatusCode)
            {
                Unreachable($"the matchmaker refused this server's check-in ({(int)response.StatusCode})");
                return;
            }

            var reply = await response.Content.ReadFromJsonAsync<Reply>(_stop.Token);
            var reserved = reply?.ReservedAccountIds ?? [];
            _server.OfferReservations(reserved);
            Interlocked.Increment(ref _beats);

            if (_lastProblem != null)
                _log("matchmaker reachable again");
            _lastProblem = null;
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            Unreachable($"can't reach the matchmaker ({e.GetType().Name}); still trying");
        }
    }

    /// <summary>
    /// Logs each problem once, not every two seconds, but logs again if the
    /// problem changes (say the web service comes back but refuses the key).
    /// </summary>
    private void Unreachable(string message)
    {
        if (message != _lastProblem)
            _log(message);
        _lastProblem = message;
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        await _loop;
        _stop.Dispose();
    }
}
