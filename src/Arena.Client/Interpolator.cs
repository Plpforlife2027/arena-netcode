using System;
using System.Collections.Generic;
using System.Numerics;
using Arena.Shared;
using Arena.Shared.Protocol;

namespace Arena.Client
{
    /// <summary>
    /// Smooths movement between server updates.
    ///
    /// The server sends positions 30 times a second, but the screen draws 60+
    /// times a second, so drawing the newest position makes players jump.
    /// Instead we draw slightly in the past (100 ms by default), where we
    /// already have an update before and after that moment, and blend
    /// between them. Late or lost packets are hidden by that small buffer.
    ///
    /// This class does no networking and reads no clock: the caller passes
    /// elapsed time, so it can be tested exactly.
    /// </summary>
    public sealed class Interpolator
    {
        /// <summary>If the playback clock is off by more than this many ticks, jump instead of drifting.</summary>
        public const double SnapThresholdTicks = 10;

        /// <summary>Most the playback clock speeds up or slows down to catch up (10%).</summary>
        public const double MaxRateAdjust = 0.10;

        private const int MaxSnapshots = 32;

        private readonly List<Snapshot> _snapshots = new List<Snapshot>();
        private readonly double _delayTicks;
        private bool _started;

        public Interpolator(float delaySeconds = 0.1f, int tickRate = GameConstants.TickRate)
        {
            if (delaySeconds < 0f) throw new ArgumentOutOfRangeException(nameof(delaySeconds));
            if (tickRate <= 0) throw new ArgumentOutOfRangeException(nameof(tickRate));
            _delayTicks = delaySeconds * tickRate;
            TickRate = tickRate;
        }

        public int TickRate { get; }

        /// <summary>The server tick currently being drawn. Has a fraction: 12.5 is halfway between ticks 12 and 13.</summary>
        public double RenderTick { get; private set; }

        /// <summary>Newest tick received.</summary>
        public uint LatestTick => _snapshots.Count == 0 ? 0 : _snapshots[_snapshots.Count - 1].Tick;

        /// <summary>How far ahead of what's drawn our newest update is. Near the delay means healthy; near 0 means starving.</summary>
        public double BufferedTicks => _snapshots.Count == 0 ? 0 : LatestTick - RenderTick;

        /// <summary>Frames where we ran out of updates and had to hold the newest position.</summary>
        public long StarvedFrames { get; private set; }

        /// <summary>Stores an update. Ones older than or equal to what we have are ignored.</summary>
        public void Add(uint tick, IReadOnlyList<PlayerState> players)
        {
            if (_snapshots.Count > 0 && tick <= LatestTick)
                return;

            var positions = new Dictionary<int, Vector2>(players.Count);
            foreach (var p in players)
                positions[p.Id] = p.Position;

            _snapshots.Add(new Snapshot(tick, positions));
            if (_snapshots.Count > MaxSnapshots)
                _snapshots.RemoveAt(0);

            if (!_started)
            {
                _started = true;
                RenderTick = tick - _delayTicks;
            }
        }

        /// <summary>
        /// Moves the playback clock forward. It runs at real speed, nudged
        /// slightly faster or slower to stay <c>delay</c> behind the newest
        /// update, and jumps if it gets far off (first update, long freeze).
        /// </summary>
        public void Advance(float deltaSeconds)
        {
            if (!_started || deltaSeconds <= 0f || float.IsNaN(deltaSeconds) || float.IsInfinity(deltaSeconds))
                return;

            double target = LatestTick - _delayTicks;
            double error = target - RenderTick;

            if (Math.Abs(error) > SnapThresholdTicks)
            {
                RenderTick = target;
                return;
            }

            // Proportional catch-up: a tick behind means run 10% fast, a tick ahead 10% slow.
            double rate = 1.0 + Math.Max(-MaxRateAdjust, Math.Min(MaxRateAdjust, error * MaxRateAdjust));
            RenderTick += deltaSeconds * TickRate * rate;

            // Never draw past the newest update: we'd have nothing to blend toward.
            if (RenderTick > LatestTick)
            {
                RenderTick = LatestTick;
                StarvedFrames++;
            }

            DropSnapshotsNoLongerNeeded();
        }

        /// <summary>Fills <paramref name="output"/> with every player's position at <see cref="RenderTick"/>.</summary>
        public void Sample(Dictionary<int, Vector2> output)
        {
            output.Clear();
            if (_snapshots.Count == 0)
                return;

            int i = IndexAtOrBefore(RenderTick);
            if (i < 0)
            {
                CopyAll(_snapshots[0], output); // Before everything we have: show the oldest.
                return;
            }

            if (i == _snapshots.Count - 1)
            {
                CopyAll(_snapshots[i], output); // At the newest: nothing to blend toward.
                return;
            }

            var from = _snapshots[i];
            var to = _snapshots[i + 1];
            float t = (float)((RenderTick - from.Tick) / (to.Tick - from.Tick));

            foreach (var pair in to.Positions)
            {
                // A player who only exists in the next update just joined: show them where they appear.
                output[pair.Key] = from.Positions.TryGetValue(pair.Key, out var start)
                    ? Vector2.Lerp(start, pair.Value, t)
                    : pair.Value;
            }

            // Players missing from the next update have left by then; drop them.
        }

        public void Clear()
        {
            _snapshots.Clear();
            _started = false;
            RenderTick = 0;
        }

        private int IndexAtOrBefore(double tick)
        {
            for (int i = _snapshots.Count - 1; i >= 0; i--)
            {
                if (_snapshots[i].Tick <= tick)
                    return i;
            }

            return -1;
        }

        private void DropSnapshotsNoLongerNeeded()
        {
            // Keep the one at or before RenderTick (we blend from it); older ones are done.
            int keepFrom = IndexAtOrBefore(RenderTick);
            if (keepFrom > 0)
                _snapshots.RemoveRange(0, keepFrom);
        }

        private static void CopyAll(Snapshot snapshot, Dictionary<int, Vector2> output)
        {
            foreach (var pair in snapshot.Positions)
                output[pair.Key] = pair.Value;
        }

        private readonly struct Snapshot
        {
            public Snapshot(uint tick, Dictionary<int, Vector2> positions)
            {
                Tick = tick;
                Positions = positions;
            }

            public uint Tick { get; }
            public Dictionary<int, Vector2> Positions { get; }
        }
    }
}
