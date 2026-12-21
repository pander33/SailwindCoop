#if EMBEDDED_OWNER_UNITY_QA
using System;

namespace SailwindCoop.Runtime
{
    internal sealed partial class EmbeddedQaSupervisorObservationSource
    {
        // Requires the normal owner-only planning prerequisite and exact held
        // A route/slot on every read. No game adapter/pipe caller is installed.
        internal static bool TryOpenOnOwner(CoopBehaviour owner, EmbeddedQaObservationContext expected,
            out EmbeddedQaSupervisorObservationSource source)
        {
            source = null;
            if (owner == null || expected.Role != EmbeddedQaObservationRole.OwnerA ||
                !owner.TryReadPrivateQaGuestPlanningOwner(out var initial) ||
                !TryDescribe(initial.Pair, initial.Pin.Slot, initial.Pin.PlayerId, initial.Pin.PublicKey, expected,
                    out var snapshot)) return false;

            bool Current() => owner != null && owner.TryReadPrivateQaGuestPlanningOwner(out var live) && initial.Matches(live);
            return TryOpen(snapshot, Current, out source);
        }

        // Reuse the reviewed B ordinary-cache source; a cold profile inspection
        // or bytes received from the supervisor cannot substitute for it.
        internal static bool TryOpenOnGuest(EmbeddedQaGuestObservationSource guest, EmbeddedQaObservationContext expected,
            out EmbeddedQaSupervisorObservationSource source)
        {
            source = null;
            if (guest == null || expected.Role != EmbeddedQaObservationRole.GuestB || !guest.TryRead(out var initial) ||
                !TryDescribe(initial.Stage, initial.Slot, initial.PlayerId, initial.PublicKey, expected, out var snapshot))
                return false;

            bool Current() => guest.TryRead(out var live) && ReferenceEquals(initial, live);
            return TryOpen(snapshot, Current, out source);
        }

        private static bool TryDescribe(EmbeddedUnityQaStagePin stage, int slot, Guid player, string key,
            EmbeddedQaObservationContext expected, out EmbeddedQaPublicObservation observation)
        {
            observation = default;
            return stage != null && Guid.TryParseExact(stage.Run, "N", out var run) &&
                EmbeddedQaObservationContext.TryCreate(expected.Role, run, stage.ManifestSha256, slot, out var local) &&
                local.Matches(expected) && EmbeddedQaPublicObservation.TryCreate(local, player, key, out observation);
        }

        private static bool TryOpen(EmbeddedQaPublicObservation snapshot, Func<bool> current,
            out EmbeddedQaSupervisorObservationSource source)
        {
            source = null;
            var check = new EmbeddedQaSupervisorObservationSource(snapshot, current);
            if (!check.TryRead(snapshot.Context, out _)) { check.Dispose(); return false; }
            source = check;
            return true;
        }
    }
}
#endif
