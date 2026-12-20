using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private const DurableWorldFeatures PaidVesselFixtureFeatures = DurableWorldFeatures.ScopedAuthorityV1 |
        DurableWorldFeatures.AtomicIntentV1 | DurableWorldFeatures.PaidVesselServiceV1;

    private static void SeedPaidVesselWorld(string world, ServerConfig cfg)
    {
        var db = WorldDatabase.CreateDefault(cfg.WorldId);
        db.InitializeDurableCommandWorld(PaidVesselFixtureFeatures);
        using var writer = new CheckpointWriter(world);
        writer.AcquireWorldLock();
        writer.CreateFreshDurableCommandLayout(PaidVesselFixtureFeatures);
        writer.WriteCheckpoint(db, Array.Empty<OperationReceiptRecord>());
    }

    private static EconomyEngine.NativeShipyardTerms PaidVesselOrder(WorldServerHost host, VesselRecord ship)
    {
        var actor = host.Database.GetOrCreatePlayer(Guid.NewGuid(), "Paid vessel fixture", "");
        ship.OwnerCrewId = actor.CrewId;
        ship.HullDamage = .2f;
        ship.WaterLevel = .12f;
        var wallet = host.Economy.ResolveActiveWallet(actor, out var crew);
        wallet[0] = 4000;
        var colors = new[] { -1, 4, -1, 2, -1 };
        Assert(NativeShipyard104.TryPrice(ship, new ShipyardOrderWire.Order { Colors = colors, Repair = true }, 1d,
            out int cost) && cost > 0 && cost < wallet[0], "the smoke fixture selects a real priced paint/repair order");
        return new EconomyEngine.NativeShipyardTerms
        {
            Request = Guid.NewGuid(), Player = actor.PlayerId, Vessel = ship.VesselId, Crew = actor.CrewId,
            Treasury = crew?.CrewId ?? Guid.Empty, Boat = ship.BoatIndex, Generation = ship.Generation,
            Port = 0, Currency = 0, Cost = cost, Repair = true, DamageAtQuote = ship.HullDamage, Colors = colors,
        };
    }

    private static void RefusePaidVesselFixture(Action action, string reason)
    {
        bool refused = false;
        try { action(); }
        catch (InvalidDataException ex)
        {
            Assert(ex.Message.Contains(reason, StringComparison.OrdinalIgnoreCase), ex.ToString());
            refused = true;
        }
        Assert(refused, "Expected validation refusal: " + reason);
    }

    private static void TestPaidVesselMarkerStorage(string root)
    {
        string world = Path.Combine(root, "paid-vessel-durable-marker");
        var cfg = new ServerConfig { WorldId = Guid.NewGuid().ToString("N"), UseRealStarterWorld = false, RequireScopedAuthorityV1 = true };
        Assert((DedicatedWorldProfile.RequiredFeatures & DurableWorldFeatures.PaidVesselServiceV1) == 0 &&
            !cfg.AtomicNativeShipyard, "The storage decoder is not in the live gameplay profile or tied to a new setting.");
        RefusePaidVesselFixture(() => DurableWorldLayout.Encode(DurableWorldFeatures.PaidVesselServiceV1),
            "Incomplete required durable");
        SeedPaidVesselWorld(world, cfg);
        string current = Path.Combine(world, "current.manifest");
        byte[] before = File.ReadAllBytes(current);
        RefusePaidVesselFixture(() => { using var unused = new WorldServerHost(world, new NullTransport()); },
            "no qualified live client");
        using (var prelocked = new CheckpointWriter(world))
        {
            prelocked.AcquireWorldLock();
            RefusePaidVesselFixture(() =>
            {
                // Same shared host entry and transferred world lock as Embedded.
                using var unused = new WorldServerHost(world, new NullTransport(), cfg, prelocked, deferModSharingScan: true);
            }, "no qualified live client");
        }
        cfg.AtomicNativeShipyard = true;
        RefusePaidVesselFixture(() =>
        {
            using var unused = new WorldServerHost(world, new NullTransport(), cfg, prelockedCheckpoints: null,
                qualifyStagedPaidVesselLayoutForTests: true);
        }, "cannot use the legacy shipyard pilot");
        cfg.AtomicNativeShipyard = false;

        Assert(File.ReadAllBytes(current).SequenceEqual(before) && !File.Exists(Path.Combine(world, "server.config.json")) &&
            !Directory.Exists(Path.Combine(world, "operations")) &&
            CheckpointWriter.TryLoadCurrentValidReadOnly(world, out var inspection, out _, out _) &&
            inspection.RequiresPaidVesselService,
            "Unqualified live startup cannot write config, checkpoint or WAL; offline inspection still reads the staged cut.");

        EconomyEngine.NativeShipyardTerms paid;
        WorldDatabase beforePayment;
        uint cargoId;
        ulong priorCut;
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using (var host = new WorldServerHost(world, new NullTransport(), cfg, prelockedCheckpoints: null,
            qualifyStagedPaidVesselLayoutForTests: true))
        {
            var ship = host.Database.AddStarterVessel(20, new Vector3(15, 0, 7));
            paid = PaidVesselOrder(host, ship);
            cargoId = host.Database.AllocateItemId();
            host.Database.Items.Add(cargoId, new ItemRecord
            {
                ItemId = cargoId, PrefabIndex = 80, VesselId = ship.VesselId,
                Placement = ItemPlacementKind.VesselDeck, LocalPos = new Vector3(1, 2, 3),
            });
            ship.AnchorSet = true;
            ship.AnchorLength = 12f;
            ship.RopeLengths = new[] { .12f, .34f };
            ship.LinearVel = new Vector3(.2f, 0, .8f);
            ship.Moorings.Add(new MooringLinkDto { MooringIndex = 0, TargetDockId = 2, SpringLength = 2.5f, IsActive = true });
            host.WriteEmbeddedCheckpoint();
            beforePayment = host.Database.CloneSnapshot();
            priorCut = host.Database.LastOperationId;
            Assert(!host.TryFenceCommittedPaidVessel(ship.VesselId, out _),
                "A painted or indexed but unpaid vessel cannot fabricate a paid body fence.");

            host.Wal.AfterFrameFlushForTest = () => throw new IOException("Synthetic failure after the paid frame flush");
            ExpectWalFence(() => host.Economy.CommitNativeShipyard(paid, now));
            Assert(host.Database.Players[paid.Player].Currencies[0] == 4000 && ship.HullDamage == .2f &&
                ship.Generation == paid.Generation && ship.LastPaidServiceOp == 0 && ship.LastPaidServiceGeneration == 0 &&
                host.Database.LastOperationId == priorCut && !host.Receipts.TryGet(paid.Player, paid.Request, now, out _),
                "Uncertain append exposes neither debit, appearance, marker, nor terminal receipt.");
            host.SimulateCrashDispose();
        }

        WalJournal.ScanReadOnly(world, priorCut, out var frames);
        var record = frames.Single(r => r.ClientRequestGuid == paid.Request);
        Assert(record.OpKind == (ushort)WalOpKind.ShipyardRefit && record.Facts[0] == 22 &&
            record.OperationId == priorCut + 1, "The same required ShipyardRefit frame names the single paid cut.");

        void RefuseMismatchedRecord(bool legacyTag)
        {
            var candidate = beforePayment.CloneSnapshot();
            byte[] facts = (byte[])record.Facts.Clone();
            byte[] receipt = (byte[])record.Receipt.Clone();
            if (legacyTag) facts[0] = 21;
            else receipt[receipt.Length - 1] ^= 1;
            var malformed = new WalRecord
            {
                OperationId = record.OperationId, OpKind = record.OpKind, PlayerId = record.PlayerId,
                ClientRequestGuid = record.ClientRequestGuid, UtcMs = record.UtcMs, Facts = facts, Receipt = receipt,
            };
            var readOnly = new EconomyEngine(candidate, new ReceiptCache(), isSingleCrewMode: false, readOnlyMode: true);
            RefusePaidVesselFixture(() => readOnly.ApplyWalReplay(malformed), legacyTag ? "required vessel service layout" : "receipt");
            Assert(candidate.LastOperationId == priorCut && candidate.Players[paid.Player].Currencies[0] == 4000 &&
                candidate.Vessels[paid.Vessel].LastPaidServiceOp == 0, "Invalid paid facts are refused before changing the replay cut.");
        }
        RefuseMismatchedRecord(legacyTag: true);
        RefuseMismatchedRecord(legacyTag: false);

        long generation;
        using (var replayed = new WorldServerHost(world, new NullTransport(), cfg, prelockedCheckpoints: null,
            qualifyStagedPaidVesselLayoutForTests: true))
        {
            var ship = replayed.Database.Vessels[paid.Vessel];
            Assert(replayed.ReplayedWalRecords > 0 && replayed.Database.LastOperationId == record.OperationId &&
                ship.Generation == paid.Generation + 1 && ship.LastPaidServiceGeneration == ship.Generation &&
                ship.LastPaidServiceOp == record.OperationId && ShipyardOrderWire.SameColors(ship.HullColors, paid.Colors) &&
                ship.HullDamage == 0f && ship.WaterLevel == 0f &&
                ship.AnchorSet && ship.AnchorLength == 12f && ship.RopeLengths.SequenceEqual(new[] { .12f, .34f }) &&
                ship.Moorings.Single().TargetDockId == 2 && ship.LinearVel.Equals(new Vector3(.2f, 0, .8f)) &&
                replayed.Database.Items[cargoId].VesselId == ship.VesselId &&
                replayed.Database.Players[paid.Player].Currencies[0] == 4000 - paid.Cost &&
                replayed.Receipts.TryGet(paid.Player, paid.Request, now, out var saved) && saved.OperationId == record.OperationId,
                "Replay restores one debit and paid marker, without losing position, item custody, rig, or moorings.");
            var duplicate = replayed.Economy.CommitNativeShipyard(paid, now);
            Assert(duplicate.Status == (byte)OperationReceiptStatus.DuplicateCached &&
                duplicate.OperationId == record.OperationId && replayed.Database.LastOperationId == record.OperationId &&
                replayed.Database.Players[paid.Player].Currencies[0] == 4000 - paid.Cost, "Duplicate returns the original payment only.");
            generation = replayed.WriteEmbeddedCheckpoint().Generation;
            replayed.SimulateCrashDispose();
        }

        using var fromCheckpoint = new WorldServerHost(world, new NullTransport(), cfg, prelockedCheckpoints: null,
            qualifyStagedPaidVesselLayoutForTests: true);
        bool attached = fromCheckpoint.TryFenceCommittedPaidVessel(paid.Vessel, out var next);
        Assert(fromCheckpoint.Checkpoints.CurrentGeneration == generation && fromCheckpoint.ReplayedWalRecords == 0 && attached &&
            next.Marker.PaidOp == record.OperationId && next.Marker.MaterializationRevision == record.OperationId &&
            next.Marker.Generation == paid.Generation + 1 && next.Stage == PaidVesselStage.WaitingForHolder,
            "The required trailer alone reconstructs a fresh fence; no holder or old install token survives restart.");
        var checkpoint = fromCheckpoint.Database.CloneSnapshot();
        var fork = AtomicIntentWal.ForkVerifiedHistoricalSnapshot(checkpoint, generation, checkpoint.LastOperationId);
        Assert(AtomicIntentWal.ReadLineage(fork) != AtomicIntentWal.ReadLineage(checkpoint) &&
            PaidVesselServiceSnapshot.TryCurrentMarker(fork, paid.Vessel, out var historical) &&
            historical.Same(next.Marker) && fork.Players[paid.Player].Currencies[0] == 4000 - paid.Cost,
            "Historical fork retains the materialized paid effect, not a second payment.");

        byte[] image = checkpoint.SerializeWorldState();
        RefusePaidVesselFixture(() => new WorldDatabase().LoadWorldState(image.Take(image.Length - 1).ToArray()), "paid vessel service");
        checkpoint.Vessels[paid.Vessel].LastPaidServiceOp++;
        RefusePaidVesselFixture(() => checkpoint.SerializeWorldState(), "invalid paid vessel service");
        fromCheckpoint.SimulateCrashDispose();
    }
}
