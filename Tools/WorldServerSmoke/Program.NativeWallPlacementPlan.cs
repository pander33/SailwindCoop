using System;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestNativeWallPlacementPlan()
    {
        const uint itemId = 3117u;
        const uint bubble = 8u, epoch = 5u;
        const NativeWallFrame frame = NativeWallFrame.VesselWalkColV1;
        var db = WorldDatabase.CreateDefault("native-wall-plan");
        var boat = db.AddStarterVessel(90, new Vector3(10000f, 4f, 15000f));
        boat.AssignedBubbleId = bubble;
        boat.SimState = VesselSimState.Simulated;
        var actorId = Guid.Parse("2529efcd-2056-46ce-b5f0-b938799cbb46");
        var ownerId = Guid.Parse("e7a9a065-465c-4569-863a-e4eb33ad62ec");
        var actor = db.GetOrCreatePlayer(actorId, "Sailor", "");
        var other = db.GetOrCreatePlayer(ownerId, "Owner", "");
        void Aboard(PlayerRecord p, uint net)
        {
            p.IsOnline = true;
            p.CurrentNetId = net;
            p.CurrentBubbleId = bubble;
            p.SupportKind = SupportAnchorKind.Vessel;
            p.SupportVesselId = boat.VesselId;
            p.SupportBoatIndex = boat.BoatIndex;
        }
        Aboard(actor, 10u);
        Aboard(other, 11u);
        var hand = new ItemRecord
        {
            ItemId = itemId, PrefabIndex = 79, ItemRevision = 19, LifecycleRevision = 4,
            Placement = ItemPlacementKind.PlayerHand, VesselId = boat.VesselId, HolderPlayerId = actorId,
            OwnerPlayerId = ownerId, AccessMode = ItemAccessMode.Personal, LocalPos = new Vector3(-3f, 7f, 9f),
            ExtraValues = new float[] { 1f, 2f, 3f, 4f, 5f },
        };
        db.Items.Add(itemId, hand);
        var look = new NativeWallHullPose(new Vector3(2f, 1f, 3f), new Quaternion(0f, .6f, 0f, .8f));
        NativeWallBasis Basis(ItemRecord row, ulong session = 61UL, uint routeEpoch = epoch) =>
            new NativeWallBasis(session, db.WorldEpoch, boat.VesselId, boat.BoatIndex, boat.Generation,
                bubble, routeEpoch, (int)row.ItemId, row.PrefabIndex, row.ItemRevision, row.LifecycleRevision);
        NativeWallChange Place(NativeWallBasis basis) => new NativeWallChange(NativeWallAction.Place, frame, basis, look);
        NativeWallChange Pick(NativeWallBasis basis) => new NativeWallChange(NativeWallAction.Detach, frame, basis, look);
        bool Plan(Guid picker, NativeWallBasis verified, NativeWallChange change, NativeWallMountMark? mark = null) =>
            NativeWallPlacementPlanner.TryPlan(db, picker, verified, change, mark, out _);
        var initial = Basis(hand);

        Assert(!Plan(actorId, initial, Place(initial)), "generic WST7 storage is never a placement-plan source");
        db.InitializeDurableCommandWorld((DurableWorldFeatures)7);
        Assert(!Plan(actorId, initial, Place(initial)), "existing WST8 marker 7 does not opt into native walls");
        db.InitializeDurableCommandWorld(DurableWorldFeatures.NativeLampSocketsV1 | DurableWorldFeatures.NativeWallsV1);
        Assert(!Plan(ownerId, initial, Place(initial)) &&
            !Plan(actorId, Basis(hand, session: 62UL), Place(initial)) &&
            !Plan(actorId, Basis(hand, routeEpoch: epoch + 1), Place(initial)) &&
            !Plan(actorId, initial, new NativeWallChange(NativeWallAction.Place, 0, initial, look)) &&
            !Plan(actorId, initial, new NativeWallChange(NativeWallAction.Place, frame, initial,
                new NativeWallHullPose(new Vector3(float.NaN, 0f, 0f), Quaternion.identity))) &&
            !Plan(actorId, initial, new NativeWallChange(NativeWallAction.Place, frame, initial,
                new NativeWallHullPose(look.Position, new Quaternion(0f, 0f, 0f, 0f)))),
            "wrong actor, stale route, unknown frame or invalid pose produces no plan");
        actor.SupportKind = SupportAnchorKind.Shore;
        Assert(!Plan(actorId, initial, Place(initial)), "actor needs a currently witnessed place on this hull");
        Aboard(actor, 10u);
        boat.PrefabIndex = 101;
        Assert(!Plan(actorId, initial, Place(initial)), "unknown body layout never takes a hull-local pose as body-local");
        boat.PrefabIndex = 90;

        Assert(NativeWallPlacementPlanner.TryPlan(db, actorId, initial, Place(initial), null, out var planned) &&
            planned.NextMark.HasValue && planned.Next.Placement == ItemPlacementKind.Fixture &&
            planned.Next.NativeSocket == NativeSocketKind.None && planned.Next.ParentItemId == 0 &&
            planned.Next.HolderPlayerId == Guid.Empty && planned.Next.OwnerPlayerId == ownerId &&
            // All native hulls have a -90-degree yaw relative to the body;
            // this one also has an elevation and a -Z root offset.
            (planned.Next.LocalPos - new Vector3(-3f, 2.55f, 1f)).sqrMagnitude < .000000001f &&
            Math.Abs(planned.Next.LocalRot.y + .14142136f) < .00001f &&
            planned.Next.LastConfirmedPos.Equals(planned.Next.LocalPos) &&
            planned.Next.ItemRevision == 20 && planned.Next.LifecycleRevision == 5,
            "known hull offset converts the exact native pose, without duplicating or transferring ownership");
        Assert(db.Items[itemId] == hand && hand.Placement == ItemPlacementKind.PlayerHand &&
            hand.ItemRevision == 19 && hand.LocalPos.x == -3f && db.LastOperationId == 0 &&
            !ReferenceEquals(planned.Next.ExtraValues, hand.ExtraValues),
            "planning leaves the actual item, save and operation counters untouched");

        // Emulate the resulting row without invoking the WAL in this pure plan test.
        var mounted = planned.Next;
        var mark = planned.NextMark;
        db.Items[itemId] = mounted;
        var after = Basis(mounted, session: 62UL);
        Assert(!NativeWallPlacementPlanner.TryResolveMount(db, itemId, null, out _) &&
            !Plan(ownerId, after, Pick(after)), "even a matching old fixture row and position cannot infer a typed mount");
        var lookalike = mounted.Clone();
        lookalike.ItemId = itemId + 1;
        db.Items.Add(lookalike.ItemId, lookalike);
        Assert(!NativeWallPlacementPlanner.TryResolveMount(db, lookalike.ItemId, mark, out _),
            "another fixture on this hull with the same pose and lifecycle cannot borrow this mark");
        db.Items.Remove(lookalike.ItemId);
        boat.SimState = VesselSimState.Parked;
        Assert(NativeWallPlacementPlanner.TryResolveMount(db, itemId, mark, out var resolved) &&
            look.Matches(resolved) && !Plan(ownerId, after, Pick(after), mark),
            "cold projection reads the canonical walk/hull pose, but cannot take while parked");
        boat.SimState = VesselSimState.Simulated;

        var nested = new ItemRecord { ItemId = 3120u, PrefabIndex = 110, ParentItemId = itemId,
            Placement = ItemPlacementKind.Fixture, NativeSocket = NativeSocketKind.VanillaLamp, VesselId = boat.VesselId };
        db.Items.Add(nested.ItemId, nested);
        Assert(!Plan(ownerId, after, Pick(after), mark), "a lamp socket child requires a separate compound command");
        db.Items.Remove(nested.ItemId);
        var busyHand = new ItemRecord { ItemId = 3121u, PrefabIndex = 85, Placement = ItemPlacementKind.PlayerHand,
            HolderPlayerId = ownerId, VesselId = boat.VesselId };
        db.Items.Add(busyHand.ItemId, busyHand);
        Assert(!Plan(ownerId, after, Pick(after), mark), "a committed hand may not receive a second item");
        db.Items.Remove(busyHand.ItemId);

        boat.Generation++;
        var refit = Basis(mounted, session: 62UL);
        Assert(!NativeWallPlacementPlanner.TryResolveMount(db, itemId, mark, out _) &&
            !Plan(ownerId, refit, Pick(refit), mark), "one cannot detach with a pre-refit contact proof");
        boat.Generation--;
        Assert(!Plan(ownerId, after, new NativeWallChange(NativeWallAction.Detach, frame, after,
            new NativeWallHullPose(new Vector3(3f, 1f, 3f), look.Rotation)), mark), "stale or different contact cannot detach");
        mounted.Nailed = true;
        Assert(!Plan(ownerId, after, Pick(after), mark) &&
            NativeWallPlacementPlanner.TryResolveMount(db, itemId, mark, out _),
            "hammer state preserves typed projection but prevents picking up the nailed item");
        mounted.Nailed = false;

        Assert(NativeWallPlacementPlanner.TryPlan(db, ownerId, after, Pick(after), mark, out var toHand) &&
            !toHand.NextMark.HasValue && toHand.Next.Placement == ItemPlacementKind.PlayerHand &&
            toHand.Next.HolderPlayerId == ownerId && toHand.Next.LifecycleRevision == 6 &&
            toHand.Next.LocalPos.Equals(mounted.LocalPos),
            "detach transfers only current custody and retains the exact accepted last recovery anchor");
        db.Items[itemId] = toHand.Next;
        var next = Basis(toHand.Next, session: 62UL);
        Assert(!Plan(ownerId, after, Pick(after), mark), "the prior pickup is stale");
        Assert(NativeWallPlacementPlanner.TryPlan(db, ownerId, next, Place(next), null, out var remounted),
            "fresh held placement can make a new lifecycle");
        db.Items[itemId] = remounted.Next;
        var newest = Basis(remounted.Next, session: 62UL);
        Assert(!Plan(ownerId, newest, Pick(newest), mark) && Plan(ownerId, newest, Pick(newest), remounted.NextMark),
            "an old mark cannot detach even the same item from the same coordinate in a new lifecycle");
    }
}
