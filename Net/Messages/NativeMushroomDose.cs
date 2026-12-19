using System;
using System.IO;

namespace SailwindCoop.Net
{
    // One finite native green/black queue; both vanilla meters drain the same slice.
    internal readonly struct NativeMushroomDose
    {
        internal const float MaxQueued = 4096f;
        internal const long RecoveryGraceMs = 30_000L;
        internal const int ProgressBytes = sizeof(ulong) + sizeof(float);
        internal readonly ulong Operation;
        internal readonly long RecoverUntilUtcMs;
        internal readonly float Remaining;

        internal NativeMushroomDose(ulong operation, long recoverUntilUtcMs, float remaining)
        { Operation = operation; RecoverUntilUtcMs = recoverUntilUtcMs; Remaining = remaining; }

        internal bool IsActive => Operation != 0 && RecoverUntilUtcMs >= 0 && Remaining > 0 && Remaining <= MaxQueued;
        internal bool HasBeenObserved => RecoverUntilUtcMs > 0;
        internal NativeMushroomDose RecoverAt(long utcMs) =>
            IsActive && utcMs > 0 && (!HasBeenObserved || utcMs < RecoverUntilUtcMs) ? this : default;

        internal bool Accepts(ulong operation, float remaining) =>
            IsActive && Operation == operation && remaining >= 0 && remaining <= Remaining;

        internal bool TryProgress(ulong operation, float remaining, long observedUtcMs, out NativeMushroomDose next)
        {
            next = default;
            if (observedUtcMs <= 0 || !Accepts(operation, remaining)) return false;
            if (remaining > 0)
            {
                long deadline = HasBeenObserved
                    ? RecoverUntilUtcMs
                    : RecoveryDeadline(observedUtcMs, Remaining);
                next = new NativeMushroomDose(Operation, deadline, remaining);
            }
            return true;
        }

        private static long RecoveryDeadline(long utcMs, float remaining) =>
            checked(utcMs + RecoveryGraceMs + (long)Math.Ceiling(remaining * 100d));

        internal static bool ValidProgress(ulong operation, float remaining) =>
            remaining >= 0f && remaining <= MaxQueued && (operation != 0 || remaining == 0f);

        internal static NativeMushroomDose Schedule(NativeMushroomDose previous, ulong operation, long utcMs, float dose,
            bool legacyExpireAtCommit = false)
        {
            float total = previous.Remaining + dose;
            if (operation == 0 || utcMs <= 0 || !(dose > 0 && dose <= 69f && total <= MaxQueued))
                throw new InvalidDataException("Invalid mushroom dose.");
            // A newly committed dose may not have reached Unity yet. Only an authenticated
            // observation of this ID starts the recovery window; another rejoin never does.
            long deadline = legacyExpireAtCommit ? Math.Max(RecoveryDeadline(utcMs, total), previous.RecoverUntilUtcMs) : 0L;
            return new NativeMushroomDose(operation, deadline, total);
        }

        internal void Write(BinaryWriter writer)
        { writer.Write(Operation); writer.Write(RecoverUntilUtcMs); writer.Write(Remaining); }

        internal static NativeMushroomDose Read(BinaryReader reader)
        {
            var dose = new NativeMushroomDose(reader.ReadUInt64(), reader.ReadInt64(), reader.ReadSingle());
            if (!dose.IsActive) throw new InvalidDataException("Invalid private mushroom dose.");
            return dose;
        }
    }

    // One staged sample every 1.25 unscaled seconds, with a final zero. Any
    // normal or forced character send on the same lane also moves the deadline.
    internal struct NativeMushroomSampleCadence
    {
        private const float Interval = 1.25f;
        private float _nextAttempt, _lastRemaining;
        private ulong _lastOperation;

        internal bool TryPlan(ulong operation, float remaining, float now)
        {
            if (operation == 0 || !NativeMushroomDose.ValidProgress(operation, remaining) || now < _nextAttempt ||
                operation == _lastOperation && remaining >= _lastRemaining) return false;
            _nextAttempt = now + Interval; // A scene or send failure is also bounded.
            return true;
        }

        // A reliable packet queued just before Disconnect may never be sent.
        // For the terminal snapshot only, repeat the exact observed completion.
        // A newer active dose has its own stamp and must never carry this one.
        internal void StampDepartureCompletion(PlayerCharacterStateMsg state, ulong activeOperation)
        {
            if (activeOperation != 0 || _lastOperation == 0 || _lastRemaining != 0f) return;
            state.MushroomOperation = _lastOperation;
            state.MushroomRemaining = 0f;
        }

        internal void Sent(ulong operation, float remaining, float now)
        {
            _nextAttempt = now + Interval;
            if (operation == 0) return; // Normal traffic must not forget a sent completion.
            _lastOperation = operation;
            _lastRemaining = remaining;
        }
    }
}
