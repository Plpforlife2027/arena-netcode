using Arena.Server;
using Arena.Shared;

namespace Arena.Tests;

public class WorldTests
{
    [Fact]
    public void NewPlayers_GetUniqueIdsAndSeparateSpawns()
    {
        var world = new World();
        var a = world.AddPlayer()!;
        var b = world.AddPlayer()!;

        Assert.NotEqual(a.Id, b.Id);
        Assert.NotEqual(a.Position, b.Position);
    }

    [Fact]
    public void FullArena_RefusesExtraPlayers()
    {
        var world = new World();
        for (int i = 0; i < GameConstants.MaxPlayers; i++)
            Assert.NotNull(world.AddPlayer());

        Assert.Null(world.AddPlayer());
    }

    [Fact]
    public void Input_MovesOnlyThatPlayer()
    {
        var world = new World();
        var mover = world.AddPlayer()!;
        var idle = world.AddPlayer()!;
        var moverStart = mover.Position;
        var idleStart = idle.Position;

        world.QueueInput(mover.Id, 1, InputFlags.Up);
        world.Step();

        Assert.True(mover.Position.Y > moverStart.Y);
        Assert.Equal(idleStart, idle.Position);
        Assert.Equal(1, world.Tick);
    }

    [Fact]
    public void UnknownPlayer_InputIsIgnored()
    {
        var world = new World();
        Assert.False(world.QueueInput(999, 1, InputFlags.Up));
    }

    [Fact]
    public void GarbageInputBits_AreIgnored()
    {
        var world = new World();
        var player = world.AddPlayer()!;

        world.QueueInput(player.Id, 1, (InputFlags)0xE0); // Bits no key uses.
        world.Step();

        Assert.Equal(InputFlags.None, player.Input);
    }

    [Fact]
    public void OlderOrRepeatedInput_IsIgnored()
    {
        var world = new World();
        var player = world.AddPlayer()!;

        Assert.True(world.QueueInput(player.Id, 2, InputFlags.Up));
        Assert.False(world.QueueInput(player.Id, 2, InputFlags.Down));
        Assert.False(world.QueueInput(player.Id, 1, InputFlags.Down));
        world.Step();

        Assert.Equal(InputFlags.Up, player.Input);
        Assert.Equal(2u, player.LastInputSequence);
    }

    [Fact]
    public void Inputs_AreAppliedOnePerTick_InOrder()
    {
        var world = new World();
        var player = world.AddPlayer()!;
        world.QueueInput(player.Id, 1, InputFlags.Up);
        world.QueueInput(player.Id, 2, InputFlags.Right);
        world.QueueInput(player.Id, 3, InputFlags.Down);

        world.Step();
        Assert.Equal((1u, InputFlags.Up, 2), (player.LastInputSequence, player.Input, player.QueuedInputs));
        world.Step();
        Assert.Equal((2u, InputFlags.Right, 1), (player.LastInputSequence, player.Input, player.QueuedInputs));
    }

    [Fact]
    public void NoInputYet_PlayerWaitsInsteadOfGuessing()
    {
        var world = new World();
        var player = world.AddPlayer()!;
        world.QueueInput(player.Id, 1, InputFlags.Right);
        world.Step();
        var position = player.Position;

        world.Step(); // Input 2 hasn't arrived.

        Assert.Equal(position, player.Position);
        Assert.Equal(1, player.CatchUpTicks);
    }

    [Fact]
    public void LateInputs_EndUpInExactlyTheSamePlace_AsOnTimeOnes()
    {
        // Same 60 inputs. One world gets each in time; the other gets them in
        // clumps with gaps, like a jittery connection. Prediction relies on
        // the result being identical.
        var inputs = Enumerable.Range(1, 60)
            .Select(i => (Sequence: (uint)i, Input: (i / 7 % 4) switch
            {
                0 => InputFlags.Right,
                1 => InputFlags.Up | InputFlags.Right,
                2 => InputFlags.Down,
                _ => InputFlags.Left,
            }))
            .ToList();

        var steady = new World();
        var a = steady.AddPlayer()!;
        foreach (var (sequence, input) in inputs)
        {
            steady.QueueInput(a.Id, sequence, input);
            steady.Step();
        }

        var jittery = new World();
        var b = jittery.AddPlayer()!;
        var clumps = new[] { 0, 0, 3, 0, 1, 2, 0, 0, 3, 1 }; // 10 inputs per 10 ticks, unevenly.
        int next = 0;
        for (int tick = 0; next < inputs.Count || b.QueuedInputs > 0; tick++)
        {
            for (int i = 0; i < clumps[tick % clumps.Length] && next < inputs.Count; i++, next++)
                jittery.QueueInput(b.Id, inputs[next].Sequence, inputs[next].Input);
            jittery.Step();
            Assert.True(tick < 500, "never finished");
        }

        Assert.Equal(a.Position, b.Position);
        Assert.Equal(0, b.InputsDropped);
    }

    [Fact]
    public void SendingInputsTooFast_DoesNotMoveAPlayerFaster()
    {
        var world = new World();
        var cheater = world.AddPlayer()!;
        float startX = cheater.Position.X;

        uint sequence = 0;
        for (int tick = 0; tick < GameConstants.TickRate; tick++)
        {
            // Twice the allowed rate.
            world.QueueInput(cheater.Id, ++sequence, InputFlags.Right);
            world.QueueInput(cheater.Id, ++sequence, InputFlags.Right);
            world.Step();
        }

        float distance = cheater.Position.X - startX;
        Assert.InRange(distance, 0f, GameConstants.MoveSpeed + 0.001f); // At most one second's worth.
        Assert.True(cheater.InputsDropped > 0);
        Assert.True(cheater.QueuedInputs <= World.MaxQueuedInputs);
    }

    [Fact]
    public void RemovedPlayer_LeavesTheWorld_AndFreesTheSlot()
    {
        var world = new World();
        for (int i = 0; i < GameConstants.MaxPlayers; i++)
            world.AddPlayer();

        var first = world.Players.First();
        Assert.True(world.RemovePlayer(first.Id));
        Assert.DoesNotContain(world.Players, p => p.Id == first.Id);
        Assert.NotNull(world.AddPlayer());
    }
}
