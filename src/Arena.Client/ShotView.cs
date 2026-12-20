using System.Numerics;

namespace Arena.Client
{
    /// <summary>A shot to draw as a line from <see cref="From"/> to <see cref="To"/>.</summary>
    public readonly struct ShotView
    {
        public ShotView(int shooterId, Vector2 from, Vector2 to, int hitPlayerId, bool isOwn)
        {
            ShooterId = shooterId;
            From = from;
            To = to;
            HitPlayerId = hitPlayerId;
            IsOwn = isOwn;
        }

        public int ShooterId { get; }
        public Vector2 From { get; }
        public Vector2 To { get; }

        /// <summary>
        /// Who it hit, or 0. For our own shots this is our prediction; the
        /// server's verdict arrives later as <see cref="ArenaClient.HitConfirmed"/>.
        /// </summary>
        public int HitPlayerId { get; }

        /// <summary>True for our own shots, drawn the moment we fired.</summary>
        public bool IsOwn { get; }
    }
}
