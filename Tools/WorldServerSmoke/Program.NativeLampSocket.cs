using System;
using System.IO;
using System.Linq;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestNativeLampSocketPlans()
    {
        var world = new WorldDatabase { SchemaVersion = WorldDatabase.DurableCommandSchemaVersion };
        Guid actor = Guid.NewGuid(), vesselId = Guid.NewGuid(), owner = Guid.NewGuid();
        world.GetOrCreatePlayer(actor, "Sailor", "");
        var vessel = new VesselRecord { VesselId = vesselId, BoatIndex = 21, Generation = 3 };
        world.Vessels.Add(vesselId, vessel);
        var hook = new ItemRecord
        {
            ItemId = 12, PrefabIndex = 231, Placement = ItemPlacementKind.VesselDeck, Nailed = true,
            VesselId = vesselId, LocalPos = new Vector3(1, 2, 3), LocalRot = Quaternion.identity,
        };
        var lamp = new ItemRecord
        {
            ItemId = 13, PrefabIndex = 245, Placement = ItemPlacementKind.PlayerHand, HolderPlayerId = actor,
            OwnerPlayerId = owner, VesselId = vesselId, Amount = 0.5f, Health = 84f,
        };
        world.Items.Add(hook.ItemId, hook);
        world.Items.Add(lamp.ItemId, lamp);
        NativeLampSocketChange Change(NativeLampSocketAction action, ItemRecord item) =>
            new NativeLampSocketChange(action, vesselId, vessel.Generation, item.ItemId, item.PrefabIndex,
                item.ItemRevision, item.LifecycleRevision, hook.ItemId, hook.PrefabIndex, hook.ItemRevision, hook.LifecycleRevision);

        var request = Change(NativeLampSocketAction.AttachFromHand, lamp);
        byte[] wire = request.Encode();
        Assert(NativeLampSocketChange.TryDecode(wire, out var decoded) && decoded.Encode().SequenceEqual(wire) &&
               !NativeLampSocketChange.TryDecode(wire.Take(wire.Length - 1).ToArray(), out _) &&
               !NativeLampSocketChange.TryDecode(wire.Concat(new byte[] { 0 }).ToArray(), out _),
            "typed facts accept only one exact version/size");
        var badVersion = (byte[])wire.Clone(); badVersion[0]++;
        Assert(!NativeLampSocketChange.TryDecode(badVersion, out _), "unknown facts version cannot write placement");

        world.SchemaVersion = WorldDatabase.CurrentSchemaVersion;
        Assert(!NativeLampSocketPlacement.TryPlan(world, actor, decoded, out _), "legacy layout does not plan typed writes");
        world.SchemaVersion = WorldDatabase.DurableCommandSchemaVersion;
        vessel.Generation++;
        Assert(!NativeLampSocketPlacement.TryPlan(world, actor, decoded, out _), "old hull generation cannot repair a socket");
        vessel.Generation--;
        hook.Nailed = false;
        Assert(!NativeLampSocketPlacement.TryPlan(world, actor, decoded, out _), "a loose hook is not a mounted deck support");
        hook.Nailed = true;
        Assert(!NativeLampSocketPlacement.TryPlan(world, owner, decoded, out _), "being the economic owner is not hand custody");
        Assert(NativeLampSocketPlacement.TryPlan(world, actor, decoded, out var attached) &&
               lamp.ParentItemId == 0 && lamp.Placement == ItemPlacementKind.PlayerHand &&
               attached.Placement == ItemPlacementKind.Fixture && attached.NativeSocket == NativeSocketKind.VanillaLamp &&
               attached.ParentItemId == hook.ItemId && attached.HolderPlayerId == Guid.Empty &&
               attached.OwnerPlayerId == owner && attached.Amount == 0.5f && attached.Health == 84f &&
               attached.ItemRevision == 2 && attached.LifecycleRevision == 2 && attached.LastConfirmedPos == hook.LocalPos,
            "attach must be side-effect free until commit and preserve the original item and ownership");
        world.Items[lamp.ItemId] = attached;
        Assert(!NativeLampSocketPlacement.TryPlan(world, actor, decoded, out _), "a stale detach-equivalent revision cannot reapply");
        var second = lamp.Clone();
        second.ItemId = 14;
        world.Items.Add(second.ItemId, second);
        Assert(!NativeLampSocketPlacement.TryPlan(world, actor, Change(NativeLampSocketAction.AttachFromHand, second), out _) &&
               !NativeLampSocketPlacement.TryPlan(world, actor, Change(NativeLampSocketAction.DetachToHand, attached), out _),
            "one native socket cannot take a second occupant and detach cannot steal a live hand");
        second.Placement = ItemPlacementKind.Tombstone;
        Assert(NativeLampSocketPlacement.TryPlan(world, actor, Change(NativeLampSocketAction.DetachToHand, attached), out var detached) &&
               detached.Placement == ItemPlacementKind.PlayerHand && detached.NativeSocket == NativeSocketKind.None &&
               detached.HolderPlayerId == actor && detached.ParentItemId == 0 && detached.ItemRevision == 3 &&
               detached.OwnerPlayerId == owner, "only exact detach moves the same item to the actual recipient's hand");
        byte[] section;
        using (var stream = new MemoryStream())
        using (var writer = new BinaryWriter(stream))
        {
            NativeLampSocketSnapshot.Write(writer, world);
            section = stream.ToArray();
        }
        var restored = world.CloneSnapshot();
        restored.Items[attached.ItemId].NativeSocket = NativeSocketKind.None; // legacy-compatible item rows carry no typed declaration
        void Read(WorldDatabase db, byte[] bytes)
        {
            using var stream = new MemoryStream(bytes, false);
            using var reader = new BinaryReader(stream);
            NativeLampSocketSnapshot.Read(reader, db);
        }
        var corrupt = restored.CloneSnapshot();
        corrupt.Items[hook.ItemId].Placement = ItemPlacementKind.Tombstone;
        AssertLayoutRefused(() => Read(corrupt, section));
        AssertLayoutRefused(() => Read(restored, section.Take(section.Length - 1).ToArray()));
        Assert(restored.Items[attached.ItemId].NativeSocket == NativeSocketKind.None,
            "invalid snapshot cannot apply part of an attachment");
        Read(restored, section);
        Assert(restored.Items[attached.ItemId].NativeSocket == NativeSocketKind.VanillaLamp &&
               restored.Items[attached.ItemId].ParentItemId == hook.ItemId,
            "explicit typed section retains only the original stable attachment, with no inference");
    }
}
