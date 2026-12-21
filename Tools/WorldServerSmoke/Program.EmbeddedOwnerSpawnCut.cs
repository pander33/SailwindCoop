using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    // Do not synthesize ClientBootstrapReady/JoinApplied. A real authoritative
    // spawn commit is durable before a live Unity scene is eligible for a grant.
    private enum OwnerCancelCut { BeforeProceed, BeforePin, AfterPin, BeforeSpawnSelection, ExpiredBeforeSpawn, AfterSpawnCommit }

    private static void TestEmbeddedOwnerSpawnCut(string root)
    {
        Assert(EmbeddedOwnerAuthFixture.AllowsSetupMessage(MsgType.HelloExt) &&
            EmbeddedOwnerAuthFixture.AllowsSetupMessage(MsgType.ModSyncResult) &&
            EmbeddedOwnerAuthFixture.AllowsSetupMessage(MsgType.TemplateRequest) &&
            EmbeddedOwnerAuthFixture.AllowsSetupMessage(MsgType.SpawnSelect) &&
            !EmbeddedOwnerAuthFixture.AllowsSetupMessage(MsgType.ClientBootstrapReady) &&
            !EmbeddedOwnerAuthFixture.AllowsSetupMessage(MsgType.BubbleControlEnvelope),
            "headless-only stream stops structurally before native ready or catch-up apply");
        string profiles = Path.Combine(root, "spawn-owner-profiles");
        Directory.CreateDirectory(profiles);
        string file = Path.Combine(profiles, LocalInstanceSlot.FormatSlotFileName("coop_identity.key", 1));
        IdentityCrypto.LoadOrCreateKeyFile(file);
        var selected = IdentityCrypto.ReadExistingKeyFile(file);
        string plugins = Path.Combine(root, "spawn-owner-plugins");
        Directory.CreateDirectory(plugins);
        string inertMod = Path.Combine(plugins, "FixtureRoute.dll");
        File.WriteAllText(inertMod, "inert comparison metadata, never loaded");
        void Manifest(ServerModSharing sharing) => sharing.ConfigureExplicitHostPlugins(plugins,
            () => new List<LoadedPlugin> { new LoadedPlugin
                { Guid = "com.test.embeddedspawn", Name = "Fixture Route", Version = "1.0", Location = inertMod } },
            () => Array.Empty<string>(), () => false, () => new List<ModSetting>());

        void Check(string suffix, OwnerCancelCut cancelCut)
        {
            long attemptClock = 100;
            using var candidates = new EmbeddedStartCandidates();
            string world = Path.Combine(root, "embedded-spawn-" + suffix);
            bool pinningWorld = cancelCut == OwnerCancelCut.BeforePin || cancelCut == OwnerCancelCut.AfterPin;
            var selection = PlayableWorldSelection.New;
            if (pinningWorld)
            {
                using var seed = new EmbeddedStartCandidates();
                Assert(seed.TryPrepare(world, PlayableWorldSelection.New, out var initial) &&
                    seed.TryOpen(initial) && seed.TryCancel(initial), "seed a real stopped fixture world");
                Assert(CheckpointWriter.TryLoadLatestValidReadOnly(world, out var prior, out _, out var initialCut) &&
                    !prior.Sidecars.ContainsKey(ServerModCompatCoordinator.SidecarPinnedCaps),
                    "fixture begins from a clean Continue with no capability pin");
                string configPath = Path.Combine(world, "server.config.json");
                var config = ServerConfig.LoadOrCreateFromFile(configPath);
                config.PinFirstClientMods = true;
                config.Save(configPath); // selected temporary world only, no roles or other configuration
                selection = PlayableWorldSelection.Continue(prior.WorldId, prior.WorldEpoch, initialCut.Generation);
            }
            Assert(candidates.TryPrepare(world, selection, out var ticket) && candidates.TryOpen(ticket),
                "open exact expendable candidate");
            Assert(candidates.TryBindOwnerAuthFixture(ticket, selected.PlayerId, IdentityCrypto.ToHex(selected.PublicKey),
                Manifest, out int port, out string data, out string worldId, allowCanonicalSpawn: true, clock: () => cancelCut == OwnerCancelCut.AfterPin &&
                    candidates.HasOwnerFixtureCapabilityPin(ticket) ? 110 : attemptClock, windowTicks: 10),
                "start exact private route through real UDP (no guest publication)");
            using var client = new TestUdpClient(selected) { SupportsInteractiveSpawn = true, PendingGameBuild = "1.0.5",
                PendingNativeDomains = NativeDomainContract.All, PendingDeckCharts = true, PendingCompleteNativeConsumption = true,
                AuthRequestedMode = (byte)(1 | HelloExtMsg.ModeFlagModCheck),
                PendingCoreFeatures = ScopedTestFeatures | HelloExtClientFeatures.NativeConsumptionV1 |
                    HelloExtClientFeatures.AtomicNativeWaterV1 | HelloExtClientFeatures.ExactMoneyOffers |
                    HelloExtClientFeatures.HandTransfersV1 | HelloExtClientFeatures.ScopedItemStreamsV1 };
            EmbeddedStartCandidates.OwnerFixtureObservation observed = default;
            void Wait(Func<bool> done)
            {
                var timer = System.Diagnostics.Stopwatch.StartNew();
                while (!done() && timer.ElapsedMilliseconds < 4500)
                {
                    if (candidates.PollOwnerAuthFixture(ticket, out var state))
                    {
                        observed = state;
                        Assert(state.PermanentOperators == 0 && state.Playing == 0,
                            "no permission or scene readiness fabricated");
                    }
                    client.Net.PollEvents();
                    Thread.Sleep(3);
                }
                Assert(done(), suffix + " failed at " + observed.Stage + ": " + client.LastRejectReason);
            }

            Assert(client.Net.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0), "fixture client loopback bind");
            client.Peer = client.Net.Connect(new IPEndPoint(IPAddress.Loopback, port), data);
            Wait(() => client.Peer.ConnectionState == ConnectionState.Connected);
            byte[] localTemplate = File.ReadAllBytes(CheckpointWriter.TemplatePath(world));
            string localTemplateSha = CheckpointWriter.ComputeSha256Hex(localTemplate);
            client.SendHello(worldId, "Selected local slot", localTemplateSha, autoCacheBypass: true);
            Wait(() => client.ReceivedAll.OfType<ModManifestMsg>().Any());
            Assert(observed.Stage == PeerJoinStage.CheckingMods && observed.Players == 0 && client.AssignedNetId == 0,
                "selected signed profile still has no state before ordinary mod Proceed");

            ulong irreversibleCut = 0;
            if (pinningWorld)
            {
                if (cancelCut == OwnerCancelCut.BeforePin) attemptClock = 110;
                client.Send(new ModSyncResultMsg { Decision = ModSyncDecision.Proceed });
                Wait(() => observed.Stage == null);
                bool accepted = cancelCut == OwnerCancelCut.AfterPin;
                Assert(observed.PassedPreAllocation == accepted && observed.Players == (accepted ? 1 : 0) &&
                    !observed.SpawnCommitted && !candidates.TryCancel(ticket),
                    "deadline before acceptance writes nothing; a synchronous pin/profile commit after acceptance cannot be relabeled expired");
            }
            else if (cancelCut != OwnerCancelCut.BeforeProceed)
            {
                client.Send(new ModSyncResultMsg { Decision = ModSyncDecision.Proceed });
                Wait(() => client.ReceivedSpawnOptions.Count == 1 && observed.Stage == PeerJoinStage.WaitingSpawnChoice);
                Assert(observed.PassedPreAllocation && observed.Players == 1 && !observed.SpawnCommitted &&
                    client.AssignedNetId != 0, "normal profile allocation/SpawnOptions precede actual spawn commit");
                if (cancelCut == OwnerCancelCut.AfterSpawnCommit || cancelCut == OwnerCancelCut.ExpiredBeforeSpawn)
                {
                    ulong beforeSpawn = observed.Operation;
                    var opt = client.ReceivedSpawnOptions.Single().Options.First(o => o.Kind == 0 && o.Region == 1);
                    client.Send(new SpawnSelectMsg
                        { OptionId = opt.OptionId, Kind = opt.Kind, Region = opt.Region, VesselId = opt.VesselId });
                    if (cancelCut == OwnerCancelCut.ExpiredBeforeSpawn)
                    {
                        // Hand the valid choice to the client socket, but do
                        // not pump the server until its local attempt expires.
                        Thread.Sleep(35);
                        attemptClock = 110;
                        Wait(() => observed.Stage == null);
                        Assert(!observed.SpawnCommitted && observed.Operation == beforeSpawn &&
                            !candidates.TryCancel(ticket), "expiry retires the exact route before processing the queued choice");
                    }
                    else
                    {
                        Wait(() => observed.SpawnCommitted && client.BootstrapBegins == 1 && client.BootstrapEnds == 1);
                        irreversibleCut = observed.Operation;
                        Assert(irreversibleCut > beforeSpawn && observed.Stage == PeerJoinStage.LoadingBootstrap &&
                            observed.Playing == 0 && client.SpawnGrants == 0 && client.CatchUpBarriers == 0,
                            "normal selection commits once into LoadingBootstrap but cannot fabricate scene readiness");
                        client.Peer.Disconnect();
                        Wait(() => observed.Stage == null);
                        Assert(!candidates.TryCancel(ticket), "actual owner disconnect retired the exact committed candidate");
                    }
                }
            }

            if (cancelCut == OwnerCancelCut.BeforeProceed || cancelCut == OwnerCancelCut.BeforeSpawnSelection)
                Assert(candidates.TryCancel(ticket) && !candidates.TryCancel(ticket), "cancel before chosen irreversible cut");

            Assert(CheckpointWriter.TryLoadLatestValidReadOnly(world, out var saved, out _, out var manifest) &&
                saved.WorldId == worldId, "checkpoint can be reopened after cancellation");
            bool hasProfile = saved.Players.TryGetValue(selected.PlayerId, out var owner);
            bool expectedProfile = cancelCut != OwnerCancelCut.BeforeProceed && cancelCut != OwnerCancelCut.BeforePin;
            Assert(hasProfile == expectedProfile && (!hasProfile || owner.HasCompletedInitialSpawn == (cancelCut == OwnerCancelCut.AfterSpawnCommit)),
                "preserve only the common durable facts already committed at cancellation");
            if (pinningWorld)
                Assert(saved.Sidecars.ContainsKey(ServerModCompatCoordinator.SidecarPinnedCaps) ==
                    (cancelCut == OwnerCancelCut.AfterPin), "reopened checkpoint preserves only the exact accepted capability pin");
            if (cancelCut == OwnerCancelCut.AfterSpawnCommit)
            {
                Assert(manifest.LastOperationId >= irreversibleCut &&
                    saved.Vessels.Values.Count(v => v.OwnerCrewId == owner.CrewId && v.IsStarterVessel && v.StarterRegion == 1) == 1,
                    "published checkpoint retains precisely the selected starter vessel");
            }

            var choice = PlayableWorldSelection.Continue(saved.WorldId, saved.WorldEpoch, manifest.Generation);
            Assert(candidates.TryPrepare(world, choice, out var continued) && candidates.TryOpen(continued) &&
                candidates.TryCancel(continued), "common factory can Continue the exact stopped cut");
            Assert(CheckpointWriter.TryLoadLatestValidReadOnly(world, out _, out _, out var after) &&
                manifest.Generation == after.Generation && manifest.LastOperationId == after.LastOperationId,
                "unbound Continue reopens the prior cut without adding another save or grant");
        }

        Check("before-mod-proceed", OwnerCancelCut.BeforeProceed);
        Check("expires-before-pin", OwnerCancelCut.BeforePin);
        Check("expires-after-pin", OwnerCancelCut.AfterPin);
        Check("before-spawn-selection", OwnerCancelCut.BeforeSpawnSelection);
        Check("expired-before-spawn", OwnerCancelCut.ExpiredBeforeSpawn);
        Check("after-spawn-commit", OwnerCancelCut.AfterSpawnCommit);
    }
}
