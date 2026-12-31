using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestDurableRescueWal(string tempRoot)
    {
        string world = Path.Combine(tempRoot, "durable-rescue-ticket-crash");
        var cfg = new ServerConfig { WorldId = "durable-rescue-ticket-crash", DurableCommandWorld = true, DurableRescueV1 = true,
            UseRealStarterWorld = false, CrewMode = ServerConfig.CrewModeSoloTeams };
        var identity = IdentityCrypto.GenerateIdentity();
        cfg.AdminIds.Add(identity.PlayerId.ToString("N"));
        var other = IdentityCrypto.GenerateIdentity();
        ulong committed, epoch;
        Guid ticket, targetId, sourceId;
        uint targetGeneration;
        const uint sid = 19, strangerSid = 20;
        long utc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        AssertLayoutRefused(() => { using var fail = new WorldServerHost(world, new NullTransport(), cfg); });
        Assert(!Directory.Exists(world), "live startup must refuse an unqualified layout before creating a world");
        using (var host = new WorldServerHost(world, new ModApiSmokeTransport(), cfg,
            prelockedCheckpoints: null, qualifyStagedRescueLayoutForTests: true))
        {
            var wire = (ModApiSmokeTransport)host.TransportInternal;
            AuthenticateModClient(host, wire, sid, identity, "Rescue", Array.Empty<ModRegistrationRecord>(), out bool reject);
            Assert(!reject, "rescue actor admitted");
            AuthenticateModClient(host, wire, strangerSid, other, "Other", Array.Empty<ModRegistrationRecord>(), out reject);
            Assert(!reject, "other actor admitted");
            var actor = host.Sessions.ById[sid];
            var stranger = host.Sessions.ById[strangerSid];
            VesselRecord target = host.Database.AddStarterVessel(101, new Vector3(10f, 0f, 10f));
            VesselRecord source = host.Database.AddStarterVessel(102, new Vector3(20f, 0f, 20f));
            target.OwnerCrewId = host.Database.Players[actor.PlayerId].CrewId;
            target.WaterLevel = 0.8f;
            targetId = target.VesselId;
            sourceId = source.VesselId;
            targetGeneration = target.Generation;
            epoch = host.Database.WorldEpoch;
            var priorSupport = host.Database.Players[actor.PlayerId].SupportPos;
            ulong priorOpId = host.Database.LastOperationId;
            SendModWireMsg(host, sid, new RecoverVesselRequestMsg
            {
                Mode = RecoverVesselRequestMsg.ModePlayerAndVessel, BoatIndex = target.BoatIndex,
                DestinationPortIndex = 9, ClientRequestId = 113u,
            });
            SendModWireMsg(host, sid, new WorldAdminEnvelopeMsg
            {
                SubType = (ushort)WorldAdminSubType.None,
                Payload = System.Text.Encoding.UTF8.GetBytes("debug tp-confirm 9 101 2147483648"),
            });
            foreach (uint rejectedRequest in new[] { 113u, 0x80000000u })
                Assert(wire.Sent.Any(p => p.SessionId == sid && p.Msg is VesselLifecycleStateMsg response &&
                    response.RequestId == rejectedRequest && !response.Succeeded && response.ErrorReason == WorldServerHost.LegacyRescueUnavailable),
                    "old gameplay and admin commands both receive an honest rejected lifecycle outcome");
            Assert(wire.Sent.Any(p => p.SessionId == sid && p.Msg is WorldAdminEnvelopeMsg reply &&
                    reply.SubType == (ushort)WorldAdminSubType.CommandResult &&
                    System.Text.Encoding.UTF8.GetString(reply.Payload) == WorldServerHost.LegacyRescueUnavailable) &&
                host.Database.Players[actor.PlayerId].SupportPos == priorSupport && target.Generation == targetGeneration &&
                target.WaterLevel == 0.8f && host.Database.LastOperationId == priorOpId,
                "neither legacy writer may bypass the required rescue facts");
            source.Moorings.Add(new MooringLinkDto { IsVesselTarget = true, TargetBoatIndex = target.BoatIndex });
            host.WriteEmbeddedCheckpoint();
            // The unrelated dock line was attached after the checkpoint; replay must preserve
            // the entire resolved mooring result, not just remove links found in the checkpoint.
            source.Moorings.Add(new MooringLinkDto { MooringIndex = 1, TargetDockId = 99, IsActive = true });

            var intent = new DurableRescueIntent(RecoverVesselRequestMsg.ModePlayerAndVessel,
                target.BoatIndex, targetId, targetGeneration, 9);
            ulong beforeRevalidation = host.Database.LastOperationId;
            using (host.Events.Subscribe<SailwindCoop.Server.Contracts.VesselSpawnPlanningEvent>(_ => target.Generation++))
            {
                Assert(host.PrepareDurableRescue(actor, epoch, Guid.NewGuid(), intent, 80, out var changedDuringHook) == RescueIntentResult.Prepared &&
                       host.ConfirmDurableRescue(actor, epoch, changedDuringHook, 90, utc, statusOnly: false, out _) == RescueIntentResult.Refused &&
                       host.Database.LastOperationId == beforeRevalidation && target.Generation == targetGeneration + 1,
                    "reentrant spawn planning must not accept a replacement vessel generation");
            }
            target.Generation = targetGeneration; // controlled fixture; the refused command wrote no state.
            stranger.AboardBoatIndex = target.BoatIndex;
            var strangerProfile = host.Database.Players[stranger.PlayerId];
            var previousSupport = strangerProfile.SupportPos;
            Assert(host.PrepareDurableRescue(actor, epoch, Guid.NewGuid(), intent, 91, out var occupied) == RescueIntentResult.Prepared &&
                   host.ConfirmDurableRescue(actor, epoch, occupied, 92, utc, statusOnly: false, out var shoreReceipt) == RescueIntentResult.Committed &&
                   shoreReceipt.ResultPayload[1] == (byte)DurableRescueOutcome.ShoreOnlyOccupied &&
                   host.Database.Players[actor.PlayerId].SupportKind == SupportAnchorKind.Shore &&
                   strangerProfile.SupportPos == previousSupport && target.WaterLevel == 0.8f &&
                   target.Generation == targetGeneration,
                "occupied recovery is a successful shore-only move; do not mutate another sailor or their boat");
            stranger.AboardBoatIndex = 0;
            Guid nonce = Guid.NewGuid();
            Assert(host.PrepareDurableRescue(actor, epoch, nonce, intent, 100, out ticket) == RescueIntentResult.Prepared,
                "prepare a WST8 rescue");
            Assert(host.PrepareDurableRescue(actor, epoch, nonce, intent, 110, out var same) == RescueIntentResult.Prepared && same == ticket,
                "retrying the same prepare returns the same ticket");
            var changed = new DurableRescueIntent(intent.Mode, intent.BoatIndex, intent.VesselId, intent.Generation, 15);
            Assert(host.PrepareDurableRescue(actor, epoch, nonce, changed, 120, out _) == RescueIntentResult.Refused &&
                   host.ConfirmDurableRescue(stranger, epoch, ticket, 120, utc, statusOnly: false, out _) == RescueIntentResult.Unknown &&
                   host.ConfirmDurableRescue(actor, epoch + 1, ticket, 120, utc, statusOnly: false, out _) == RescueIntentResult.Refused,
                "a ticket must not be reinterpreted, stolen or used in another epoch");
            Assert(host.ConfirmDurableRescue(actor, epoch, ticket, 130, utc, statusOnly: true, out _) == RescueIntentResult.Unknown,
                "status cannot consume a prepared ticket");

            committed = host.Database.LastOperationId + 1;
            host.Wal.AfterFrameFlushForTest = () => throw new IOException("injected termination after durable rescue flush");
            ExpectWalFence(() => host.ConfirmDurableRescue(actor, epoch, ticket, 140, utc, statusOnly: false, out _));
            Assert(host.Database.LastOperationId < committed && target.Generation == targetGeneration,
                "failed live projection must not acknowledge or move the vessel before recovery");
            host.SimulateCrashDispose();
        }

        cfg.DurableCommandWorld = null;
        cfg.DurableRescueV1 = null;
        AssertLayoutRefused(() => { using var fail = new WorldServerHost(world, new NullTransport(), cfg); });
        var startupOptions = new SailwindCoop.Server.ServerCliOptions { WorldArg = world, BaseDir = world };
        string standaloneConfig = Path.Combine(world, "server.config.json");
        Assert(!File.Exists(standaloneConfig), "fixture starts without a standalone configuration");
        AssertLayoutRefused(() => SailwindCoop.Server.DedicatedServerApp.ResolveStartupConfig(
            startupOptions, out _, out _, out _, out _));
        Assert(!File.Exists(standaloneConfig), "standalone preflight must refuse before creating configuration");
        string oldDll = Environment.GetEnvironmentVariable("SAILWIND_V7_BASELINE_DLL");
        if (!string.IsNullOrWhiteSpace(oldDll)) AssertOldServerRefuses(oldDll, world);
        string readerOnlyDll = Environment.GetEnvironmentVariable("SAILWIND_WST8_GUARD_BASELINE_DLL");
        if (!string.IsNullOrWhiteSpace(readerOnlyDll))
        {
            AssertOldServerRefuses(readerOnlyDll, world, "exceeds transfer bounds");
            Console.WriteLine("Verified reader-only e532a8e0 rejects the required rescue marker and cannot skip a durable rescue record.");
        }
        // Historical binaries can leave their default config when probing a new layout. If
        // present, verify the new CLI also refuses with that explicit input untouched.
        if (File.Exists(standaloneConfig))
        {
            byte[] previousConfig = File.ReadAllBytes(standaloneConfig);
            AssertLayoutRefused(() => SailwindCoop.Server.DedicatedServerApp.ResolveStartupConfig(
                startupOptions, out _, out _, out _, out _));
            Assert(previousConfig.SequenceEqual(File.ReadAllBytes(standaloneConfig)),
                "startup refusal must not alter an existing config");
        }
        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(world, out var offline, out _, out _) &&
               offline.RequiredDurableFeatures == DurableWorldFeatures.RescueV1,
            "an existing required layout remains inspectable while live startup refuses it");
        var resumedWire = new ModApiSmokeTransport();
        using (var resumed = new WorldServerHost(world, resumedWire, cfg,
            prelockedCheckpoints: null, qualifyStagedRescueLayoutForTests: true))
        {
            var vessel = resumed.Database.Vessels[targetId];
            var source = resumed.Database.Vessels[sourceId];
            Assert(resumed.Database.LastOperationId == committed && vessel.Generation == targetGeneration + 1 &&
                   vessel.WaterLevel == 0f && vessel.NeedsInitialDockMooring && !vessel.AnchorSet && vessel.AnchorLength == 0f &&
                   VesselSpawnService.TryIdentifyPierBerth(vessel.RealPos, out _) &&
                   source.Moorings.Count == 1 && source.Moorings[0].TargetDockId == 99 &&
                   resumed.Database.Players[identity.PlayerId].LastVisitedPort == 9,
                "replay must apply the exact accepted player, vessel generation, pier berth mooring and retained links");
            AuthenticateModClient(resumed, resumedWire, 55u, identity, "Rescue", Array.Empty<ModRegistrationRecord>(), out bool reject);
            Assert(!reject, "requester reconnects under a new NetId");
            var replacementSession = resumed.Sessions.ById[55u];
            ulong beforeRetry = resumed.Database.LastOperationId;
            Assert(resumed.ConfirmDurableRescue(replacementSession, epoch, ticket, 150, utc, statusOnly: false, out var reply) == RescueIntentResult.Duplicate &&
                   reply.OperationId == committed && reply.ResultPayload.Length > 0,
                "retry must read the persisted rescue result across restart");
            Assert(resumed.ConfirmDurableRescue(replacementSession, epoch, ticket, 160, utc + 26L * 3600000, statusOnly: false, out _) ==
                   RescueIntentResult.Unknown && resumed.Database.LastOperationId == beforeRetry,
                "an expired receipt cannot authorize a second execution");
        }

        using var legacy = new WorldServerHost(Path.Combine(tempRoot, "durable-rescue-legacy-refusal"), new NullTransport(),
            new ServerConfig { WorldId = "durable-rescue-legacy-refusal", UseRealStarterWorld = false });
        bool blocked = false;
        try { legacy.Wal.Append(new WalRecord { OpKind = (ushort)WalOpKind.DurableRescueV1 }); }
        catch (InvalidOperationException) { blocked = true; }
        Assert(blocked && legacy.Wal.LastOperationId == 0UL, "even a direct WAL append must refuse required rescue facts in WST7");
        string readerOnlyWorld = Path.Combine(tempRoot, "durable-rescue-reader-only-refusal");
        var readerOnlyCfg = new ServerConfig { WorldId = "durable-rescue-reader-only-refusal", DurableCommandWorld = true, UseRealStarterWorld = false };
        using (var unmarked = new WorldServerHost(readerOnlyWorld, new NullTransport(), readerOnlyCfg))
        {
            blocked = false;
            try { unmarked.Wal.Append(new WalRecord { OpKind = (ushort)WalOpKind.DurableRescueV1 }); }
            catch (InvalidOperationException) { blocked = true; }
            Assert(blocked && unmarked.Wal.LastOperationId == 0UL, "WST8 alone must not permit the new required operation");
        }
        readerOnlyCfg.DurableRescueV1 = true;
        AssertLayoutRefused(() => { using var fail = new WorldServerHost(readerOnlyWorld, new NullTransport(), readerOnlyCfg); });
        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(readerOnlyWorld, out _, out _, out var current),
            "baseline WST8 publishes a verified current checkpoint");
        // Even when all constituent hashes are valid and the external flag agrees with the marker,
        // an already-decoded world-state cannot be reinterpreted with a packed feature mask.
        string packPath = Path.Combine(readerOnlyWorld, "generations", current.Generation.ToString("D6"), "sidecars", "sidecars.pack");
        byte[] packed;
        using (var buffer = new MemoryStream())
        {
            using var writer = new BinaryWriter(buffer, System.Text.Encoding.UTF8, leaveOpen: true);
            byte[] marker = DurableWorldLayout.Encode(DurableWorldFeatures.RescueV1);
            writer.Write(1);
            writer.Write(DurableWorldLayout.FeatureSidecar);
            writer.Write(marker.Length);
            writer.Write(marker);
            writer.Flush();
            packed = buffer.ToArray();
        }
        Directory.CreateDirectory(Path.GetDirectoryName(packPath));
        File.WriteAllBytes(packPath, packed);
        File.WriteAllBytes(Path.Combine(readerOnlyWorld, "generations", "requires-wst8"),
            DurableWorldLayout.Encode(DurableWorldFeatures.RescueV1));
        current.RequiredDurableFeatures = DurableWorldFeatures.RescueV1;
        current.SidecarsSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(packed)).ToLowerInvariant();
        File.WriteAllText(Path.Combine(readerOnlyWorld, "current.manifest"), current.ToJson());
        Assert(!CheckpointWriter.TryLoadCurrentValidReadOnly(readerOnlyWorld, out _, out _, out _),
            "the manifest and packed hash must not substitute for the embedded WST8 feature stamp");
    }
}
