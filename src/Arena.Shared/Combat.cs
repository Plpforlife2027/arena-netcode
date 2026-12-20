using System;
using System.Numerics;

namespace Arena.Shared
{
    /// <summary>Combat rules, shared so the client can draw its own shots without waiting.</summary>
    public static class Combat
    {
        public const int MaxHealth = 100;

        /// <summary>Four hits kill.</summary>
        public const int ShotDamage = 25;

        /// <summary>Inputs (ticks) between shots: 8 ticks is about 0.27 s, so 3.75 shots a second.</summary>
        public const int FireCooldownTicks = 8;

        /// <summary>Shots are instant lines this long, enough to cross the arena diagonally.</summary>
        public const float ShotRange = 25f;

        /// <summary>Ticks a killed player waits before coming back (2 seconds).</summary>
        public const int RespawnTicks = GameConstants.TickRate * 2;

        /// <summary>
        /// Furthest back the server will rewind to check a shot (500 ms). Players
        /// with worse connections have to lead their targets a little; without a
        /// limit, a cheater could claim to have fired at where someone was long ago.
        /// </summary>
        public const int MaxRewindTicks = 15;

        /// <summary>
        /// Where a straight shot from <paramref name="origin"/> along
        /// <paramref name="direction"/> (length 1) first touches a circle, as a
        /// distance along the shot; or null if it misses or is out of range.
        /// A shot starting inside the circle hits at distance 0.
        /// </summary>
        public static float? HitDistance(Vector2 origin, Vector2 direction, Vector2 center, float radius, float range = ShotRange)
        {
            Vector2 toCenter = center - origin;
            float radiusSquared = radius * radius;
            if (toCenter.LengthSquared() <= radiusSquared)
                return 0f;

            // Closest approach of the line to the circle's center.
            float along = Vector2.Dot(toCenter, direction);
            if (along < 0f)
                return null; // Behind the shooter.

            float missSquared = toCenter.LengthSquared() - along * along;
            if (missSquared > radiusSquared)
                return null;

            float distance = along - (float)Math.Sqrt(radiusSquared - missSquared);
            return distance <= range ? distance : (float?)null;
        }
    }
}
