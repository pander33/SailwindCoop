using System;
using HarmonyLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class ShipyardSync
    {
        private static readonly System.Reflection.MethodInfo ReadNativePaidColors = BoatColorsType == null
            ? null : AccessTools.DeclaredMethod(BoatColorsType, "GetCurrentColors", Type.EmptyTypes);

        private bool LocatePaidBody(PaidVesselProofWire.Offer offer, Transform boat, Rigidbody body,
            out Hull hull, out Component colors, out BoatDamage damage)
        {
            hull = null; colors = null; damage = null;
            if (offer?.Valid != true || boat == null || body == null || !body.isKinematic ||
                !boat.gameObject.activeInHierarchy || BoatSync.FindBody(boat) != body ||
                ShipyardExpansionRig.Present || ReadNativePaidColors == null || LoadBoatColors == null ||
                !GameState.playing || GameState.currentlyLoading || GameState.loadingScenes > 0) return false;
            var lease = offer.Cut.Lease;
            if (BoatLocator.FindByIndex(lease.Boat) != boat ||
                BoatGenerationBook.Session.Compare(lease.Boat, lease.Generation) != GenerationOrder.Current) return false;
            hull = Bind(lease.Boat);
            if (hull == null || hull.Boat != boat || hull.Custom == null || hull.Editing || hull.Editor != null ||
                hull.ReadyFrame > Time.frameCount) return false;
            colors = hull.Custom.GetComponent(BoatColorsType);
            damage = hull.Custom.GetComponent<BoatDamage>();
            var snapshotDamage = boat.GetComponentInParent<BoatDamage>() ?? boat.GetComponentInChildren<BoatDamage>(true);
            return colors != null && damage != null && damage == snapshotDamage;
        }

        internal static bool TryApplyStagedPaidBody(PaidVesselProofWire.Offer offer, Transform boat, Rigidbody body,
            out PaidVesselProofWire.Body installed)
        {
            installed = null;
            var sync = Instance;
            try
            {
                if (sync == null || !sync.LocatePaidBody(offer, boat, body, out var hull, out _, out var damage)) return false;
                using (InteractionContext.Begin(InteractionSource.RemoteApply))
                {
                    // Same native LoadColors as committed shipyard paint; never
                    // call the local purchase or a stale receipt's repair flag.
                    ApplyColors(hull, offer.Canonical.CopyColors());
                    damage.hullDamage = offer.Canonical.Damage;
                    damage.waterLevel = offer.Canonical.Water;
                    if (!TryReadStagedPaidBody(offer, boat, body, out installed)) return false;
                    // A provisional candidate is still remote to the water tick.
                    // Preserve the actual readback until Motion+Details; zero
                    // is only the post-repair value of a dry canonical vessel.
                    BoatDamageSync.Instance?.ResetRemoteWaterLevel(hull.Id, installed.Water);
                    hull.Committed = sync.Capture(hull);
                }
                return true;
            }
            catch (Exception e) { Report("staged paid native materialization", e); return false; }
        }

        internal static bool TryReadStagedPaidBody(PaidVesselProofWire.Offer offer, Transform boat, Rigidbody body,
            out PaidVesselProofWire.Body installed)
        {
            installed = null;
            var sync = Instance;
            try
            {
                if (sync == null || !sync.LocatePaidBody(offer, boat, body, out _, out var colors, out var damage)) return false;
                var native = ReadNativePaidColors.Invoke(colors, null) as int[];
                if (!offer.Canonical.Matches(native, damage.hullDamage, damage.waterLevel)) return false;
                installed = new PaidVesselProofWire.Body(native, damage.hullDamage, damage.waterLevel);
                return true;
            }
            catch (Exception e) { Report("staged paid native readback", e); return false; }
        }
    }
}
