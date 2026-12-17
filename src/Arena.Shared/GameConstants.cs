namespace Arena.Shared
{
    /// <summary>Rules both the server and client must agree on.</summary>
    public static class GameConstants
    {
        /// <summary>Server simulation steps per second.</summary>
        public const int TickRate = 30;

        /// <summary>Seconds of game time in one tick.</summary>
        public const float TickDelta = 1f / TickRate;

        /// <summary>Player speed in world units per second.</summary>
        public const float MoveSpeed = 5f;

        /// <summary>The arena spans -HalfWidth..HalfWidth on X.</summary>
        public const float ArenaHalfWidth = 10f;

        /// <summary>The arena spans -HalfHeight..HalfHeight on Y.</summary>
        public const float ArenaHalfHeight = 6f;

        /// <summary>Players are circles of this radius.</summary>
        public const float PlayerRadius = 0.5f;

        /// <summary>Step 1 supports a small lobby; raise later and measure.</summary>
        public const int MaxPlayers = 4;
    }
}
