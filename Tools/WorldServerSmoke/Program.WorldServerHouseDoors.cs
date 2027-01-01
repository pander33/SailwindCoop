using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestWorldServerHouseDoors(string root)
    {
        const ushort door = 0x2A03;
        const uint owner = 67, witness = 68, visitor = 69;
        var cfg = new ServerConfig { WorldId = "door-worldserver", Port = 0, RequireScopedAuthorityV1 = true, UseRealStarterWorld = false };
        var world = Path.Combine(root, cfg.WorldId);
        var wire = new CapturingTransport();
        Guid retainedId;
        using (var host = new WorldServerHost(world, wire, cfg))
        {
            host.Tick(50);
            var first = ScopedBegin(host, cfg, wire, owner, Vector3.zero);
            ScopedSend(host, owner, new HouseDoorMsg { Door = door, Open = true });
            Assert(!host.HouseDoorStatesInternal.ContainsKey(door),
                "A bootstrapping player cannot publish a door target");
            void Join(ScopedJoinKey key)
            {
                ScopedSceneReady(host, key);
                ScopedSend(host, key.Session, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, key)));
                Assert(host.Sessions.ById[key.Session].Stage == PeerJoinStage.Playing, "The player is admitted by WorldServer");
            }
            Join(first);
            Join(ScopedBegin(host, cfg, wire, witness, new Vector3(15f, 0f, 0f)));
            for (int i = 0; i < 16; i++) host.StepClustering(1000 + i * 250, forceRun: true);
            Assert(host.Sessions.ById[owner].Routing.BubbleId != 0 &&
                host.Sessions.ById[owner].Routing.BubbleId == host.Sessions.ById[witness].Routing.BubbleId,
                "The two players share a bubble");
            void Expect(uint sid, bool open) => Assert(wire.Sent.Any(p => p.SessionId == sid &&
                p.Channel == PeerExt.InteractiveChannel && p.Method == DeliveryMethod.ReliableOrdered &&
                p.Msg is HouseDoorMsg m && m.Door == door && m.Open == open),
                "WorldServer must send the absolute " + (open ? "open" : "closed") + " target to " + sid);

            wire.Sent.Clear();
            ScopedSend(host, owner, new HouseDoorMsg { Door = door, Open = true });
            Expect(witness, true);
            Assert(!wire.Sent.Any(p => p.SessionId == owner && p.Msg is HouseDoorMsg), "The player's local click is not echoed");
            wire.Sent.Clear();
            ScopedSend(host, witness, new HouseDoorMsg { Door = door, Open = false });
            Expect(owner, false);
            Assert(!host.HouseDoorStatesInternal[door], "The server retains the closed target, not merely open markers");

            var player = host.Database.Players[host.Sessions.ById[owner].PlayerId];
            var crew = host.Database.Crews[player.CrewId];
            var port = WorldPortCatalog.Ports.First();
            VesselRecord AddBoat(ushort slot)
            {
                var boat = new VesselRecord
                {
                    BoatIndex = slot, PrefabIndex = 30, VesselId = Guid.NewGuid(),
                    OwnerCrewId = crew.CrewId, OriginalOwnerPlayerId = player.PlayerId,
                    RealPos = new Vector3(port.X, 0, port.Z)
                };
                host.Database.Vessels.Add(boat.VesselId, boat);
                host.Database.VesselByBoatIndex.Add(slot, boat.VesselId);
                crew.OwnedVesselIds.Add(boat.VesselId);
                return boat;
            }
            HouseDoorMsg Click(VesselRecord boat, bool open) => new HouseDoorMsg
                { BoatIndex = boat.BoatIndex, VesselId = boat.VesselId, Generation = boat.Generation, Door = 4, Open = open };
            void SetCabin(VesselRecord boat, bool open) => ScopedSend(host, owner, Click(boat, open));
            bool Received(uint sid, VesselRecord boat, bool open) => wire.Sent.Any(p => p.SessionId == sid &&
                p.Channel == PeerExt.InteractiveChannel && p.Method == DeliveryMethod.ReliableOrdered &&
                p.Msg is HouseDoorMsg m && m.BoatIndex == boat.BoatIndex && m.VesselId == boat.VesselId &&
                m.Door == 4 && m.Open == open);

            var stock = AddBoat(30);
            stock.IsStarterVessel = true;
            retainedId = stock.VesselId;
            var clone = AddBoat(10040);
            SetCabin(stock, false);
            SetCabin(clone, true);
            Assert(Received(witness, stock, false) && Received(witness, clone, true) && Received(owner, clone, true) &&
                host.HouseDoorStatesInternal.Count == 1, "Stock and cloned cabins have independent targets outside island keys");
            var late = ScopedBegin(host, cfg, wire, visitor, new Vector3(9000f, 0f, 0f));
            var beforeRefit = Click(clone, false);
            clone.Generation++;
            Assert(clone.CabinDoors.Contains(4), "A refit retains the open cabin");
            ScopedSend(host, owner, beforeRefit);
            Assert(Received(witness, clone, false) && Received(owner, clone, false) &&
                clone.CabinDoors == null && stock.CabinDoors == null,
                "A close across an ordinary refit reaches live peers and releases the last open marker");
            wire.Sent.Clear();
            Join(late);
            Expect(visitor, false);
            int CabinFrames(uint sid) => wire.Sent.Count(p => p.SessionId == sid && p.Msg is HouseDoorMsg m && m.BoatIndex != 0);
            Assert(CabinFrames(visitor) == 0, "Closed cabins need no admission replay");
            wire.Sent.Clear();
            SetCabin(clone, true);
            Assert(Received(visitor, clone, true), "A moving boat's target reaches observers outside the sender's bubble");
            var moving = host.Sessions.ById[visitor];
            var previousBubble = moving.Routing.BubbleId;
            wire.Sent.Clear();
            moving.Routing.RealPos = new Vector3(12, 0, 0);
            for (int i = 0; i < 32; i++) host.StepClustering(6000 + i * 500, forceRun: true);
            Assert(moving.Routing.BubbleId != previousBubble && moving.Routing.BubbleId == host.Sessions.ById[owner].Routing.BubbleId,
                "The visitor changed bubbles");
            Expect(visitor, false);
            Assert(CabinFrames(visitor) == 0, "A bubble transition replays island doors without global cabin targets");

            SetCabin(stock, true);
            var refresh = ScopedBegin(host, cfg, wire, 71, new Vector3(18000, 0, 0));
            ScopedSceneReady(host, refresh);
            var fence = ScopedFence(wire, refresh);
            var beforeStorage = Click(stock, true);
            Assert(host.Economy.StoreIdleStarterVessel(stock.VesselId, 23000, out var stored) &&
                stored.IsStored && stored.CabinDoors == null, "Storage clears the stock cabin");
            SetCabin(stock, true);
            Assert(stored.CabinDoors == null, "Stored hulls reject stale clicks");
            wire.Sent.Clear();
            ScopedSend(host, refresh.Session, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fence));
            Assert(ScopedSent(wire, refresh.Session, ScopedAuthorityOp.JoinRefresh).Length == 1 &&
                host.Sessions.ById[refresh.Session].Stage == PeerJoinStage.Playing &&
                CabinFrames(refresh.Session) == 1 && Received(refresh.Session, clone, true),
                "JoinRefresh admits with exactly the remaining active cabin target");
            Assert(host.Economy.RestoreStoredVesselsForPlayer(player.PlayerId, 24000, out var restored) &&
                restored.Any(v => v.VesselId == retainedId && !v.IsStored && v.CabinDoors == null),
                "Restore keeps the vessel identity with a closed cabin");
            wire.Sent.Clear();
            ScopedSend(host, owner, beforeStorage);
            Assert(stock.CabinDoors == null && !wire.Sent.Any(p => p.Msg is HouseDoorMsg),
                "A captured pre-storage click delivered after starter restoration cannot reopen the cabin");
            SetCabin(stock, true);
            Assert(Received(witness, stock, true), "The restored manifest allows fresh clicks");
            var beforeQuarantine = Click(stock, true);
            void Admin(string action, long now) => host.Economy.CommitAdminVessel(stock, action, Guid.NewGuid().ToString("N"),
                Convert.ToBase64String(new byte[32]), "", stock.RealPos, default, now);
            Admin("quarantine", 24100);
            Admin("restore", 24200);
            wire.Sent.Clear();
            ScopedSend(host, owner, beforeQuarantine);
            Assert(!stock.IsStored && stock.CabinDoors == null && !wire.Sent.Any(p => p.Msg is HouseDoorMsg),
                "An independent admin restore also fences an in-flight pre-quarantine click");
            Assert(host.Economy.SellCrewVessel(player.PlayerId, clone.VesselId, clone.BoatIndex, null, null, 25000,
                out _, out _, out string error) && !host.Database.Vessels.ContainsKey(clone.VesselId) &&
                !host.Database.VesselByBoatIndex.ContainsKey(clone.BoatIndex), "Sell the open cabin: " + error);
            var replacement = AddBoat(clone.BoatIndex);
            wire.Sent.Clear();
            SetCabin(clone, false);
            Assert(replacement.CabinDoors == null && !wire.Sent.Any(p => p.Msg is HouseDoorMsg),
                "Delayed door requests cannot target a replacement vessel in a recycled slot");
            SetCabin(stock, true);
            Assert(host.Database.Vessels[retainedId].CabinDoors.Contains(4), "Checkpoint a live open cabin on a retained hull");
            long generation = host.WriteEmbeddedCheckpoint().Generation;
            Assert(generation > 0, "Checkpoint the actual retained door state");
            host.SimulateCrashDispose(); // Do not exercise the shutdown save.
        }

        var restartedWire = new CapturingTransport();
        using (var restarted = new WorldServerHost(world, restartedWire, cfg))
        {
            restarted.Tick(50);
            Assert(restarted.Database.Vessels.TryGetValue(retainedId, out var retained) && !retained.IsStored &&
                retained.CabinDoors == null, "Restart retains the active vessel without session door targets");
            var key = ScopedBegin(restarted, cfg, restartedWire, 70, Vector3.zero);
            ScopedSceneReady(restarted, key);
            ScopedSend(restarted, key.Session, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(restartedWire, key)));
            Assert(!restartedWire.Sent.Any(p => p.Msg is HouseDoorMsg cabin && cabin.BoatIndex != 0) &&
                !restarted.HouseDoorStatesInternal[door] &&
                restartedWire.Sent.Any(p => p.SessionId == key.Session && p.Msg is HouseDoorMsg m && m.Door == door && !m.Open),
                "After a restart the next scoped join receives the saved closed target");
        }
    }
}
