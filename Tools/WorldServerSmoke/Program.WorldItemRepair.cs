using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.Tools;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestWorldItemRepairPlan()
    {
        var db = new WorldDatabase();
        var ship = new VesselRecord { VesselId = Guid.NewGuid(), BoatIndex = 10060, PrefabIndex = 10 };
        db.Vessels[ship.VesselId] = ship;
        uint next = 100;
        ItemRecord Add(int prefab, Vector3 pos, ItemPlacementKind placement = ItemPlacementKind.VesselDeck, uint parent = 0)
        {
            var item = new ItemRecord { ItemId = next++, PrefabIndex = prefab, Placement = placement, ParentItemId = parent, LocalPos = pos,
                VesselId = placement == ItemPlacementKind.WorldShore ? Guid.Empty : ship.VesselId, LocalRot = Quaternion.identity };
            db.Items[item.ItemId] = item;
            return item;
        }
        Vector3 At(float x) => new Vector3(x, 1, 0);

        var deadCrate = Add(15, At(0), ItemPlacementKind.Tombstone);
        var food = Add(52, Vector3.zero, ItemPlacementKind.Container, deadCrate.ItemId);
        var fullCrate = Add(15, At(.1f));
        var kept = Add(52, Vector3.zero, ItemPlacementKind.Container, fullCrate.ItemId);
        var emptyCrate = Add(15, At(.2f));
        var lostCrate = Add(8, At(5), ItemPlacementKind.Tombstone);
        var lost = Add(53, Vector3.zero, ItemPlacementKind.Container, lostCrate.ItemId);

        var cargo = Add(213, At(10)); cargo.MissionIndex = 0; cargo.AccessMode = ItemAccessMode.Crew; cargo.OwnerCrewId = Guid.NewGuid();
        var cargoCopy = Add(213, At(10.01f));
        var neighbour = Add(213, At(11)); // an ordinary second crate
        var mineA = Add(79, At(20)); mineA.AccessMode = ItemAccessMode.Personal; mineA.OwnerPlayerId = Guid.NewGuid();
        var mineB = Add(79, At(20)); mineB.AccessMode = ItemAccessMode.Personal; mineB.OwnerPlayerId = mineA.OwnerPlayerId;

        var hook = Add(79, At(30));
        var torn = Add(92, new Vector3(0, 406, 0), ItemPlacementKind.WorldShore);
        var hung = Add(92, At(30));
        var goodHook = Add(79, At(32));
        var deadHook = Add(79, At(33), ItemPlacementKind.Tombstone);
        var deadTool = Add(92, At(34), ItemPlacementKind.Tombstone);
        var otherHook = Add(79, At(35));
        var hill = Add(145, new Vector3(0, 45, 0), ItemPlacementKind.WorldShore);
        using (var blob = new MemoryStream())
        {
            var bonds = new[] { (hook, torn), (goodHook, hung), (deadHook, neighbour), (otherHook, deadTool) };
            var w = new BinaryWriter(blob);
            w.Write(0u); w.Write(bonds.Length);
            foreach (var (h, i) in bonds)
            {
                w.Write((byte)HookAttachmentKind.Item); w.Write(true); w.Write(ship.BoatIndex);
                w.Write((int)h.ItemId); w.Write(h.PrefabIndex); w.Write((int)i.ItemId); w.Write(i.PrefabIndex);
            }
            db.Sidecars[ServerModCompatCoordinator.SidecarHooksHangMore] = blob.ToArray();
        }

        var plan = ItemRepairPlan.Build(db);
        var back = plan.Moves.Single(m => m.Item == food.ItemId);
        Assert(back.Crate == emptyCrate.ItemId, "contents return to the empty replacement, never to a crate that is in use");
        var loose = plan.Moves.Single(m => m.Item == lost.ItemId);
        Assert(loose.Crate == 0 && loose.Vessel == ship.VesselId, "contents without a replacement crate go to the deck of their ship");
        var fallen = plan.Moves.Single(m => m.Item == torn.ItemId);
        Assert(fallen.Crate == 0 && fallen.Vessel == ship.VesselId, "a tool torn off its hook returns to the ship of that hook");
        Assert(plan.Moves.Count == 3 && !plan.Moves.Any(m => m.Item == hill.ItemId || m.Item == kept.ItemId), "healthy items do not move");
        Assert(plan.Duplicates.Count == 1 && plan.Duplicates[0].Key == cargoCopy.ItemId && plan.Duplicates[0].Value == cargo.ItemId,
            "only the ownerless copy is thrown away, never mission cargo, a neighbour or a personal item");
        Assert(plan.Notes.Any(n => n.Contains(mineA.ItemId.ToString()) && n.Contains(mineB.ItemId.ToString())), "an uncertain pair is reported");
        Assert(plan.Unhook.OrderBy(x => x).SequenceEqual(new[] { torn.ItemId, deadHook.ItemId, deadTool.ItemId }.OrderBy(x => x)),
            "only links to a dead or departed end are dropped");
    }
}
