namespace Arena.Server;

/// <summary>
/// Turns real elapsed time into a whole number of fixed game steps.
/// Leftover time carries over, so the game runs at the same speed on a
/// fast or slow machine. Kept separate from the clock so it can be tested.
/// </summary>
public sealed class FixedTicker
{
    private readonly double _stepSeconds;
    private readonly int _maxStepsPerUpdate;
    private double _accumulated;

    public FixedTicker(double stepSeconds, int maxStepsPerUpdate = 5)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(stepSeconds);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxStepsPerUpdate);
        _stepSeconds = stepSeconds;
        _maxStepsPerUpdate = maxStepsPerUpdate;
    }

    /// <summary>Total steps dropped because the server fell too far behind.</summary>
    public long DroppedSteps { get; private set; }

    /// <summary>Adds elapsed time and returns how many steps to run now.</summary>
    public int Advance(double elapsedSeconds)
    {
        if (elapsedSeconds > 0)
            _accumulated += elapsedSeconds;

        int steps = (int)(_accumulated / _stepSeconds);
        _accumulated -= steps * _stepSeconds;

        // If the server stalls (debugger, slow PC), don't try to catch up
        // with hundreds of steps at once; that would only make it slower.
        if (steps > _maxStepsPerUpdate)
        {
            DroppedSteps += steps - _maxStepsPerUpdate;
            steps = _maxStepsPerUpdate;
        }

        return steps;
    }

    /// <summary>Seconds until the next step is due.</summary>
    public double SecondsUntilNextStep => Math.Max(0, _stepSeconds - _accumulated);
}
