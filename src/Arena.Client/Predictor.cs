using System;
using System.Collections.Generic;
using System.Numerics;
using Arena.Shared;

namespace Arena.Client
{
    /// <summary>
    /// Client-side prediction for the local player. Instead of waiting a full
    /// round trip for the server to say where we are, the client runs the same
    /// movement code itself the moment a key is pressed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every input sent is remembered until the server confirms it. When a
    /// world update arrives, it says where the server has us and the newest
    /// input it applied. That position is the truth, but it's a round trip
    /// old, so the inputs the server hasn't applied yet are replayed on top of
    /// it (reconciliation). If the server agreed with our guess, the result is
    /// exactly where we already were and nothing visibly happens.
    /// </para>
    /// <para>
    /// When it disagrees (an input was lost, or another rule we can't predict
    /// moved us), the difference is not shown as a jump: it's kept as an
    /// offset that fades away over about a tenth of a second.
    /// </para>
    /// </remarks>
    public sealed class Predictor
    {
        /// <summary>Unconfirmed inputs kept (about 4 seconds). Beyond this the oldest are forgotten.</summary>
        public const int MaxPendingInputs = 128;

        /// <summary>Corrections bigger than this snap straight to the server's position.</summary>
        public const float SnapDistance = 2f;

        /// <summary>Time for a correction to fade to about 37% of its size.</summary>
        public const float CorrectionFadeSeconds = 0.1f;

        /// <summary>Corrections smaller than this are float rounding, not real disagreement.</summary>
        public const float CorrectionThreshold = 0.001f;

        private readonly List<(uint Sequence, InputFlags Input)> _pending = new List<(uint, InputFlags)>();
        private Vector2 _previous;
        private Vector2 _current;
        private Vector2 _correctionOffset;

        /// <summary>False until the first server position arrives.</summary>
        public bool HasPosition { get; private set; }

        /// <summary>
        /// True while our player can't move (dead), so inputs, and replays of
        /// them, leave the position alone, as on the server.
        /// </summary>
        public bool Frozen { get; set; }

        /// <summary>Where we predict we are after the newest input.</summary>
        public Vector2 Position => _current;

        /// <summary>Inputs sent but not yet confirmed by the server.</summary>
        public int PendingInputs => _pending.Count;

        /// <summary>The not-yet-faded part of past corrections, added to the drawn position.</summary>
        public Vector2 CorrectionOffset => _correctionOffset;

        /// <summary>How many server updates disagreed with the prediction.</summary>
        public long Corrections { get; private set; }

        /// <summary>The largest disagreement seen, in units.</summary>
        public float LargestCorrection { get; private set; }

        /// <summary>The disagreement from the newest update, in units (usually 0).</summary>
        public float LastCorrection { get; private set; }

        /// <summary>Starts predicting from a position the server gave.</summary>
        public void Reset(Vector2 serverPosition)
        {
            _pending.Clear();
            _previous = _current = serverPosition;
            _correctionOffset = Vector2.Zero;
            HasPosition = true;
        }

        /// <summary>Forgets everything, for example after a disconnect.</summary>
        public void Clear()
        {
            _pending.Clear();
            _previous = _current = _correctionOffset = Vector2.Zero;
            HasPosition = false;
            Frozen = false;
            LastCorrection = 0f;
        }

        /// <summary>Applies one tick of input right away, as the server will once it arrives.</summary>
        public void ApplyInput(uint sequence, InputFlags input)
        {
            if (!HasPosition)
                return;

            _pending.Add((sequence, input));
            if (_pending.Count > MaxPendingInputs)
                _pending.RemoveAt(0);

            _previous = _current;
            _current = Move(_current, input);
        }

        /// <summary>
        /// Takes the server's position, which includes every input up to
        /// <paramref name="lastAppliedSequence"/>, and replays the rest on top.
        /// </summary>
        /// <param name="expectedJump">
        /// True when the game itself moved us in a way we couldn't predict (we
        /// died or respawned): take the server's position at once, and don't
        /// count it as a prediction error.
        /// </param>
        public void Reconcile(Vector2 serverPosition, uint lastAppliedSequence, bool expectedJump = false)
        {
            if (!HasPosition)
            {
                Reset(serverPosition);
                return;
            }

            // The server has these now; their effect is in its position.
            int confirmed = 0;
            while (confirmed < _pending.Count && _pending[confirmed].Sequence <= lastAppliedSequence)
                confirmed++;
            _pending.RemoveRange(0, confirmed);

            Vector2 replayed = serverPosition;
            foreach (var (_, input) in _pending)
                replayed = Move(replayed, input);

            Vector2 error = _current - replayed;
            if (expectedJump)
            {
                _previous = _current = replayed;
                _correctionOffset = Vector2.Zero;
                LastCorrection = 0f;
                return;
            }

            LastCorrection = error.Length();
            if (LastCorrection <= CorrectionThreshold)
            {
                // Agreed (to float rounding). Keep our value so nothing moves at all.
                LastCorrection = 0f;
                return;
            }

            Corrections++;
            LargestCorrection = Math.Max(LargestCorrection, LastCorrection);

            // Move the prediction to the corrected place, but keep the drawn
            // position where it was for now; the offset fades out in Advance.
            _previous -= error;
            _current = replayed;
            _correctionOffset += error;

            if (_correctionOffset.Length() > SnapDistance)
                _correctionOffset = Vector2.Zero;
        }

        private Vector2 Move(Vector2 position, InputFlags input) =>
            Frozen ? position : Movement.Step(position, input, GameConstants.TickDelta);

        /// <summary>Fades out any correction. Call once per frame.</summary>
        public void Advance(float deltaSeconds)
        {
            if (deltaSeconds <= 0f || _correctionOffset == Vector2.Zero)
                return;

            _correctionOffset *= (float)Math.Exp(-deltaSeconds / CorrectionFadeSeconds);
            if (_correctionOffset.Length() < CorrectionThreshold)
                _correctionOffset = Vector2.Zero;
        }

        /// <summary>
        /// Where to draw the local player. Prediction moves in whole ticks, 30
        /// times a second, so this blends between the last two ticks:
        /// <paramref name="tickFraction"/> is how far we are towards the next one (0 to 1).
        /// </summary>
        public Vector2 DrawPosition(float tickFraction)
        {
            float t = Math.Clamp(tickFraction, 0f, 1f);
            return Vector2.Lerp(_previous, _current, t) + _correctionOffset;
        }
    }
}
