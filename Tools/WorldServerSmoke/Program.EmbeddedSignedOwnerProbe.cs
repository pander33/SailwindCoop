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
    private static void TestEmbeddedSignedOwnerProbe(string root)
    {
        string profiles = Path.Combine(root, "fixture-owner-profiles");
        Directory.CreateDirectory(profiles);
        string Key(int slot) => Path.Combine(profiles, LocalInstanceSlot.FormatSlotFileName("coop_identity.key", slot));
        for (int slot = 1; slot <= 2; slot++) IdentityCrypto.LoadOrCreateKeyFile(Key(slot));
        var selected = IdentityCrypto.ReadExistingKeyFile(Key(1));
        var other = IdentityCrypto.ReadExistingKeyFile(Key(2));
        Assert(selected.PlayerId != other.PlayerId, "two different disposable canonical local profiles");

        string plugins = Path.Combine(root, "fixture-owner-plugins");
        Directory.CreateDirectory(plugins);
        string mod = Path.Combine(plugins, "FixtureHarbour.dll");
        File.WriteAllText(mod, "inert metadata fixture, never dynamically loaded");
        void Manifest(ServerModSharing sharing) => sharing.ConfigureExplicitHostPlugins(plugins,
            () => new List<LoadedPlugin> { new LoadedPlugin
                { Guid = "com.test.embeddedharbour", Name = "Fixture Harbour", Version = "1.0", Location = mod } },
            () => Array.Empty<string>(), () => false, () => new List<ModSetting>());

        void Check(string suffix, ClientIdentity signedProfile, ModSyncDecision? decision, bool qualifies)
        {
            using var fixture = new EmbeddedStartCandidates();
            string world = Path.Combine(root, "owner-auth-" + suffix);
            Assert(fixture.TryPrepare(world, PlayableWorldSelection.New, out var ticket) && fixture.TryOpen(ticket),
                "prepare and open exact unpublished candidate");
            Assert(fixture.TryBindOwnerAuthFixture(ticket, selected.PlayerId, IdentityCrypto.ToHex(selected.PublicKey),
                Manifest, out int port, out string data, out string expectedWorld) && port > 0,
                "bind fixture-only owner route to actual loopback ephemeral port");

            using var client = new TestUdpClient(signedProfile) { SupportsInteractiveSpawn = true, PendingGameBuild = "1.0.5",
                PendingNativeDomains = NativeDomainContract.All, PendingDeckCharts = true, PendingCompleteNativeConsumption = true,
                AuthRequestedMode = (byte)(1 | HelloExtMsg.ModeFlagModCheck),
                PendingCoreFeatures = ScopedTestFeatures | HelloExtClientFeatures.NativeConsumptionV1 |
                    HelloExtClientFeatures.AtomicNativeWaterV1 | HelloExtClientFeatures.ExactMoneyOffers |
                    HelloExtClientFeatures.HandTransfersV1 | HelloExtClientFeatures.ScopedItemStreamsV1 };
            bool qualified = false;
            void Wait(Func<bool> done)
            {
                var timer = System.Diagnostics.Stopwatch.StartNew();
                while (!done() && timer.ElapsedMilliseconds < 4500)
                {
                    if (fixture.PollOwnerAuthFixture(ticket, out bool observed, out int count, out int operators))
                    {
                        qualified |= observed;
                        Assert(count == 0 && operators == 0, "fixture must never allocate a world profile or operator");
                    }
                    client.Net.PollEvents();
                    Thread.Sleep(3);
                }
                Assert(done(), "expected actual owner admission callback: " + suffix + " (" + client.LastRejectReason + ")");
            }

            using (var ordinary = new TestUdpClient())
            {
                Assert(ordinary.Net.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0), "isolated ordinary key probe");
                ordinary.Peer = ordinary.Net.Connect(new IPEndPoint(IPAddress.Loopback, port),
                    LiteNetLibWorldTransport.ConnectionKey);
                var timer = System.Diagnostics.Stopwatch.StartNew();
                while (!ordinary.WasDisconnected && timer.ElapsedMilliseconds < 3000)
                {
                    Assert(fixture.PollOwnerAuthFixture(ticket, out bool passed, out int count, out int operators) &&
                        !passed && count == 0 && operators == 0,
                        "an unrelated ordinary connection cannot consume or close the exact candidate");
                    ordinary.Net.PollEvents();
                    Thread.Sleep(3);
                }
                Assert(ordinary.WasDisconnected && ordinary.AssignedNetId == 0 &&
                    !ordinary.ReceivedAll.OfType<HelloExtAckMsg>().Any(),
                    "fixture is owner-only and never downgrades to standalone admission");
            }

            Assert(client.Net.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0), "isolated headless local client");
            client.Peer = client.Net.Connect(new IPEndPoint(IPAddress.Loopback, port), data);
            Wait(() => client.Peer.ConnectionState == ConnectionState.Connected);
            client.SendHello(expectedWorld, "Fixture profile", "", autoCacheBypass: false);
            Wait(() => client.WasDisconnected || client.ReceivedAll.OfType<ModManifestMsg>().Any());
            Assert(client.ReceivedAll.OfType<HelloExtAckMsg>().Any(a => a.Mode == 0 && a.WorldId == expectedWorld),
                "real common native capability/challenge reply on the exact prepared world");
            if (decision is ModSyncDecision result)
            {
                Assert(!client.WasDisconnected && client.ReceivedAll.OfType<ModManifestMsg>()
                    .Single().Mods.Any(m => m.Plugins.Any(p => p.Guid == "com.test.embeddedharbour")),
                    "ordinary verified selected owner reaches actual manifest");
                client.Send(new ModSyncResultMsg { Decision = result });
                Wait(() => client.WasDisconnected);
            }
            else Assert(client.WasDisconnected && client.LastRejectReason == RejectReason.SessionLocked &&
                !client.ReceivedAll.OfType<ModManifestMsg>().Any(),
                "valid signature of another selected slot is still refused before manifest");

            Assert(qualified == qualifies && client.AssignedNetId == 0 && client.SpawnGrants == 0 &&
                client.BootstrapBegins == 0 && client.ReceivedAll.OfType<HelloExtAckMsg>().All(a => a.Mode == 0),
                "only expected signed Proceed crosses the validation witness, never profile/Ready/Playing");
            var retiring = System.Diagnostics.Stopwatch.StartNew();
            while (fixture.PollOwnerAuthFixture(ticket, out _, out _, out _) && retiring.ElapsedMilliseconds < 3000)
                Thread.Sleep(3);
            Assert(!fixture.TryCancel(ticket), "terminal actual disconnect already retired its exact generation");
            using var writer = new CheckpointWriter(world);
            writer.AcquireWorldLock();
        }

        using (var fixture = new EmbeddedStartCandidates())
        {
            string staleWorld = Path.Combine(root, "owner-auth-stale-setup");
            string nextWorld = Path.Combine(root, "owner-auth-next-setup");
            Assert(fixture.TryPrepare(staleWorld, PlayableWorldSelection.New, out var stale) && fixture.TryOpen(stale),
                "stage one fixture before a reentrant manifest callback");
            EmbeddedStartCandidates.Ticket next = null;
            Assert(!fixture.TryBindOwnerAuthFixture(stale, selected.PlayerId, IdentityCrypto.ToHex(selected.PublicKey), _ =>
            {
                Assert(fixture.TryCancel(stale) && fixture.TryPrepare(nextWorld, PlayableWorldSelection.New, out next) &&
                    fixture.TryOpen(next), "the callback may retire only its own attempt and stage another");
            }, out int stalePort, out string staleData, out _) && stalePort == 0 && staleData == null,
                "a retired setup callback cannot bind or disclose the replacement's endpoint");
            Assert(fixture.TryBindOwnerAuthFixture(next, selected.PlayerId, IdentityCrypto.ToHex(selected.PublicKey),
                Manifest, out int replacementPort, out _, out _) && replacementPort > 0 && fixture.TryCancel(next),
                "the replacement remains independent and usable by its exact ticket");
        }

        Check("positive", selected, ModSyncDecision.Proceed, true);
        Check("other-profile", other, null, false);
        Check("abort", selected, ModSyncDecision.Abort, false);
    }
}
