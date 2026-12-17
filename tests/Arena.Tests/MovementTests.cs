using System.Numerics;
using Arena.Shared;

namespace Arena.Tests;

public class MovementTests
{
    private const float Dt = GameConstants.TickDelta;
    private const float Tolerance = 1e-4f;

    [Fact]
    public void NoInput_StaysStill()
    {
        var start = new Vector2(1f, 2f);
        Assert.Equal(start, Movement.Step(start, InputFlags.None, Dt));
    }

    [Theory]
    [InlineData(InputFlags.Right, 1f, 0f)]
    [InlineData(InputFlags.Left, -1f, 0f)]
    [InlineData(InputFlags.Up, 0f, 1f)]
    [InlineData(InputFlags.Down, 0f, -1f)]
    public void SingleKey_MovesAtFullSpeed(InputFlags input, float dx, float dy)
    {
        Vector2 end = Movement.Step(Vector2.Zero, input, Dt);
        Vector2 expected = new Vector2(dx, dy) * GameConstants.MoveSpeed * Dt;
        Assert.Equal(expected.X, end.X, Tolerance);
        Assert.Equal(expected.Y, end.Y, Tolerance);
    }

    [Fact]
    public void Diagonal_IsNotFasterThanStraight()
    {
        float straight = Movement.Step(Vector2.Zero, InputFlags.Right, Dt).Length();
        float diagonal = Movement.Step(Vector2.Zero, InputFlags.Right | InputFlags.Up, Dt).Length();
        Assert.Equal(straight, diagonal, Tolerance);
    }

    [Fact]
    public void OppositeKeys_CancelOut()
    {
        var input = InputFlags.Left | InputFlags.Right | InputFlags.Up | InputFlags.Down;
        Assert.Equal(Vector2.Zero, Movement.Step(Vector2.Zero, input, Dt));
    }

    [Fact]
    public void OneSecondOfTicks_TravelsMoveSpeed()
    {
        Vector2 position = Vector2.Zero;
        for (int i = 0; i < GameConstants.TickRate; i++)
            position = Movement.Step(position, InputFlags.Right, Dt);

        Assert.Equal(GameConstants.MoveSpeed, position.X, 3);
    }

    [Theory]
    [InlineData(InputFlags.Right)]
    [InlineData(InputFlags.Left)]
    [InlineData(InputFlags.Up)]
    [InlineData(InputFlags.Down)]
    [InlineData(InputFlags.Up | InputFlags.Right)]
    public void HoldingIntoAWall_NeverLeavesTheArena(InputFlags input)
    {
        Vector2 position = Vector2.Zero;
        for (int i = 0; i < GameConstants.TickRate * 30; i++)
            position = Movement.Step(position, input, Dt);

        float maxX = GameConstants.ArenaHalfWidth - GameConstants.PlayerRadius;
        float maxY = GameConstants.ArenaHalfHeight - GameConstants.PlayerRadius;
        Assert.InRange(position.X, -maxX, maxX);
        Assert.InRange(position.Y, -maxY, maxY);
    }

    [Fact]
    public void HoldingIntoAWall_StopsExactlyAtTheWall()
    {
        Vector2 position = Vector2.Zero;
        for (int i = 0; i < GameConstants.TickRate * 30; i++)
            position = Movement.Step(position, InputFlags.Right, Dt);

        Assert.Equal(GameConstants.ArenaHalfWidth - GameConstants.PlayerRadius, position.X, Tolerance);
    }

    [Fact]
    public void SlidingAlongAWall_StillMovesSideways()
    {
        float maxX = GameConstants.ArenaHalfWidth - GameConstants.PlayerRadius;
        var start = new Vector2(maxX, 0f);
        Vector2 end = Movement.Step(start, InputFlags.Right | InputFlags.Up, Dt);

        Assert.Equal(maxX, end.X, Tolerance);
        Assert.True(end.Y > 0f);
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(-1f)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    public void BadTimeStep_DoesNotMove(float dt)
    {
        var start = new Vector2(1f, 1f);
        Assert.Equal(start, Movement.Step(start, InputFlags.Right, dt));
    }

    [Fact]
    public void BrokenPosition_IsPulledBackIntoTheArena()
    {
        Vector2 end = Movement.ClampToArena(new Vector2(float.NaN, 1000f));
        Assert.False(float.IsNaN(end.X));
        Assert.Equal(GameConstants.ArenaHalfHeight - GameConstants.PlayerRadius, end.Y, Tolerance);
    }
}
