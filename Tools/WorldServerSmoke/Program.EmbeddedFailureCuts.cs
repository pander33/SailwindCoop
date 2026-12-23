using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void RunEmbeddedFailureCutTests(string tempRoot)
    {
        Test("Embedded failure cuts: New busy LAN port cancels cleanly and the same port can be reused",
            () => TestEmbeddedBusyStartAndContinue(tempRoot, useContinue: false));
        Test("Embedded failure cuts: Continue busy LAN port preserves the exact stopped cut and can retry",
            () => TestEmbeddedBusyStartAndContinue(tempRoot, useContinue: true));
        Test("Embedded failure cuts: Save and Stop with a playing guest preserves deck cargo and private belt",
            () => TestEmbeddedStopWithGuestInventory(tempRoot));
        Test("Embedded failure cuts: repeated owner loss expires at 60 seconds and stops the exact world once",
            () => TestEmbeddedRepeatedOwnerLoss(tempRoot));
        Test("Embedded failure cuts: cancelled guest completion stays retired around the next guest join",
            () => TestEmbeddedCancelledGuestCut(tempRoot));
    }

    private static void TestEmbeddedBusyStartAndContinue(string root, bool useContinue)
    {
        string fixture = Path.Combine(root, useContinue ? "embedded-port-continue" : "embedded-port-new");
        string key = M4LocalOwner(fixture, out Guid owner);
        string publicKey = EmbeddedLocalOwnerPin.ReadExisting(key).PublicKey;
        string worlds = Path.Combine(fixture, "worlds");
        var selected = EmbeddedOwnedWorld.SelectNew(worlds, key);
        var id = Guid.Parse(selected.WorldId);
        using var candidate = new EmbeddedStartCandidates();

        if (useContinue)
        {
            Assert(candidate.TryPrepare(selected.WorldDirectory, PlayableWorldSelection.ForOwnedWorld(selected), out var seed) &&
                candidate.TryOpen(seed) && candidate.TryCancel(seed), "seed a real stopped fixture world");
            selected = EmbeddedOwnedWorld.SelectCurrent(worlds, id, key);
        }

        Assert(candidate.TryPrepare(selected.WorldDirectory, PlayableWorldSelection.ForOwnedWorld(selected), out var failed) &&
            candidate.TrySetGuestSessionOptions(failed, "", 2) && candidate.TryOpen(failed), "open exactly the selected start");
        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(selected.WorldDirectory, out var before, out _, out var beforeCut),
            "an opened start already has a valid local checkpoint");
        string pointer = Path.Combine(selected.WorldDirectory, "current.manifest");
        byte[] pointerBeforeBind = File.ReadAllBytes(pointer);
        int port;
        using (var blocker = new UdpClient(AddressFamily.InterNetwork))
        {
            blocker.ExclusiveAddressUse = true;
            blocker.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
            port = ((IPEndPoint)blocker.Client.LocalEndPoint).Port;
            Assert(!candidate.TryBindOwnerLanWithGuests(failed, owner, publicKey, port, true, "fixture",
                out int refusedPort, out var refusedGate) && refusedPort == 0 && refusedGate == null &&
                !candidate.IsBoundEmbeddedLan(failed) && candidate.ProbeLanAdvertisementForTest(failed) == null &&
                File.ReadAllBytes(pointer).SequenceEqual(pointerBeforeBind),
                "the occupied port must not publish, install admission, or alter the checkpoint");
            Assert(candidate.TryCancel(failed) && !candidate.HasCandidate, "the failed candidate releases its exact writer");
        }

        selected = EmbeddedOwnedWorld.SelectCurrent(worlds, id, key);
        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(selected.WorldDirectory, out var after, out _, out var afterCut) &&
            after.WorldId == before.WorldId && after.WorldEpoch == before.WorldEpoch &&
            afterCut.LastOperationId == beforeCut.LastOperationId &&
            (!useContinue || afterCut.Generation == beforeCut.Generation),
            "the aborted Continue must never advance a previously confirmed cut");
        Assert(candidate.TryPrepare(selected.WorldDirectory, PlayableWorldSelection.ForOwnedWorld(selected), out var retry) &&
            candidate.TrySetGuestSessionOptions(retry, "", 2) && candidate.TryOpen(retry) &&
            candidate.TryBindOwnerLanWithGuests(retry, owner, publicKey, port, true, "fixture", out int bound, out var gate) &&
            bound == port && gate != null && !gate.CanAdvertiseGuests && candidate.ProbeLanAdvertisementForTest(retry) == null &&
            !candidate.TryCancel(failed) && candidate.TryCancel(retry), "exact new attempt reuses the released port without stale publication");
    }

    private static void TestEmbeddedCancelledGuestCut(string root)
    {
        using var f = new M4EmbeddedGuestHarness(root, "embedded-cancelled-guest-cut", maximum: 2);
        var owner = f.PublishFirstOwner(out _);
        var retired = f.Hello(2, f.B);
        var retiredFence = f.ReachFence(retired);
        Assert(retired.Stage == PeerJoinStage.WaitingCatchUpAck && f.Host.PlayingCount == 1,
            "the first guest has the snapshot and is waiting to apply it");
        f.Host.OnPeerDisconnected(retired.SessionId, "guest cancels its own initial join");
        var current = f.Hello(3, f.B);
        var currentFence = f.ReachFence(current);
        Assert(!currentFence.Key.Equals(retiredFence.Key) && f.Host.PlayingCount == 1,
            "the retry has a distinct cut for the same guest and still is not Playing");

        // Legitimate completion dispatched on its original transport route
        // after cancellation, never impersonating a live or different route.
        f.Send(retired, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, retiredFence));
        Assert(current.Stage == PeerJoinStage.WaitingCatchUpAck && !current.ScopedGrantSent &&
            !f.Host.Sessions.ById.ContainsKey(retired.SessionId) && f.Host.PlayingCount == 1,
            "a late completion cannot publish the cancelled or the replacement attempt");
        f.Apply(current, currentFence);
        f.Send(retired, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, retiredFence));
        f.Host.OnPeerDisconnected(retired.SessionId, "old queued close notification");
        Assert(f.Host.PlayingCount == 2 && ReferenceEquals(f.Host.Sessions.ById[owner.SessionId], owner) &&
            ReferenceEquals(f.Host.Sessions.ById[current.SessionId], current) &&
            ScopedSent(f.Transport.Wire, retired.SessionId, ScopedAuthorityOp.LiveGranted).Length == 0 &&
            ScopedSent(f.Transport.Wire, current.SessionId, ScopedAuthorityOp.LiveGranted).Length == 1,
            "late completion and close leave the published guest and owner untouched");
    }
    private static void TestEmbeddedRepeatedOwnerLoss(string root)
    {
        const string fixture = "embedded-owner-repeat-expiry";
        string world = Path.Combine(root, fixture, "world");
        long clock = 100;
        var policy = new EmbeddedOwnerReconnectPolicy(() => clock, 1000L);
        using var f = new M4EmbeddedGuestHarness(root, fixture, maximum: 3);
        var host = f.Host;
        var first = f.PublishFirstOwner(out object firstLink);
        host.EmbeddedOwnerPlayerId = f.A.PlayerId; // the managed harness represents the controller's publication
        var guest = f.Hello(2, f.B);
        f.Apply(guest, f.ReachFence(guest));
        f.Gate.RetireOwner(f.Lease, firstLink, 1);
        host.OnPeerDisconnected(first.SessionId, "first synthetic link loss");

        // Stock admission and the real monotonic policy, with controller glue
        // performed by this headless fixture; no Unity controller or listener.
        var binding = new EmbeddedOwnerReconnectBinding(f.Lease, host.Database.WorldId, host.Database.WorldEpoch,
            f.SourcePort(first.SessionId), f.A.PlayerId);
        Assert(policy.BeginRecovery(binding, host.IsSessionLocked), "start a recovery window for the published world");
        host.SetSessionLocked(true);
        var secondLink = new object();
        Assert(f.Gate.TryArmOwner(f.Lease, secondLink, 2, f.SourcePort(3), () => true), "route a fresh ordinary owner seat");
        var second = f.Hello(3, f.A);
        var live = f.ReachFence(second);
        f.Apply(second, live);
        Assert(f.Gate.TryPublishOwner(f.Lease, secondLink, 2, second.NetId, live.Key, () => true),
            "owner replacement reaches a real Playing cut");
        Assert(policy.ConfirmRecovered(binding, out bool restoreLock) && !restoreLock,
            "restoring the first attempt retains the previous unlocked policy");
        host.SetSessionLocked(restoreLock);

        clock = 5000;
        f.Gate.RetireOwner(f.Lease, secondLink, 2);
        host.OnPeerDisconnected(second.SessionId, "second synthetic link loss");
        Assert(policy.BeginRecovery(binding, host.IsSessionLocked), "a second actual loss starts a fresh window");
        host.SetSessionLocked(true);
        long generation = host.Checkpoints.CurrentGeneration;
        clock += 59999;
        Assert(!policy.PollExpired() && policy.MatchesRecoveryTarget(binding) && !policy.TryReadStopTarget(out _) &&
            host.PlayingCount == 1 && ReferenceEquals(host.Sessions.ById[guest.SessionId], guest) &&
            !f.Gate.CanAdvertiseGuests && host.Checkpoints.CurrentGeneration == generation,
            "one millisecond before 60 seconds the existing guest still plays and no stop has been written");
        clock++;
        Assert(policy.PollExpired() && policy.TryReadStopTarget(out var stopTarget) && stopTarget.Matches(binding) &&
            !policy.PollExpired(), "at exactly 60 seconds the policy yields only one exact stop target");

        int writes = 0;
        host.Checkpoints.BeforeCurrentManifestPublishForTest = () => writes++;
        Assert(host.TryPrepareMenuStop(), "begin a clean stop after the timed-out owner");
        Assert(host.TrySaveAndDrainEmbeddedForMenu(null, out string error), "confirm the stopped cut: " + error);
        Assert(host.ConnectedPeerCount == 0 && f.Transport.Refusals.Count(x => x.Session == guest.SessionId) == 1 &&
            host.TryFinalizeShutdown(out _) && writes == 1 &&
            CheckpointWriter.TryLoadCurrentValidReadOnly(world, out var saved, out _, out var current) &&
            current.Generation > generation && current.Generation == host.Checkpoints.CurrentGeneration &&
            saved.WorldId == binding.WorldId && saved.WorldEpoch == binding.WorldEpoch &&
            saved.Players.ContainsKey(f.B.PlayerId), "the timed-out exact world saves once and then releases its guest");
    }
    private static void TestEmbeddedStopWithGuestInventory(string root)
    {
        const string fixture = "embedded-stop-playing-inventory";
        string world = Path.Combine(root, fixture, "world");
        uint cargoId, beltId;
        Guid vesselId, owner, guest;
        long savedGeneration;
        ServerConfig config;
        ulong epoch;
        ulong lastOp;
        var local = new Vector3(1.25f, 0.375f, -2.5f);
        var rotation = new Quaternion(0.5f, 0.5f, 0.5f, 0.5f);

        using (var f = new M4EmbeddedGuestHarness(root, fixture, maximum: 2))
        {
            f.PublishFirstOwner(out _);
            var b = f.Hello(2, f.B);
            f.Apply(b, f.ReachFence(b));
            var host = f.Host;
            config = host.Config;
            owner = f.A.PlayerId;
            guest = f.B.PlayerId;
            epoch = host.Database.WorldEpoch;
            host.EmbeddedOwnerPlayerId = owner; // publication callback belongs to the Unity controller
            Assert(host.PlayingCount == 2, "both ordinary actors actually reached Playing");

            // Seed authoritative post-operation state, not Unity/game input. Custody
            // itself is a live server transition also covered by ItemBeltCustody.
            var db = host.Database;
            var vessel = db.AddStarterVessel(101, new Vector3(12, 0, 15));
            vesselId = vessel.VesselId;
            var cargo = new ItemRecord
            {
                ItemId = db.AllocateItemId(), PrefabIndex = 19, ItemRevision = 7,
                VesselId = vesselId, Placement = ItemPlacementKind.VesselDeck, LocalPos = local, LocalRot = rotation,
                OwnerPlayerId = owner, AccessMode = ItemAccessMode.Personal, Amount = 2.5f
            };
            var belt = new ItemRecord
            {
                ItemId = db.AllocateItemId(), PrefabIndex = 19, ItemRevision = 9,
                Placement = ItemPlacementKind.PlayerHand, OwnerPlayerId = owner, HolderPlayerId = guest,
                AccessMode = ItemAccessMode.Personal, Amount = 0.75f
            };
            cargoId = cargo.ItemId;
            beltId = belt.ItemId;
            db.Items.Add(cargoId, cargo);
            db.Items.Add(beltId, belt);
            Assert(WorldServerHost.TrySetBeltPlacement(db, belt, guest, 1, allowLooseLeader: false),
                "capture the guest's confirmed belt placement before stop");
            long priorGeneration = host.Checkpoints.CurrentGeneration;
            int writes = 0;
            host.Checkpoints.BeforeCurrentManifestPublishForTest = () =>
            {
                writes++;
                Assert(ReferenceEquals(host.Sessions.ById[b.SessionId], b) && b.Stage == PeerJoinStage.Playing &&
                    f.Transport.Refusals.Count == 0, "guest remains live up to publication");
            };
            Assert(host.TryPrepareMenuStop(), "enter the real Embedded menu stop");
            Assert(host.TrySaveAndDrainEmbeddedForMenu(null, out string error), "confirm and drain: " + error);
            savedGeneration = host.Checkpoints.CurrentGeneration;
            Assert(savedGeneration > priorGeneration && writes == 1 && host.HasSavedFinalDrain &&
                host.ConnectedPeerCount == 0 && f.Transport.Refusals.Count == 2,
                "both peers leave only after one durable stop");
            Assert(host.TryFinalizeShutdown(out _) && writes == 1, "cleanup must not create another generation");
            Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(world, out var published, out _, out var cut) &&
                cut.Generation == savedGeneration, "read the confirmed primary, not a backup");
            lastOp = cut.LastOperationId;
            CheckInventory(published);
        }

        using var reopened = new WorldServerHost(world, new NullTransport(), config, prelockedCheckpoints: null,
            standardStandaloneWorlds: true);
        Assert(reopened.Checkpoints.CurrentGeneration == savedGeneration && !reopened.RequiresStorageRecovery &&
            reopened.ConnectedPeerCount == 0 &&
            CheckpointWriter.TryLoadCurrentValidReadOnly(world, out _, out _, out var reopenedCut) &&
            reopenedCut.LastOperationId == lastOp, "continue opens the exact primary and prior session routes are gone");
        CheckInventory(reopened.Database);
        var own = JoinBootstrapCodec.Decode(reopened.Database.BuildJoinBootstrapRaw(guest, 0));
        var other = JoinBootstrapCodec.Decode(reopened.Database.BuildJoinBootstrapRaw(owner, 0));
        Assert(own.Items.Count(x => x.ItemId == beltId) == 1 &&
            !other.Items.Any(x => x.ItemId == beltId), "the reopened belt is projected only to the same holder");

        void CheckInventory(WorldDatabase data)
        {
            Assert(data.WorldEpoch == epoch, "checkpoint world epoch");
            Assert(data.Items.TryGetValue(cargoId, out var cargo), "same cargo item ID");
            Assert(cargo.Placement == ItemPlacementKind.VesselDeck && cargo.VesselId == vesselId &&
                cargo.ParentItemId == 0 && cargo.OwnerPlayerId == owner && cargo.LocalPos.Equals(local) && cargo.LocalRot.Equals(rotation) &&
                cargo.Amount == 2.5f && cargo.ItemRevision == 7,
                $"cargo: {cargo.Placement}, vessel={cargo.VesselId == vesselId}, parent={cargo.ParentItemId}, owner={cargo.OwnerPlayerId == owner}, pos={cargo.LocalPos.Equals(local)}, amount={cargo.Amount}, revision={cargo.ItemRevision}");
            Assert(data.Items.TryGetValue(beltId, out var belt), "same belt item ID");
            Assert(belt.Placement == ItemPlacementKind.PlayerBelt &&
                belt.OwnerPlayerId == owner && belt.HolderPlayerId == guest && belt.SlotKey == 1 &&
                belt.Amount == 0.75f && belt.ItemRevision == 9 && data.Players[guest].BeltItemIds[1] == beltId,
                $"belt: {belt.Placement}, owner={belt.OwnerPlayerId == owner}, holder={belt.HolderPlayerId == guest}, slot={belt.SlotKey}, amount={belt.Amount}, revision={belt.ItemRevision}, mapped={data.Players[guest].BeltItemIds[1] == beltId}");
        }
    }
}
