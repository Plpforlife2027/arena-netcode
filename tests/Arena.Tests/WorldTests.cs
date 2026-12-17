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

        world.SetInput(mover.Id, 1, InputFlags.Up);
        world.Step();

        Assert.True(mover.Position.Y > moverStart.Y);
        Assert.Equal(idleStart, idle.Position);
        Assert.Equal(1, world.Tick);
    }

    [Fact]
    public void UnknownPlayer_InputIsIgnored()
    {
        var world = new World();
        Assert.False(world.SetInput(999, 1, InputFlags.Up));
    }

    [Fact]
    public void GarbageInputBits_AreIgnored()
    {
        var world = new World();
        var player = world.AddPlayer()!;

        world.SetInput(player.Id, 1, (InputFlags)0xF0);

        Assert.Equal(InputFlags.None, player.Input);
    }

    [Fact]
    public void OlderOrRepeatedInput_IsIgnored()
    {
        var world = new World();
        var player = world.AddPlayer()!;

        Assert.True(world.SetInput(player.Id, 2, InputFlags.Up));
        Assert.False(world.SetInput(player.Id, 2, InputFlags.Down));
        Assert.False(world.SetInput(player.Id, 1, InputFlags.Down));

        Assert.Equal(InputFlags.Up, player.Input);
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
