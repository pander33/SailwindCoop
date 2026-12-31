using System;
using System.Collections.Generic;
using System.IO;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    internal enum DurableRescueOutcome : byte { ShoreOnly = 1, VesselAndShore, ShoreOnlyOccupied }

    internal sealed class DurableRescueFacts
    {
        internal readonly struct MooringState
        {
            internal readonly Guid VesselId;
            internal readonly MooringLinkDto[] Remaining;
            internal MooringState(Guid vesselId, MooringLinkDto[] remaining) { VesselId = vesselId; Remaining = remaining; }
        }

        internal ulong Epoch;
        internal DurableRescueOutcome Outcome;
        internal RecoveryShorePlacement Shore;
        internal Quaternion ShoreRotation;
        internal Guid VesselId;
        internal ushort BoatIndex;
        internal uint PreviousGeneration;
        internal VesselSpawnPlan Placement;
        internal NativeRescueEffects Effects;
        internal MooringState[] InboundRemaining = Array.Empty<MooringState>();

        internal static DurableRescueFacts Capture(WorldDatabase world, PlayerRecord actor, RecoveryShorePlacement shore,
            VesselRecoveryPlan vessel, DurableRescueOutcome outcome)
        {
            var facts = new DurableRescueFacts
            {
                Epoch = world.WorldEpoch,
                Outcome = outcome,
                Shore = shore,
                ShoreRotation = actor.SupportKind == SupportAnchorKind.Shore
                    ? WorldPortCatalog.NormalizeOrIdentity(actor.SupportRot)
                    : Quaternion.identity,
            };
            if (vessel == null) return facts;
            facts.VesselId = vessel.VesselId;
            facts.BoatIndex = vessel.BoatIndex;
            facts.PreviousGeneration = vessel.PreviousGeneration;
            facts.Placement = vessel.Placement;
            var inbound = new List<MooringState>(vessel.IncomingMooringVessels.Count);
            foreach (Guid source in vessel.IncomingMooringVessels)
            {
                var remaining = world.Vessels[source].Clone().Moorings;
                remaining.RemoveAll(m => VesselRecoveryPlanner.IsIncomingMooring(m, vessel.BoatIndex));
                inbound.Add(new MooringState(source, remaining.ToArray()));
            }
            facts.InboundRemaining = inbound.ToArray();
            return facts;
        }

        // Staged caller contract: incident position and the native shore pose come from verified
        // server state and the pinned RecoveryPort survey. Capture under the writer lock after hooks.
        internal static DurableRescueFacts CaptureNative(EconomyEngine economy, WorldDatabase world, PlayerRecord actor,
            RecoveryShorePlacement nativeShore, Quaternion nativeShoreRotation, Vector3 incidentReal, VesselRecoveryPlan vessel,
            DurableRescueOutcome outcome)
        {
            var facts = Capture(world, actor, nativeShore, vessel, outcome);
            facts.ShoreRotation = nativeShoreRotation;
            facts.Effects = NativeRescueEffects.Capture(economy, actor, incidentReal, nativeShore.RealPos);
            return facts;
        }
    }

    /// <summary>Required WST8 operation: the same fact projector handles live commit and replay.</summary>
    internal sealed class RescueWal : IWalRecordHandler
    {
        internal const byte MovementFactsVersion = 1;
        internal const byte NativeEffectsVersion = 2;
        private const int MaxSources = 4096;
        private readonly WalTransactionService _tx;
        internal RescueWal(WalTransactionService tx) => _tx = tx;
        public WalOpKind OpKind => WalOpKind.DurableRescueV1;

        internal OperationReceiptMsg Commit(Guid actor, Guid ticket, long utcMs, DurableRescueFacts facts)
        {
            lock (_tx.SyncRoot)
            {
                // Check all required identities and bytes before append. Runtime physics references
                // are never used by the projector once the durable decision is made.
                Validate(_tx.Database, actor, ticket, facts);
                byte[] encoded = Encode(facts);
                byte[] result = EncodeResult(facts);
                return _tx.CommitExternalTransaction(OpKind, actor, ticket, utcMs, encoded, result,
                    _ => Apply(_tx.Database, actor, facts));
            }
        }

        public void ApplyReplay(WalRecord record)
        {
            if (record.Facts == null || record.Facts.Length == 0 || record.Receipt == null)
                throw new InvalidDataException("A durable rescue record is incomplete.");
            DurableRescueFacts facts = Decode(record.Facts);
            Validate(_tx.Database, record.PlayerId, record.ClientRequestGuid, facts);
            byte[] expected = EncodeResult(facts);
            if (expected.Length != record.Receipt.Length)
                throw new InvalidDataException("The durable rescue receipt does not match its facts.");
            for (int i = 0; i < expected.Length; i++)
                if (expected[i] != record.Receipt[i]) throw new InvalidDataException("The durable rescue receipt does not match its facts.");
            Apply(_tx.Database, record.PlayerId, facts);
        }

        private static void Validate(WorldDatabase world, Guid actor, Guid ticket, DurableRescueFacts facts)
        {
            if (!world.IsDurableCommandWorld || (world.RequiredDurableFeatures & DurableWorldFeatures.RescueV1) == 0 ||
                world.WorldEpoch != facts.Epoch || ticket == Guid.Empty ||
                actor == Guid.Empty || !world.Players.TryGetValue(actor, out var player) || facts.Shore.PortIndex < 0 ||
                !WorldServerHost.IsFinite(facts.Shore.RealPos) || !WorldServerHost.IsFinite(facts.ShoreRotation))
                throw new InvalidDataException("Invalid durable rescue world, requester or shore.");
            bool requiresEffects = (world.RequiredDurableFeatures & DurableWorldFeatures.RescueNativeEffectsV1) != 0;
            if (requiresEffects != (facts.Effects != null))
                throw new InvalidDataException("Durable rescue facts do not match the required effects feature.");
            facts.Effects?.ValidateAccount(player);
            if (facts.Outcome == DurableRescueOutcome.ShoreOnly || facts.Outcome == DurableRescueOutcome.ShoreOnlyOccupied)
            {
                if (facts.VesselId != Guid.Empty || facts.InboundRemaining.Length != 0)
                    throw new InvalidDataException("Shore-only rescue must not move any vessel.");
                return;
            }
            if (facts.Outcome != DurableRescueOutcome.VesselAndShore ||
                !world.Vessels.TryGetValue(facts.VesselId, out var vessel) || vessel.IsStored ||
                vessel.BoatIndex != facts.BoatIndex || vessel.Generation != facts.PreviousGeneration ||
                facts.PreviousGeneration == uint.MaxValue || !WorldServerHost.IsFinite(facts.Placement.RealPos) ||
                !WorldServerHost.IsFinite(facts.Placement.Rot) || !WorldServerHost.IsFinite(facts.Placement.AnchorLength) ||
                facts.InboundRemaining.Length > MaxSources)
                throw new InvalidDataException("Invalid durable rescue vessel placement.");

            var seen = new HashSet<Guid>();
            foreach (var source in facts.InboundRemaining)
            {
                if (source.VesselId == facts.VesselId || !seen.Add(source.VesselId) ||
                    !world.Vessels.ContainsKey(source.VesselId) || source.Remaining.Length > VesselManifestDto.MaxMoorings)
                    throw new InvalidDataException("Invalid durable rescue mooring source.");
                foreach (MooringLinkDto m in source.Remaining)
                    if (m == null || VesselRecoveryPlanner.IsIncomingMooring(m, facts.BoatIndex) ||
                        !WorldServerHost.IsFinite(m.SpringLength) || !WorldServerHost.IsFinite(m.TargetRealPos))
                        throw new InvalidDataException("Invalid durable rescue retained mooring.");
            }
        }

        private static void Apply(WorldDatabase world, Guid actorId, DurableRescueFacts facts)
        {
            PlayerRecord actor = world.Players[actorId];
            actor.SupportKind = SupportAnchorKind.Shore;
            actor.SupportVesselId = Guid.Empty;
            actor.SupportBoatIndex = 0;
            actor.SupportSceneKey = facts.Shore.SceneKey;
            actor.SupportPos = facts.Shore.RealPos;
            actor.SupportRot = facts.ShoreRotation;
            actor.LastVisitedPort = facts.Shore.PortIndex;
            facts.Effects?.Apply(actor);
            if (facts.Outcome != DurableRescueOutcome.VesselAndShore) return;

            VesselRecord target = world.Vessels[facts.VesselId];
            target.Generation = checked(facts.PreviousGeneration + 1u);
            target.LastCheckpointTick = 0L;
            target.WaterLevel = 0f;
            VesselSpawnService.ApplySpawnPlacement(target, facts.Placement);

            // A prior checkpoint can still contain an inbound link released before the
            // rescue. None may remain anchored to the moved vessel at the old location.
            foreach (VesselRecord source in world.Vessels.Values)
                source?.Moorings?.RemoveAll(m => VesselRecoveryPlanner.IsIncomingMooring(m, facts.BoatIndex));
            foreach (var source in facts.InboundRemaining)
                world.Vessels[source.VesselId].Moorings = new List<MooringLinkDto>(source.Remaining);
        }

        private static byte[] Encode(DurableRescueFacts facts)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(facts.Effects == null ? MovementFactsVersion : NativeEffectsVersion);
            writer.Write(facts.Epoch);
            writer.Write((byte)facts.Outcome);
            writer.Write(facts.Shore.PortIndex);
            writer.Write((byte)(facts.Shore.SceneKey == "Emerald" ? 1 : facts.Shore.SceneKey == "Aestrin" ? 2 : 0));
            Put(writer, facts.Shore.RealPos);
            Put(writer, facts.ShoreRotation);
            facts.Effects?.WriteFacts(writer);
            if (facts.Outcome == DurableRescueOutcome.VesselAndShore)
            {
                writer.Write(facts.VesselId.ToByteArray());
                writer.Write(facts.BoatIndex);
                writer.Write(facts.PreviousGeneration);
                Put(writer, facts.Placement.RealPos);
                Put(writer, facts.Placement.Rot);
                writer.Write(facts.Placement.AnchorSet);
                writer.Write(facts.Placement.AnchorLength);
                writer.Write(facts.Placement.NeedsInitialDockMooring);
                writer.Write(facts.InboundRemaining.Length);
                foreach (var source in facts.InboundRemaining)
                {
                    writer.Write(source.VesselId.ToByteArray());
                    writer.Write(source.Remaining.Length);
                    foreach (MooringLinkDto link in source.Remaining)
                    {
                        writer.Write(link.MooringIndex);
                        writer.Write(link.IsVesselTarget);
                        writer.Write(link.TargetDockId);
                        writer.Write(link.TargetBoatIndex);
                        writer.Write(link.TargetCleatIndex);
                        writer.Write(link.SpringLength);
                        writer.Write(link.IsActive);
                        Put(writer, link.TargetRealPos);
                    }
                }
            }
            return stream.ToArray();
        }

        private static DurableRescueFacts Decode(byte[] payload)
        {
            using var stream = new MemoryStream(payload, writable: false);
            using var reader = new BinaryReader(stream);
            byte version = reader.ReadByte();
            if (version != MovementFactsVersion && version != NativeEffectsVersion)
                throw new InvalidDataException("Unsupported durable rescue facts version.");
            var facts = new DurableRescueFacts { Epoch = reader.ReadUInt64(), Outcome = (DurableRescueOutcome)reader.ReadByte() };
            short port = reader.ReadInt16();
            byte region = reader.ReadByte();
            if (region > 2) throw new InvalidDataException("Unknown durable rescue shore region.");
            Vector3 shore = ReadVector(reader);
            facts.Shore = new RecoveryShorePlacement(new PortCatalogEntry(port, "", region, false, shore.x, shore.z), shore);
            facts.ShoreRotation = ReadRotation(reader);
            if (version == NativeEffectsVersion) facts.Effects = NativeRescueEffects.ReadFacts(reader);
            if (facts.Outcome == DurableRescueOutcome.VesselAndShore)
            {
                facts.VesselId = new Guid(reader.ReadBytes(16));
                facts.BoatIndex = reader.ReadUInt16();
                facts.PreviousGeneration = reader.ReadUInt32();
                Vector3 pos = ReadVector(reader);
                Quaternion rot = ReadRotation(reader);
                bool anchorSet = reader.ReadBoolean();
                float anchorLength = reader.ReadSingle();
                bool needsInitialDockMooring = reader.ReadBoolean();
                facts.Placement = new VesselSpawnPlan(pos, rot, anchorSet, anchorLength, needsInitialDockMooring, needsInitialDockMooring, port);
                int sources = WalFactsCodec.ReadCheckedCount(reader, stream, MaxSources, 20, "recovery mooring sources");
                facts.InboundRemaining = new DurableRescueFacts.MooringState[sources];
                for (int i = 0; i < sources; i++)
                {
                    Guid vessel = new Guid(reader.ReadBytes(16));
                    int count = WalFactsCodec.ReadCheckedCount(reader, stream, VesselManifestDto.MaxMoorings, 29, "recovery retained moorings");
                    var links = new MooringLinkDto[count];
                    for (int j = 0; j < count; j++)
                        links[j] = new MooringLinkDto
                        {
                            MooringIndex = reader.ReadByte(), IsVesselTarget = reader.ReadBoolean(), TargetDockId = reader.ReadInt32(),
                            TargetBoatIndex = reader.ReadUInt16(), TargetCleatIndex = reader.ReadInt32(), SpringLength = reader.ReadSingle(),
                            IsActive = reader.ReadBoolean(), TargetRealPos = ReadVector(reader),
                        };
                    facts.InboundRemaining[i] = new DurableRescueFacts.MooringState(vessel, links);
                }
            }
            if (stream.Position != stream.Length) throw new InvalidDataException("Unexpected durable rescue facts data.");
            return facts;
        }

        private static byte[] EncodeResult(DurableRescueFacts facts)
        {
            using var stream = new MemoryStream(50);
            using var writer = new BinaryWriter(stream);
            writer.Write(facts.Effects == null ? MovementFactsVersion : NativeEffectsVersion);
            writer.Write((byte)facts.Outcome);
            writer.Write(facts.Shore.PortIndex);
            Put(writer, facts.Shore.RealPos);
            writer.Write(facts.VesselId.ToByteArray());
            writer.Write(facts.BoatIndex);
            writer.Write(facts.Outcome == DurableRescueOutcome.VesselAndShore ? checked(facts.PreviousGeneration + 1u) : 0u);
            if (facts.Effects != null)
            {
                Put(writer, facts.ShoreRotation);
                facts.Effects.WriteResult(writer);
            }
            return stream.ToArray();
        }

        private static void Put(BinaryWriter w, Vector3 v) { w.Write(v.x); w.Write(v.y); w.Write(v.z); }
        private static void Put(BinaryWriter w, Quaternion q) { w.Write(q.x); w.Write(q.y); w.Write(q.z); w.Write(q.w); }
        private static Vector3 ReadVector(BinaryReader r) => new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        private static Quaternion ReadRotation(BinaryReader r) => new Quaternion(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
    }
}
