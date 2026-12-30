using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static int RunM4EmbeddedGuestAdmissionOnly()
    {
        const string prefix = "sailwind-m4-guest-admission-";
        var root = Directory.CreateTempSubdirectory(prefix);
        try
        {
            RunM4EmbeddedGuestAdmissionTests(root.FullName);
            Console.WriteLine("M4 reserved guest admission: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        finally
        {
            if (root.Exists && root.Name.StartsWith(prefix, StringComparison.Ordinal) &&
                string.Equals(root.Parent?.FullName, Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())),
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) &&
                (root.Attributes & FileAttributes.ReparsePoint) == 0)
                root.Delete(recursive: true);
        }
    }

    private static void TestEmbeddedNewCapacity(string parent)
    {
        string root = Path.Combine(parent, "new-host-capacity");
        string key = M4LocalOwner(parent, out _);
        foreach (int slots in new[] { 3, 73, 250 })
        {
            var owned = EmbeddedOwnedWorld.SelectNew(root, key);
            var selection = PlayableWorldSelection.ForOwnedWorld(owned);
            selection.NewWorldPlayerLimit = slots;
            int expected = Math.Max(new ServerConfig().MaxClients, slots);
            var startup = PlayableWorldStartup.PrepareEmbedded(owned.WorldDirectory, selection);
            Assert(startup.Config.MaxClients == expected, "the new world can fit the first session");
            startup.Config.EmbeddedSessionLimit = slots;
            using (var host = startup.Open(new NullTransport()))
                Assert(host.Config.EmbeddedCapacity == slots && host.TryFinalizeShutdown(out _), "save the selected world");
            var current = EmbeddedOwnedWorld.SelectCurrent(root, Guid.Parse(owned.WorldId), key);
            var resume = PlayableWorldSelection.ForOwnedWorld(current);
            resume.NewWorldPlayerLimit = 250;
            var continued = PlayableWorldStartup.PrepareEmbedded(current.WorldDirectory, resume);
            Assert(continued.Config.MaxClients == expected && continued.Config.EmbeddedCapacity == expected,
                "Continue keeps the world's default without persisting the temporary session limit");
            continued.Config.EmbeddedSessionLimit = 250;
            Assert(continued.Config.EmbeddedCapacity == 250, "the owner may open any world to more players for one session");
        }
    }

    private static void RunM4EmbeddedGuestAdmissionTests(string parent)
    {
        Test("Embedded New supports a larger first session and Continue honors the saved maximum",
            () => TestEmbeddedNewCapacity(parent));
        Test("Embedded directed first guest spawn is bound to the current published owner and exact support",
            () => TestEmbeddedDirectedGuestSpawn(parent));
        Test("Embedded independent guest chooses a region and keeps the same crew and boat on reconnect",
            () => TestEmbeddedIndependentGuestSpawn(parent));
        Test("M4 explicit loopback guest start checks the exact candidate and capacity before opening or binding",
            () => TestM4EmbeddedGuestPreparation(parent));
        Test("M4 owner reserves the first ordinary seat; a full world allows only its scoped owner replacement",
            () => TestM4EmbeddedReservedCapacity(parent, 2));
        Test("M4 capacity one never creates a guest seat, including around owner recovery",
            () => TestM4EmbeddedReservedCapacity(parent, 1));
        Test("M4 failed owner retry at the scene fence preserves the playing guest and cannot retire a later owner",
            () => TestM4OwnerRetryAfterFenceLoss(parent));
        Test("M4 stock passcode and removed allowlist still stop the guest before allocating its profile",
            () => TestM4EmbeddedStockAccess(parent));
        Test("M4 owner loss after the guest's lane fences prevents a final grant",
            () => TestM4EmbeddedRevokedPublication(parent, recover: false));
        Test("M4 a retired guest fence cannot block owner recovery or attach to the replacement owner",
            () => TestM4EmbeddedRevokedPublication(parent, recover: true));
        Test("M4 retiring a provisional guest cannot leave a failed owner arm active",
            () => TestM4EmbeddedArmFailure(parent, replaceDuringDisconnect: false));
        Test("M4 failed owner arm cleanup preserves a newer exact arm selected by the disconnect callback",
            () => TestM4EmbeddedArmFailure(parent, replaceDuringDisconnect: true));
        Test("M4 a delayed legitimate starter selection cannot commit after its owner cut is withdrawn",
            () => TestM4EmbeddedRetiredSpawn(parent));
        Test("M6 Relay source classifier enforces origin isolation, Friends-only LAN refusal, and mid-join revocation",
            () => TestM6EmbeddedRelayClassifierEnforcement(parent));
        Test("M4 canonical owner controls enforce Lock (preserving playing guests), Pause, manual Checkpoint, and PreparingStop guards",
            () => TestM4EmbeddedOwnerRuntimeControls(parent));
        Test("M4 canonical LAN bind gates LanHost advertisement on owner publication/lock/stop and ListSummaries is strictly read-only",
            () => TestM4EmbeddedLanBindAndOwnedWorldList(parent));
        Test("M4 session passcode and player limit cannot relax the saved world policy", TestEmbeddedSessionRestrictions);
    }

    private static void TestEmbeddedIndependentGuestSpawn(string parent)
    {
        using var f = new M4EmbeddedGuestHarness(parent, "embedded-independent", maximum: 3);
        f.Host.Config.EmbeddedGuestsStartInHostCrew = false;
        f.PublishFirstOwner(out _);
        var db = f.Host.Database;
        var owner = db.Players[f.A.PlayerId];
        var peer = f.Hello(2, f.B);
        f.Send(peer, new ModSyncResultMsg { Decision = ModSyncDecision.Proceed });
        f.Send(peer, new TemplateRequestMsg { TemplateSha256 = f.Host.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });
        var choices = f.Sent<SpawnOptionsMsg>(2).Single().Options;
        Assert(choices.Count(o => o.Kind == 0) == 3 && !choices.Any(o => o.Kind == SpawnOptionDto.KindEmbeddedHost),
            "an admitted independent guest must receive region choices instead of a directed offer");
        var option = choices.Single(o => o.Kind == 0 && o.Region == 2);
        f.Send(peer, new SpawnSelectMsg { OptionId = option.OptionId, Kind = option.Kind, Region = option.Region });
        var guest = db.Players[f.B.PlayerId];
        var crewId = guest.CrewId;
        var boat = db.Vessels[db.Crews[crewId].OwnedVesselIds.Single()];
        Assert(guest.HasCompletedInitialSpawn && crewId != owner.CrewId && boat.IsDynamicClone &&
            boat.StarterRegion == option.Region && boat.PrefabIndex == option.BoatIndex,
            "the selected region determines the independent crew's starter hull");
        Assert(ScopedAuthorityWire.TryKey(ScopedSent(f.Transport.Wire, peer.SessionId, ScopedAuthorityOp.JoinBegin).Single(),
            out var key), "independent spawn starts bootstrap");
        ScopedSceneReady(f.Host, key);
        f.Apply(peer, ScopedFence(f.Transport.Wire, key));
        f.Host.OnPeerDisconnected(peer.SessionId, "independent-guest-reconnect");
        var next = f.Hello(3, f.B);
        f.Apply(next, f.ReachFence(next));
        Assert(f.Sent<SpawnOptionsMsg>(3).Length == 0 && db.Players[f.B.PlayerId].CrewId == crewId &&
            db.Crews[crewId].OwnedVesselIds.Single() == boat.VesselId,
            "reconnect must not repeat the choice or allocate another boat");
    }

    private static void TestEmbeddedDirectedGuestSpawn(string parent)
    {
        using (var f = new M4EmbeddedGuestHarness(parent, "embedded-directed-old-client", maximum: 3))
        {
            f.PublishFirstOwner(out _);
            var b=f.Hello(2,f.B);
            f.Send(b,new ModSyncResultMsg{Decision=ModSyncDecision.Proceed});
            f.Send(b,new TemplateRequestMsg{TemplateSha256=f.Host.Checkpoints.TemplateSha256,ResumeChunkIndex=-1});
            var packet=f.Sent<SpawnOptionsMsg>(2).Single();
            // Same SpawnOptions codec as e9e551e0, including existing bounded HullName.
            var bytes=Protocol.Write(packet).CopyData();
            var reread=(SpawnOptionsMsg)Protocol.ReadBody((MsgType)bytes[0],new LiteNetLib.Utils.NetDataReader(bytes,1,bytes.Length));
            var opt=reread.Options.Single();
            Assert(opt.HullName=="coop:lossless-belt-v1", "server advertises proof contract only inside the existing directed offer");
            var legacy=SampleLegacyPayload(seed:63,emptyBelt:true); // legacy client may have silently filtered all items
            f.Send(b,new SpawnSelectMsg{OptionId=opt.OptionId,Kind=opt.Kind,Region=opt.Region,LegacyCharacter=legacy});
            Assert(!f.Host.Database.Players[f.B.PlayerId].HasCompletedInitialSpawn &&
                !LegacyCharacterImport.HasImported(f.Host.Database,f.B.PlayerId), "old partial automatic payload must not consume the one-shot import");
        }
        foreach (bool aboard in new[] { false, true })
        {
            using var f = new M4EmbeddedGuestHarness(parent, "embedded-directed-" + aboard, maximum: 3);
            var a = f.PublishFirstOwner(out _);
            var owner = f.Host.Database.Players[f.A.PlayerId];
            var crew = f.Host.Database.Crews[owner.CrewId];
            var ownerMoney = (int[])owner.Currencies.Clone();
            var b = f.Hello(2, f.B);
            f.Send(b, new ModSyncResultMsg { Decision = ModSyncDecision.Proceed });
            f.Send(b, new TemplateRequestMsg { TemplateSha256 = f.Host.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });
            var offer = f.Sent<SpawnOptionsMsg>(2).Single();
            Assert(offer.AllowOldCharacters && offer.Options.Length == 1 && offer.Options[0].Kind == SpawnOptionDto.KindEmbeddedHost &&
                offer.Options[0].OptionId == 1 && offer.Options[0].VesselId == Guid.Empty && offer.Options[0].BoatIndex == 0,
                "Embedded guest receives only the server-directed host option, never regional choices");
            var p = f.Host.Database.Players[f.B.PlayerId];
            Assert(!p.HasCompletedInitialSpawn, "offer does not complete spawn before legacy decision");
            // Move the host after the offer: guest spawn is resolved at commit, not at offer time.
            Guid vesselId = Guid.Empty;
            ushort boatIndex = 0;
            Vector3 current = new Vector3(-43626f, 4f, -44073f);
            if (aboard)
            {
                var vr = new VesselRecord
                {
                    VesselId = Guid.NewGuid(), PrefabIndex = 10, BoatIndex = 10, Generation = 1,
                    OwnerCrewId = crew.CrewId, OriginalOwnerPlayerId = owner.PlayerId,
                    RealPos = current, Rot = new Quaternion(0f, .6f, 0f, .8f)
                };
                f.Host.Database.Vessels.Add(vr.VesselId, vr);
                f.Host.Database.VesselByBoatIndex.Add(vr.BoatIndex, vr.VesselId);
                crew.OwnedVesselIds.Add(vr.VesselId);
                vesselId = vr.VesselId;
                boatIndex = vr.BoatIndex;
                a.Routing.RealPos = current;
                current = new Vector3(2f, 3f, -1.5f);
            }
            f.Send(a, new PlayerStateMsg { NetId = a.NetId, Frame = aboard ? CoordFrame.Boat : CoordFrame.World,
                BoatIndex = boatIndex, Pos = current, Rot = Quaternion.identity, Vel = Vector3.zero });
            Assert(owner.SupportPos.Equals(current) && owner.SupportBoatIndex == boatIndex, "real host pose accepted");
            int vessels = f.Host.Database.Vessels.Count;
            var legacy = aboard ? SampleLegacyPayload(withDebt: true) : null;
            var opt = offer.Options[0];
            f.Send(b, new SpawnSelectMsg { OptionId = legacy != null ? (byte)129 : opt.OptionId, Kind = opt.Kind, Region = opt.Region,
                VesselId = opt.VesselId, LegacyCharacter = legacy });
            Assert(p.HasCompletedInitialSpawn && p.SupportPos.Equals(current) && p.SupportBoatIndex == boatIndex &&
                p.SupportVesselId == vesselId && p.SupportKind == owner.SupportKind &&
                f.Host.Database.Vessels.Count == vessels && p.CrewId == owner.CrewId && p.StarterBoatGranted,
                "guest joins the host's current support in the same spawn without a new ship");
            Assert(ownerMoney.SequenceEqual(owner.Currencies) && owner.SupportPos.Equals(current), "guest spawn cannot mutate owner");
            if (legacy != null)
                Assert(legacy.Currencies.SequenceEqual(p.Currencies) && p.Food == legacy.Food && p.BeltItemIds[0] != 0 &&
                    LegacyCharacterImport.HasImported(f.Host.Database, p.PlayerId), "legacy character and exact support share one spawn");
            else
                Assert(!LegacyCharacterImport.HasImported(f.Host.Database, p.PlayerId), "missing profile remains a new character");
            long committed = (long)f.Host.Database.LastOperationId;
            f.Send(b, new SpawnSelectMsg { OptionId = legacy != null ? (byte)129 : opt.OptionId, Kind = opt.Kind, Region = opt.Region,
                VesselId = opt.VesselId, LegacyCharacter = legacy });
            Assert((long)f.Host.Database.LastOperationId == committed, "duplicate automatic selection cannot grant twice");
            var key = ScopedSent(f.Transport.Wire, b.SessionId, ScopedAuthorityOp.JoinBegin).Single();
            Assert(ScopedAuthorityWire.TryKey(key, out var scope), "guest receives bootstrap");
            ScopedSceneReady(f.Host, scope);
            f.Apply(b, ScopedFence(f.Transport.Wire, scope));
            // Returning guest retains his own point even after the host moves.
            p.SupportPos = aboard ? new Vector3(1f, 2f, 1f) : current + new Vector3(1f, 0f, 1f);
            Vector3 returning = p.SupportPos;
            f.Host.OnPeerDisconnected(b.SessionId, "directed-guest-reconnect");
            var next = f.Hello(3, f.B);
            f.Apply(next, f.ReachFence(next));
            Assert(f.Sent<SpawnOptionsMsg>(3).Length == 0 && p.SupportPos.Equals(returning),
                "returning character skips both choices and retains its persisted point");
        }

        using (var f = new M4EmbeddedGuestHarness(parent, "embedded-directed-staged-admin", maximum: 3))
        {
            var ownerSession=f.PublishFirstOwner(out _);
            var owner=f.Host.Database.Players[f.A.PlayerId];var source=owner.SupportPos;
            var ownerWallet=(int[])owner.Currencies.Clone();
            var guest=f.Hello(2,f.B);
            f.Send(guest,new ModSyncResultMsg{Decision=ModSyncDecision.Proceed});
            f.Send(guest,new TemplateRequestMsg{TemplateSha256=f.Host.Checkpoints.TemplateSha256,ResumeChunkIndex=-1});
            var opt=f.Sent<SpawnOptionsMsg>(2).Single().Options.Single();
            var guestRecord=f.Host.Database.Players[f.B.PlayerId];var guestWallet=(int[])guestRecord.Currencies.Clone();
            ownerSession.AdminDeckTravelFence=true;
            ownerSession.AdminDeckTravelBoatIndex=101;
            ownerSession.AdminDeckTravelRoutePos=source+new Vector3(10000,0,10000);
            f.Send(guest,new SpawnSelectMsg{OptionId=opt.OptionId,Kind=opt.Kind,Region=opt.Region});
            Assert(!guestRecord.HasCompletedInitialSpawn&&guestRecord.Currencies.SequenceEqual(guestWallet)&&
                owner.SupportPos==source&&owner.Currencies.SequenceEqual(ownerWallet),"guest spawn cannot consume selected region or currency while host scope is staged");
            ownerSession.AdminDeckTravelFence=false;ownerSession.AdminDeckTravelBoatIndex=0;
            ownerSession.AdminDeckTravelRoutePos=default;
            var retry=f.Hello(3,f.B);
            f.Send(retry,new ModSyncResultMsg{Decision=ModSyncDecision.Proceed});
            f.Send(retry,new TemplateRequestMsg{TemplateSha256=f.Host.Checkpoints.TemplateSha256,ResumeChunkIndex=-1});
            var second=f.Sent<SpawnOptionsMsg>(3).Single().Options.Single();
            f.Send(retry,new SpawnSelectMsg{OptionId=second.OptionId,Kind=second.Kind,Region=second.Region});
            Assert(guestRecord.HasCompletedInitialSpawn&&guestRecord.SupportPos==source&&guestRecord.SupportSceneKey==owner.SupportSceneKey&&
                owner.SupportPos==source&&owner.Currencies.SequenceEqual(ownerWallet),"after cancellation guest joins current canonical owner source");
        }
        using (var f = new M4EmbeddedGuestHarness(parent, "embedded-directed-forged", maximum: 3))
        {
            var a = f.PublishFirstOwner(out _);
            var b = f.Hello(2, f.B);
            f.Send(b, new ModSyncResultMsg { Decision = ModSyncDecision.Proceed });
            f.Send(b, new TemplateRequestMsg { TemplateSha256 = f.Host.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });
            int before = f.Host.Database.Vessels.Count;
            f.Send(b, new SpawnSelectMsg { OptionId = 1, Kind = 0, Region = 2, VesselId = Guid.NewGuid(),
                LegacyCharacter = SampleLegacyPayload() });
            Assert(!f.Host.Database.Players[f.B.PlayerId].HasCompletedInitialSpawn &&
                f.Host.Database.Vessels.Count == before &&
                !LegacyCharacterImport.HasImported(f.Host.Database, f.B.PlayerId) &&
                a.Stage == PeerJoinStage.Playing, "forged regional/boat authority cannot mutate a directed spawn");
        }
    }

    private static void TestEmbeddedSessionRestrictions()
    {
        var config = new ServerConfig { WorldId = "m4", MaxClients = 3, EmbeddedSessionLimit = 8,
            EmbeddedSessionPasscode = "session" };
        var client = IdentityCrypto.GenerateIdentity();
        var challenge = Enumerable.Range(1, 32).Select(n => (byte)n).ToArray();
        var hello = new HelloExtMsg
        {
            ProtocolVersion = Protocol.Version, WorldId = config.WorldId, RequestedMode = 1, PlayerName = "Guest",
            IdentityPubKey = client.PublicKey,
            AuthSignature = IdentityCrypto.Sign(client.PrivateKey,
                IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, config.WorldId, client.PublicKey, challenge))
        };
        bool Allows(string supplied)
        {
            hello.Passcode = supplied;
            return new IdentityStore(config).AuthorizeJoin(hello, config.WorldId, Protocol.Version, challenge,
                out _, out _, out _);
        }
        Assert(config.EmbeddedCapacity == 8 && !Allows("") && Allows("session"),
            "an open world can require a session-only code and take the player limit chosen by its owner");
        config.Passcode = "permanent";
        config.EmbeddedSessionLimit = 2;
        Assert(config.EmbeddedCapacity == 2 && !Allows("session") && Allows("permanent"),
            "a temporary code cannot replace the saved passcode");
    }

    private static void TestM4EmbeddedGuestPreparation(string parent)
    {
        string worlds = Path.Combine(parent, "cap");
        string key = M4LocalOwner(parent, out Guid player);
        var pin = EmbeddedLocalOwnerPin.ReadExisting(key);
        Guid world = Guid.NewGuid();
        string worldId = world.ToString("N");
        string directory = Path.Combine(worlds, worldId);
        // Seed an already current snapshot, not an unrelated legacy backup
        // migration. The shell checks below must never open a writer.
        var db = WorldDatabase.CreateDefault(worldId);
        db.InitializeDurableCommandWorld(DedicatedWorldProfile.RequiredFeatures);
        EmbeddedWorldOrigin.RecordNew(db, player, pin.PublicKey);
        using (var writer = new CheckpointWriter(directory))
        {
            writer.AcquireWorldLock();
            writer.CreateFreshDurableCommandLayout(db.RequiredDurableFeatures);
            writer.EnsureTemplate();
            writer.WriteAdminBaseline(db.CloneSnapshot(), Array.Empty<OperationReceiptRecord>());
        }

        string cfgPath = Path.Combine(directory, "server.config.json");
        var cfg = new ServerConfig { WorldId = worldId, WorldDirectory = ".", Port = 0, RequireScopedAuthorityV1 = true };
        using var candidate = new EmbeddedStartCandidates();
        EmbeddedStartCandidates.Ticket previous = null;
        foreach (int maximum in new[] { 1, 2 })
        {
            cfg.MaxClients = maximum;
            File.WriteAllText(cfgPath, cfg.ToJson());
            var selected = EmbeddedOwnedWorld.SelectCurrent(worlds, world, key);
            var expected = M4FileSnapshot(directory);
            Assert(candidate.TryPrepare(directory, PlayableWorldSelection.ForOwnedWorld(selected), out var exact) &&
                candidate.CanOpenCandidate(exact) &&
                candidate.CanPrepareLocalGuests(exact) == (maximum > 1) &&
                !candidate.CanPrepareLocalGuests(previous), "only the exact stopped selection can opt in to capacity above one");
            Assert(!candidate.TryBindOwnerLoopbackWithLocalGuests(exact, player, pin.PublicKey,
                out var port, out var admission) && port == 0 && admission == null &&
                candidate.CanOpenCandidate(exact) && candidate.TryCancel(exact) && M4SameFiles(directory, expected),
                "a preparation without a live writer cannot bind, install the gate, or change the saved world");
            previous = exact;
        }
    }

    private static void TestM4OwnerRetryAfterFenceLoss(string parent)
    {
        using var f = new M4EmbeddedGuestHarness(parent, "owner-retry", 3);
        var first = f.PublishFirstOwner(out var old);
        var guest = f.Hello(2, f.B);
        f.Apply(guest, f.ReachFence(guest));
        f.Host.SetSessionLocked(true);
        f.Gate.RetireOwner(f.Lease, old, 1);
        f.Host.OnPeerDisconnected(first.SessionId, "owner-link-lost");

        var failed = new object();
        Assert(f.Gate.TryArmOwner(f.Lease, failed, 2, f.SourcePort(3), () => true), "first retry");
        var retry = f.Hello(3, f.A);
        var stale = f.ReachFence(retry);
        f.Host.OnPeerDisconnected(retry.SessionId, "owner-retry-lost");
        f.Gate.RetireOwner(f.Lease, failed, 2);
        Assert(f.Host.PlayingCount == 1 && !f.Gate.CanAdvertiseGuests &&
            f.Reserve(5) == EmbeddedGuestAdmission.Admission.Closed, "only existing B remains admitted");

        var current = new object();
        Assert(f.Gate.TryArmOwner(f.Lease, current, 3, f.SourcePort(4), () => true), "second retry");
        var owner = f.Hello(4, f.A);
        var live = f.ReachFence(owner);
        f.Apply(owner, live);
        f.Gate.RetireOwner(f.Lease, failed, 2);
        Assert(!f.Gate.TryPublishOwner(f.Lease, current, 3, owner.NetId, stale.Key, () => true) &&
            f.Gate.TryPublishOwner(f.Lease, current, 3, owner.NetId, live.Key, () => true) &&
            !f.Gate.CanAdvertiseGuests, "a new ticket requires its own live grant and the lock stays closed");
        f.Host.SetSessionLocked(false);
        f.Host.OnPeerDisconnected(first.SessionId, "late-owner-close");
        f.Host.OnPeerDisconnected(retry.SessionId, "late-retry-close");
        Assert(f.Host.PlayingCount == 2 && f.Host.Sessions.ById[guest.SessionId] == guest &&
            f.Host.Sessions.ById[owner.SessionId] == owner && f.Gate.CanAdvertiseGuests &&
            f.Reserve(5) == EmbeddedGuestAdmission.Admission.Reserved, "only the new owner restores admission");
    }

    private static void TestM4EmbeddedReservedCapacity(string parent, int maximum)
    {
        using var f = new M4EmbeddedGuestHarness(parent, "embedded-cap-" + maximum, maximum);
        var link = new object();
        Assert(f.Reserve(2) == EmbeddedGuestAdmission.Admission.Closed &&
            !f.Gate.TryArmOwner(new object(), link, 1, f.SourcePort(1), () => true) &&
            f.Gate.TryArmOwner(f.Lease, link, 1, f.SourcePort(1), () => true) &&
            f.Reserve(2) == EmbeddedGuestAdmission.Admission.Closed, "only the selected local seat before publication");
        var a = f.Hello(1, f.A);
        var ownerFence = f.ReachFence(a);
        Assert(!f.Gate.TryPublishOwner(f.Lease, link, 1, a.NetId, ownerFence.Key, () => true) &&
            f.Reserve(2) == EmbeddedGuestAdmission.Admission.Closed, "server fences alone do not open guest capacity");
        f.Apply(a, ownerFence);
        Assert(f.Reserve(2) == EmbeddedGuestAdmission.Admission.Closed &&
            f.Gate.TryPublishOwner(f.Lease, link, 1, a.NetId, ownerFence.Key, () => true),
            "stock Playing remains owner-only until the exact shell confirms the cut");

        WorldClientSession b = null;
        ScopedJoinFence bFence = default;
        if (maximum == 2)
        {
            b = f.Hello(2, f.B);
            Assert(f.Host.PlayingCount == 1 && f.Reserve(3) == EmbeddedGuestAdmission.Admission.Full,
                "pending ordinary guest counts toward the configured capacity");
            bFence = f.ReachFence(b);
            f.Apply(b, bFence);
            Assert(b.PlayerId == f.B.PlayerId && b.NetId != a.NetId && !f.Host.Identity.IsAdmin(b.PlayerId, b.IdentityPubKeyHex),
                "ordinary guest has its own durably created profile without operator status");
        }
        else
            Assert(f.Reserve(2) == EmbeddedGuestAdmission.Admission.Full, "the owner counts toward a one-player limit");

        f.Gate.RetireOwner(f.Lease, new object(), 1);
        Assert(f.Reserve(3) == EmbeddedGuestAdmission.Admission.Full, "an unrelated owner-link retirement is ignored");
        f.Gate.RetireOwner(f.Lease, link, 1);
        var newLink = new object();
        Assert(f.Reserve(3) == EmbeddedGuestAdmission.Admission.Closed &&
            !f.Gate.TryArmOwner(f.Lease, link, 1, f.SourcePort(4), () => true) &&
            f.Gate.TryArmOwner(f.Lease, newLink, 2, f.SourcePort(4), () => true),
            "no new guest capacity and no reusing the withdrawn owner ticket");

        var returning = f.Hello(4, f.A);
        Assert(f.Host.ConnectedPeerCount == maximum + 1 && f.Host.PlayingCount == maximum &&
            f.Reserve(4) == EmbeddedGuestAdmission.Admission.Closed && f.Reserve(3) == EmbeddedGuestAdmission.Admission.Closed,
            "only one provisional recovery seat overlaps the old authenticated owner at capacity");
        var newFence = f.ReachFence(returning);
        f.Apply(returning, newFence);
        Assert(f.Transport.Refusals.Any(x => x.Session == a.SessionId && x.Reason == RejectReason.AlreadyConnected) &&
            !f.Host.Sessions.ById.ContainsKey(a.SessionId) && !f.Host.Sessions.ByNetId.ContainsKey(a.NetId) &&
            !f.Gate.TryPublishOwner(f.Lease, newLink, 2, a.NetId, ownerFence.Key, () => true) &&
            f.Gate.TryPublishOwner(f.Lease, newLink, 2, returning.NetId, newFence.Key, () => true) &&
            f.Host.ConnectedPeerCount == maximum && f.Host.PlayingCount == maximum &&
            (b == null || f.Host.Sessions.ById[b.SessionId] == b && b.Routing.IsPlaying),
            "stock reconnect evicts precisely A's old route and never revives its scope or drops B");
        Assert(f.Reserve(3) == EmbeddedGuestAdmission.Admission.Full, "exact new publication still uses the original capacity");
        if (b != null)
        {
            f.Send(b, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, bFence));
            Assert(f.Host.Sessions.ById[b.SessionId] == b &&
                ScopedSent(f.Transport.Wire, b.SessionId, ScopedAuthorityOp.LiveGranted).Length == 1,
                "an old-fence retry does not grant again or eject an already-playing guest");
        }
    }

    private static void TestM4EmbeddedStockAccess(string parent)
    {
        using var f = new M4EmbeddedGuestHarness(parent, "embedded-acl", 2);
        var a = f.PublishFirstOwner(out _);
        var denied = f.Hello(2, f.B, wrongPasscode: true);
        Assert(!f.Host.Sessions.ById.ContainsKey(denied.SessionId) &&
            f.Transport.Refusals.Last().Detail.IndexOf("passcode", StringComparison.OrdinalIgnoreCase) >= 0 &&
            f.Count<ModManifestMsg>(denied.SessionId) == 0, "ordinary passcode decision precedes a mod offer");

        var withdrawn = f.Hello(3, f.B);
        Assert(withdrawn.Stage == PeerJoinStage.CheckingMods && !f.Host.Database.Players.ContainsKey(f.B.PlayerId),
            "the configured guest is not a profile while comparing mods");
        Assert(f.Host.Identity.RemoveWhitelist(IdentityCrypto.ToHex(f.B.PublicKey)), "revoke only the disposable stock allowlist entry");
        f.Send(withdrawn, new ModSyncResultMsg { Decision = ModSyncDecision.Proceed });
        Assert(!f.Host.Sessions.ById.ContainsKey(withdrawn.SessionId) && !f.Host.Database.Players.ContainsKey(f.B.PlayerId) &&
            f.Transport.Refusals.Last().Detail.IndexOf("allowlist", StringComparison.OrdinalIgnoreCase) >= 0 &&
            f.Host.Sessions.ById[a.SessionId] == a && f.Host.PlayingCount == 1,
            "unchanged stock ACL recheck denies and leaves A untouched");
    }

    private static void TestM4EmbeddedRevokedPublication(string parent, bool recover)
    {
        using var f = new M4EmbeddedGuestHarness(parent, recover ? "embedded-retired-rejoin" : "embedded-retired-final", 3);
        bool hasOwnerLink = true;
        var a = f.PublishFirstOwner(out var oldLink, () => hasOwnerLink);
        var b = f.Hello(2, f.B);
        var bFence = f.ReachFence(b);
        Assert(b.Stage == PeerJoinStage.WaitingCatchUpAck && !b.ScopedGrantSent && f.Host.PlayingCount == 1,
            "B has the original ordinary scoped fence but has not played");
        hasOwnerLink = false;
        Assert(f.Reserve(3) == EmbeddedGuestAdmission.Admission.Closed, "local owner publication loss withdraws new guest seats");
        hasOwnerLink = true;
        Assert(f.Reserve(3) == EmbeddedGuestAdmission.Admission.Closed &&
            !f.Gate.TryPublishOwner(f.Lease, oldLink, 1, a.NetId, a.ScopedJoin, () => true),
            "the same old link cannot revive an observed lost owner publication");
        if (!recover)
        {
            f.Send(b, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, bFence));
            Assert(!f.Host.Sessions.ById.ContainsKey(b.SessionId) && !b.ScopedGrantSent &&
                ScopedSent(f.Transport.Wire, b.SessionId, ScopedAuthorityOp.LiveGranted).Length == 0 &&
                f.Host.Sessions.ById[a.SessionId] == a && f.Host.PlayingCount == 1,
                "the ordinary final fence rechecks the owner publication before first Playing");
            var rejects = (Dictionary<string, long>)f.Host.Storage.Performance.ToStatus()["joinRejectsByReason"];
            Assert(rejects[nameof(RejectReason.SessionLocked)] == 1,
                "Withdrawing the owner's publication records one rejection for the pending guest");
            return;
        }
        f.Gate.RetireOwner(f.Lease, oldLink, 1);
        var newLink = new object();
        Assert(f.Gate.TryArmOwner(f.Lease, newLink, 2, f.SourcePort(4), () => true), "reserve the next local owner only");
        var newOwner = f.Hello(4, f.A);
        var newFence = f.ReachFence(newOwner);
        f.Apply(newOwner, newFence);
        Assert(!f.Host.Sessions.ById.ContainsKey(a.SessionId) &&
            f.Gate.TryPublishOwner(f.Lease, newLink, 2, newOwner.NetId, newFence.Key, () => true),
            "a genuinely new owner session is published");

        f.Send(b, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, bFence));
        Assert(!f.Host.Sessions.ById.ContainsKey(b.SessionId) && !b.ScopedGrantSent &&
            ScopedSent(f.Transport.Wire, b.SessionId, ScopedAuthorityOp.LiveGranted).Length == 0 &&
            f.Host.PlayingCount == 1 && f.Host.Sessions.ById[newOwner.SessionId] == newOwner,
            "an exact ordinary fence from the earlier owner cut cannot publish B under a newer link");
    }

    private static void TestM4EmbeddedArmFailure(string parent, bool replaceDuringDisconnect)
    {
        using var f = new M4EmbeddedGuestHarness(parent, "embedded-arm-failure-" + replaceDuringDisconnect, 3);
        var original = f.PublishFirstOwner(out var oldLink);
        var pending = f.Hello(2, f.B);
        var pendingFence = f.ReachFence(pending);
        Assert(pending.Stage == PeerJoinStage.WaitingCatchUpAck, "the prior guest holds a real provisional fence");
        f.Gate.RetireOwner(f.Lease, oldLink, 1);

        var failed = new object();
        var replacement = new object();
        var failure = new InvalidOperationException("Synthetic failure while disconnecting the old provisional guest.");
        var duringCleanup = EmbeddedGuestAdmission.Admission.Full;
        f.Transport.BeforeDisconnect = peer =>
        {
            if (peer != pending.SessionId) return;
            f.Transport.BeforeDisconnect = null;
            duringCleanup = f.Reserve(3);
            if (replaceDuringDisconnect)
            {
                f.Host.OnPeerDisconnected(peer, "managed fixture reentrant retirement");
                f.Gate.RetireOwner(f.Lease, failed, 2);
                Assert(f.Gate.TryArmOwner(f.Lease, replacement, 3, f.SourcePort(4), () => true),
                    "an exact newer selection may take ownership during the retiring callback");
            }
            throw failure;
        };

        bool surfaced = false;
        try { f.Gate.TryArmOwner(f.Lease, failed, 2, f.SourcePort(3), () => true); }
        catch (InvalidOperationException ex) when (ReferenceEquals(ex, failure)) { surfaced = true; }
        Assert(surfaced && !f.Host.Sessions.ById.ContainsKey(pending.SessionId) &&
            f.Host.Sessions.ById[original.SessionId] == original && f.Host.PlayingCount == 1,
            "the ordinary retirement fault is visible, the exact old guest is gone, and the playing owner is untouched");
        Assert(duringCleanup == EmbeddedGuestAdmission.Admission.Closed,
            "a transport callback cannot reserve the selected port before the owner arm is sealed");
        Assert(f.Reserve(3) == EmbeddedGuestAdmission.Admission.Closed &&
            !f.Gate.TryArmOwner(f.Lease, failed, 2, f.SourcePort(3), () => true),
            "the failed port stays closed and the failed ticket is consumed");
        if (!replaceDuringDisconnect)
            Assert(f.Gate.TryArmOwner(f.Lease, replacement, 3, f.SourcePort(4), () => true),
                "an explicit fresh ticket can recover the owner after a failed arm");

        var returning = f.Hello(4, f.A);
        var returningFence = f.ReachFence(returning);
        f.Apply(returning, returningFence);
        Assert(f.Gate.TryPublishOwner(f.Lease, replacement, 3, returning.NetId, returningFence.Key, () => true) &&
            f.Host.PlayingCount == 1 && !f.Host.Sessions.ById.ContainsKey(original.SessionId),
            "only the fresh exact arm reaches ordinary Playing and may publish capacity");
        f.Send(pending, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, pendingFence));
        Assert(ScopedSent(f.Transport.Wire, pending.SessionId, ScopedAuthorityOp.LiveGranted).Length == 0,
            "the old guest still has no grant after recovery");
    }

    private static void TestM4EmbeddedRetiredSpawn(string parent)
    {
        using var f = new M4EmbeddedGuestHarness(parent, "embedded-retired-spawn", 2);
        bool hasOwnerLink = true;
        var a = f.PublishFirstOwner(out _, () => hasOwnerLink);
        var b = f.Hello(2, f.B);
        f.Send(b, new ModSyncResultMsg { Decision = ModSyncDecision.Proceed });
        f.Send(b, new TemplateRequestMsg { TemplateSha256 = f.Host.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });
        var option = f.Transport.Wire.Sent.Where(p => p.SessionId == b.SessionId).Select(p => p.Msg)
            .OfType<SpawnOptionsMsg>().Single().Options.Single(o => o.Kind == SpawnOptionDto.KindEmbeddedHost);
        ulong cut = f.Host.Database.LastOperationId;
        int vessels = f.Host.Database.Vessels.Count;
        hasOwnerLink = false;
        f.Send(b, new SpawnSelectMsg { OptionId = option.OptionId, Kind = option.Kind, Region = option.Region, VesselId = option.VesselId });
        Assert(!f.Host.Sessions.ById.ContainsKey(b.SessionId) && f.Host.Sessions.ById[a.SessionId] == a &&
            !f.Host.Database.Players[f.B.PlayerId].HasCompletedInitialSpawn && f.Host.Database.Vessels.Count == vessels &&
            f.Host.Database.LastOperationId == cut, "retired provisional route cannot commit a starter or its durable grant");
    }

    private static void TestM6EmbeddedRelayClassifierEnforcement(string parent)
    {
        // Case 1: SteamRelayOnly (Friends-only) — direct LAN and unknown loopback are both refused;
        // registered Relay port is accepted as a guest Relay seat (never owner) and revocable mid-join.
        using (var f = new M4EmbeddedGuestHarness(parent, "m6-relay-only", maximum: 3))
        {
            int relayPortB = f.SourcePort(2);
            int relayPortC = f.SourcePort(3);
            int unknownLoopbackPort = f.SourcePort(4);
            bool relayBAllowed = true;
            bool relayCAllowed = true;

            Assert(f.Gate.TryInstallGuestSourceClassifier(f.Lease, (IPAddress addr, int port, out EmbeddedGuestAdmission.GuestTransportLease lease) =>
            {
                lease = default;
                if (!IPAddress.Loopback.Equals(addr)) return false; // Friends-only: direct LAN refused.
                if (port == relayPortB)
                {
                    if (!relayBAllowed) return false;
                    lease = new EmbeddedGuestAdmission.GuestTransportLease(isRelay: true, () => relayBAllowed);
                    return true;
                }
                if (port == relayPortC)
                {
                    if (!relayCAllowed) return false;
                    lease = new EmbeddedGuestAdmission.GuestTransportLease(isRelay: true, () => relayCAllowed);
                    return true;
                }
                return false; // Unknown or retired loopback port refused.
            }), "install relay-only guest source classifier before any seats exist");

            // Owner A arms and publishes on its own exact loopback port (not a relay seat).
            var a = f.PublishFirstOwner(out _);
            Assert(!f.Gate.IsRelaySeat(a.SessionId), "local owner seat must never be tagged as a relay seat");

            // Second classifier installation fails closed once seats exist.
            Assert(!f.Gate.TryInstallGuestSourceClassifier(f.Lease, (IPAddress _, int _, out EmbeddedGuestAdmission.GuestTransportLease l) =>
                { l = default; return true; }), "cannot replace classifier after seats exist");

            // Direct LAN IP is refused under SteamRelayOnly.
            Assert(f.Gate.TryReserve(IPAddress.Parse("192.168.1.42"), 41234, out _) == EmbeddedGuestAdmission.Admission.Closed,
                "direct non-loopback LAN guest must be rejected when relayOnly is active");

            // Unknown loopback port (attempting to bypass Relay over 127.0.0.1) is refused.
            Assert(f.Gate.TryReserve(IPAddress.Loopback, unknownLoopbackPort, out _) == EmbeddedGuestAdmission.Admission.Closed,
                "unknown loopback source must be rejected when Relay classifier is active");

            // Registered Relay guest B connects, authenticates as B (never owner A), and reaches Playing.
            var b = f.Hello(2, f.B);
            Assert(f.Gate.IsRelaySeat(b.SessionId), "registered relay guest must carry a relay seat");
            var fenceB = f.ReachFence(b);
            f.Apply(b, fenceB);

            // Registered Relay guest C starts join, then loses relay/friend authorization before JoinApplied.
            var cId = IdentityCrypto.GenerateIdentity();
            f.Host.Identity.AddWhitelist(IdentityCrypto.ToHex(cId.PublicKey));
            var c = f.Hello(3, cId);
            Assert(f.Gate.IsRelaySeat(c.SessionId), "guest C reserved via relay");
            var fenceC = f.ReachFence(c);
            relayCAllowed = false; // Revoke Relay route / Friends policy mid-join.
            Assert(f.Gate.IsRetiredGuest(c), "revoked pre-Playing relay guest is immediately classified as retired");
            f.Send(c, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fenceC));
            Assert(c.Stage != PeerJoinStage.Playing && !f.Host.Sessions.ById.ContainsKey(c.SessionId),
                "revoked relay guest must be rejected before Playing");

            // Existing Playing relay guest B stays unaffected while revoked C cannot re-reserve.
            Assert(b.Stage == PeerJoinStage.Playing &&
                f.Gate.TryReserve(IPAddress.Loopback, relayPortC, out _) == EmbeddedGuestAdmission.Admission.Closed,
                "revoked relay port cannot re-reserve while existing Playing guest stays alive");
        }

        // Case 2: LocalAndSteamRelay (LAN allowed alongside Relay) — non-loopback LAN passes when enabled,
        // unknown loopback still fails closed so Relay isolation holds.
        using (var f = new M4EmbeddedGuestHarness(parent, "m6-lan-and-relay", maximum: 3))
        {
            bool lanAllowed = true;
            Assert(f.Gate.TryInstallGuestSourceClassifier(f.Lease, (IPAddress addr, int port, out EmbeddedGuestAdmission.GuestTransportLease lease) =>
            {
                lease = default;
                if (IPAddress.Loopback.Equals(addr)) return false; // Unmapped loopback stays closed.
                if (!lanAllowed) return false;
                lease = new EmbeddedGuestAdmission.GuestTransportLease(isRelay: false, () => lanAllowed);
                return true;
            }), "install mixed LAN+Relay classifier");

            f.PublishFirstOwner(out _);
            Assert(f.Gate.TryReserve(IPAddress.Loopback, f.SourcePort(2), out _) == EmbeddedGuestAdmission.Admission.Closed,
                "unmapped loopback stays closed even when LAN is open");
            Assert(f.Gate.TryReserve(IPAddress.Parse("192.168.1.55"), 41555, out var lanSeat) == EmbeddedGuestAdmission.Admission.Reserved &&
                lanSeat != null && !lanSeat.IsRelay,
                "direct LAN guest is accepted as non-relay when LAN is allowed");
            f.Gate.Release(lanSeat);
            lanAllowed = false;
            Assert(f.Gate.TryReserve(IPAddress.Parse("192.168.1.55"), 41555, out _) == EmbeddedGuestAdmission.Admission.Closed,
                "direct LAN guest is rejected once LAN policy closes");
        }
    }

    private static void TestM4EmbeddedOwnerRuntimeControls(string parent)
    {
        string dir = Path.Combine(parent, "owner-controls");
        string key = M4LocalOwner(dir, out Guid ownerId);
        var pin = EmbeddedLocalOwnerPin.ReadExisting(key);
        Guid world = Guid.NewGuid();
        string worldId = world.ToString("N");
        string worldDir = Path.Combine(dir, "worlds", worldId);
        var db = WorldDatabase.CreateDefault(worldId);
        db.InitializeDurableCommandWorld(DedicatedWorldProfile.RequiredFeatures);
        EmbeddedWorldOrigin.RecordNew(db, ownerId, pin.PublicKey);
        using (var writer = new CheckpointWriter(worldDir))
        {
            writer.AcquireWorldLock();
            writer.CreateFreshDurableCommandLayout(db.RequiredDurableFeatures);
            writer.EnsureTemplate();
            writer.WriteAdminBaseline(db.CloneSnapshot(), Array.Empty<OperationReceiptRecord>());
        }
        var cfg = new ServerConfig
        {
            WorldId = worldId,
            WorldDirectory = ".",
            Port = 0,
            MaxClients = 3,
            RequireScopedAuthorityV1 = true,
        };
        File.WriteAllText(Path.Combine(worldDir, "server.config.json"), cfg.ToJson());

        var selected = EmbeddedOwnedWorld.SelectCurrent(Path.Combine(dir, "worlds"), world, key);
        using var candidate = new EmbeddedStartCandidates();
        Assert(candidate.TryPrepare(worldDir, PlayableWorldSelection.ForOwnedWorld(selected), out var ticket) &&
            candidate.TryOpen(ticket),
            "prepare and open canonical Embedded candidate");

        // 0. Before bind (unbound candidate), Lock/Pause/Checkpoint must all be refused so
        //    TrySuppressExtraUnpublishedContinueCheckpoint cannot be defeated by pre-bind writes.
        Assert(!candidate.TrySetSessionLocked(ticket, true, out _) &&
               !candidate.TrySetWorldPaused(ticket, true, out _) &&
               !candidate.TryWriteCheckpoint(ticket, out _, out bool recPreBind, out _) && !recPreBind,
            "Unbound canonical candidate must refuse Lock, Pause, and manual Checkpoint");

        Assert(candidate.TryBindOwnerLoopbackWithLocalGuests(ticket, ownerId, pin.PublicKey, out int port, out var admission) &&
            port > 0 && admission != null,
            "bind canonical Embedded candidate with guest admission");

        // 1. Lock / Unlock toggle closes Relay/guest admission while keeping candidate alive
        Assert(candidate.CanAcceptEmbeddedRelayGuests(ticket), "unlocked candidate accepts Relay guests");
        Assert(candidate.TrySetSessionLocked(ticket, locked: true, out bool lockedNow) && lockedNow &&
            !candidate.CanAcceptEmbeddedRelayGuests(ticket),
            "TrySetSessionLocked(true) must lock session and close CanAcceptEmbeddedRelayGuests");
        Assert(candidate.TrySetSessionLocked(ticket, locked: false, out lockedNow) && !lockedNow &&
            candidate.CanAcceptEmbeddedRelayGuests(ticket),
            "TrySetSessionLocked(false) must unlock session and restore CanAcceptEmbeddedRelayGuests");

        // 2. Pause / Resume toggle
        Assert(candidate.TrySetWorldPaused(ticket, paused: true, out bool pausedNow) && pausedNow,
            "TrySetWorldPaused(true) must pause canonical Embedded world");
        Assert(candidate.TrySetWorldPaused(ticket, paused: false, out pausedNow) && !pausedNow,
            "TrySetWorldPaused(false) must resume canonical Embedded world");
        // Bare F8 pause is a true kernel toggle, even when neither command has seen a new client snapshot.
        Assert(candidate.TrySetWorldPaused(ticket, null, out pausedNow) && pausedNow &&
            candidate.TrySetWorldPaused(ticket, null, out pausedNow) && !pausedNow,
            "two immediate canonical toggles must read the live state, not the last projected pause flag");

        // 3. Manual checkpoint advances generation cleanly
        Assert(candidate.TryWriteCheckpoint(ticket, out long gen1, out bool rec1, out string err1) &&
            !rec1 && string.IsNullOrEmpty(err1) && gen1 >= 2L,
            "TryWriteCheckpoint must advance generation cleanly: " + err1);
        Assert(candidate.TryWriteCheckpoint(ticket, out long gen2, out bool rec2, out string err2) &&
            !rec2 && gen2 == gen1 + 1L,
            "Second TryWriteCheckpoint must advance generation monotonically: " + err2);

        // 4. Stale/foreign ticket is refused for all three controls
        using var other = new EmbeddedStartCandidates();
        Assert(!other.TrySetSessionLocked(ticket, true, out _) &&
               !other.TrySetWorldPaused(ticket, true, out _) &&
               !other.TryWriteCheckpoint(ticket, out _, out _, out _),
            "Foreign candidate must reject all owner controls");

        // 5. During PreparingStop, all three controls are refused
        var stopTarget = candidate.GetMenuStopTarget(ticket);
        Assert(stopTarget != null && stopTarget.TryPrepare(), "begin reversible menu stop");
        Assert(!candidate.TrySetSessionLocked(ticket, true, out _) &&
               !candidate.TrySetWorldPaused(ticket, true, out _) &&
               !candidate.TryWriteCheckpoint(ticket, out _, out _, out _),
            "PreparingStop must refuse Lock, Pause, and manual Checkpoint");
        stopTarget.Cancel();
        Assert(candidate.TrySetWorldPaused(ticket, true, out pausedNow) && pausedNow,
            "Cancelling reversible menu stop must restore owner controls");

        // 6. Lock preserves Playing guest B, proactively retires mid-join guest C, rejects new guests,
        //    AND still allows the verified non-admin canonical Embedded owner A to reconnect while locked!
        using (var fx = new M4EmbeddedGuestHarness(dir, "live-lock", maximum: 3))
        {
            var cIdentity = IdentityCrypto.GenerateIdentity();
            fx.Host.Identity.AddWhitelist(IdentityCrypto.ToHex(cIdentity.PublicKey));

            var a = fx.PublishFirstOwner(out var link1);
            Assert(!fx.Host.Identity.IsAdmin(fx.A.PlayerId, IdentityCrypto.ToHex(fx.A.PublicKey)),
                "Canonical owner A must NOT require AdminIds for lock-bypass reconnect");

            var b = fx.Hello(2, fx.B);
            fx.Apply(b, fx.ReachFence(b));
            Assert(b.Stage == PeerJoinStage.Playing && a.Stage == PeerJoinStage.Playing, "A and B both Playing");

            // Guest C starts joining and is mid-join (CheckingMods) when host locks the session
            var c = fx.Hello(3, cIdentity);
            Assert(c.Stage == PeerJoinStage.CheckingMods && fx.Host.Sessions.ById.ContainsKey(c.SessionId),
                "Guest C must be mid-join in CheckingMods before lock");

            // Lock session: B stays Playing, mid-join C is proactively retired, new guest D is rejected
            fx.Host.SetSessionLocked(true);
            Assert(b.Stage == PeerJoinStage.Playing && fx.Host.PlayingCount == 2,
                "Locking session must preserve already-playing guest B");
            Assert(!fx.Host.Sessions.ById.ContainsKey(c.SessionId),
                "Locking session must proactively retire mid-join guest C before Playing");
            Assert(fx.Gate.TryReserve(IPAddress.Loopback, fx.SourcePort(4), out _) == EmbeddedGuestAdmission.Admission.Closed,
                "Locked session must reject new guest reservation");

            // Pause while A & B are playing broadcasts PauseStateMsg to both via TrySetEmbeddedWorldPaused
            fx.Transport.Wire.Sent.Clear();
            Assert(fx.Host.TrySetEmbeddedWorldPaused(true, out bool effPaused) && effPaused && fx.Host.IsPaused &&
                fx.Count<PauseStateMsg>(a.SessionId) == 1 &&
                fx.Count<PauseStateMsg>(b.SessionId) == 1,
                "TrySetEmbeddedWorldPaused must broadcast PauseStateMsg to both A and B");
            Assert(fx.Host.TrySetEmbeddedWorldPaused(false, out effPaused) && !effPaused && !fx.Host.IsPaused,
                "TrySetEmbeddedWorldPaused(false) must resume cleanly");

            // Owner A disconnects while session is LOCKED (owner reconnect grace window):
            // B remains Playing, non-admin canonical owner A reconnects through the locked server,
            // and guest C remains refused until unlock.
            fx.Host.OnPeerDisconnected(a.SessionId, "owner-reconnect-drop");
            fx.Gate.RetireOwner(fx.Lease, link1, 1);
            Assert(b.Stage == PeerJoinStage.Playing && fx.Host.PlayingCount == 1,
                "Owner disconnect during reconnect window must keep Playing guest B connected");
            Assert(fx.Gate.TryReserve(IPAddress.Loopback, fx.SourcePort(4), out _) == EmbeddedGuestAdmission.Admission.Closed,
                "Guest must remain rejected while owner is reconnecting under lock");

            var link2 = new object();
            Assert(fx.Gate.TryArmOwner(fx.Lease, link2, 2, fx.SourcePort(4), () => true),
                "Owner replacement must arm while session is locked");
            var a2 = fx.Hello(4, fx.A);
            var a2Fence = fx.ReachFence(a2);
            fx.Apply(a2, a2Fence);
            Assert(a2.Stage == PeerJoinStage.Playing && fx.Host.PlayingCount == 2,
                "Non-admin canonical Embedded owner A must complete reconnect even while session is locked");
            Assert(fx.Gate.TryPublishOwner(fx.Lease, link2, 2, a2.NetId, a2Fence.Key, () => true),
                "Reconnected owner A must re-publish cleanly");
            Assert(fx.Gate.TryReserve(IPAddress.Loopback, fx.SourcePort(3), out _) == EmbeddedGuestAdmission.Admission.Closed,
                "New guest must still be rejected while lock remains active after owner reconnect");

            // Unlock session: guest C can now reserve a seat
            fx.Host.SetSessionLocked(false);
            Assert(fx.Gate.TryReserve(IPAddress.Loopback, fx.SourcePort(3), out var cSeat) == EmbeddedGuestAdmission.Admission.Reserved &&
                cSeat != null,
                "Unlocking session must re-open admission for guest C");
        }

        Assert(candidate.TryCancel(ticket), "release canonical candidate cleanly");
    }

    private static void TestM4EmbeddedLanBindAndOwnedWorldList(string parent)
    {
        string dir = Path.Combine(parent, "lan-list");
        string worldsRoot = Path.Combine(dir, "worlds");
        string missingKey = Path.Combine(dir, "missing-identity.key");

        // 1. Missing root and missing identity key return empty without creating directories or minting keys.
        Assert(EmbeddedOwnedWorld.ListSummaries(worldsRoot, missingKey).Length == 0 &&
               !Directory.Exists(worldsRoot) && !File.Exists(missingKey),
            "ListSummaries must return empty on missing root/key without creating files or directories");

        Directory.CreateDirectory(worldsRoot);
        Assert(EmbeddedOwnedWorld.ListSummaries(worldsRoot, missingKey).Length == 0 && !File.Exists(missingKey),
            "ListSummaries must never mint an identity key when missing");

        string ownerKey = M4LocalOwner(dir, out Guid ownerId);
        var ownerPin = EmbeddedLocalOwnerPin.ReadExisting(ownerKey);
        var foreignIdentity = IdentityCrypto.GenerateIdentity();
        string foreignPubHex = IdentityCrypto.ToHex(foreignIdentity.PublicKey);

        // Seed worlds: (a) valid owned, (b) foreign-owned, (c) standalone-plugin, (d) Steam-required,
        // (e) missing server.config.json, (f) mismatched WorldId in config, (g) banned owner, (h) non-GUID noise folder
        Guid validGuid = Guid.NewGuid();
        Guid foreignGuid = Guid.NewGuid();
        Guid pluginGuid = Guid.NewGuid();
        Guid steamGuid = Guid.NewGuid();
        Guid missingCfgGuid = Guid.NewGuid();
        Guid wrongIdCfgGuid = Guid.NewGuid();
        Guid bannedOwnerGuid = Guid.NewGuid();
        void SeedWorld(Guid id, Guid creatorId, string creatorPubHex, string name, int gameDay,
            bool withPlugin = false, bool requireSteam = false, bool omitConfig = false,
            string configWorldIdOverride = null, bool banOwner = false)
        {
            string wId = id.ToString("N");
            string wDir = Path.Combine(worldsRoot, wId);
            var db = WorldDatabase.CreateDefault(wId);
            db.GameDay = gameDay;
            db.TimeOfDay = 11.5f;
            db.InitializeDurableCommandWorld(DedicatedWorldProfile.RequiredFeatures);
            EmbeddedWorldOrigin.RecordNew(db, creatorId, creatorPubHex);
            using (var writer = new CheckpointWriter(wDir))
            {
                writer.AcquireWorldLock();
                writer.CreateFreshDurableCommandLayout(db.RequiredDurableFeatures);
                writer.EnsureTemplate();
                writer.WriteAdminBaseline(db.CloneSnapshot(), Array.Empty<OperationReceiptRecord>());
            }
            if (!omitConfig)
            {
                var cfg = new ServerConfig
                {
                    WorldId = configWorldIdOverride ?? wId,
                    WorldDirectory = ".",
                    WorldName = name,
                    Port = 0,
                    MaxClients = 3,
                    RequireScopedAuthorityV1 = true,
                    EnableServerPlugins = withPlugin,
                    RequireVerifiedSteamIdentity = requireSteam,
                };
                if (banOwner) cfg.BlacklistIds.Add(creatorPubHex);
                File.WriteAllText(Path.Combine(wDir, "server.config.json"), cfg.ToJson());
            }
        }

        SeedWorld(validGuid, ownerId, ownerPin.PublicKey, "My Co-op Sea", gameDay: 7);
        SeedWorld(foreignGuid, foreignIdentity.PlayerId, foreignPubHex, "Foreign Sea", gameDay: 3);
        SeedWorld(pluginGuid, ownerId, ownerPin.PublicKey, "Dedicated Plugin Sea", gameDay: 5, withPlugin: true);
        SeedWorld(steamGuid, ownerId, ownerPin.PublicKey, "Steam Auth Sea", gameDay: 4, requireSteam: true);
        SeedWorld(missingCfgGuid, ownerId, ownerPin.PublicKey, "Missing Cfg Sea", gameDay: 2, omitConfig: true);
        SeedWorld(wrongIdCfgGuid, ownerId, ownerPin.PublicKey, "Wrong Id Sea", gameDay: 6, configWorldIdOverride: Guid.NewGuid().ToString("N"));
        SeedWorld(bannedOwnerGuid, ownerId, ownerPin.PublicKey, "Banned Owner Sea", gameDay: 8, banOwner: true);
        Directory.CreateDirectory(Path.Combine(worldsRoot, "not-a-guid-folder"));

        var validBefore = M4FileSnapshot(Path.Combine(worldsRoot, validGuid.ToString("N")));
        var summaries = EmbeddedOwnedWorld.ListSummaries(worldsRoot, ownerKey);
        var validAfter = M4FileSnapshot(Path.Combine(worldsRoot, validGuid.ToString("N")));
        Assert(validBefore.SequenceEqual(validAfter), "ListSummaries must never modify files in inspected worlds");
        Assert(summaries.Length == 7, "ListSummaries must ignore non-GUID folders and inspect all 7 GUID worlds");
        Assert(summaries[0].WorldGuid == validGuid && summaries[0].CanContinue && summaries[0].MaxClients == 3 &&
               summaries[0].WorldName == "My Co-op Sea" && summaries[0].GameDay == 7 &&
               summaries[0].Generation >= 1L && string.IsNullOrEmpty(summaries[0].RefusalReason),
            "First sorted entry must be the continuable owned world with exact metadata");
        Assert(!summaries.Single(s => s.WorldGuid == foreignGuid).CanContinue, "Foreign-owned world must not be continuable");
        Assert(!summaries.Single(s => s.WorldGuid == pluginGuid).CanContinue &&
               summaries.Single(s => s.WorldGuid == pluginGuid).RefusalReason.Contains("Dedicated"),
            "World requiring standalone server plugins must be flagged non-continuable");
        Assert(!summaries.Single(s => s.WorldGuid == steamGuid).CanContinue, "Steam-identity-required world must not be continuable");
        Assert(!summaries.Single(s => s.WorldGuid == missingCfgGuid).CanContinue, "World without server.config.json must not be continuable");
        Assert(!summaries.Single(s => s.WorldGuid == wrongIdCfgGuid).CanContinue, "World with mismatched config.WorldId must not be continuable");
        Assert(!summaries.Single(s => s.WorldGuid == bannedOwnerGuid).CanContinue, "World banning local owner must not be continuable");

        // .bak-only recoverable key still lists non-Solo owned worlds cleanly
        string ownerKeyBak = ownerKey + ".bak";
        File.Copy(ownerKey, ownerKeyBak, overwrite: true);
        File.Delete(ownerKey);
        try
        {
            var bakSummaries = EmbeddedOwnedWorld.ListSummaries(worldsRoot, ownerKey);
            Assert(bakSummaries.Length == 7 && bakSummaries[0].WorldGuid == validGuid && bakSummaries[0].CanContinue,
                "ListSummaries must support .bak-recoverable owner key parity with SelectCurrent");
        }
        finally
        {
            File.Move(ownerKeyBak, ownerKey);
        }

        // 2. Canonical LAN bind validates port, cleans up failed bind on port conflict, and gates LanHost advertisement
        var selected = EmbeddedOwnedWorld.SelectCurrent(worldsRoot, validGuid, ownerKey);
        Assert(selected.MatchesListing(summaries[0]) &&
            !selected.MatchesListing(new EmbeddedOwnedWorldSummary(validGuid, selected.WorldId, "Replaced",
                selected.Generation, 7, 0, false, false, true, "", "different checkpoint")),
            "Continue must match the displayed checkpoint even with a reused world id and generation");
        using (var candidate = new EmbeddedStartCandidates())
        {
            Assert(candidate.TryPrepare(selected.WorldDirectory, PlayableWorldSelection.ForOwnedWorld(selected), out var ticket) &&
                !candidate.TrySetGuestSessionOptions(ticket, "", 1) &&
                candidate.TrySetGuestSessionOptions(ticket, "session-only", 2) &&
                candidate.TryOpen(ticket) && !candidate.TrySetGuestSessionOptions(ticket, "", 3),
                "prepare and open canonical LAN candidate");
            Assert(!candidate.TryBindOwnerLanWithGuests(ticket, ownerId, ownerPin.PublicKey, -1, true, "0.20.0", out _, out _) &&
                   !candidate.TryBindOwnerLanWithGuests(ticket, ownerId, ownerPin.PublicKey, 70000, true, "0.20.0", out _, out _),
                "Invalid LAN listen ports must be rejected before binding");
            // Occupy a UDP port so TryBindOwnerLanWithGuests fails on busy port, then verify fallback to port 0 still succeeds cleanly
            using (var blocker = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Any, 0)))
            {
                int busyPort = ((IPEndPoint)blocker.Client.LocalEndPoint).Port;
                Assert(!candidate.TryBindOwnerLanWithGuests(ticket, ownerId, ownerPin.PublicKey, busyPort, true, "0.20.0", out _, out _) &&
                       !candidate.IsBoundEmbeddedLan(ticket),
                    "Busy LAN port failure must reset transport cleanly without poisoning retry");
            }
            Assert(candidate.TryBindOwnerLanWithGuests(ticket, ownerId, ownerPin.PublicKey, 0, true, "0.20.0",
                out int boundPort, out var admission) && boundPort > 0 && admission?.Maximum == 2,
                "Valid LAN listen bind must succeed with ephemeral port and guest admission after busy-port retry");
            Assert(candidate.IsBoundEmbeddedLan(ticket) && candidate.IsCurrentCandidateBoundEmbeddedLan,
                "IsBoundEmbeddedLan must report true for LAN-bound candidate");
            Assert(candidate.ProbeLanAdvertisementForTest(ticket) == null,
                "LAN discovery MUST stay silent (null) before the owner connects and publishes");
            Assert(candidate.TryCancel(ticket), "cancel LAN candidate cleanly");
        }
        var stored = ServerConfig.ReadRequiredPrimaryConfig(Path.Combine(selected.WorldDirectory, "server.config.json"),
            canonicalDedicated: true, out _);
        Assert(stored.EmbeddedCapacity == 3 && stored.EffectivePasscode == "",
            "temporary guest restrictions must not change the stopped world's saved settings");
        Assert(!EmbeddedOwnedWorld.SelectCurrent(worldsRoot, validGuid, ownerKey).MatchesListing(summaries[0]),
            "Continue must decline a stale listing after the world is saved again");

        // 3. In-memory admission verifies CanAdvertiseGuests lifecycle:
        //    false before owner publish -> true when published & unlocked -> false on lock/mid-join-full/Playing-full/PreparingStop/owner-route-false/owner-retire
        using (var fx = new M4EmbeddedGuestHarness(dir, "lan-adv", maximum: 2))
        {
            bool ownerRouteCurrent = true;
            Assert(!fx.Gate.CanAdvertiseGuests, "CanAdvertiseGuests must be false before owner is published");
            var a = fx.PublishFirstOwner(out var link1, published: () => ownerRouteCurrent);
            Assert(fx.Gate.CanAdvertiseGuests, "CanAdvertiseGuests must become true after owner publishes with free slot");

            // Flipping owner route predicate to false stops advertising without mutating/forgetting owner state
            ownerRouteCurrent = false;
            Assert(!fx.Gate.CanAdvertiseGuests, "CanAdvertiseGuests must be false when owner route proof is false");
            ownerRouteCurrent = true;
            Assert(fx.Gate.CanAdvertiseGuests, "Side-effect-free CanAdvertiseGuests must not retire owner on transient probe");

            fx.Host.SetSessionLocked(true);
            Assert(!fx.Gate.CanAdvertiseGuests, "CanAdvertiseGuests must become false when session is locked");
            fx.Host.SetSessionLocked(false);
            Assert(fx.Gate.CanAdvertiseGuests, "CanAdvertiseGuests must restore when session unlocks");

            Assert(fx.Host.TryPrepareMenuStop(), "begin reversible menu stop");
            Assert(!fx.Gate.CanAdvertiseGuests, "CanAdvertiseGuests must become false during PreparingStop");
            fx.Host.CancelMenuStop();
            Assert(fx.Gate.CanAdvertiseGuests, "CanAdvertiseGuests must restore after CancelMenuStop");

            // Mid-join guest B takes the last seat -> advertising stops immediately (even before B reaches Playing)
            var b = fx.Hello(2, fx.B);
            Assert(b.Stage == PeerJoinStage.CheckingMods && !fx.Gate.CanAdvertiseGuests,
                "CanAdvertiseGuests must be false as soon as a mid-join guest occupies the last seat");
            fx.Apply(b, fx.ReachFence(b));
            Assert(!fx.Gate.CanAdvertiseGuests, "CanAdvertiseGuests must remain false when Playing reaches max capacity");

            // Retire owner -> advertising stays false even after B leaves
            fx.Host.OnPeerDisconnected(b.SessionId, "guest-left");
            Assert(fx.Gate.CanAdvertiseGuests, "CanAdvertiseGuests restores once a slot opens");
            fx.Gate.RetireOwner(fx.Lease, link1, 1);
            Assert(!fx.Gate.CanAdvertiseGuests, "CanAdvertiseGuests must become false once owner is retired");
        }
    }

    private sealed class M4EmbeddedGuestHarness : IDisposable
    {
        internal readonly WorldServerHost Host;
        internal readonly EmbeddedGuestAdmission Gate;
        internal readonly M4EmbeddedGuestTransport Transport = new M4EmbeddedGuestTransport();
        internal readonly object Lease = new object();
        internal readonly ClientIdentity A = IdentityCrypto.GenerateIdentity(), B = IdentityCrypto.GenerateIdentity();
        internal bool OfferAdminWorkbench;
        private const string Passcode = "synthetic-m4-fixture-passcode";

        internal M4EmbeddedGuestHarness(string parent, string leaf, int maximum)
        {
            string root = Path.Combine(parent, leaf);
            string worldId = Guid.NewGuid().ToString("N");
            string world = Path.Combine(root, "world"), plugins = Path.Combine(root, "plugins");
            Directory.CreateDirectory(plugins);
            string file = Path.Combine(plugins, "EmbeddedAdmissionFixture.dll");
            File.WriteAllText(file, "Inert compatibility fixture. Never loaded.");
            string ownerKey = IdentityCrypto.ToHex(A.PublicKey);
            var seed = WorldDatabase.CreateDefault(worldId);
            seed.InitializeDurableCommandWorld(DedicatedWorldProfile.RequiredFeatures);
            EmbeddedWorldOrigin.RecordNew(seed, A.PlayerId, ownerKey);
            var profile = seed.GetOrCreatePlayer(A.PlayerId, "A", "npc:auto|scoped");
            profile.SupportKind = SupportAnchorKind.Shore;
            // A published fixture owner must have a real support point for directed first guests.
            profile.SupportPos = new Vector3(-43634f, 4f, -44085f);
            profile.HasCompletedInitialSpawn = true;
            using (var writer = new CheckpointWriter(world))
            {
                writer.AcquireWorldLock();
                writer.CreateFreshDurableCommandLayout(seed.RequiredDurableFeatures);
                writer.EnsureTemplate();
                writer.WriteAdminBaseline(seed.CloneSnapshot(), Array.Empty<OperationReceiptRecord>());
            }
            var config = new ServerConfig { WorldId = worldId, Port = 0, MaxClients = maximum, Passcode = Passcode,
                ShareMods = false, RequireScopedAuthorityV1 = true, PauseWhenEmpty = false };
            config.WhitelistIds.Add(ownerKey);
            config.WhitelistIds.Add(IdentityCrypto.ToHex(B.PublicKey));
            Host = new WorldServerHost(world, Transport, config, prelockedCheckpoints: null, standardStandaloneWorlds: true);
            Transport.Host = Host;
            try
            {
                Host.ModSharing.ConfigureExplicitHostPlugins(plugins,
                    () => new List<LoadedPlugin> { new LoadedPlugin
                        { Guid = "com.test.sailwindcoop.embedded-admission", Version = "1.0", Name = "Managed gate fixture", Location = file } },
                    () => Array.Empty<string>(), () => false, () => new List<ModSetting>());
                var origin = EmbeddedWorldOrigin.RequireExisting(Host.Database, A.PlayerId, ownerKey);
                Assert(Host.TryCreateEmbeddedGuestAdmission(origin, Lease, out Gate), "select the explicit server-only gate");
            }
            catch { Dispose(); throw; }
        }

        internal int SourcePort(uint sid) => checked(25000 + (int)sid);
        internal EmbeddedGuestAdmission.Admission Reserve(uint sid) => Gate.TryReserve(IPAddress.Loopback, SourcePort(sid), out _);

        internal WorldClientSession Hello(uint sid, ClientIdentity identity, bool wrongPasscode = false)
        {
            Assert(Gate.TryReserve(IPAddress.Loopback, SourcePort(sid), out var seat) == EmbeddedGuestAdmission.Admission.Reserved &&
                Gate.TryAssignOrdinarySession(seat, sid), "the fake carrier yields just the exact selected ordinary seat");
            Host.OnPeerConnected(sid, "127.0.0.1:" + SourcePort(sid));
            var peer = Host.Sessions.ById[sid];
            Send(peer, new HelloExtMsg
                { ProtocolVersion = Protocol.Version, WorldId = Host.Database.WorldId, IdentityPubKey = identity.PublicKey });
            var challenge = Sent<HelloExtAckMsg>(sid).Single();
            Assert(challenge.Mode == 0 && challenge.SessionId == sid && challenge.AssignedNetId == 0 &&
                challenge.ChallengeOrAck?.Length == 32, "ordinary challenge and correct new session");
            Send(peer, new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version, RequestedMode = (byte)(1 | HelloExtMsg.ModeFlagModCheck),
                WorldId = challenge.WorldId, PlayerName = identity.PlayerId == A.PlayerId ? "A" : "B", Avatar = "npc:auto|scoped",
                IdentityPubKey = identity.PublicKey, Passcode = wrongPasscode ? "wrong-fixture-passcode" : Passcode,
                AuthSignature = IdentityCrypto.Sign(identity.PrivateKey,
                    IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, challenge.WorldId, identity.PublicKey, challenge.ChallengeOrAck)),
                CachedTemplateSha256 = Host.Checkpoints.TemplateSha256, GameBuild = "1.0.5",
                NativeDomains = NativeDomainContract.All, DeckCharts = true, CompleteNativeConsumption = true,
                NativeWaterReceiptV3 = challenge.HasCurrentNativeWaterContract, SupportsInteractiveSpawn = true,
                AdminWorkbenchV1=OfferAdminWorkbench&&challenge.AdminWorkbenchV1,
                CoreFeatures = ScopedTestFeatures | HelloExtClientFeatures.NativeConsumptionV1 |
                    HelloExtClientFeatures.AtomicNativeWaterV1 | HelloExtClientFeatures.ExactMoneyOffers |
                    HelloExtClientFeatures.HandTransfersV1 | HelloExtClientFeatures.ScopedItemStreamsV1 |
                    HelloExtClientFeatures.AtomicStarterSetV1,
            });
            if (!wrongPasscode)
                Assert(Host.Sessions.ById[sid] == peer && Count<ModManifestMsg>(sid) == 1 &&
                    peer.Stage == PeerJoinStage.CheckingMods && peer.NetId == 0, "stock signed pending mod comparison");
            return peer;
        }

        internal ScopedJoinFence ReachFence(WorldClientSession peer)
        {
            Send(peer, new ModSyncResultMsg { Decision = ModSyncDecision.Proceed });
            Send(peer, new TemplateRequestMsg { TemplateSha256 = Host.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });
            var options = Sent<SpawnOptionsMsg>(peer.SessionId).SingleOrDefault();
            if (options != null)
            {
                var spawn = options.Options.SingleOrDefault(o => o.Kind == SpawnOptionDto.KindEmbeddedHost)
                    ?? options.Options.First(o => o.Kind == 0);
                Send(peer, new SpawnSelectMsg
                    { OptionId = spawn.OptionId, Kind = spawn.Kind, Region = spawn.Region, VesselId = spawn.VesselId });
            }
            Assert(ScopedAuthorityWire.TryKey(ScopedSent(Transport.Wire, peer.SessionId, ScopedAuthorityOp.JoinBegin).Single(),
                out var key) && key.Session == peer.SessionId && key.WorldEpoch == Host.Database.WorldEpoch &&
                Sent<JoinBootstrapBeginMsg>(peer.SessionId).Single().BaselineTick == key.Tick &&
                Sent<JoinBootstrapEndMsg>(peer.SessionId).Single().Ok, "real ordinary bootstrap cut for the selected player");
            ScopedSceneReady(Host, key);
            return ScopedFence(Transport.Wire, key);
        }

        internal void Apply(WorldClientSession peer, ScopedJoinFence fence)
        {
            Send(peer, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fence));
            Assert(peer.Stage == PeerJoinStage.Playing && peer.Routing.IsPlaying && peer.ScopedGrantSent &&
                ScopedSent(Transport.Wire, peer.SessionId, ScopedAuthorityOp.LiveGranted).Length == 1,
                "ordinary server exclusively grants Playing after the three prefixes");
        }

        internal WorldClientSession PublishFirstOwner(out object link, Func<bool> published = null)
        {
            link = new object();
            Assert(Gate.TryArmOwner(Lease, link, 1, SourcePort(1), () => true), "select the initial local owner seat");
            var a = Hello(1, A);
            var fence = ReachFence(a);
            Apply(a, fence);
            Assert(Gate.TryPublishOwner(Lease, link, 1, a.NetId, fence.Key, published ?? (() => true)),
                "bind guest capacity to the exact Playing owner");
            return a;
        }

        internal void Send(WorldClientSession peer, INetMessage message) => ScopedSend(Host, peer.SessionId, message);
        internal int Count<T>(uint sid) where T : class, INetMessage => Sent<T>(sid).Length;
        internal T[] Sent<T>(uint sid) where T : class, INetMessage =>
            Transport.Wire.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg).OfType<T>().ToArray();

        public void Dispose()
        {
            try { Host.Dispose(); }
            finally
            {
                Array.Clear(A.PrivateKey, 0, A.PrivateKey.Length);
                Array.Clear(B.PrivateKey, 0, B.PrivateKey.Length);
            }
        }
    }

    private sealed class M4EmbeddedGuestTransport : IWorldServerTransport
    {
        internal readonly CapturingTransport Wire = new CapturingTransport();
        internal readonly List<(uint Session, RejectReason Reason, string Detail)> Refusals =
            new List<(uint, RejectReason, string)>();
        internal WorldServerHost Host;
        internal Action<uint> BeforeDisconnect;
        private void Check(uint peer) => Assert(peer >= 1 && peer <= 4 && Wire.Sent.Count + Refusals.Count < 4096,
            "bounded in-memory carrier, four sequential fixture session IDs");

        public void SendToPeer(uint peer, byte channel, DeliveryMethod method, INetMessage message)
        { Check(peer); Wire.SendToPeer(peer, channel, method, message); }
        public void SendRawEnvelope(uint peer, byte channel, DeliveryMethod method, uint bubble, uint epoch,
            uint sender, MsgType inner, ArraySegment<byte> payload)
        { Check(peer); Wire.SendRawEnvelope(peer, channel, method, bubble, epoch, sender, inner, payload); }
        public void SendRawDirect(uint peer, byte channel, DeliveryMethod method, MsgType type, ArraySegment<byte> payload)
        { Check(peer); Wire.SendRawDirect(peer, channel, method, type, payload); }
        public void DisconnectPeer(uint peer, RejectReason reason, string detail)
        {
            Check(peer);
            Refusals.Add((peer, reason, detail));
            BeforeDisconnect?.Invoke(peer);
            Host.OnPeerDisconnected(peer, "managed fixture disconnect");
        }
    }
}
