using System;
using System.IO;
using System.Linq;
using System.Reflection;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void RunAtomicBoundMissionTests(string root)
    {
        Test("Freight private ingress is dormant on the exact standard profile and on marker-only worlds",
            () => { TestAtomicMissionIngress(root, standard: true); TestAtomicMissionIngress(root, standard: false, staged: false); });
        Test("Freight private ingress restores a still-live Ready after a fresh scoped binding, and recovers one receipt",
            () => TestAtomicMissionIngress(root, standard: false, staged: true));
        Test("Freight private ingress refuses a busy queue without falling through to ordinary settlement",
            () => TestAtomicMissionIngress(root, standard: false, staged: true, claimLimit: 0));
        Test("Freight private ingress cannot settle a disconnected Ready from the restored loose pose",
            () => TestAtomicMissionIngress(root, standard: false, staged: true, restart: MissionIngressRestart.Ready));
        Test("Freight private ingress replays a durable Open without ordinary settlement or a live ticket",
            () => TestAtomicMissionIngress(root, standard: false, staged: true, restart: MissionIngressRestart.Open));
        Test("Freight private ingress replays a durable Cancel without ordinary settlement",
            () => TestAtomicMissionIngress(root, standard: false, staged: true, restart: MissionIngressRestart.Cancelled));
        Test("The actual leader's ordered pickup/drop and later native port entry pay once",
            () => TestAtomicMissionIngress(root, standard: false, staged: true, own: OwnLeaderHandIn.Ordered));
        Test("The leader's delayed ordered drop certifies one accepted physical projection without rewinding pose",
            () => TestAtomicMissionIngress(root, standard: false, staged: true, own: OwnLeaderHandIn.Reordered));
        Test("Leader custody waits only briefly for the current ordered release; timeout cannot auto-pay",
            () => TestAtomicMissionIngress(root, standard: false, staged: true, own: OwnLeaderHandIn.NoOrdered));
        Test("A leader scope rotation, drop expiry or wallet change cannot fall into ordinary payout",
            () =>
            {
                TestAtomicMissionIngress(root, standard: false, staged: true, own: OwnLeaderHandIn.ChangedScope);
                TestAtomicMissionIngress(root, standard: false, staged: true, own: OwnLeaderHandIn.ChangedWhileHeld);
                TestAtomicMissionIngress(root, standard: false, staged: true, own: OwnLeaderHandIn.Expired);
                TestAtomicMissionIngress(root, standard: false, staged: true, own: OwnLeaderHandIn.ChangedWallet);
            });
        Test("A reached capacity never settles a chosen leader Drop; an unbound genuine Drop stays ordinary",
            () =>
            {
                TestAtomicMissionIngress(root, standard: false, staged: true, claimLimit: 0, own: OwnLeaderHandIn.Busy);
                TestAtomicMissionIngress(root, standard: false, staged: true, own: OwnLeaderHandIn.Unbound);
            });
        Test("A leader Drop does not change routes or wallet when binding or eligibility change afterwards",
            () =>
            {
                TestAtomicMissionIngress(root, standard: false, staged: true, own: OwnLeaderHandIn.BindAfterDrop);
                TestAtomicMissionIngress(root, standard: false, staged: true, own: OwnLeaderHandIn.WalletEligibleAfterDrop);
            });
        Test("Rotating the leader scope before queued ordinary or scoped pickup/drop/port cannot manufacture proof",
            () =>
            {
                TestAtomicMissionIngress(root, standard: false, staged: true, own: OwnLeaderHandIn.OldQueue);
                TestAtomicMissionIngress(root, standard: false, staged: true, own: OwnLeaderHandIn.UnboundOldQueue);
            });
        Test("A staged leader Open replays without a live physical witness, payment, or confirmation ticket",
            () => TestAtomicMissionIngress(root, standard: false, staged: true, own: OwnLeaderHandIn.Restart));
        Test("Staged bound freight commands conflict at the last closed sequence, unlike read-only recovery",
            () => TestAtomicBoundMissionCommandConflict(root));
        Test("Staged bound freight: exact custody and membership; cancel and requote leave both cargo and treasury alone",
            () => TestAtomicBoundMissionDelivery(root, apply: false));
        Test("Staged bound freight: partial/final hand-ins, one competing winner, private receipt and actual restart",
            () => TestAtomicBoundMissionDelivery(root, apply: true));
        Test("Staged bound freight: uncertain final flush fences the whole live cut and recovers one delivery",
            () => TestAtomicBoundMissionDelivery(root, apply: true, fault: true));
    }

    private static void TestAtomicBoundMissionCommandConflict(string root)
        => WithCompassHost104(root, (host, join, _, _, _) =>
    {
        var peer = join(63);
        var core = host.WalTx.AtomicIntents;
        Guid world = Guid.Parse(host.Database.WorldId), lineage = AtomicIntentWal.ReadLineage(host.Database);
        Guid route = peer.CurrentAtomicIntentRoute();
        AtomicIntentKey Key() => new AtomicIntentKey(world, host.Database.WorldEpoch, lineage, peer.PlayerId, 1, Guid.NewGuid());
        var won = Key();
        Assert(core.CancelOrGetResult(peer.PlayerId, won, route, 5000).Reason == AtomicNoEffect.Cancelled,
            "a legitimate admitted intent has already closed this sequence");
        var other = Key();
        ulong cut = host.Database.LastOperationId;
        // Only exercise the real private adapter's receipt-first branch, with no
        // live dispatcher or fabricated native-world witness required.
        AtomicIntentReply HostCommand(string method, params object[] args) =>
            (AtomicIntentReply)typeof(WorldServerHost).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic).Invoke(host, args);
        var prepared = HostCommand("PrepareAtomicBoundMission", peer, other,
            AtomicBoundMissionDelivery.Request(Guid.NewGuid(), 1), null, 5001L);
        var confirmed = HostCommand("ConfirmAtomicBoundMission", peer, other, Guid.NewGuid(), Array.Empty<byte>(), null, 5001L);
        var known = HostCommand("ConfirmAtomicBoundMission", peer, won, Guid.Empty, Array.Empty<byte>(), null, 5001L);
        Assert(prepared.Status == AtomicIntentStatus.Conflict && confirmed.Status == AtomicIntentStatus.Conflict &&
            prepared.Result.Length == 0 && confirmed.Result.Length == 0 &&
            core.GetStatus(peer.PlayerId, other, route, 101).Status == AtomicIntentStatus.Archived &&
            known.Status == AtomicIntentStatus.NoEffect && known.Reason == AtomicNoEffect.Cancelled &&
            host.Database.LastOperationId == cut, "commands never mistake a different protected intent for their own receipt");
    });

    private static void TestAtomicBoundMissionDelivery(string root, bool apply, bool fault = false)
    {
        var world = Guid.NewGuid();
        var db = WorldDatabase.CreateDefault(world.ToString("N"));
        const DurableWorldFeatures features = DurableWorldFeatures.AtomicIntentV1 | DurableWorldFeatures.ScopedAuthorityV1;
        db.InitializeDurableCommandWorld(features);
        db.GameDay = 7; // Two days late: each nominal 51 crate now pays 46, rep 15 -> 9.
        var lineage = AtomicIntentWal.ReadLineage(db);
        var actor = db.GetOrCreatePlayer(Guid.NewGuid(), "Freighter", "");
        var other = db.GetOrCreatePlayer(Guid.NewGuid(), "Other crew", "");
        var mate = db.GetOrCreatePlayer(Guid.NewGuid(), "Crewmate", "");
        db.Crews.Remove(mate.CrewId);
        mate.CrewId = actor.CrewId;
        var crew = db.Crews[actor.CrewId];
        crew.MemberPlayerIds.Add(mate.PlayerId);
        crew.IsExplicitTeam = true; crew.UseSharedTreasury = true; crew.Treasury[0] = 30;
        actor.Currencies[0] = 60; mate.Currencies[0] = 15; other.Currencies[0] = 40;
        var another = new MissionEntry { MissionIndex = 0, OriginPort = 2, DestinationPort = 31, GoodCount = 1, GoodPrefabIndex = 26 };
        crew.SavedMissions.Add(another);
        var path = Path.Combine(root, (apply ? "atomic-freight-replay-" : "atomic-freight-denials-") + db.WorldId);
        Guid actorRoute = Guid.NewGuid(), mateRoute = Guid.NewGuid(), otherRoute = Guid.NewGuid();
        AtomicIntentKey Key(PlayerRecord p, ulong seq) => new AtomicIntentKey(world, db.WorldEpoch, lineage, p.PlayerId, seq, Guid.NewGuid());
        var first = Key(actor, 1);
        var final = Key(actor, 2);
        var competitor = Key(mate, 1);
        uint[] cargo;
        byte[] receipt;
        ulong operation;
        const long utc = 5000;

        using (var cp = new CheckpointWriter(path))
        {
            cp.AcquireWorldLock(); cp.CreateFreshDurableCommandLayout(features); cp.EnsureTemplate();
            using var log = new WalJournal(path);
            log.OpenAndScan(0, out _);
            log.BindDurableCommandGate(() => cp.HasDurableCommandLayout && cp.CurrentGeneration > 0, () => db.RequiredDurableFeatures);
            var cache = new ReceiptCache();
            var engine = new EconomyEngine(db, log, cache);
            var transaction = WalTransactionService.CreateStandardReplayRouter(db, log, cache, engine, null);
            cp.WriteAdminBaseline(db.CloneSnapshot(), cache.Snapshot());
            var grant = engine.AcceptCanonicalMission(actor.PlayerId, new CanonicalMissionAcceptRequest
            {
                RequestId = Guid.NewGuid(), CrewId = crew.CrewId, WorldEpoch = db.WorldEpoch,
                JournalRevision = db.DomainRevision, DockPosition = new Vector3(42947, 2, -41899),
                DockRotation = Quaternion.identity, Offer = new MissionEntry
                {
                    OriginPort = 9, DestinationPort = 0, GoodPrefabIndex = 26, GoodCount = 2, TotalPrice = 103, DueDay = 5, Distance = 10
                }
            }, utc, out cargo);
            Assert(grant.Status == (byte)OperationReceiptStatus.Applied && cargo.Length == 2 &&
                CanonicalMissionAcceptRequest.TryReadAccepted(grant.ResultPayload, out var grantedCrew, out _, out _, out _) &&
                grantedCrew == crew.CrewId, "existing canonical accept supplies the persisted freight and items");
            Guid freight = engine.FreightId(crew.CrewId, 1);
            Assert(freight != Guid.Empty && db.Items[cargo[0]].OwnerCrewId == crew.CrewId, "canonical freight is crew-owned");
            // Reopen from before the canonical grant. After replaying that real
            // grant neither its later volatile travel nor the witness is present.
            for (int i = 0; i < cargo.Length; i++)
            {
                var item = db.Items[cargo[i]];
                item.LocalPos = WorldServerHost.GoldRockHandInCenter;
                item.ItemRevision = 12;
                item.LifecycleRevision = 4;
            }

            var core = transaction.AtomicIntents;
            Assert(core.BindAuthenticatedRoute(actor.PlayerId, actorRoute) &&
                core.BindAuthenticatedRoute(mate.PlayerId, mateRoute) &&
                core.BindAuthenticatedRoute(other.PlayerId, otherRoute), "admitted actor routes");
            byte[] Request(uint id) => AtomicBoundMissionDelivery.Request(freight, id);
            AtomicBoundMissionDelivery.Witness Proof(uint id) =>
                new AtomicBoundMissionDelivery.Witness(crew.CrewId, freight, id, 4, 12, 9, 1, noDeadline: false);
            AtomicIntentReply Prepare(AtomicIntentKey key, Guid route, uint id)
            {
                var request = Request(id);
                return core.Prepare(key.Actor, key, route, 100, utc + 1, 2000, AtomicBoundMissionDelivery.Kind,
                    request, db.LastOperationId, engine.QuoteAtomicBoundMission(key, request, Proof(id)));
            }
            AtomicIntentReply Confirm(AtomicIntentKey key, Guid route, uint id, AtomicIntentReply quote)
            {
                var plan = engine.PlanAtomicBoundMission(key, Request(id), quote.Terms, Proof(id));
                return core.Confirm(key.Actor, key, route, quote.Ticket, quote.Terms, 101, utc + 2, db.LastOperationId, plan);
            }

            if (!apply)
            {
                var item = db.Items[cargo[0]];
                ulong before = db.LastOperationId;
                Assert(engine.QuoteAtomicBoundMission(first, Request(item.ItemId), null) == null &&
                    engine.QuoteAtomicBoundMission(first, Request(cargo[1]), Proof(item.ItemId)) == null &&
                    engine.QuoteAtomicBoundMission(Key(other, 1), Request(item.ItemId), Proof(item.ItemId)) == null,
                    "no witness, another crate, or a foreign crew cannot open the observed delivery");
                var staleFreight = Guid.NewGuid();
                var staleProof = new AtomicBoundMissionDelivery.Witness(crew.CrewId, staleFreight, item.ItemId, 4, 12, 9, 1, noDeadline: false);
                Assert(engine.QuoteAtomicBoundMission(first, AtomicBoundMissionDelivery.Request(staleFreight, item.ItemId), staleProof) == null,
                    "the same slot and prefab do not match a replaced freight identity");
                actor.CrewId = other.CrewId;
                Assert(engine.QuoteAtomicBoundMission(first, Request(item.ItemId), Proof(item.ItemId)) == null,
                    "crew membership is checked on the current durable actor");
                actor.CrewId = crew.CrewId;
                crew.UseSharedTreasury = false;
                Assert(engine.QuoteAtomicBoundMission(first, Request(item.ItemId), Proof(item.ItemId)) == null, "split payout belongs to the existing route");
                crew.UseSharedTreasury = true;
                crew.Treasury[0] = int.MaxValue;
                Assert(engine.QuoteAtomicBoundMission(first, Request(item.ItemId), Proof(item.ItemId)) == null, "no parcel lost to an overflowing treasury");
                crew.Treasury[0] = 30;
                Assert(db.LastOperationId == before, "disqualified quotes are read-only");

                var q = Prepare(first, actorRoute, item.ItemId);
                Assert(q.Status == AtomicIntentStatus.Quoted, "current exact freight can open");
                item.ItemRevision++;
                var stale = Confirm(first, actorRoute, item.ItemId, q);
                Assert(stale.Status == AtomicIntentStatus.NoEffect && stale.Reason == AtomicNoEffect.Requote,
                    "a fresh custody revision invalidates the old preparation");
                item.ItemRevision--;
                var cancellation = Prepare(final, actorRoute, item.ItemId);
                Assert(cancellation.Status == AtomicIntentStatus.Quoted, "new consent may retry");
                Assert(core.CancelOrGetResult(actor.PlayerId, final, actorRoute, utc + 3).Reason == AtomicNoEffect.Cancelled &&
                    Confirm(final, actorRoute, item.ItemId, cancellation).Reason == AtomicNoEffect.Cancelled &&
                    item.Placement == ItemPlacementKind.WorldShore && crew.SavedMissions[1].DeliveredGoods == 0 &&
                    crew.Treasury[0] == 30 && actor.PreparedFreightHistory == null, "cancellation never hands over the crate or pays it");

                var walletKey = Key(actor, 3);
                var walletQuote = Prepare(walletKey, actorRoute, item.ItemId);
                Assert(walletQuote.Status == AtomicIntentStatus.Quoted, "wallet test opens while sharing is still active");
                crew.UseSharedTreasury = false;
                Assert(Confirm(walletKey, actorRoute, item.ItemId, walletQuote).Reason == AtomicNoEffect.Requote,
                    "an active treasury becoming a personal wallet after Open cannot redirect a payout");
                crew.UseSharedTreasury = true;

                var missionKey = Key(actor, 4);
                var missionQuote = Prepare(missionKey, actorRoute, item.ItemId);
                Assert(missionQuote.Status == AtomicIntentStatus.Quoted, "mission test opens on the exact bound journal row");
                var original = crew.SavedMissions[1];
                var replacement = original;
                replacement.DueDay++;
                crew.SavedMissions[1] = replacement;
                Assert(Confirm(missionKey, actorRoute, item.ItemId, missionQuote).Reason == AtomicNoEffect.Requote &&
                    crew.SavedMissions[1].Equals(replacement), "a changed journal row cannot be overwritten by the old quote");
                crew.SavedMissions[1] = original;

                var newerKey = Key(actor, 5);
                var newerQuote = Prepare(newerKey, actorRoute, item.ItemId);
                Assert(newerQuote.Status == AtomicIntentStatus.Quoted, "lifecycle test opens on the currently witnessed crate");
                var oldPlan = engine.PlanAtomicBoundMission(newerKey, Request(item.ItemId), newerQuote.Terms, Proof(item.ItemId));
                item.LifecycleRevision = 8;
                ulong newerCut = db.LastOperationId;
                try
                {
                    core.Confirm(actor.PlayerId, newerKey, actorRoute, newerQuote.Ticket, newerQuote.Terms, 102, utc + 3, newerCut, oldPlan);
                    throw new Exception("A stale planned effect was allowed to reduce a newer durable lifecycle.");
                }
                catch (InvalidDataException) { }
                Assert(db.LastOperationId == newerCut && log.RecoveryFailure == WalRecoveryFailure.None && item.LifecycleRevision == 8,
                    "the reducer rejects the newer durable state before adding any effect frame");
                Assert(Confirm(newerKey, actorRoute, item.ItemId, newerQuote).Reason == AtomicNoEffect.Requote &&
                    item.Placement == ItemPlacementKind.WorldShore && item.LifecycleRevision == 8 && crew.SavedMissions[1].DeliveredGoods == 0 &&
                    crew.Treasury[0] == 30 && actor.Currencies[0] == 60 && actor.PreparedFreightHistory == null,
                    "all drift cases leave the crate and all wallets untouched");
                return;
            }

            var ready = Prepare(first, actorRoute, cargo[0]);
            var rival = Prepare(competitor, mateRoute, cargo[0]);
            Assert(ready.Status == AtomicIntentStatus.Quoted && rival.Status == AtomicIntentStatus.Quoted &&
                db.Items[cargo[0]].Placement == ItemPlacementKind.WorldShore && crew.Treasury[0] == 30, "Open alone is not delivery");
            var paid = Confirm(first, actorRoute, cargo[0], ready);
            Assert(paid.Status == AtomicIntentStatus.Applied && paid.Result.Length != 0 &&
                crew.SavedMissions[1].DeliveredGoods == 1 && crew.Treasury[0] == 76 && actor.Reputation[0] == 9 &&
                db.Items[cargo[0]].Placement == ItemPlacementKind.Tombstone && db.Items[cargo[0]].LifecycleRevision == 5,
                "one record retires only that crate, pays the true treasury, advances the line and applies rep");
            var lost = Confirm(competitor, mateRoute, cargo[0], rival);
            Assert(lost.Status == AtomicIntentStatus.NoEffect && lost.Reason == AtomicNoEffect.Requote && crew.Treasury[0] == 76,
                "strict crate identity allows only one outcome across two crew members");

            var lastQuote = Prepare(final, actorRoute, cargo[1]);
            Assert(lastQuote.Status == AtomicIntentStatus.Quoted, "final crate has its own exact consent");
            if (fault)
            {
                ulong priorCut = db.LastOperationId;
                receipt = engine.PlanAtomicBoundMission(final, Request(cargo[1]), lastQuote.Terms, Proof(cargo[1])).Result;
                operation = priorCut + 1;
                log.AfterFrameFlushForTest = () => throw new IOException("Synthetic interruption after durable final hand-in frame");
                ExpectWalFence(() => Confirm(final, actorRoute, cargo[1], lastQuote));
                var unavailable = core.GetStatus(actor.PlayerId, final, actorRoute, 102);
                Assert(db.LastOperationId == priorCut && log.RecoveryFailure == WalRecoveryFailure.AppendUncertain &&
                    unavailable.Status == AtomicIntentStatus.Unavailable && unavailable.Result.Length == 0 &&
                    crew.Treasury[0] == 76 && actor.Reputation[0] == 9 && crew.SavedMissions[1].DeliveredGoods == 1 &&
                    db.Items[cargo[1]].Placement == ItemPlacementKind.WorldShore,
                    "an uncertain append does not expose a paid result or report no payment");
            }
            else
            {
                var completed = Confirm(final, actorRoute, cargo[1], lastQuote);
                Assert(completed.Status == AtomicIntentStatus.Applied && crew.SavedMissions.SequenceEqual(new[] { another }) &&
                    engine.FreightId(crew.CrewId, 1) == Guid.Empty && crew.Treasury[0] == 122 &&
                    actor.Currencies[0] == 60 && mate.Currencies[0] == 15 && other.Currencies[0] == 40 &&
                    actor.Reputation[0] == 18 && actor.Reputation[1] == 18 &&
                    mate.Reputation[0] == 18 && mate.Reputation[1] == 18 && other.Reputation[0] == 0,
                    "final crate closes only this freight, credits no personal wallet and uses existing crew reputation");
                Assert(Confirm(final, actorRoute, cargo[1], lastQuote).OperationId == completed.OperationId &&
                    core.GetStatus(mate.PlayerId, final, mateRoute, 102).Status == AtomicIntentStatus.Refused &&
                    core.GetStatus(other.PlayerId, final, otherRoute, 102).Result.Length == 0, "paid retry is exact and actor-private");
                receipt = completed.Result;
                operation = completed.OperationId;
            }
        }

        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(path, out var recovered, out _, out var baseline) &&
            recovered.Items.Count == 0 && recovered.Crews[crew.CrewId].Treasury[0] == 30,
            "restart begins before the volatile custody and paid hand-in");
        using var locked = new CheckpointWriter(path);
        locked.AcquireWorldLock(); locked.TryLoadLatestValid(out _, out _, out _);
        locked.VerifyCommandLayoutOnOpen(recovered, baseline); locked.LoadCheckpointTemplate(baseline);
        using var reopened = new WalJournal(path);
        reopened.OpenAndScan(recovered.LastOperationId, out var pending);
        reopened.BindDurableCommandGate(() => locked.HasDurableCommandLayout && locked.CurrentGeneration > 0, () => recovered.RequiredDurableFeatures);
        var cacheOnReplay = new ReceiptCache();
        var replay = WalTransactionService.CreateStandardReplayRouter(recovered, reopened, cacheOnReplay,
            new EconomyEngine(recovered, reopened, cacheOnReplay), null);
        Assert(replay.ReplayAll(pending) == 7 && replay.ReplayAll(pending) == 0 &&
            cargo.All(id => recovered.Items[id].Placement == ItemPlacementKind.Tombstone && recovered.Items[id].LifecycleRevision == 5) &&
            recovered.Crews[crew.CrewId].SavedMissions.SequenceEqual(new[] { another }) &&
            recovered.Crews[crew.CrewId].Treasury[0] == 122 &&
            recovered.Players[actor.PlayerId].Reputation[0] == 18 && recovered.Players[mate.PlayerId].PreparedFreightHistory == null,
            "replay knows neither current release nor pose, and exactly reproduces the completed durable operation");
        var history = PreparedMissionBook.Decode(recovered.Players[actor.PlayerId].PreparedFreightHistory);
        Assert(history.Recent.Count == 2 && history.Recent.All(x => x.Actual == 46 && x.Expected == 51) &&
            (fault || recovered.Players[actor.PlayerId].PreparedFreightHistory.SequenceEqual(db.Players[actor.PlayerId].PreparedFreightHistory)),
            "the native history shows each persisted reward, not a second payment");
        Guid renewed = Guid.NewGuid();
        Assert(replay.AtomicIntents.BindAuthenticatedRoute(actor.PlayerId, renewed), "rejoin authorizes a new route");
        var recoveredReceipt = replay.AtomicIntents.GetStatus(actor.PlayerId, final, renewed, 200);
        Assert(recoveredReceipt.OperationId == operation && recoveredReceipt.Status == AtomicIntentStatus.Applied &&
            receipt.SequenceEqual(recoveredReceipt.Result), "same paid result after losing the reply and the process");
    }
}
