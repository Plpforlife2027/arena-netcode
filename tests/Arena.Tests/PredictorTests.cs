using System.Numerics;
using Arena.Client;
using Arena.Shared;

namespace Arena.Tests;

public class PredictorTests
{
    private static readonly Vector2 Start = new(-6f, 0f);

    /// <summary>What the server computes after applying the first <paramref name="count"/> inputs.</summary>
    private static Vector2 ServerAfter(IReadOnlyList<InputFlags> inputs, int count)
    {
        var position = Start;
        for (int i = 0; i < count; i++)
            position = Movement.Step(position, inputs[i], GameConstants.TickDelta);
        return position;
    }

    private static Predictor PredictorAfter(IReadOnlyList<InputFlags> inputs)
    {
        var predictor = new Predictor();
        predictor.Reset(Start);
        for (int i = 0; i < inputs.Count; i++)
            predictor.ApplyInput((uint)(i + 1), inputs[i]);
        return predictor;
    }

    [Fact]
    public void BeforeTheServerSaysWhereWeAre_InputIsIgnored()
    {
        var predictor = new Predictor();
        predictor.ApplyInput(1, InputFlags.Right);

        Assert.False(predictor.HasPosition);
        Assert.Equal(0, predictor.PendingInputs);
    }

    [Fact]
    public void Input_MovesUsImmediately()
    {
        var predictor = PredictorAfter([InputFlags.Right]);

        Assert.Equal(Movement.Step(Start, InputFlags.Right, GameConstants.TickDelta), predictor.Position);
        Assert.Equal(1, predictor.PendingInputs);
    }

    [Fact]
    public void WhenTheServerAgrees_NothingMoves()
    {
        InputFlags[] inputs = [InputFlags.Right, InputFlags.Right, InputFlags.Up, InputFlags.Up, InputFlags.Left];
        var predictor = PredictorAfter(inputs);
        var before = predictor.Position;
        var drawnBefore = predictor.DrawPosition(0.5f);

        // The server's answer is a round trip old: it has only applied the first two.
        predictor.Reconcile(ServerAfter(inputs, 2), lastAppliedSequence: 2);

        Assert.Equal(before, predictor.Position);
        Assert.Equal(drawnBefore, predictor.DrawPosition(0.5f));
        Assert.Equal(3, predictor.PendingInputs);
        Assert.Equal(0, predictor.Corrections);
    }

    [Fact]
    public void WhenTheServerDisagrees_WeMoveToItsAnswer_WithoutAJump()
    {
        InputFlags[] inputs = [InputFlags.Right, InputFlags.Right, InputFlags.Right, InputFlags.Right];
        var predictor = PredictorAfter(inputs);
        var drawnBefore = predictor.DrawPosition(1f);

        // Something we couldn't predict pushed us half a unit up.
        var pushed = ServerAfter(inputs, 2) + new Vector2(0f, 0.5f);
        predictor.Reconcile(pushed, lastAppliedSequence: 2);

        var expected = Movement.Step(Movement.Step(pushed, InputFlags.Right, GameConstants.TickDelta), InputFlags.Right, GameConstants.TickDelta);
        Assert.Equal(expected, predictor.Position);
        Assert.Equal(1, predictor.Corrections);
        Assert.Equal(0.5f, predictor.LastCorrection, 4);

        // Drawn where it was a moment ago, then eased over to the new place.
        Assert.Equal(drawnBefore, predictor.DrawPosition(1f));
        for (int frame = 0; frame < 60; frame++)
            predictor.Advance(1f / 60f);
        Assert.Equal(Vector2.Zero, predictor.CorrectionOffset);
        Assert.Equal(expected, predictor.DrawPosition(1f));
    }

    [Fact]
    public void AHugeCorrection_SnapsInsteadOfSliding()
    {
        var predictor = PredictorAfter([InputFlags.Right]);

        predictor.Reconcile(new Vector2(5f, 5f), lastAppliedSequence: 1);

        Assert.Equal(new Vector2(5f, 5f), predictor.Position);
        Assert.Equal(Vector2.Zero, predictor.CorrectionOffset);
    }

    [Fact]
    public void PredictionStopsAtWalls_LikeTheServer()
    {
        var predictor = new Predictor();
        var nearWall = new Vector2(GameConstants.ArenaHalfWidth - GameConstants.PlayerRadius - 0.05f, 0f);
        predictor.Reset(nearWall);
        for (uint i = 1; i <= 10; i++)
            predictor.ApplyInput(i, InputFlags.Right);

        var server = nearWall;
        for (int i = 0; i < 10; i++)
            server = Movement.Step(server, InputFlags.Right, GameConstants.TickDelta);
        predictor.Reconcile(server, lastAppliedSequence: 10);

        Assert.Equal(GameConstants.ArenaHalfWidth - GameConstants.PlayerRadius, predictor.Position.X);
        Assert.Equal(0, predictor.Corrections);
    }

    [Fact]
    public void DrawPosition_BlendsBetweenTicks()
    {
        var predictor = PredictorAfter([InputFlags.Right]);
        var after = predictor.Position;

        Assert.Equal(Start, predictor.DrawPosition(0f));
        Assert.Equal(Vector2.Lerp(Start, after, 0.5f), predictor.DrawPosition(0.5f));
        Assert.Equal(after, predictor.DrawPosition(1f));
        Assert.Equal(after, predictor.DrawPosition(3f)); // Clamped.
    }

    [Fact]
    public void UnconfirmedInputs_AreCapped()
    {
        var predictor = new Predictor();
        predictor.Reset(Vector2.Zero);
        for (uint i = 1; i <= Predictor.MaxPendingInputs + 50; i++)
            predictor.ApplyInput(i, InputFlags.None);

        Assert.Equal(Predictor.MaxPendingInputs, predictor.PendingInputs);
    }

    [Fact]
    public void WhileDead_InputsAndReplaysDontMove()
    {
        var predictor = new Predictor();
        predictor.Reset(Start);
        predictor.Frozen = true;
        predictor.ApplyInput(1, InputFlags.Right);
        predictor.ApplyInput(2, InputFlags.Right);
        Assert.Equal(Start, predictor.Position);

        predictor.Reconcile(Start, lastAppliedSequence: 1);
        Assert.Equal(Start, predictor.Position);
        Assert.Equal(0, predictor.Corrections);
    }

    [Fact]
    public void Respawning_JumpsStraightThere_WithoutCountingAsAnError()
    {
        var predictor = PredictorAfter([InputFlags.Right]);
        var spawn = new Vector2(6f, 0f);

        predictor.Reconcile(spawn, lastAppliedSequence: 1, expectedJump: true);

        Assert.Equal(spawn, predictor.Position);
        Assert.Equal(spawn, predictor.DrawPosition(0.5f));
        Assert.Equal(0, predictor.Corrections);
    }

    [Fact]
    public void Clear_ForgetsEverything()
    {
        var predictor = PredictorAfter([InputFlags.Up]);
        predictor.Clear();

        Assert.False(predictor.HasPosition);
        Assert.Equal(0, predictor.PendingInputs);
    }
}
