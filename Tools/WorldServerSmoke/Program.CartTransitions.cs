using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private sealed class CartWorld : IDisposable
    {
        internal readonly CapturingTransport Wire = new CapturingTransport();
        internal readonly WorldServerHost Host;
        internal readonly Vector3 At = new Vector3(100, 2, 100);
        internal readonly WorldClientSession A, B, M;
        internal CartWorld(string root, string name)
        {
            var cfg = new ServerConfig { WorldId = name, Port = 0, UseRealStarterWorld = false,
                RequireScopedAuthorityV1 = true, PauseWhenEmpty = false };
            Host = new WorldServerHost(Path.Combine(root, name), Wire, cfg);
            Host.Tick(50);
            WorldClientSession Join(uint sid)
            {
                var key = ScopedBegin(Host, cfg, Wire, sid, At);
                ScopedSceneReady(Host, key);
                ScopedSend(Host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(Wire, key)));
                return Host.Sessions.ById[sid];
            }
            A = Join(80); B = Join(81); M = Join(82);
            Elect(A);
        }

        internal void Elect(WorldClientSession next)
        {
            foreach (var session in Host.Sessions.ById.Values)
                session.ScopedLeaseBackoffUntilMs = session == next ? 0 : long.MaxValue;
            Host.Tick(Host.ClockMs + 300);
            Host.StepClustering(Host.CurrentLogicMsExternal(), forceRun: true);
            Assert(Host.Clusterer.CurrentBubbles.Values.Single().LeaderNetId == next.NetId, "cart leader elected");
        }

        internal ItemRecord Add(ItemRecord parent = null, Guid? cart = null)
        {
            var row = new ItemRecord
            {
                ItemId = Host.Database.AllocateItemId(), PrefabIndex = 29, IsSold = true,
                Placement = parent == null ? ItemPlacementKind.WorldShore : ItemPlacementKind.Container,
                ParentItemId = parent?.ItemId ?? 0, ItemRevision = 1, Health = 81, Amount = 2,
                SceneKey = cart.HasValue ? VanillaSaveImporter.EncodeItemMetadataKey(0, 101) : "",
                CargoCarrierOwnerPlayerId = cart ?? Guid.Empty, DaysInStorage = cart.HasValue ? 4 : 0,
                LocalPos = At, LastConfirmedPos = At, LocalRot = Quaternion.identity, LastConfirmedRot = Quaternion.identity,
                LastConfirmedKind = SupportAnchorKind.Shore
            };
            Host.Database.Items.Add(row.ItemId, row);
            return row;
        }

        public void Dispose() => Host.Dispose();
    }

    private static void TestFormerLeaderMemberCartDeposit(string root)
    {
        using var w = new CartWorld(root, "former-member-cart");
        var host = w.Host;
        var m = w.M;

        var policies = new[] { ItemOwnershipPolicy.Open, ItemOwnershipPolicy.CoopProtected, ItemOwnershipPolicy.StrictPersonal };
        var rows = (from policy in policies
                    from mode in new[] { ItemAccessMode.Public, ItemAccessMode.Crew, ItemAccessMode.Personal }
                    select (policy, mode, item: w.Add())).ToArray();
        foreach (var row in rows)
            ItemAccessPolicyEngine.SetAccess(row.item, row.mode, row.mode == ItemAccessMode.Crew
                ? host.Database.Players[m.PlayerId].CrewId : m.PlayerId);
        var unknown = w.Add(); var own = w.Add(); var changed = w.Add();
        var repeated = w.Add();
        w.Elect(w.B);
        static void Deposit(CartWorld world, ItemRecord item, uint actor) => ScopedSend(world.Host, world.A.SessionId, new ItemStateMsg
        {
            InstanceId = (int)item.ItemId, PrefabIndex = item.PrefabIndex, Revision = 2, Sold = true,
            Requester = actor, RequestId = 42, CargoPort = 1, HolderNetId = 0, CrateId = 0, InventorySlot = -1,
            Frame = CoordFrame.World, BoatIndex = ushort.MaxValue, Pos = Vector3.zero, Rot = Quaternion.identity,
            Amount = 2, Health = 81
        });
        var livePos = m.Routing.RealPos = w.At + new Vector3(5, 0, 0);
        foreach (var row in rows)
        {
            host.Economy.OwnershipPolicy = row.policy;
            w.Wire.Sent.Clear();
            Deposit(w, row.item, m.NetId);
            Assert(row.item.CargoCarrierOwnerPlayerId == m.PlayerId && row.item.LocalPos == livePos,
                "late member deposit uses member and live position " + row.policy + " " + row.mode);
            Assert(w.Wire.Sent.Count(p => p.SessionId == m.SessionId && p.Msg is ItemStateMsg s &&
                s.InstanceId == row.item.ItemId && s.Requester == 0 && s.RequestId == 0) == 1 &&
                !w.Wire.Sent.Any(p => p.SessionId != m.SessionId && p.Msg is ItemStateMsg),
                "only owner receives state and no stale ACK");
            w.Wire.Sent.Clear();
            Deposit(w, row.item, m.NetId);
            Assert(w.Wire.Sent.Count == 0, "duplicate did not relay");
        }
        Deposit(w, unknown, 90001);
        changed.ItemRevision++;
        Deposit(w, changed, m.NetId);
        Assert(unknown.ItemRevision == 1 && changed.CargoCarrierOwnerPlayerId == Guid.Empty, "unknown or changed rejected");
        Deposit(w, own, 0);
        Assert(own.CargoCarrierOwnerPlayerId == w.A.PlayerId, "zero requester is former leader");
        w.Elect(w.A);
        w.Elect(w.B);
        Deposit(w, repeated, m.NetId);
        Assert(repeated.ItemRevision == 1, "second shore demotion without Ready cannot reapply");

        using var splitWorld = new CartWorld(root, "former-member-split");
        host = splitWorld.Host;
        m = splitWorld.M;
        var cutPos = m.Routing.RealPos = splitWorld.At + new Vector3(3, 0, 0);
        var split = splitWorld.Add(); var disconnected = splitWorld.Add(); var reused = splitWorld.Add();
        splitWorld.Elect(splitWorld.B);
        m.Routing.RealPos = splitWorld.At + new Vector3(9000, 0, 0);
        long now = host.CurrentLogicMsExternal();
        host.StepClustering(now + 1, forceRun: true);
        host.StepClustering(now + BubbleClusterer.SplitHoldMs + 500, forceRun: true);
        Assert(m.Routing.BubbleId != splitWorld.B.Routing.BubbleId, "member split");
        splitWorld.Wire.Sent.Clear();
        Deposit(splitWorld, split, m.NetId);
        Assert(split.CargoCarrierOwnerPlayerId == m.PlayerId && !splitWorld.Wire.Sent.Any(p => p.Msg is ItemStateMsg),
            "split owner waits for baseline");
        host.OnPeerDisconnected(m.SessionId, "member departed");
        Deposit(splitWorld, disconnected, m.NetId);
        Assert(disconnected.CargoCarrierOwnerPlayerId == m.PlayerId && disconnected.LocalPos == cutPos, "offline cut position");
        host.Sessions.ByNetId[m.NetId] = splitWorld.B;
        try { Deposit(splitWorld, reused, m.NetId); }
        finally { host.Sessions.ByNetId.Remove(m.NetId); }
        Assert(reused.CargoCarrierOwnerPlayerId == m.PlayerId && reused.LocalPos == cutPos, "reused net ID cannot replace actor");
    }

    private static void TestNestedCartMoveByStateAndSpawn(string root)
    {
        foreach (bool spawn in new[] { false, true })
        {
            using var w = new CartWorld(root, "cart-tree-" + spawn);
            var host = w.Host;
            var db = host.Database;
            var m = w.M;
            var observer = w.B;
            void Move(ItemRecord row, ItemRecord parent, WorldClientSession actor, int port = -1)
            {
                int crate = (int)(parent?.ItemId ?? 0);
                if (spawn)
                    ScopedSend(host, w.A.SessionId, new SpawnObjectMsg { Kind = (byte)NetObjKind.Item,
                        InstanceId = (int)row.ItemId, PrefabIndex = 29, Revision = row.ItemRevision + 1, Sold = true,
                        AuthorRequester = actor.NetId, CrateId = crate, CargoPort = port, IsBaselineItem = true,
                        Frame = CoordFrame.World, Pos = w.At, Rot = Quaternion.identity, Health = 39 });
                else
                    ScopedSend(host, w.A.SessionId, new ItemStateMsg { InstanceId = (int)row.ItemId, PrefabIndex = 29,
                        Revision = row.ItemRevision + 1, Sold = true, Requester = actor.NetId, CrateId = crate,
                        CargoPort = port, Frame = CoordFrame.World, Pos = w.At, Rot = Quaternion.identity, Health = 39 });
            }
            var cart = w.Add(cart: m.PlayerId); var inner = w.Add(cart);
            var other = w.Add(cart: observer.PlayerId); var legacy = w.Add(cart: Guid.Empty);
            var moving = w.Add(); var child = w.Add(moving);
            host.Economy.OwnershipPolicy = ItemOwnershipPolicy.Open;
            Move(moving, inner, observer);
            Assert(moving.ItemRevision == 1 && moving.Health == 81 && moving.ParentItemId == 0, "foreign destination blocked under Open");
            var orphan = w.Add(inner);
            orphan.ParentItemId = 99999;
            Move(orphan, null, m);
            Assert(orphan.ItemRevision == 1 && orphan.ParentItemId == 99999, "broken source is not public");
            host.Economy.OwnershipPolicy = ItemOwnershipPolicy.StrictPersonal;
            ItemAccessPolicyEngine.SetAccess(child, ItemAccessMode.Personal, observer.PlayerId);
            Move(moving, inner, m);
            Assert(moving.ItemRevision == 1, "foreign child blocks deposit");
            ItemAccessPolicyEngine.SetAccess(child, ItemAccessMode.Personal, m.PlayerId);
            Move(moving, inner, m);
            Assert(moving.ParentItemId == inner.ItemId && moving.SceneKey == "" && moving.CargoCarrierOwnerPlayerId == Guid.Empty &&
                CargoCarrierOwnership.ResolveCartRoot(db, child) == cart, "deep deposit inherits cart");
            host.Economy.OwnershipPolicy = ItemOwnershipPolicy.Open;
            Move(moving, null, observer);
            Move(moving, other, m);
            Move(moving, child, m);
            Move(moving, inner, m, 1);
            Move(moving, new ItemRecord { ItemId = 99999 }, m);
            Assert(moving.ItemRevision == 2 && moving.ParentItemId == inner.ItemId && cart.DaysInStorage == 4,
                "foreign source, other owner, cycle, ambiguous and dangling target leave graph intact");
            observer.EvictedLiveItems?.Clear();
            Move(moving, cart, m);
            Assert(moving.ParentItemId == cart.ItemId && moving.ItemRevision == 3 && cart.DaysInStorage == 4,
                "same cart reparent preserves stay");
            observer.EvictedLiveItems?.Clear();
            Move(moving, null, m);
            Assert(moving.ParentItemId == 0 && observer.EvictedLiveItems.Contains(moving.ItemId) &&
                observer.EvictedLiveItems.Contains(child.ItemId) && !observer.EvictedLiveItems.Contains(cart.ItemId) &&
                !observer.EvictedLiveItems.Contains(inner.ItemId), "only moved subtree marked for revival");
            Move(legacy, null, m, 1);
            Assert(legacy.ItemRevision == 2 && legacy.CargoCarrierOwnerPlayerId == Guid.Empty && legacy.DaysInStorage == 4,
                "legacy refresh retains unowned stay");
            var deepest = inner;
            for (int i = 3; i <= 6; i++) deepest = w.Add(deepest);
            var seventh = w.Add(deepest);
            Move(moving, seventh, m);
            Assert(moving.ParentItemId == 0, "ninth record in subtree refused");
            Move(moving, deepest, m);
            Assert(moving.ParentItemId == deepest.ItemId && CargoCarrierOwnership.ResolveCartRoot(db, child) == cart,
                "eighth record fits");
            if (spawn)
            {
                uint next = db.NextItemId;
                var fresh = new ItemRecord { ItemId = next + 20 };
                Move(fresh, inner, observer);
                Assert(db.NextItemId == next && !db.Items.ContainsKey(fresh.ItemId), "rejected spawn leaves allocator untouched");
                Move(fresh, inner, m);
                Assert(db.Items[fresh.ItemId].ParentItemId == inner.ItemId && db.NextItemId == fresh.ItemId + 1,
                    "new nested spawn registered once");
            }
        }
    }

    private static void TestNestedCartResetAndAdminView(string root)
    {
        string dir = Path.Combine(root, "nested-cart-reset-admin");
        var cfg = new ServerConfig { WorldId = "nested-cart-reset", Port = 0, UseRealStarterWorld = false,
            RequireScopedAuthorityV1 = true, PauseWhenEmpty = false, DurableCommandWorld = true };
        Guid aId, bId;
        uint bCartId, cargoInBCartId, grandchildId, aCartId, cargoInACartId, legacyCartId, cargoInLegacyCartId, contractIdMarker;
        using (var host = new WorldServerHost(dir, new CapturingTransport(), cfg))
        {
            host.Tick(50);
            var wire = new CapturingTransport();
            var db = host.Database;
            aId = Guid.NewGuid();
            bId = Guid.NewGuid();
            db.Players[aId] = new PlayerRecord { PlayerId = aId, Name = "Alice", CrewId = Guid.Empty };
            db.Players[bId] = new PlayerRecord { PlayerId = bId, Name = "Bob", CrewId = Guid.Empty };

            var at = new Vector3(100, 2, 100);
            ItemRecord MakeItem(ItemRecord parent, Guid? cartOwner, Guid owner, ItemAccessMode access, int missionIndex = -1)
            {
                var row = new ItemRecord
                {
                    ItemId = db.AllocateItemId(), PrefabIndex = 29, IsSold = true,
                    Placement = parent == null ? ItemPlacementKind.WorldShore : ItemPlacementKind.Container,
                    ParentItemId = parent?.ItemId ?? 0, ItemRevision = 1, Health = 81, Amount = 2,
                    SceneKey = cartOwner.HasValue ? VanillaSaveImporter.EncodeItemMetadataKey(0, 101) : "",
                    CargoCarrierOwnerPlayerId = cartOwner ?? Guid.Empty,
                    OwnerPlayerId = owner, AccessMode = access, MissionIndex = missionIndex,
                    LocalPos = at, LastConfirmedPos = at, LocalRot = Quaternion.identity, LastConfirmedRot = Quaternion.identity,
                    LastConfirmedKind = SupportAnchorKind.Shore
                };
                db.Items[row.ItemId] = row;
                return row;
            }

            // B's personal cart holds a nested contract cargo item of A (plus its grandchild).
            var bCart = MakeItem(null, bId, bId, ItemAccessMode.Personal);
            var cargoInBCart = MakeItem(bCart, null, aId, ItemAccessMode.Personal, missionIndex: 3);
            var grandchild = MakeItem(cargoInBCart, null, aId, ItemAccessMode.Personal);
            // A's own personal cart holds a nested contract cargo item of A (must be removed).
            var aCart = MakeItem(null, aId, aId, ItemAccessMode.Personal);
            var cargoInACart = MakeItem(aCart, null, aId, ItemAccessMode.Personal, missionIndex: 3);
            // Shared legacy cart (Guid.Empty) holds a nested contract cargo item of A (must NOT be protected).
            var legacyCart = MakeItem(null, Guid.Empty, Guid.Empty, ItemAccessMode.Public);
            var cargoInLegacyCart = MakeItem(legacyCart, null, aId, ItemAccessMode.Personal, missionIndex: 3);

            var contract = new ContractRecord
            {
                ContractId = Guid.NewGuid(), OwnerPlayerId = aId, IsCrewContract = false,
                CargoItemIds = new System.Collections.Generic.List<uint> { cargoInBCart.ItemId, cargoInACart.ItemId, cargoInLegacyCart.ItemId }
            };
            db.Contracts[contract.ContractId] = contract;

            bCartId = bCart.ItemId; cargoInBCartId = cargoInBCart.ItemId; grandchildId = grandchild.ItemId;
            aCartId = aCart.ItemId; cargoInACartId = cargoInACart.ItemId;
            legacyCartId = legacyCart.ItemId; cargoInLegacyCartId = cargoInLegacyCart.ItemId;
            contractIdMarker = 1;

            // 1. ItemAdmin inspector resolves cart port, owner ID, and owner name from cart root while keeping item access.
            var inspectNested = host.RunVesselAdmin(new System.Collections.Generic.Dictionary<string, object>
            {
                ["entity"] = "item", ["mode"] = "detail", ["id"] = cargoInBCartId.ToString(System.Globalization.CultureInfo.InvariantCulture)
            });
            var rowMap = inspectNested["item"] as System.Collections.Generic.Dictionary<string, object>;
            Assert(rowMap != null, "inspect returned nested cart item");
            Assert(Convert.ToInt32(rowMap["cargoCarrierId"]) == 1, "nested cart item reports root port 1");
            Assert((string)rowMap["cartOwnerId"] == bId.ToString("N"), "nested cart item reports root cart owner id");
            Assert((string)rowMap["cartOwner"] == "Bob", "nested cart item reports root cart owner name");
            Assert((string)rowMap["ownerId"] == aId.ToString("N") && (string)rowMap["accessMode"] == "personal",
                "nested cart item preserves its own access fields");

            var inspectLegacy = host.RunVesselAdmin(new System.Collections.Generic.Dictionary<string, object>
            {
                ["entity"] = "item", ["mode"] = "detail", ["id"] = cargoInLegacyCartId.ToString(System.Globalization.CultureInfo.InvariantCulture)
            });
            var legacyRow = inspectLegacy["item"] as System.Collections.Generic.Dictionary<string, object>;
            Assert(legacyRow != null && Convert.ToInt32(legacyRow["cargoCarrierId"]) == 1 &&
                (string)legacyRow["cartOwnerId"] == "" && (string)legacyRow["cartOwner"] == "",
                "shared legacy nested cart item reports empty cart owner");

            // 2. Legacy non-WST8 world refuses ambiguous nested-cart reset before mutating.
            int origSchema = db.SchemaVersion;
            db.SchemaVersion = WorldDatabase.CurrentSchemaVersion;
            Assert(!host.Economy.CanResetPlayer(aId, null, out string legacyErr) && !string.IsNullOrEmpty(legacyErr),
                "non-WST8 world refuses ambiguous nested cart reset");
            Assert(!host.Economy.ResetPlayer(aId, null, 2000L, out _, out legacyErr) && db.Items.ContainsKey(cargoInACartId),
                "refused legacy reset leaves DB untouched");
            db.SchemaVersion = origSchema;

            // 3. Persist baseline checkpoint so WAL-only replay will exercise ResetPlayerCartV1 (76).
            Assert(host.WriteEmbeddedCheckpoint() != null, "baseline checkpoint");

            // Preflight agrees with apply on fixture conflicts: a lamp fixture in A's own cart blocks reset,
            // while B's protected nested lamp fixture does NOT block reset.
            cargoInBCart.NativeSocket = NativeSocketKind.VanillaLamp;
            cargoInACart.NativeSocket = NativeSocketKind.VanillaLamp;
            Assert(!host.Economy.CanResetPlayer(aId, null, out string fixtureErr) && !string.IsNullOrEmpty(fixtureErr),
                "fixture inside A's own cart blocks reset");
            cargoInACart.NativeSocket = NativeSocketKind.None;

            // Preflight agrees with apply: B's protected nested fixture does not block reset of A.
            Assert(host.Economy.CanResetPlayer(aId, null, out string err), "preflight allows reset: " + err);
            Assert(host.Economy.ResetPlayer(aId, null, 3000L, out _, out err), "reset player A succeeds: " + err);

            Assert(!db.Players.ContainsKey(aId) && db.Contracts.Count == 0, "A and contract removed");
            Assert(db.Items.ContainsKey(bCartId) && db.Items.ContainsKey(cargoInBCartId) && db.Items.ContainsKey(grandchildId),
                "B's cart and nested cargo subtree survive reset of A");
            Assert(db.Items[cargoInBCartId].MissionIndex == -1 && db.Items[cargoInBCartId].OwnerPlayerId == Guid.Empty &&
                db.Items[cargoInBCartId].AccessMode == ItemAccessMode.Public,
                "preserved nested cargo clears dead mission binding and reset owner");
            Assert(!db.Items.ContainsKey(aCartId) && !db.Items.ContainsKey(cargoInACartId) && !db.Items.ContainsKey(cargoInLegacyCartId),
                "A's own cart tree and unprotected legacy cart cargo removed");
            Assert(db.Items.ContainsKey(legacyCartId), "shared legacy cart root itself stays");

            // Subsequent WAL op after ResetPlayerCartV1 advances cleanly.
            var afterOp = MakeItem(null, null, bId, ItemAccessMode.Personal);
            host.Economy.CommitItem(afterOp, 4000L);
            contractIdMarker = afterOp.ItemId;
        }

        // 4. WAL-only reopen replays ResetPlayerCartV1 (76) and subsequent WAL op identically.
        using (var reopened = new WorldServerHost(dir, new CapturingTransport(), cfg))
        {
            var rdb = reopened.Database;
            Assert(!rdb.Players.ContainsKey(aId) && rdb.Contracts.Count == 0, "replayed reset removes A and contract");
            Assert(rdb.Items.ContainsKey(bCartId) && rdb.Items.ContainsKey(cargoInBCartId) && rdb.Items.ContainsKey(grandchildId),
                "replayed ResetPlayerCartV1 preserves B's nested cargo subtree");
            Assert(rdb.Items[cargoInBCartId].MissionIndex == -1 && rdb.Items[cargoInBCartId].OwnerPlayerId == Guid.Empty,
                "replayed ResetPlayerCartV1 detaches deleted mission binding");
            Assert(!rdb.Items.ContainsKey(aCartId) && !rdb.Items.ContainsKey(cargoInACartId) && !rdb.Items.ContainsKey(cargoInLegacyCartId),
                "replayed ResetPlayerCartV1 removes A's cart and legacy cart cargo");
            Assert(rdb.Items.ContainsKey(contractIdMarker), "subsequent WAL op applied after ResetPlayerCartV1");
        }

        // 5. Verify WAL sub-op framing: ResetPlayerCartV1 (76) is written for nested case, rejects trailing bytes /
        // wrong OpKind / non-WST8 / unknown sub-op (old-reader contract), while historical ResetPlayer keeps old replay.
        var walRecords = WalJournal.ScanReadOnlyForTransfer(dir, 0UL);
        var resetRec = walRecords.FirstOrDefault(r => r.OpKind == (ushort)WalOpKind.CrewMutation &&
            r.Facts != null && r.Facts.Length >= 2 && r.Facts[0] == 11 && r.Facts[1] == 76);
        Assert(resetRec != null, "ResetPlayerCartV1 (76) was written to WAL");

        void ExpectReplayReject(WorldDatabase targetDb, WalRecord badRec, string why)
        {
            ulong before = targetDb.LastOperationId;
            var engine = new EconomyEngine(targetDb, new ReceiptCache(), false, true);
            bool threw = false;
            try { engine.ApplyWalReplay(badRec); }
            catch (InvalidDataException) { threw = true; }
            Assert(threw && targetDb.LastOperationId == before, why + " must reject without advancing watermark");
        }

        var testDb = WorldDatabase.CreateDefault("reset-wal-reject");
        testDb.InitializeDurableCommandWorld(DurableWorldFeatures.None);
        var trailingFacts = new byte[resetRec.Facts.Length + 1];
        Buffer.BlockCopy(resetRec.Facts, 0, trailingFacts, 0, resetRec.Facts.Length);
        ExpectReplayReject(testDb, new WalRecord { OperationId = 1, OpKind = resetRec.OpKind, Facts = trailingFacts },
            "ResetPlayerCartV1 trailing byte");
        ExpectReplayReject(testDb, new WalRecord { OperationId = 1, OpKind = (ushort)WalOpKind.WalletDelta, Facts = resetRec.Facts },
            "ResetPlayerCartV1 wrong OpKind");
        var unknownFacts = (byte[])resetRec.Facts.Clone();
        unknownFacts[1] = 250;
        ExpectReplayReject(testDb, new WalRecord { OperationId = 1, OpKind = resetRec.OpKind, Facts = unknownFacts },
            "unknown crew mutation sub-op (old-reader rejection contract)");
        var legacyDb = WorldDatabase.CreateDefault("reset-wal-legacy");
        ExpectReplayReject(legacyDb, new WalRecord { OperationId = 1, OpKind = resetRec.OpKind, Facts = resetRec.Facts },
            "ResetPlayerCartV1 on non-WST8 DB");

        // Historical ResetPlayer (sub-op 13) replay retains pre-v1 behavior (does not inspect nested cart root).
        string histDir = Path.Combine(root, "nested-cart-reset-historical");
        using (var histHost = new WorldServerHost(histDir, new CapturingTransport(), cfg))
        {
            histHost.Tick(50);
            var hdb = histHost.Database;
            var ha = Guid.NewGuid();
            var hb = Guid.NewGuid();
            hdb.Players[ha] = new PlayerRecord { PlayerId = ha, Name = "HistA", CrewId = Guid.Empty };
            hdb.Players[hb] = new PlayerRecord { PlayerId = hb, Name = "HistB", CrewId = Guid.Empty };
            var hbCart = new ItemRecord
            {
                ItemId = hdb.AllocateItemId(), PrefabIndex = 29, IsSold = true, Placement = ItemPlacementKind.WorldShore,
                SceneKey = VanillaSaveImporter.EncodeItemMetadataKey(0, 101), CargoCarrierOwnerPlayerId = hb,
                OwnerPlayerId = hb, AccessMode = ItemAccessMode.Personal, LocalRot = Quaternion.identity, LastConfirmedRot = Quaternion.identity
            };
            var hCargo = new ItemRecord
            {
                ItemId = hdb.AllocateItemId(), PrefabIndex = 29, IsSold = true, Placement = ItemPlacementKind.Container,
                ParentItemId = hbCart.ItemId, OwnerPlayerId = ha, AccessMode = ItemAccessMode.Personal, MissionIndex = 2,
                LocalRot = Quaternion.identity, LastConfirmedRot = Quaternion.identity
            };
            hdb.Items[hbCart.ItemId] = hbCart;
            hdb.Items[hCargo.ItemId] = hCargo;
            var hContract = new ContractRecord
            {
                ContractId = Guid.NewGuid(), OwnerPlayerId = ha, IsCrewContract = false,
                CargoItemIds = new System.Collections.Generic.List<uint> { hCargo.ItemId }
            };
            hdb.Contracts[hContract.ContractId] = hContract;

            // Craft historical ResetPlayer (sub-op 13) facts with the exact ResetPlayer wire layout.
            using var ms = new MemoryStream();
            using (var bw = new BinaryWriter(ms))
            {
                bw.Write((byte)11);
                bw.Write((byte)13); // CrewMutationSubOp.ResetPlayer
                bw.Write(ha.ToByteArray());
                bw.Write(0); // removeVessels
                bw.Write(0); // unclaimVessels
            }
            var replayEngine = new EconomyEngine(hdb, new ReceiptCache(), false, true);
            replayEngine.ApplyWalReplay(new WalRecord
            {
                OperationId = hdb.LastOperationId + 1,
                OpKind = (ushort)WalOpKind.CrewMutation,
                Facts = ms.ToArray()
            });
            Assert(!hdb.Items.ContainsKey(hCargo.ItemId) && hdb.Items.ContainsKey(hbCart.ItemId),
                "historical ResetPlayer sub-op 13 retains legacy non-nested replay semantics");
        }
    }
}
