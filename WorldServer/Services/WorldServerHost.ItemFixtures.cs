using System;
using SailwindCoop.Net;
using SailwindCoop.Server.Contracts;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private readonly Guid _fixtureRunId = Guid.NewGuid();

        internal bool TryCaptureItemFixtureScope(string guid, uint senderNetId, ulong worldEpoch, uint bubbleId,
            uint bubbleEpoch, Guid vesselId, uint vesselGeneration, out VesselItemFixtureScope scope, out string error)
        {
            Scheduler.AssertServerThread(nameof(TryCaptureItemFixtureScope));
            scope = default;
            error = "Await a matching Dedicated baseline and vessel simulation assignment.";
            if (_disposed || _draining || EmbeddedOwnerPlayerId != Guid.Empty || IsPaused || worldEpoch == 0 || worldEpoch != Database.WorldEpoch || bubbleId == 0 || bubbleEpoch == 0 ||
                !_sessionsByNetId.TryGetValue(senderNetId, out var session) || session.Stage != PeerJoinStage.Playing ||
                session.Routing.BubbleId != bubbleId || session.Routing.BubbleEpoch != bubbleEpoch ||
                !Clusterer.CurrentBubbles.TryGetValue(bubbleId, out var bubble) || bubble.BubbleEpoch != bubbleEpoch ||
                bubble.LeaderNetId != senderNetId || !bubble.MemberNetIds.Contains(senderNetId) ||
                !Database.Vessels.TryGetValue(vesselId, out var vessel) || vessel.IsStored ||
                vesselGeneration == 0 || vessel.Generation != vesselGeneration ||
                vessel.SimState != VesselSimState.Simulated || vessel.AssignedBubbleId != bubbleId ||
                !bubble.SimulatedBoatIndices.Contains(vessel.BoatIndex) || Handovers.HasActiveHandover(vessel.BoatIndex))
                return false;

            uint modId = ModIdHasher.ComputeModId(guid);
            if (!PluginHost.HasEndpoint(modId, out ushort endpointSchema) || session.ModApis == null ||
                !Array.Exists(session.ModApis, row => row != null && row.ModId == modId &&
                    string.Equals(row.ModGuid, guid, StringComparison.OrdinalIgnoreCase) &&
                    row.Requirement == ModRequirementPolicy.WorldCritical && row.SchemaVersion == endpointSchema &&
                    row.ConfigFingerprint != 0 && row.PrefabFingerprint != 0) ||
                !Array.Exists(session.EffectiveModApis, entry => entry != null && entry.ModId == modId &&
                    entry.SchemaVersion == endpointSchema && entry.Requirement == ModRequirementPolicy.WorldCritical &&
                    (entry.NegotiatedFlags & 1u) != 0))
            {
                error = "No matching WorldCritical endpoint was negotiated for this sender.";
                return false;
            }
            scope = new VesselItemFixtureScope(_fixtureRunId, worldEpoch, vesselId, vessel.Generation, senderNetId,
                bubbleId, bubbleEpoch, modId);
            error = "";
            return true;
        }

        private bool TryGetFixtureItem(string guid, VesselItemFixtureScope scope, uint itemId, out ItemRecord item, out string error)
        {
            item = null;
            error = "The vessel fixture scope expired.";
            if (scope.ServerRunId != _fixtureRunId || scope.ModId != ModIdHasher.ComputeModId(guid) ||
                !TryCaptureItemFixtureScope(guid, scope.LeaderNetId, scope.WorldEpoch, scope.BubbleId,
                    scope.BubbleEpoch, scope.VesselId, scope.VesselGeneration, out _, out error))
            {
                if (error.Length == 0) error = "The vessel fixture scope expired.";
                return false;
            }

            if (!Database.Items.TryGetValue(itemId, out var existing) || existing == null ||
                existing.VesselId != scope.VesselId || existing.Placement != ItemPlacementKind.VesselDeck ||
                !ItemCatalog.TryGetItem(existing.PrefabIndex, out var definition) || definition.IsContainer ||
                definition.Category == "trade_good")
            {
                error = "Only catalogued non-container, non-trade items are eligible.";
                return false;
            }
            item = existing;
            return true;
        }

        internal bool TryGetFixtureNailState(string guid, VesselItemFixtureScope scope, uint itemId,
            out uint revision, out bool nailed, out string error)
        {
            revision = 0;
            nailed = false;
            if (!TryGetFixtureItem(guid, scope, itemId, out var item, out error)) return false;
            revision = item.ItemRevision;
            nailed = item.Nailed;
            return true;
        }

        internal bool TrySetItemFixtureNailed(string guid, VesselItemFixtureScope scope, uint itemId, uint expectedRevision,
            bool nailed, out uint revision, out string error)
        {
            revision = 0;
            if (!TryGetFixtureItem(guid, scope, itemId, out _, out error)) return false;
            bool PersistPredecessor()
            {
                try { return WriteAndPruneCheckpoint(adminBaseline: true) != null; }
                catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException)
                {
                    EmitLog("[Mod API] Fixture checkpoint failed: " + ex.Message);
                    return false;
                }
            }
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (!Economy.PluginSetVesselItemNailed(scope.VesselId, itemId, expectedRevision, nailed, nowMs, PersistPredecessor,
                out var item, out bool changed, out revision, out error))
                return false;
            if (changed)
            {
                var vessel = Database.Vessels[scope.VesselId];
                var snapshot = BuildDirectItemSpawnMsg(item, vessel);
                snapshot.Tick = Database.ServerTick;
                PublishScopedPluginItemSpawn(item, vessel, snapshot);
            }
            return true;
        }
    }
}
