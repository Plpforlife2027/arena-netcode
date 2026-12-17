using System.Collections.Generic;
using System.Numerics;
using Arena.Client;

/// <summary>
/// Measures how smooth other players look, by comparing frame to frame
/// what smoothing draws with what the raw server positions would draw.
/// While someone moves steadily, smoothed movement should change on almost
/// every frame; raw movement only changes when an update arrives.
/// </summary>
public sealed class MotionStats
{
    private readonly Dictionary<int, Vector2> _lastSmoothed = new Dictionary<int, Vector2>();
    private readonly Dictionary<int, Vector2> _lastRaw = new Dictionary<int, Vector2>();

    public int Frames { get; private set; }
    public int MovingFrames { get; private set; }
    public int SmoothedChanged { get; private set; }
    public int RawChanged { get; private set; }
    public float BiggestSmoothedStep { get; private set; }
    public float BiggestRawStep { get; private set; }

    /// <summary>Call once per frame, after the client updates.</summary>
    public void Record(ArenaClient client)
    {
        Frames++;
        bool anyMoving = false;

        foreach (var pair in client.SmoothedPlayers)
        {
            if (pair.Key == client.LocalPlayerId)
                continue; // Only other players: our own will be handled by prediction later.

            if (!_lastSmoothed.TryGetValue(pair.Key, out var lastSmoothed) ||
                !client.Players.TryGetValue(pair.Key, out var raw) ||
                !_lastRaw.TryGetValue(pair.Key, out var lastRaw))
                continue;

            float smoothedStep = Vector2.Distance(lastSmoothed, pair.Value);
            float rawStep = Vector2.Distance(lastRaw, raw);

            // Count frames where this player is visibly in motion either way.
            if (smoothedStep > 0f || rawStep > 0f)
            {
                anyMoving = true;
                if (smoothedStep > 0f) SmoothedChanged++;
                if (rawStep > 0f) RawChanged++;
                if (smoothedStep > BiggestSmoothedStep) BiggestSmoothedStep = smoothedStep;
                if (rawStep > BiggestRawStep) BiggestRawStep = rawStep;
            }
        }

        if (anyMoving)
            MovingFrames++;

        Copy(client.SmoothedPlayers, _lastSmoothed);
        Copy(client.Players, _lastRaw);
    }

    /// <summary>One-line summary, then starts counting again.</summary>
    public string TakeSummary()
    {
        string text = MovingFrames == 0
            ? $"others still ({Frames} frames)"
            : $"others moving in {MovingFrames} of {Frames} frames | smoothed changed {Percent(SmoothedChanged)}, biggest step {BiggestSmoothedStep:F3} | raw would change {Percent(RawChanged)}, biggest step {BiggestRawStep:F3}";

        Frames = MovingFrames = SmoothedChanged = RawChanged = 0;
        BiggestSmoothedStep = BiggestRawStep = 0f;
        return text;
    }

    private string Percent(int count) => $"{100 * count / System.Math.Max(1, MovingFrames)}%";

    private static void Copy(IReadOnlyDictionary<int, Vector2> from, Dictionary<int, Vector2> to)
    {
        to.Clear();
        foreach (var pair in from)
            to[pair.Key] = pair.Value;
    }
}
