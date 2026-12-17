using System.Numerics;
using Arena.Client;
using Arena.Shared.Protocol;

namespace Arena.Tests;

public class InterpolatorTests
{
    private const float Frame = 1f / 60f; // A 60 fps screen.
    private const int Mover = 1;

    /// <summary>An update where player 1 is at x = tick, i.e. moving 1 unit per tick.</summary>
    private static void AddMoving(Interpolator interpolator, uint tick, params PlayerState[] others)
    {
        var players = new List<PlayerState> { new(Mover, new Vector2(tick, 0f), 0) };
        players.AddRange(others);
        interpolator.Add(tick, players);
    }

    private static float MoverX(Interpolator interpolator)
    {
        var output = new Dictionary<int, Vector2>();
        interpolator.Sample(output);
        return output[Mover].X;
    }

    /// <summary>Runs 60 fps frames with updates arriving every other frame (30 per second), like the real server.</summary>
    private static List<float> RunSteady(Interpolator interpolator, ref uint tick, int frames)
    {
        var xs = new List<float>();
        for (int frame = 0; frame < frames; frame++)
        {
            if (frame % 2 == 0)
                AddMoving(interpolator, ++tick);
            interpolator.Advance(Frame);
            xs.Add(MoverX(interpolator));
        }
        return xs;
    }

    [Fact]
    public void FirstUpdate_StartsTheDelayBehind()
    {
        var interpolator = new Interpolator(delaySeconds: 0.1f, tickRate: 30);
        AddMoving(interpolator, 100);

        Assert.Equal(97, interpolator.RenderTick, 6);
    }

    [Fact]
    public void BetweenTwoUpdates_PositionIsBlended()
    {
        var interpolator = new Interpolator();
        uint tick = 0;
        AddMoving(interpolator, tick);
        RunSteady(interpolator, ref tick, 120);

        // Mover is at x = tick, so the drawn x must equal the (fractional) tick being drawn.
        Assert.NotEqual(Math.Floor(interpolator.RenderTick), interpolator.RenderTick);
        Assert.Equal((float)interpolator.RenderTick, MoverX(interpolator), 3);
    }

    [Fact]
    public void SteadyUpdates_MoveEveryFrame_InEvenSteps()
    {
        var interpolator = new Interpolator();
        uint tick = 0;
        AddMoving(interpolator, tick);
        RunSteady(interpolator, ref tick, 60); // Settle in.

        var xs = RunSteady(interpolator, ref tick, 300);
        var steps = xs.Zip(xs.Skip(1), (a, b) => b - a).ToList();

        // 30 ticks/s drawn at 60 fps is half a tick per frame. Without smoothing
        // half the frames would move 1 and half would move 0.
        Assert.All(steps, step => Assert.InRange(step, 0.4f, 0.6f));
        Assert.Equal(0, interpolator.StarvedFrames);
    }

    [Fact]
    public void SteadyUpdates_StayAboutTheDelayBehind()
    {
        var interpolator = new Interpolator(delaySeconds: 0.1f);
        uint tick = 0;
        AddMoving(interpolator, tick);
        RunSteady(interpolator, ref tick, 600);

        // 0.1 s at 30 ticks/s = 3 ticks, measured when a frame starts. We check
        // after the frame has advanced (half a tick), and on frames without a new
        // update the newest is a tick older, so 2 to 3 is the healthy range.
        Assert.InRange(interpolator.BufferedTicks, 2.0, 3.0);
    }

    [Fact]
    public void JitteryUpdates_StillLookSmooth()
    {
        // Real networks deliver in clumps: sometimes 0 updates in a frame, sometimes 2 or 3.
        var interpolator = new Interpolator();
        var random = new Random(42);
        uint tick = 0;
        uint sentByServer = 0;
        AddMoving(interpolator, tick);

        var xs = new List<float>();
        for (int frame = 0; frame < 1200; frame++)
        {
            if (frame % 2 == 0)
                sentByServer++;

            // Each update arrives up to ~50 ms late.
            uint arrived = (uint)Math.Max(0, sentByServer - random.Next(0, 4));
            while (tick < arrived)
                AddMoving(interpolator, ++tick);

            interpolator.Advance(Frame);
            if (frame > 120)
                xs.Add(MoverX(interpolator));
        }

        var steps = xs.Zip(xs.Skip(1), (a, b) => b - a).ToList();
        Assert.All(steps, step => Assert.InRange(step, 0.4f, 0.6f));
        Assert.Equal(0, interpolator.StarvedFrames);
    }

    [Fact]
    public void ServerClockSlightlyFast_IsFollowedWithoutJumps()
    {
        // The server's 30 ticks/s is really 30.3 by our clock (1% drift).
        var interpolator = new Interpolator();
        uint tick = 0;
        double serverTicks = 0;
        AddMoving(interpolator, tick);

        var xs = new List<float>();
        for (int frame = 0; frame < 3600; frame++) // One minute.
        {
            serverTicks += Frame * 30.3;
            while (tick < (uint)serverTicks)
                AddMoving(interpolator, ++tick);

            interpolator.Advance(Frame);
            if (frame > 120)
                xs.Add(MoverX(interpolator));
        }

        var steps = xs.Zip(xs.Skip(1), (a, b) => b - a).ToList();
        Assert.All(steps, step => Assert.InRange(step, 0.4f, 0.6f));
        Assert.InRange(interpolator.BufferedTicks, 2, 4.5);
    }

    [Fact]
    public void NoNewUpdates_HoldsTheNewestPosition_InsteadOfGuessing()
    {
        var interpolator = new Interpolator();
        uint tick = 0;
        AddMoving(interpolator, tick);
        RunSteady(interpolator, ref tick, 60);

        for (int frame = 0; frame < 60; frame++) // One second with nothing arriving.
            interpolator.Advance(Frame);

        Assert.Equal(tick, interpolator.RenderTick);
        Assert.Equal(tick, MoverX(interpolator));
        Assert.True(interpolator.StarvedFrames > 0);
    }

    [Fact]
    public void AfterALongGap_JumpsToCatchUp_InsteadOfFastForwarding()
    {
        var interpolator = new Interpolator(delaySeconds: 0.1f);
        uint tick = 0;
        AddMoving(interpolator, tick);
        RunSteady(interpolator, ref tick, 60);

        tick += 90; // Three seconds of updates lost.
        AddMoving(interpolator, tick);
        interpolator.Advance(Frame);

        Assert.Equal(tick - 3, interpolator.RenderTick, 6);
    }

    [Fact]
    public void OldOrRepeatedUpdates_AreIgnored()
    {
        var interpolator = new Interpolator();
        AddMoving(interpolator, 10);
        AddMoving(interpolator, 9);
        AddMoving(interpolator, 10);

        Assert.Equal(10u, interpolator.LatestTick);
    }

    [Fact]
    public void PlayerWhoJustJoined_AppearsWhereTheyAre_NotSlidingFromZero()
    {
        var interpolator = new Interpolator(delaySeconds: 0f);
        AddMoving(interpolator, 1);
        AddMoving(interpolator, 2, new PlayerState(2, new Vector2(5f, 5f), 0));

        interpolator.Advance(Frame); // Now between tick 1 and 2.
        var output = new Dictionary<int, Vector2>();
        interpolator.Sample(output);

        Assert.True(interpolator.RenderTick is > 1 and < 2);
        Assert.Equal(new Vector2(5f, 5f), output[2]);
    }

    [Fact]
    public void PlayerWhoLeft_IsNotDrawn_OnceTheyAreGoneFromTheNextUpdate()
    {
        var interpolator = new Interpolator(delaySeconds: 0f);
        AddMoving(interpolator, 1, new PlayerState(2, Vector2.One, 0));
        AddMoving(interpolator, 2);

        interpolator.Advance(Frame);
        var output = new Dictionary<int, Vector2>();
        interpolator.Sample(output);

        Assert.False(output.ContainsKey(2));
        Assert.True(output.ContainsKey(Mover));
    }

    [Fact]
    public void Clear_StartsOver()
    {
        var interpolator = new Interpolator();
        AddMoving(interpolator, 50);
        interpolator.Clear();

        var output = new Dictionary<int, Vector2>();
        interpolator.Sample(output);
        Assert.Empty(output);

        AddMoving(interpolator, 5);
        Assert.Equal(5u, interpolator.LatestTick);
    }
}
