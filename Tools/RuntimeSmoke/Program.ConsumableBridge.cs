using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void RunConsumableBridgeTests()
    {
        Test("Classic deck fixture: two participants, single-use revision tickets, disconnect and reload", () =>
        {
            var tickets = new SailwindCoop.ModApi.ClassicFixtureTickets<object>();
            var deckItem = new object();
            bool opened = tickets.TryIssue(100, 2, deckItem, 40, 4, 17, 1, 0, out Guid read);
            Assert(tickets.TryIssue(100, 3, deckItem, 40, 4, 17, 1, 0, out Guid observer) && opened,
                "two peers may observe one shared item");
            Assert(!tickets.TryTake(100, 3, read, 1, out _) &&
                !tickets.TryTake(101, 2, read, 1, out _),
                "a ticket belongs to the ready sender and declaring mod");
            Assert(tickets.TryTake(100, 2, read, 1, out var first) && first.Matches(deckItem, 4, 17, 1) &&
                !tickets.TryTake(100, 2, read, 1, out _),
                "first write wins and its ticket cannot be retried");
            Assert(tickets.TryTake(100, 3, observer, 1, out var second) &&
                !second.Matches(deckItem, 5, 17, 1) &&
                !second.Matches(new object(), 4, 17, 1) &&
                !second.Matches(deckItem, 4, 18, 1) &&
                !second.Matches(deckItem, 4, 17, 2),
                "stale revision, recycled object, new boat or new layout reject");
            Assert(tickets.TryIssue(100, 2, deckItem, 40, 5, 17, 1, 3, out read) &&
                !tickets.TryTake(100, 2, read, 13, out _), "expired read cannot mutate");
            Assert(tickets.TryIssue(100, 2, deckItem, 40, 5, 17, 1, 14, out read),
                "query again to receive authoritative revision");
            tickets.ForgetActor(2);
            Assert(!tickets.TryTake(100, 2, read, 15, out _), "disconnect revokes ticket");
            Assert(tickets.TryIssue(100, 3, deckItem, 40, 5, 17, 1, 16, out read),
                "new read after another player's disconnect");
            tickets.Reset();
            Assert(!tickets.TryTake(100, 3, read, 17, out _), "world reload clears all tickets");
        });
        Test("Classic supply: guest payment survives disconnect and reconciles exactly once", () =>
        {
            var journal = new ConsumableEscrow();
            var wallet = new[] { 137, 200, 320 };
            Guid A = Guid.NewGuid(), B = Guid.NewGuid(), id = Guid.NewGuid();
            var disk = new Dictionary<string, string>();
            int[] durableWallet = null;
            bool Save()
            {
                disk.Clear();
                journal.SaveProfile(disk);
                durableWallet = (int[])wallet.Clone();
                return true;
            }
            Assert(journal.Reserve(A, id, 1, 80, wallet, Save) && wallet[1] == 120 &&
                durableWallet[1] == 120, "before send we must persist the charge and the request together");
            journal = new ConsumableEscrow();
            journal.LoadProfile(disk);
            wallet = durableWallet;
            Assert(journal.Find(A)?.Request == id && journal.Find(B) == null &&
                !journal.Reserve(A, Guid.NewGuid(), 1, 80, wallet, Save), "no second dispatch while uncertain");
            Assert(!journal.Complete(B, id, false, wallet, Save) &&
                !journal.Complete(A, Guid.NewGuid(), false, wallet, Save) && wallet[1] == 120,
                "neither another world nor a different request can issue a refund");
            Assert(!journal.Complete(A, id, false, wallet, () => false) && wallet[1] == 120 &&
                journal.Find(A)?.Request == id, "failed refund profile write must leave the pending debit unchanged");
            Assert(journal.Complete(A, id, false, wallet, Save) && wallet[1] == 200 &&
                !journal.Complete(A, id, false, wallet, Save) && wallet[1] == 200 && disk.Count == 0,
                "one terminal rejection must return the charge once");
            id = Guid.NewGuid();
            Assert(journal.Reserve(A, id, 0, 80, wallet, Save) &&
                journal.Complete(A, id, true, wallet, Save) && wallet[0] == 57 && disk.Count == 0 &&
                !journal.Complete(A, id, false, wallet, Save), "success never refunds a purchase");
            Assert(!journal.Reserve(A, Guid.NewGuid(), 0, 80, wallet, Save) &&
                !journal.Reserve(A, Guid.NewGuid(), 1, 80, wallet, () => false) &&
                wallet[0] == 57 && wallet[1] == 200 && journal.Find(A) == null, "insufficient funds/profile rejection");
        });

        Test("Signal Flares release version is independent of wire schema", () =>
        {
            using (var asm = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
            {
                var definition = asm.MainModule.Types.Single(t => t.Name == "ModConsumable");
                Assert((string)definition.Fields.Single(f => f.Name == "ModVersion").Constant == "1.1.0" &&
                       (ushort)definition.Fields.Single(f => f.Name == "Schema").Constant == 2,
                    "Signal Flares 1.1.0 must keep the boxed-item wire schema 2");
                var fingerprint = asm.MainModule.Types.Single(t => t.Name == "ModApiRuntime")
                    .Methods.Single(m => m.Name == "ConsumableFingerprint");
                Assert(fingerprint.Parameters[1].Name == "version" &&
                       fingerprint.Body.Instructions.Any(i => i.Operand is string version && version == "1.1.0"),
                    "client fingerprint must be stamped for the release only");
            }
        });

        Test("Consumable bridge: receipts, classic host and direct native projection wired", () =>
        {
            using (var asm = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
            {
                MethodDefinition Find(string type, string method) => asm.MainModule.Types
                    .Single(t => t.Name == type).Methods.Single(m => m.Name == method);
                bool Calls(string type, string method, string target, string name) =>
                    Find(type, method).Body.Instructions.Any(i => i.Operand is MethodReference r &&
                        r.Name == name && r.DeclaringType.Name == target);

                const string route = "ModApiRuntime", bridge = "CoopModApiBridgeEntry";
                foreach (string method in new[] { "RegisterConsumablePrefabs", "TryBindConsumable",
                    "IsConsumableSessionReady", "TryRequestConsumable" })
                    Assert(Calls(bridge, method, route, method), method + " missing runtime binding");
                Assert(Find(bridge, "IsConsumableNetworkGame").IsPublic &&
                       Calls(bridge, "RegisterMod", route, "ConsumableFingerprint") &&
                       Calls(route, "RegisterConsumablePrefabs", "SharedPrefabRegistry", "RegisterCustomModPrefabs"),
                    "catalog fingerprint and stable prefab registration required");
                Assert(Calls(route, "OnReliablePacket", route, "HandleConsumablePacket") &&
                       Calls(route, "OnUnreliablePacket", route, "ReservedConsumableMessage") &&
                       Calls(route, "OnP2PClientReady", route, "SendClassicConsumableWorld") &&
                       Calls(route, "OnSessionTeardown", route, "ClearConsumableSession"),
                    "the feature must not leak receipts across transports or across sessions");
                Assert(Calls("CoopModApiBridgeEntry", "DeclareWorldContent", route, "DeclareWorldContent") &&
                       Calls(route, "DeclareWorldContent", "ModConsumable", "WorldContentPrefabFingerprint") &&
                       Calls(route, "DeclareWorldContent", "SharedPrefabRegistry", "ReserveWorldContent") &&
                       Calls("DedicatedClientSession", "HandleHelloExtAck", route, "OnWorldContentHandshake") &&
                       Calls(route, "IsConsumableSessionReady", route, "IsWorldContentReady") &&
                       Calls(route, "TryRequestConsumable", route, "ResolveWorldContent") &&
                       Calls(route, "HandleConsumablePacket", "ModConsumable", "TryReadWorldContent") &&
                       Calls("ItemSync", "IsConsumableItem", route, "IsWorldContentItem"),
                    "world content needs an authorized layout, per-mod negotiation and a real item projection");
                Assert(Calls("ModSync", "ValidateP2PModApis", route, "ClassicFixtureRowsMatch") &&
                       Calls(route, "TryOpenClassicItemFixture", route, "TryClassicFixtureHost") &&
                       Calls(route, "TryApplyClassicItemFixture", route, "TryClassicFixtureHost") &&
                       Calls("ItemSync", "TryApplyClassicFixture", "SessionGateway", "Send"),
                    "Classic fixture must use negotiated host readiness and native item replication");
                Assert(Calls(route, "TryRequestConsumable", "ConsumableEscrow", "Reserve") &&
                       Calls(route, "ExecuteClassicSupply", "ItemSync", "TryApplyHostedConsumable") &&
                       Calls(route, "FinishConsumable", "ItemSync", "ApplyConsumableReceipt") &&
                       Calls(route, "TryBindConsumable", "ItemSync", "TryBindConsumable"),
                    "missing host, client or escrow integration");
                Assert(Calls("ItemSync", "TryApplyHostedConsumable", "ItemSync", "NearConsumableShop") &&
                       Calls("ItemSync", "TryApplyHostedConsumable", "ItemSync", "RemoveConsumedProjection") &&
                       Calls("ItemSync", "TryBindConsumable", "ItemSync", "TrackConsumable"),
                    "native grant/consume path is disconnected");
            }
        });
    }
}
