using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    // The leader takes the contents out of a destroyed crate before it reports the crate. The server
    // must keep them reachable, or it refuses every later state of an item it still lists inside.
    private static void TestDespawnedCrateReleasesContents(string tempRoot)
    {
        var cfg = new ServerConfig { WorldId = "crate-release", Port = 0, ShareMods = false, UseRealStarterWorld = true };
        string world = Path.Combine(tempRoot, "crate-release");
        var tx = new ModApiSmokeTransport();
        var host = new WorldServerHost(world, tx, cfg);
        uint shoreCrate, shoreItem, deckCrate, deckItem, nested, heldCrate, heldItem;
        Vector3 shore;
        try
        {
            uint net = AuthenticateModClient(host, tx, 80, IdentityCrypto.GenerateIdentity(), "A", null, out bool rejected);
            Assert(!rejected && WorldPortCatalog.TryGetPort(0, out _), "leader joined");
            WorldPortCatalog.TryGetPort(0, out var port);
            shore = new Vector3(port.X, 2, port.Z);
            SendModWireMsg(host, 80, new PlayerStateMsg { NetId = net, Frame = CoordFrame.World, Pos = shore, Rot = Quaternion.identity });
            host.Tick(host.ClockMs + 500L);
            Assert(host.Clusterer.CurrentBubbles.Values.Any(b => b.LeaderNetId == net), "active leader");

            var db = host.Database;
            var crateRot = new Quaternion(0, 1, 0, 0);
            uint Add(int prefab, ItemPlacementKind placement, Vector3 pos, uint parent = 0, Guid vessel = default)
            {
                uint id = db.AllocateItemId();
                db.Items[id] = new ItemRecord
                {
                    ItemId = id, PrefabIndex = prefab, ItemRevision = 5, Placement = placement, ParentItemId = parent, VesselId = vessel,
                    LocalPos = pos, LocalRot = parent == 0 ? crateRot : Quaternion.identity, Health = 100, Amount = 1
                };
                return id;
            }
            shoreCrate = Add(15, ItemPlacementKind.WorldShore, shore);
            shoreItem = Add(53, ItemPlacementKind.Container, Vector3.zero, shoreCrate);
            nested = Add(53, ItemPlacementKind.Container, Vector3.zero, shoreItem);

            SendModWireMsg(host, 80, new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = (int)shoreCrate });
            var released = db.Items[shoreItem];
            Assert(db.Items[shoreCrate].Placement == ItemPlacementKind.Tombstone && released.ParentItemId == 0 &&
                released.Placement == ItemPlacementKind.WorldShore && (released.LocalPos - shore).magnitude < .01f &&
                released.LocalRot.y == crateRot.y && (released.LastConfirmedPos - shore).magnitude < .01f,
                "contents of a destroyed shore crate lie where the crate stood");
            Assert(db.Items[nested].ParentItemId == shoreItem && db.Items[nested].Placement == ItemPlacementKind.Container,
                "an inner container keeps its own contents");

            var moved = shore + new Vector3(1, 0, 0);
            SendModWireMsg(host, 80, new ItemStateMsg { InstanceId = (int)shoreItem, PrefabIndex = 53, Revision = 6,
                Frame = CoordFrame.World, BoatIndex = ushort.MaxValue, Pos = moved, Rot = Quaternion.identity,
                Sold = true, Amount = 1, Health = 100, CargoPort = -1, InventorySlot = -1 });
            Assert(db.Items[shoreItem].ItemRevision == 6 && (db.Items[shoreItem].LocalPos - moved).magnitude < .01f,
                "the server accepts the next state of a released item");

            // The former leader's removal is journaled, so its release must also survive a replay.
            var vessel = db.Vessels.Values.First(v => !v.IsStored);
            var deckPos = new Vector3(.5f, 1, 2);
            deckCrate = Add(15, ItemPlacementKind.VesselDeck, deckPos, 0, vessel.VesselId);
            deckItem = Add(53, ItemPlacementKind.Container, Vector3.zero, deckCrate, vessel.VesselId);
            heldCrate = Add(15, ItemPlacementKind.PlayerHand, Vector3.zero);
            db.Items[heldCrate].LastConfirmedPos = shore;
            heldItem = Add(53, ItemPlacementKind.Container, Vector3.zero, heldCrate);
            host.WriteEmbeddedCheckpoint();
            host.Economy.CommitFormerLeaderDespawn(db.Items[deckCrate], 1);
            host.Economy.CommitFormerLeaderDespawn(db.Items[heldCrate], 1);
            Check(db, "live");
            void Check(WorldDatabase at, string when)
            {
                var deck = at.Items[deckItem];
                Assert(deck.ParentItemId == 0 && deck.Placement == ItemPlacementKind.VesselDeck && deck.VesselId == vessel.VesselId &&
                    (deck.LocalPos - deckPos).magnitude < .01f && deck.LastConfirmedKind == SupportAnchorKind.Vessel &&
                    deck.LastConfirmedVesselId == vessel.VesselId, when + ": contents of a deck crate stay on that deck");
                var held = at.Items[heldItem];
                Assert(held.ParentItemId == 0 && held.Placement == ItemPlacementKind.WorldShore &&
                    (held.LocalPos - shore).magnitude < .01f, when + ": contents of a carried crate return to its last support");
            }
            host.SimulateCrashDispose();
            host = new WorldServerHost(world, new ModApiSmokeTransport(), cfg);
            Check(host.Database, "replayed");
        }
        finally { host.SimulateCrashDispose(); }
    }
}
