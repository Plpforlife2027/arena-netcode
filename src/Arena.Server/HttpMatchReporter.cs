using System.Net;
using System.Net.Http.Json;
using System.Threading.Channels;

namespace Arena.Server;

/// <summary>
/// Sends finished matches to the web service (POST /matches).
///
/// The game loop must never wait on the network, so <see cref="Report"/> only
/// puts the result in a queue; a background task sends it. If the web service
/// is down or slow, the send is retried with growing waits. Retrying is safe
/// because each match has an id the web service recognises.
/// </summary>
public sealed class HttpMatchReporter : IMatchReporter, IAsyncDisposable
{
    public const string ServerKeyHeader = "X-Server-Key";

    /// <summary>If this many results are waiting (the service has been down a long time), the oldest is dropped.</summary>
    private const int MaxWaiting = 100;

    private static readonly TimeSpan[] DefaultRetryDelays =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30)];

    private readonly HttpClient _http;
    private readonly Action<string> _log;
    private readonly TimeSpan[] _retryDelays;
    private readonly Channel<MatchResult> _queue = Channel.CreateBounded<MatchResult>(
        new BoundedChannelOptions(MaxWaiting) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _sender;
    private int _sent, _failed;

    /// <param name="http">With its BaseAddress set to the web service.</param>
    public HttpMatchReporter(HttpClient http, string serverKey, Action<string>? log = null, TimeSpan[]? retryDelays = null)
    {
        _http = http;
        _http.DefaultRequestHeaders.Add(ServerKeyHeader, serverKey);
        _log = log ?? (_ => { });
        _retryDelays = retryDelays ?? DefaultRetryDelays;
        _sender = Task.Run(SendLoop);
    }

    /// <summary>Matches the web service has stored.</summary>
    public int Sent => Volatile.Read(ref _sent);

    /// <summary>Matches given up on (refused, or still failing after every retry).</summary>
    public int Failed => Volatile.Read(ref _failed);

    public void Report(MatchResult result) => _queue.Writer.TryWrite(result);

    private async Task SendLoop()
    {
        try
        {
            await foreach (var result in _queue.Reader.ReadAllAsync(_stop.Token))
            {
                if (await TrySend(result))
                    Interlocked.Increment(ref _sent);
                else
                    Interlocked.Increment(ref _failed);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }

    private async Task<bool> TrySend(MatchResult result)
    {
        var body = new
        {
            id = result.Id,
            startedAt = result.StartedAt,
            endedAt = result.EndedAt,
            guestCount = result.Players.Count(p => p.IsGuest),
            players = result.Players
                .Where(p => !p.IsGuest)
                .Select(p => new { accountId = p.AccountId, kills = p.Kills, deaths = p.Deaths, leftEarly = p.LeftEarly }),
        };

        for (int attempt = 0; ; attempt++)
        {
            string why;
            try
            {
                using var response = await _http.PostAsJsonAsync("/matches", body, _stop.Token);
                if (response.IsSuccessStatusCode)
                {
                    _log($"match {result.Id} reported{(attempt > 0 ? $" after {attempt} retries" : "")}");
                    return true;
                }

                why = $"HTTP {(int)response.StatusCode}";
                if (!IsWorthRetrying(response.StatusCode))
                {
                    // The service understood and said no (bad key, bad data):
                    // sending the same thing again won't change its mind.
                    _log($"match {result.Id} refused by the web service ({why}); not retrying");
                    return false;
                }
            }
            catch (HttpRequestException e)
            {
                why = e.Message;
            }
            catch (TaskCanceledException) when (!_stop.IsCancellationRequested)
            {
                why = "timed out";
            }

            if (attempt >= _retryDelays.Length)
            {
                _log($"match {result.Id} not reported after {attempt + 1} tries ({why}); giving up");
                return false;
            }

            _log($"match {result.Id} report failed ({why}); retrying in {_retryDelays[attempt].TotalSeconds:0.#} s");
            await Task.Delay(_retryDelays[attempt], _stop.Token);
        }
    }

    /// <summary>Server errors, overload and timeouts may pass; other refusals won't.</summary>
    private static bool IsWorthRetrying(HttpStatusCode status) =>
        (int)status >= 500 || status == HttpStatusCode.RequestTimeout || status == HttpStatusCode.TooManyRequests;

    /// <summary>Gives queued reports a few seconds to go out, then stops.</summary>
    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        if (await Task.WhenAny(_sender, Task.Delay(TimeSpan.FromSeconds(5))) != _sender)
        {
            _log("stopping with match reports still unsent");
            _stop.Cancel();
        }

        try { await _sender; } catch (OperationCanceledException) { }
        _stop.Dispose();
    }
}
