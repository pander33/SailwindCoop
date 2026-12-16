using System;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.Sync;

namespace SailwindCoop.ModApi
{
    public static partial class CoopModApiBridgeEntry
    {
        public static bool TryGetVesselItemIntentScope(string modGuid, ushort boatIndex, out Guid vesselId,
            out ulong worldEpoch, out uint bubbleId, out uint bubbleEpoch, out uint vesselGeneration) =>
            ModApiRuntime.TryGetVesselItemIntentScope(modGuid, boatIndex, out vesselId, out worldEpoch,
                out bubbleId, out bubbleEpoch, out vesselGeneration);
    }

    internal static partial class ModApiRuntime
    {
        // Local send precondition, not a server ACK. The recipient validates again.
        internal static bool TryGetVesselItemIntentScope(string modGuid, ushort boatIndex, out Guid vesselId,
            out ulong worldEpoch, out uint bubbleId, out uint bubbleEpoch, out uint vesselGeneration)
        {
            vesselId = Guid.Empty;
            worldEpoch = bubbleId = bubbleEpoch = vesselGeneration = 0;
            var coop = CoopBehaviour.Instance;
            if (coop == null) return false;
            var dedicated = coop.Dedicated;
            var auth = coop.Authority;
            if (boatIndex == 0 || boatIndex == BoatLocator.NoBoat || !_sessionStartedEmitted ||
                CurrentTopology != SessionTopology.Dedicated || dedicated == null || !dedicated.IsConnected ||
                dedicated.WorldEpoch == 0 || coop.Items?.BaselineReady != true || coop.ClientAwaitingWorldSync ||
                !GameState.playing || GameState.currentlyLoading || coop.WorldGameplayPaused ||
                auth == null || !auth.HasBubbleAssignment || !auth.IsBubbleLeader || !auth.SimulatesBoat(boatIndex) ||
                auth.ActiveBubbleId == 0 || auth.ActiveBubbleEpoch == 0 ||
                dedicated.Handovers?.IsHandoverAwaitingSnapshot(boatIndex) != false ||
                dedicated.Bubbles?.IsPendingColdWakeup(boatIndex) != false)
                return false;

            if (!TryGetModHandle(modGuid, out var owner) || !(owner is ModHandle handle) ||
                handle.Spec.Requirement != ModRequirementPolicy.WorldCritical ||
                !GetSessionCapabilities(modGuid).HasServerEndpoint)
                return false;

            lock (Sync)
            {
                if (!AcquiredNotifiedBoats.Contains(boatIndex) || !TryResolveVesselId(boatIndex, out vesselId) ||
                    vesselId == Guid.Empty)
                    return false;
                uint layout = BoatGenerationBook.Session.Get(boatIndex);
                if (layout == 0) { vesselId = Guid.Empty; return false; }
                vesselGeneration = layout;
                worldEpoch = dedicated.WorldEpoch;
                bubbleId = auth.ActiveBubbleId;
                bubbleEpoch = auth.ActiveBubbleEpoch;
                return true;
            }
        }
    }
}
