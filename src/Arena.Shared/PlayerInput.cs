using System;
using System.Numerics;

namespace Arena.Shared
{
    /// <summary>
    /// Everything a player decided during one tick: keys held and, when firing,
    /// where they aimed and which moment of the game they were looking at.
    /// </summary>
    public readonly struct PlayerInput : IEquatable<PlayerInput>
    {
        /// <summary>View times are sent in 1/256ths of a tick.</summary>
        public const int ViewTimeScale = 256;

        public PlayerInput(InputFlags keys, ushort aim = 0, uint viewTime = 0)
        {
            Keys = keys;
            Aim = aim;
            ViewTime = viewTime;
        }

        public InputFlags Keys { get; }

        /// <summary>Aim angle: 0 is +X (right), counting counter-clockwise; 65536 steps per full turn.</summary>
        public ushort Aim { get; }

        /// <summary>
        /// The server tick the player was seeing when they fired, in 1/256ths of
        /// a tick. Other players are drawn about 100 ms in the past, so the server
        /// rewinds to this moment to check what the shot hit.
        /// </summary>
        public uint ViewTime { get; }

        public bool Fire => (Keys & InputFlags.Fire) != 0;

        /// <summary><see cref="ViewTime"/> in ticks, with a fraction.</summary>
        public double ViewTick => ViewTime / (double)ViewTimeScale;

        /// <summary>A direction of length 1.</summary>
        public Vector2 AimDirection
        {
            get
            {
                double angle = Aim * (2 * Math.PI / 65536.0);
                return new Vector2((float)Math.Cos(angle), (float)Math.Sin(angle));
            }
        }

        public static PlayerInput Firing(InputFlags keys, Vector2 aimDirection, double viewTick) =>
            new PlayerInput(keys | InputFlags.Fire, AimFromDirection(aimDirection), ToViewTime(viewTick));

        /// <summary>Turns a direction into the compact aim angle. A zero direction aims right.</summary>
        public static ushort AimFromDirection(Vector2 direction)
        {
            if (direction == Vector2.Zero || float.IsNaN(direction.X) || float.IsNaN(direction.Y))
                return 0;

            double turns = Math.Atan2(direction.Y, direction.X) / (2 * Math.PI);
            if (turns < 0) turns += 1;
            return (ushort)((int)Math.Round(turns * 65536.0) & 0xFFFF);
        }

        public static uint ToViewTime(double tick)
        {
            if (double.IsNaN(tick) || tick <= 0) return 0;
            double scaled = tick * ViewTimeScale;
            return scaled >= uint.MaxValue ? uint.MaxValue : (uint)Math.Round(scaled);
        }

        public bool Equals(PlayerInput other) => Keys == other.Keys && Aim == other.Aim && ViewTime == other.ViewTime;
        public override bool Equals(object? obj) => obj is PlayerInput other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(Keys, Aim, ViewTime);
        public override string ToString() => Fire ? $"{Keys} aim {Aim} view {ViewTick:F2}" : Keys.ToString();
    }
}
