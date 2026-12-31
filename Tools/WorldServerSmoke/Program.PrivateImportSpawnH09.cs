using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Text;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void RunH09PrivateImportSpawnTests(string root)
    {
        foreach (bool otherRegion in new[] { false, true })
            Test("H09 private World Pack owner chooses " + (otherRegion ? "another" : "home") + " region without starter grant", () =>
            {
                using var f = new H09ImportFixture(root);
                var offered = f.Offer(50, f.Owner);
                int region = otherRegion ? (f.Host.Database.StartRegion + 1) % 3 : f.Host.Database.StartRegion;
                f.Select(50, offered, region);
                f.AssertRestored(f.Owner, region, expectedBoats: 1, expectedWallet: 60);
                f.AssertPierOffer(offered, hasShip: true);
                f.Grant(50);
                f.ColdReturn(51, f.Owner);
                f.AssertRestored(f.Owner, region, expectedBoats: 1, expectedWallet: 60);
            });
        Test("H09 guest joins before configured private owner", () =>
        {
            using var f = new H09ImportFixture(root);
            var guest = IdentityCrypto.GenerateIdentity();
            int region = (f.Host.Database.StartRegion + 1) % 3;
            var guestOffer = f.Offer(50, guest);
            Assert(guestOffer.Options.Any(o => o.Kind == 0 && o.StarterAmount > 0 && o.BoatIndex != 0),
                "ordinary guest is still offered starter money and ship");
            f.Select(50, guestOffer, region);
            f.Grant(50);
            var guestRecord = f.Host.Database.Players[guest.PlayerId];
            Assert(VanillaOwnerImport.HasPending(f.Host.Database) && f.Host.Database.Vessels[f.ImportedShip].OriginalOwnerPlayerId == f.Escrow,
                "guest cannot claim another player's import");
            var offer = f.Offer(51, f.Owner);
            f.AssertPierOffer(offer, hasShip: true);
            f.Select(51, offer, f.Host.Database.StartRegion);
            f.AssertRestored(f.Owner, f.Host.Database.StartRegion, expectedBoats: 2, expectedWallet: 60);
            Assert(guestRecord.BeltItemIds[0] != 1001, "guest does not receive source belt");
        });
        Test("H09 bound private owner restores exactly but a mismatched configured identity cannot take it", () =>
        {
            using (var f = new H09ImportFixture(root, bound: true))
            {
                var offer = f.Offer(50, f.Owner);
                f.Select(50, offer, f.Host.Database.StartRegion);
                f.AssertRestored(f.Owner, f.Host.Database.StartRegion, expectedBoats: 1, expectedWallet: 60);
                f.AssertPierOffer(offer, hasShip: true);
            }
            using (var f = new H09ImportFixture(root, bound: true, wrongRecipient: true))
            {
                // Even an explicit configured claimant cannot overwrite an accepted private recipient.
                var offer = f.Offer(50, f.Owner);
                Assert(offer.Options.Any(o => o.Kind == 0 && o.StarterAmount > 0),
                    "a differently bound profile is not offered as this player's restore");
                f.Select(50, offer, f.Host.Database.StartRegion);
                var db = f.Host.Database;
                Assert(VanillaOwnerImport.HasPending(db) && db.Vessels[f.ImportedShip].OriginalOwnerPlayerId == f.Escrow &&
                    db.Items[1001].HolderPlayerId == Guid.Empty && db.Vessels.Count == 2,
                    "the existing entitlement checks still deny the other recipient's assets");
            }
        });
        Test("H09 private restore offer refuses a vessel choice", () =>
        {
            using var f = new H09ImportFixture(root);
            var offer = f.Offer(50, f.Owner);
            var choice = offer.Options.First(o => o.Kind == 0);
            ScopedSend(f.Host, 50, new SpawnSelectMsg { OptionId = choice.OptionId, Kind = 1,
                Region = choice.Region, VesselId = f.ImportedShip });
            Assert(!f.Host.Database.Players[f.Owner.PlayerId].HasCompletedInitialSpawn &&
                VanillaOwnerImport.HasPending(f.Host.Database) && f.Options(50).Length == 2,
                "a restore choice cannot be converted into a vessel boarding request");
            var refreshed = f.Options(50).Last();
            f.Select(50, refreshed, f.Host.Database.StartRegion);
            f.AssertRestored(f.Owner, f.Host.Database.StartRegion, expectedBoats: 1, expectedWallet: 60);
        });
        Test("H09 actual raw save open claim uses ordinary player_choice without a duplicate starter", () =>
        {
            using var f = new H09ImportFixture(root, rawOpen: true);
            var offer = f.Offer(50, f.Owner);
            int region = f.Host.Database.StartRegion;
            f.Select(50, offer, region);
            f.AssertRestored(f.Owner, region, expectedBoats: 1, expectedWallet: 0);
            f.AssertPierOffer(offer, hasShip: true);
        });
        Test("H09 automatic server_region uses the same private claim", () =>
        {
            using var f = new H09ImportFixture(root, automatic: true);
            f.Open(50, f.Owner);
            Assert(f.Options(50).Length == 0, "server_region does not display a choice");
            f.AssertRestored(f.Owner, f.Host.Database.StartRegion, expectedBoats: 1, expectedWallet: 60);
        });
        Test("H09 no imported ship still offers a starter hull without bonus money", () =>
        {
            using var f = new H09ImportFixture(root, noShip: true);
            var offer = f.Offer(50, f.Owner);
            int region = f.Host.Database.StartRegion;
            f.Select(50, offer, region);
            var db = f.Host.Database;
            var player = db.Players[f.Owner.PlayerId];
            Assert(db.Vessels.Count == 1 && db.Vessels.Values.Single().StarterSetPending && player.Currencies[0] == 60 &&
                player.BeltItemIds[0] == 1001, "only new hull/set, original balance and belt");
            f.AssertPierOffer(offer, hasShip: false);
        });
        Test("H09 single crew claim preserves team treasury and credits only owner's reserve", () =>
        {
            using var f = new H09ImportFixture(root, single: true);
            var global = f.Host.Database.GetOrCreateGlobalSingleCrew();
            global.Treasury[0] = 123;
            var offer = f.Offer(50, f.Owner);
            f.Select(50, offer, f.Host.Database.StartRegion);
            var pr = f.Host.Database.Players[f.Owner.PlayerId];
            Assert(f.Host.Database.Vessels.Count == 1 && global.Treasury[0] == 123 && pr.PersonalReserve[0] == 60 &&
                pr.Currencies[0] == 0 && pr.BeltItemIds[0] == 1001, "private money stays separate from existing global treasury");
            f.AssertPierOffer(offer, hasShip: true);
        });
        Test("H09 deferred open claimant with an obsolete location-only offer receives new options", () =>
        {
            using var f = new H09ImportFixture(root, open: true);
            var next = IdentityCrypto.GenerateIdentity();
            var a = f.Offer(50, f.Owner);
            var b = f.Offer(51, next);
            int region = f.Host.Database.StartRegion;
            f.Select(50, a, region);
            f.Select(51, b, region); // A's immutable bootstrap cut holds this exact selection.
            Assert(f.Host.Sessions.ById[51].DeferredInitialSpawn.HasValue, "the second choice is deferred");
            f.Grant(50);
            f.Host.Tick(f.Host.ClockMs + 50);
            var session = f.Host.Sessions.ById[51];
            Assert(session.Stage == PeerJoinStage.WaitingSpawnChoice && !session.DeferredInitialSpawn.HasValue &&
                !f.Host.Database.Players[next.PlayerId].HasCompletedInitialSpawn && f.Options(51).Length == 2 &&
                f.Options(51).Last().Options.Any(o => o.Kind == 0 && o.StarterAmount > 0),
                "obsolete claim must return a fresh ordinary offer, not silently allocate a starter");
            f.AssertRestored(f.Owner, region, expectedBoats: 1, expectedWallet: 60);
            // Even another delivery of the stale option is not a normal choice.
            f.Select(51, b, region);
            Assert(!f.Host.Database.Players[next.PlayerId].HasCompletedInitialSpawn && f.Options(51).Length == 3,
                "a stale private region ID cannot fulfill the refreshed ordinary offer");
            f.Select(51, f.Options(51).Last(), region);
            Assert(f.Host.Database.Players[next.PlayerId].HasCompletedInitialSpawn && f.Host.Database.Vessels.Count == 2 &&
                f.Host.Database.Vessels[f.ImportedShip].OriginalOwnerPlayerId == f.Owner.PlayerId,
                "an explicitly selected new ordinary option grants exactly the usual guest starter");
        });
    }

    private sealed class H09ImportFixture : IDisposable
    {
        internal readonly ClientIdentity Owner = IdentityCrypto.GenerateIdentity();
        internal WorldServerHost Host { get; private set; }
        internal readonly Guid ImportedShip, Escrow;
        private CapturingTransport wire = new CapturingTransport();
        private readonly ServerConfig cfg;
        private readonly string path;
        private readonly bool legacyPolicy;

        internal H09ImportFixture(string root, bool rawOpen = false, bool open = false, bool noShip = false,
            bool automatic = false, bool single = false, bool bound = false, bool wrongRecipient = false)
        {
            string fixture = Path.Combine(root, "h09-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(fixture);
            path = Path.Combine(fixture, "world");
            string source = Path.Combine(fixture, "slot-fixture.save");
            File.WriteAllBytes(source, BuildSyntheticNrbfSave(7, 14.5f, 10));
            cfg = new ServerConfig { WorldId = Guid.NewGuid().ToString("N"),
                ImportOwnerPlayerId = (open || rawOpen) ? Guid.Empty : Owner.PlayerId,
                RequireScopedAuthorityV1 = true, CheckpointIntervalSeconds = 3600,
                SpawnPolicy = automatic ? ServerConfig.SpawnPolicyServerRegion : ServerConfig.SpawnPolicyPlayerChoice,
                CrewMode = single ? ServerConfig.CrewModeSingleCrew : ServerConfig.CrewModeSoloTeams };
            legacyPolicy = automatic || single;
            if (!legacyPolicy) DedicatedGameplayPolicy.Apply(cfg);
            var db = RawSaveWorldImport.Read(source).CreateWorld(cfg.WorldId);
            // Legacy policy cases use a newly created scoped-only test layout; the
            // canonical F8/export and raw cases use the full Dedicated layout.
            if (legacyPolicy) db.InitializeDurableCommandWorld(DurableWorldFeatures.ScopedAuthorityV1);
            Escrow = VanillaOwnerImport.PendingAssetCrew(db);
            ImportedShip = db.Vessels.Values.Single().VesselId;
            if (noShip)
            {
                db.Vessels.Clear();
                db.VesselByBoatIndex.Clear();
                db.Crews[Escrow].OwnedVesselIds.Clear();
            }
            if (!rawOpen)
            {
                var saved = new PlayerRecord { PlayerId = bound
                    ? (wrongRecipient ? Guid.NewGuid() : Owner.PlayerId) : Guid.Empty, Food = 74f };
                saved.Currencies[0] = 60;
                saved.BeltItemIds[0] = 1001;
                // The ordinary exported World Pack uses the same fresh open v4 carrier.
                VanillaOwnerImport.Capture(db, saved, Array.Empty<MissionEntry>(), privateWallet: true,
                    pendingAssetCrewId: Escrow, openOwner: !bound);
            }
            using (var cp = new CheckpointWriter(path))
            {
                cp.AcquireWorldLock();
                cp.CreateFreshDurableCommandLayout(db.RequiredDurableFeatures);
                cp.EnsureTemplate(Encoding.UTF8.GetBytes("SW_NEUTRAL_TEMPLATE_V1\n"), overwrite: true);
                cp.WriteCheckpoint(db, Array.Empty<OperationReceiptRecord>());
            }
            Host = new WorldServerHost(path, wire, cfg, prelockedCheckpoints: null, standardStandaloneWorlds: !legacyPolicy);
            Host.Tick(50);
        }
        internal SpawnOptionsMsg[] Options(uint sid) => wire.Sent.Where(p => p.SessionId == sid)
            .Select(p => p.Msg).OfType<SpawnOptionsMsg>().ToArray();
        internal void Open(uint sid, ClientIdentity identity)
        {
            ScopedHello(Host, cfg, wire, sid, identity, ScopedTestFeatures |
                HelloExtClientFeatures.HandTransfersV1 | HelloExtClientFeatures.NativeConsumptionV1 |
                HelloExtClientFeatures.AtomicNativeWaterV1 | HelloExtClientFeatures.ExactMoneyOffers |
                HelloExtClientFeatures.ScopedItemStreamsV1 | HelloExtClientFeatures.AtomicStarterSetV1,
                requiresScope: true, gameVersion: "1.0.5", interactiveSpawn: true, paidFixture: true);
            ScopedSend(Host, sid, new TemplateRequestMsg {
                TemplateSha256 = Host.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });
        }
        internal SpawnOptionsMsg Offer(uint sid, ClientIdentity identity)
        {
            Open(sid, identity);
            Assert(Options(sid).Length == 1, "signed join should reach ordinary spawn selector: " +
                string.Join(", ", wire.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg is RejectMsg r ? r.Detail : p.Msg.Type.ToString())));
            return Options(sid).Single();
        }
        internal void Select(uint sid, SpawnOptionsMsg offer, int region)
        {
            var choice = offer.Options.Single(o => o.Kind == 0 && o.Region == region);
            ScopedSend(Host, sid, new SpawnSelectMsg { OptionId = choice.OptionId, Kind = choice.Kind,
                Region = choice.Region, VesselId = choice.VesselId });
        }
        internal void Grant(uint sid)
        {
            Assert(ScopedAuthorityWire.TryKey(ScopedSent(wire, sid, ScopedAuthorityOp.JoinBegin).Single(), out var key), "scoped begin");
            ScopedSceneReady(Host, key);
            ScopedSend(Host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, key)));
            Assert(Host.Sessions.ById[sid].Stage == PeerJoinStage.Playing, "scoped grant");
        }
        internal void ColdReturn(uint sid, ClientIdentity identity)
        {
            // Force a cold reopen of the committed checkpoint + WAL, without a
            // graceful final checkpoint. The returning client must never regrant.
            Host.SimulateCrashDispose();
            wire = new CapturingTransport();
            Host = new WorldServerHost(path, wire, cfg, prelockedCheckpoints: null, standardStandaloneWorlds: !legacyPolicy);
            Host.Tick(50);
            Open(sid, identity);
            Assert(Options(sid).Length == 0, "returning character skips first-spawn choices");
            Grant(sid);
        }
        internal void AssertPierOffer(SpawnOptionsMsg offer, bool hasShip)
        {
            Assert(!offer.AllowOldCharacters && offer.Options.Count(o => o.Kind == 0) == 3 &&
                offer.Options.Where(o => o.Kind == 0).All(o => o.Title.Contains("Restore save") && o.StarterAmount == 0 &&
                    (hasShip ? o.BoatIndex == 0 && string.IsNullOrEmpty(o.HullName) && !o.Subtitle.Contains("Starter") && !o.Subtitle.Contains("Cloned")
                        : o.BoatIndex != 0 && !string.IsNullOrEmpty(o.HullName))),
                "restore offer matches the actual delivery, not a starter money advertisement");
            if (hasShip) Assert(offer.Options.All(o => o.Kind == 0), "asset claimant may choose a dock, not another vessel");
        }
        internal void AssertRestored(ClientIdentity who, int region, int expectedBoats, int expectedWallet)
        {
            var db = Host.Database;
            var pr = db.Players[who.PlayerId];
            WorldDatabase.GetRegionStarterSpec(region, out _, out _, out _, out Vector3 dock, out _, out _, out _, out _, out _, out _);
            Assert(pr.HasCompletedInitialSpawn && pr.StarterBoatGranted && pr.Currencies[0] == expectedWallet &&
                db.Vessels.Count == expectedBoats && db.Vessels[ImportedShip].OriginalOwnerPlayerId == who.PlayerId &&
                db.Vessels[ImportedShip].OwnerCrewId == pr.CrewId && !db.Vessels[ImportedShip].StarterSetPending &&
                !VanillaOwnerImport.HasPending(db) && pr.BeltItemIds[0] == 1001 && db.Items[1001].HolderPlayerId == who.PlayerId &&
                pr.SupportKind == SupportAnchorKind.Shore && (pr.SupportPos - dock).sqrMagnitude < 1f,
                "owner receives exact source ship/belt/wallet at selected pier, not an extra starter grant: wallet=" +
                pr.Currencies[0] + " boats=" + db.Vessels.Count + " support=" + pr.SupportKind);
        }
        public void Dispose() => Host.Dispose();
    }
}
