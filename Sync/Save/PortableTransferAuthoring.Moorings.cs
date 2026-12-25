using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static partial class PortableTransferAuthoring
    {
        private readonly struct DockWitness
        {
            internal readonly int Slot, RegisteredSlot, Hash;
            internal readonly Vector3 RealPosition;
            internal DockWitness(int slot, int registeredSlot, int hash, Vector3 real)
            { Slot = slot; RegisteredSlot = registeredSlot; Hash = hash; RealPosition = real; }
        }

        // This chooses the rope encoding only. It never authorizes a save or a scene.
        private static NativeMooringLayout ExportMooringLayout(Guid loadedModule, Guid verifiedModule,
            bool soloCopyVerified, NativeMooringLayout layout)
        {
            if (VerifiedNativeCopyBuild != null && loadedModule == VerifiedNativeCopyBuild.ModuleId)
                return NativeMooringLayout.Legacy;
            return soloCopyVerified && layout == NativeMooringLayout.SavedLength &&
                loadedModule != Guid.Empty && loadedModule == verifiedModule
                ? layout : NativeMooringLayout.Unsupported;
        }

        private static IEnumerable<DockWitness> ObserveNativeDocks(GPButtonDockMooring[] docks)
        {
            if (docks == null || !CoordSpace.Ready || CoordSpace.ShiftingThisFrame) yield break;
            for (int i = 0; i < docks.Length; i++)
            {
                var dock = docks[i];
                if (dock == null) continue;
                Vector3 real = CoordSpace.LocalToReal(dock.transform.position);
                yield return new DockWitness(i, dock.mooringIndex, BubbleClientController.ComputeStableDockHash(dock.name, real), real);
            }
        }

        private static bool ProjectSceneDockRope(SaveContainer save, VesselRecord ship, int hullScene, int ropeScene, MooringLinkDto link)
        {
            var layout = ExportMooringLayout(typeof(SaveContainer).Module.ModuleVersionId,
                NativeSailwindBuild.VerifiedModuleId, NativeSailwindBuild.SoloCopyVerified,
                NativeSailwindBuild.MooringLayout);
            int candidate = layout == NativeMooringLayout.SavedLength ? MooringSync.NativeSaveSlot(link) : 0;
            return ProjectDockRope(save, ship, hullScene, ropeScene, link, layout, candidate,
                candidate > 0 && Moorings.instance != null ? ObserveNativeDocks(Moorings.instance.moorings) : null);
        }

        private static bool ProjectDockRope(SaveContainer save, VesselRecord ship, int hullScene, int ropeScene,
            MooringLinkDto link, NativeMooringLayout layout, int candidate, IEnumerable<DockWitness> docks)
        {
            // -1 may be carried by a historical handoff, but it never identifies a native dock.
            if (link == null || !link.IsActive || link.IsVesselTarget || link.TargetDockId == -1) return false;
            if (layout == NativeMooringLayout.Legacy)
            {
                // Older clients could not import a hash below -1. Do not silently add an unverified
                // legacy case just because a signed modern handoff can now be read.
                return link.TargetDockId >= 0 && ClientBootstrapSynthesizer.TryAddVanillaBoatAttachment(save, ship,
                    hullScene, ropeScene, link.TargetRealPos, Quaternion.identity, false);
            }
            float encodedSlot = candidate;
            if (layout != NativeMooringLayout.SavedLength || docks == null || candidate <= 0 ||
                !VanillaSaveImporter.IsStockMooringScene(hullScene, link.MooringIndex, ropeScene) ||
                (double)encodedSlot != candidate || !VanillaSaveImporter.HasSavedMooringLength(candidate, link.SpringLength) ||
                link.TargetRealPos.Equals(Vector3.zero)) return false;

            // NativeSaveSlot supplies the usual slot. A detached file has no live handover
            // to repair an absent or ambiguous bollard: certify the same single occurrence.
            // A transfer with no stable hash needs one exact world position, never a nearest dock.
            bool found = false;
            foreach (var dock in docks)
            {
                bool matches = link.TargetDockId == 0 ? dock.RealPosition.Equals(link.TargetRealPos)
                    : dock.Hash == link.TargetDockId && (dock.RealPosition - link.TargetRealPos).sqrMagnitude <= 0.04f;
                if (!matches) continue;
                if (found || dock.Slot != candidate || dock.RegisteredSlot != candidate) return false;
                found = true;
            }
            return found && ClientBootstrapSynthesizer.TryAddVanillaBoatAttachment(save, ship, hullScene, ropeScene,
                link.TargetRealPos, Quaternion.identity, false, candidate, link.SpringLength);
        }
    }
}
