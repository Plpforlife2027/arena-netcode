using System.Numerics;
using Arena.Server;
using Arena.Shared;

namespace Arena.Tests;

public class CombatTests
{
    // ---------- Hit-test math ----------

    [Fact]
    public void Shot_HitsACircleInFront_AtItsNearEdge()
    {
        float? distance = Combat.HitDistance(Vector2.Zero, Vector2.UnitX, new Vector2(5f, 0f), 0.5f);
        Assert.Equal(4.5f, distance!.Value, 4);
    }

    [Theory]
    [InlineData(-5f, 0f)]   // Behind the shooter.
    [InlineData(5f, 0.51f)] // Just beside the line.
    [InlineData(30f, 0f)]   // Out of range.
    public void Shot_Misses(float x, float y)
    {
        Assert.Null(Combat.HitDistance(Vector2.Zero, Vector2.UnitX, new Vector2(x, y), 0.5f));
    }

    [Fact]
    public void Shot_GrazingTheEdge_Hits()
    {
        Assert.NotNull(Combat.HitDistance(Vector2.Zero, Vector2.UnitX, new Vector2(5f, 0.49f), 0.5f));
    }

    [Fact]
    public void Aim_SurvivesBeingSqueezedIntoTwoBytes()
    {
        for (int degrees = 0; degrees < 360; degrees += 7)
        {
            double radians = degrees * Math.PI / 180;
            var direction = new Vector2((float)Math.Cos(radians), (float)Math.Sin(radians));
            var back = new PlayerInput(InputFlags.Fire, PlayerInput.AimFromDirection(direction)).AimDirection;

            // 65536 steps per turn: under 0.01 degrees off, about 1 mm at 10 units.
            Assert.True(Vector2.Distance(direction, back) < 0.0002f, $"{degrees} degrees came back as {back}");
        }
    }

    [Fact]
    public void ViewTime_KeepsAFractionOfATick()
    {
        var input = PlayerInput.Firing(InputFlags.None, Vector2.UnitX, 1234.5);
        Assert.Equal(1234.5, input.ViewTick, 3);
        Assert.True(input.Fire);
    }

    // ---------- Server rules ----------

    /// <summary>Two players facing each other on the X axis: a shooter at (-6, 0) and a target at (6, 0).</summary>
    private sealed class Duel
    {
        public readonly World World = new();
        public readonly Player Shooter;
        public readonly Player Target;
        private uint _shooterSeq, _targetSeq;

        public Duel()
        {
            Shooter = World.AddPlayer()!;
            Target = World.AddPlayer()!;
        }

        /// <summary>One tick. The shooter fires at where the target was at <paramref name="viewTick"/> (default: now).</summary>
        public void Tick(bool fire = false, InputFlags targetKeys = InputFlags.None, double? viewTick = null, Vector2? aim = null)
        {
            var shooterInput = fire
                ? PlayerInput.Firing(InputFlags.None, aim ?? Vector2.UnitX, viewTick ?? World.Tick)
                : new PlayerInput(InputFlags.None);
            World.QueueInput(Shooter.Id, ++_shooterSeq, shooterInput);
            World.QueueInput(Target.Id, ++_targetSeq, targetKeys);
            World.Step();
        }

        /// <summary>Both players fire at each other this tick.</summary>
    public void TargetShoots(Vector2 aim)
        {
            World.QueueInput(Shooter.Id, ++_shooterSeq, PlayerInput.Firing(InputFlags.None, aim, World.Tick));
            World.QueueInput(Target.Id, ++_targetSeq, PlayerInput.Firing(InputFlags.None, -aim, World.Tick));
            World.Step();
        }

        public void Wait(int ticks)
        {
            for (int i = 0; i < ticks; i++)
                Tick();
        }
    }

    [Fact]
    public void AShotInLine_HitsAndDamages()
    {
        var duel = new Duel();
        duel.Tick(fire: true);

        Assert.Equal(Combat.MaxHealth - Combat.ShotDamage, duel.Target.Health);
        var shot = Assert.Single(duel.World.TakeShots());
        Assert.Equal(duel.Target.Id, shot.HitPlayerId);
        Assert.Equal(5.5f, shot.To.X, 3); // Stops at the target's near edge.
    }

    [Fact]
    public void AMiss_TravelsItsFullRange()
    {
        var duel = new Duel();
        duel.Tick(fire: true, aim: Vector2.UnitY);

        var shot = Assert.Single(duel.World.TakeShots());
        Assert.Equal(0, shot.HitPlayerId);
        Assert.Equal(Combat.ShotRange, Vector2.Distance(shot.From, shot.To), 3);
        Assert.Equal(Combat.MaxHealth, duel.Target.Health);
    }

    [Fact]
    public void HoldingFire_ShootsOncePerCooldown()
    {
        var duel = new Duel();
        for (int i = 0; i < Combat.FireCooldownTicks * 2; i++)
            duel.Tick(fire: true, aim: Vector2.UnitY); // Aim away, so nobody dies.

        Assert.Equal(2, duel.World.TakeShots().Count);
    }

    [Fact]
    public void FourHits_Kill_ScoreAKill_AndFreezeTheVictim()
    {
        var duel = new Duel();
        for (int shot = 0; shot < 4; shot++)
        {
            duel.Tick(fire: true);
            duel.Wait(Combat.FireCooldownTicks - 1);
        }

        Assert.False(duel.Target.IsAlive);
        Assert.Equal(1, duel.Shooter.Kills);
        Assert.Equal(1, duel.Target.Deaths);

        // The dead can't move.
        var where = duel.Target.Position;
        duel.Tick(targetKeys: InputFlags.Up);
        Assert.Equal(where, duel.Target.Position);
    }

    [Fact]
    public void TheDead_ComeBackAfterTwoSeconds_WithFullHealth_AwayFromOthers()
    {
        var duel = new Duel();
        for (int shot = 0; shot < 4; shot++)
        {
            duel.Tick(fire: true);
            duel.Wait(Combat.FireCooldownTicks - 1);
        }

        duel.Wait(Combat.RespawnTicks + 1);

        Assert.True(duel.Target.IsAlive);
        Assert.Equal(Combat.MaxHealth, duel.Target.Health);
        // The shooter is at (-6, 0), so the farthest spawn point is (6, 0).
        Assert.Equal(new Vector2(6f, 0f), duel.Target.Position);
    }

    [Fact]
    public void TwoPlayersShootingEachOtherInTheSameTick_BothLandTheirShots()
    {
        var duel = new Duel();
        for (int i = 0; i < 3; i++)
        {
            duel.TargetShoots(Vector2.UnitX); // Both fire at each other.
            duel.Wait(Combat.FireCooldownTicks - 1);
        }
        Assert.Equal((Combat.ShotDamage, Combat.ShotDamage), (duel.Shooter.Health, duel.Target.Health));

        duel.TargetShoots(Vector2.UnitX);

        Assert.False(duel.Shooter.IsAlive);
        Assert.False(duel.Target.IsAlive);
        Assert.Equal(1, duel.Shooter.Kills);
        Assert.Equal(1, duel.Target.Kills);
    }

    [Fact]
    public void LagCompensation_HitsWhereTheShooterSawTheTarget()
    {
        // The target walks up out of the line of fire. The shooter, seeing the
        // past, fires at where the target was 6 ticks (200 ms) ago: still in line.
        var duel = new Duel();
        duel.Wait(2);
        for (int i = 0; i < 6; i++)
            duel.Tick(targetKeys: InputFlags.Up);
        Assert.True(duel.Target.Position.Y > 0.9f, "target moved out of line");

        duel.Tick(fire: true, targetKeys: InputFlags.Up, viewTick: duel.World.Tick - 6);

        Assert.Equal(duel.Target.Id, Assert.Single(duel.World.TakeShots()).HitPlayerId);
    }

    [Fact]
    public void WithoutLagCompensation_TheSameShotMisses()
    {
        var duel = new Duel();
        duel.World.LagCompensation = false;
        duel.Wait(2);
        for (int i = 0; i < 6; i++)
            duel.Tick(targetKeys: InputFlags.Up);

        duel.Tick(fire: true, targetKeys: InputFlags.Up, viewTick: duel.World.Tick - 6);

        Assert.Equal(0, Assert.Single(duel.World.TakeShots()).HitPlayerId);
    }

    [Fact]
    public void ClaimingToSeeTheDistantPast_IsCappedAtHalfASecond()
    {
        // The target stood in line long ago, then left. A cheater claims to
        // have seen that moment; the server won't rewind that far.
        var duel = new Duel();
        duel.Wait(2);
        for (int i = 0; i < 30; i++)
            duel.Tick(targetKeys: InputFlags.Up);

        duel.Tick(fire: true, viewTick: 2);

        Assert.Equal(0, Assert.Single(duel.World.TakeShots()).HitPlayerId);
    }

    [Theory]
    [InlineData(3.0, false)] // Target centre at y = 0.50: the shot passes just over it.
    [InlineData(2.5, true)]  // Halfway to the next tick, y = 0.58: now it clips the top.
    public void ShotsBetweenTicks_UseTheBlendedPosition(double ticksAgo, bool hits)
    {
        // Clients draw other players blended between updates, so the server
        // must rewind to the same blend, not just the nearest whole tick.
        var duel = new Duel();
        duel.Wait(2);
        for (int i = 0; i < 6; i++)
            duel.Tick(targetKeys: InputFlags.Up); // 1/6 of a unit per tick.

        var aimPoint = new Vector2(6f, 1.05f); // Just over the top of the target at y = 0.5.
        duel.Tick(fire: true, viewTick: duel.World.Tick - ticksAgo, aim: Vector2.Normalize(aimPoint - duel.Shooter.Position));

        int hit = Assert.Single(duel.World.TakeShots()).HitPlayerId;
        Assert.Equal(hits ? duel.Target.Id : 0, hit);
    }
}
