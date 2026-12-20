using System;

namespace Arena.Shared
{
    /// <summary>
    /// The keys a player is holding. Clients send this, never a position,
    /// so the server stays in charge of where everyone is.
    /// Stored as one byte to keep network messages small.
    /// </summary>
    [Flags]
    public enum InputFlags : byte
    {
        None = 0,
        Up = 1 << 0,
        Down = 1 << 1,
        Left = 1 << 2,
        Right = 1 << 3,

        /// <summary>Fire button held. Shots go out as fast as the cooldown allows.</summary>
        Fire = 1 << 4,
    }
}
