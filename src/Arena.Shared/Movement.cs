using System;
using System.Numerics;

namespace Arena.Shared
{
    /// <summary>
    /// Movement rules. This is a pure function of (position, input, time):
    /// no randomness and no hidden state, so the client can later run the
    /// exact same code to predict its own movement (step 2).
    /// </summary>
    public static class Movement
    {
        /// <summary>Turns held keys into a direction of length 0 or 1.</summary>
        public static Vector2 Direction(InputFlags input)
        {
            float x = 0f;
            float y = 0f;

            if ((input & InputFlags.Right) != 0) x += 1f;
            if ((input & InputFlags.Left) != 0) x -= 1f;
            if ((input & InputFlags.Up) != 0) y += 1f;
            if ((input & InputFlags.Down) != 0) y -= 1f;

            var direction = new Vector2(x, y);

            // Without this, holding two keys would move ~41% faster.
            return direction == Vector2.Zero ? Vector2.Zero : Vector2.Normalize(direction);
        }

        /// <summary>Moves a player for one step and keeps them inside the arena.</summary>
        public static Vector2 Step(Vector2 position, InputFlags input, float deltaSeconds)
        {
            if (deltaSeconds <= 0f || float.IsNaN(deltaSeconds) || float.IsInfinity(deltaSeconds))
                return ClampToArena(position);

            Vector2 next = position + Direction(input) * (GameConstants.MoveSpeed * deltaSeconds);
            return ClampToArena(next);
        }

        /// <summary>Keeps a player's whole circle inside the arena walls.</summary>
        public static Vector2 ClampToArena(Vector2 position)
        {
            const float maxX = GameConstants.ArenaHalfWidth - GameConstants.PlayerRadius;
            const float maxY = GameConstants.ArenaHalfHeight - GameConstants.PlayerRadius;

            float x = float.IsNaN(position.X) ? 0f : Math.Clamp(position.X, -maxX, maxX);
            float y = float.IsNaN(position.Y) ? 0f : Math.Clamp(position.Y, -maxY, maxY);
            return new Vector2(x, y);
        }
    }
}
