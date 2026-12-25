using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using SailwindCoop.Sync;
using SailwindCoop.Net;

internal static partial class Program
{
    private static void RunConsumableBridgeTests()
    {
        Test("WorldContent: same-slot item purchase only, distinct crate and unit unchanged", () =>
        {
            int id = 24640, box = 24641, unit = 24642;
            Assert(WorldContentSlotPolicy.TryResolve(1, id, id, 1, true, 1, out int grant) && grant == id,
                "same-slot item purchase");
            Assert(!WorldContentSlotPolicy.TryResolve(2, id, id, 1, true, 1, out _) &&
                   !WorldContentSlotPolicy.TryResolve(3, id, id, 1, true, 1, out _) &&
                   !WorldContentSlotPolicy.TryResolve(1, id, id, 1, true, 2, out _),
                "same-slot items cannot be split or consumed or over-granted");
            Assert(WorldContentSlotPolicy.TryResolve(1, box, unit, 8, true, 8, out grant) && grant == box &&
                   WorldContentSlotPolicy.TryResolve(2, box, unit, 8, true, 4, out grant) && grant == unit &&
                   WorldContentSlotPolicy.TryResolve(3, unit, unit, 8, false, 1, out grant) && grant == unit,
                "distinct crate buy/take/use");
            Assert(!WorldContentSlotPolicy.TryResolve(1, unit, unit, 8, false, 8, out _) &&
                   !WorldContentSlotPolicy.TryResolve(2, unit, unit, 8, false, 1, out _) &&
                   !WorldContentSlotPolicy.TryResolve(3, box, unit, 8, true, 1, out _),
                "distinct slot operation confusion");
        });
        Test("WorldContent: authority mirrors a released scroll without crossing the consumable scalar fence", () =>
        {
            // Herald-24640 is a registered same-slot, non-consumable item. A
            // distinct box or unit may be managed by the server's receipt path.
            var policy = typeof(WorldContentSlotPolicy).GetMethod("AllowsScrollPresentation",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            Assert(policy != null, "leader currently discards ScrollOpen on WorldContent State and Drop along with the protected amount");
            bool Accept(bool fresh, bool exact, bool negotiated, bool box, int id, int unit, int capacity = 1) =>
                (bool)policy.Invoke(null, new object[] { fresh, exact, negotiated, box, id, unit, capacity });
            Assert(Accept(true, true, true, true, 24640, 24640), "validated single-scroll roll/drop presentation");
            Assert(!Accept(false, true, true, true, 24640, 24640) &&
                   !Accept(true, false, true, true, 24640, 24640) &&
                   !Accept(true, true, false, true, 24640, 24640),
                "stale holder revision, non-matching native item and unnegotiated template cannot apply");
            Assert(!Accept(true, true, true, true, 24641, 24642) &&
                   !Accept(true, true, true, false, 24642, 24642) &&
                   !Accept(true, true, true, true, 24640, 24640, capacity: 8),
                "distinct consumable box and unit or multi-amount same-slot product remain protected");
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var sync = dll.MainModule.GetType("SailwindCoop.Sync.ItemSync");
            var accepted = sync.Methods.Single(m => m.Name == "ApplyAcceptedItemRequest");
            var code = accepted.Body.Instructions.ToList();
            int apply = code.FindIndex(i => i.Operand is MethodReference m && m.Name == "TryApplyWorldContentScrollPresentation");
            int freshness = code.FindIndex(i => i.Operand is MethodReference m && m.Name == "CanApplyHolderScalars");
            int epoch = code.FindIndex(i => i.Operand is MethodReference m && m.Name == "SupersedesClientScalars");
            int consumable = code.FindIndex(freshness + 1, i => i.Operand is MethodReference m && m.Name == "IsConsumableItem");
            Assert(freshness >= 0 && epoch > freshness && consumable > epoch && apply > consumable,
                "accepted remote State/Drop freshness fence must precede the dedicated visual path");
            var route = sync.Methods.Single(m => m.Name == "TryApplyWorldContentScrollPresentation");
            bool Calls(MethodDefinition method, string target) =>
                method.Body.Instructions.Any(i => i.Operand is MethodReference m && m.Name == target);
            Assert(Calls(route, "CanMirrorWorldContentScroll") && Calls(route, "ApplyInstruments") &&
                    !Calls(route, "ApplyScalarState") && !Calls(route, "Apply"),
                "leader mirrors only native scroll instruments from exact registered content, never client scalar or food/fuel state");
            var writes = route.Body.Instructions.Where(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Stfld)
                .Select(i => ((FieldReference)i.Operand).Name).OrderBy(n => n).ToArray();
            Assert(writes.SequenceEqual(new[] { "HasScroll", "ScrollOpen", "ScrollPage" }),
                "the new presentation details must expose only native scroll fields to ApplyInstruments");
            var api = dll.MainModule.GetType("SailwindCoop.ModApi.ModApiRuntime");
            var proof = api.Methods.Single(m => m.Name == "CanMirrorWorldContentScroll");
            Assert(Calls(proof, "AllowsScrollPresentation") && Calls(proof, "IsWorldContentItem") &&
                   proof.Body.Instructions.Any(i => i.Operand is TypeReference t && t.Name == "ShipItemScroll"),
                "Guide/manual and unrelated prefab numeric IDs never use this exception");
        });
        Test("WorldContent: authoritative free-scroll presentation has its own revision and never changes placement", () =>
        {
            var policy = typeof(WorldContentSlotPolicy).GetMethod("AcceptScrollSnapshot",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            Assert(policy != null, "shared free-scroll replies currently fall through to ordinary ItemRequest routing");
            bool Accept(bool negotiated, bool source, uint revision, uint current, long seq, long last, uint proof = 11) =>
                (bool)policy.Invoke(null, new object[] { negotiated, source, revision, current, seq, last, proof });
            Assert(Accept(true, true, 11, 11, 7, 6), "fresh exact server presentation");
            Assert(!Accept(false, true, 11, 11, 7, 6) && !Accept(true, false, 11, 11, 7, 6) &&
                    !Accept(true, true, 10, 11, 8, 6) && !Accept(true, true, 11, 11, 6, 6),
                "legacy session, peer-originated, old custody revision and duplicate presentation are rejected");
            var route = typeof(WorldContentSlotPolicy).GetMethod("MatchesScrollRoute",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            bool Matches(uint bubble, uint epoch, int wb, int we) => (bool)route.Invoke(null, new object[] { bubble, epoch, wb, we });
            Assert(Matches(9, 20, 9, 20) && !Matches(9, 21, 9, 20) && !Matches(8, 20, 9, 20) &&
                !Matches(0, 0, 0, 0), "old bubble/leader epoch cannot replay a stale public bit");
            var requestRevision = typeof(WorldContentSlotPolicy).GetMethod("ScrollRequestRevision",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            Assert(requestRevision != null, "current native ItemState and a direct accepted proof must advance scroll request revision beyond old ledger");
            uint RequestRev(uint ledger, uint tracked, uint proof) => (uint)requestRevision.Invoke(null, new object[] { ledger, tracked, proof });
            Assert(RequestRev(11, 13, 0) == 13 && RequestRev(11, 13, 14) == 14 && RequestRev(11, 13, 12) == 13,
                "after pickup/drop at revision 13 use native state, then after direct receipt use verified revision 14");
            Assert(Accept(true, true, 14, 13, 7, 7, 13) &&
                !Accept(true, true, 12, 14, 9, 7, 14) && !Accept(true, true, 14, 14, 7, 7, 14),
                "Open -> semantic ItemState revision++ -> same-bit acknowledgement -> Close uses latest proof; old custody rejected");
            var identity = typeof(WorldContentSlotPolicy).GetMethod("IsHeraldGroundScrollProduct",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            Assert(identity != null, "ground presentation must not clamp other registered scroll mods");
            bool Herald(string guid, string key) => (bool)identity.Invoke(null, new object[] { guid, key });
            Assert(Herald("com.pander33.sailwind.heraldchat.content", "herald-scroll") &&
                !Herald("other.mod", "herald-scroll") && !Herald("com.pander33.sailwind.heraldchat.content", "manual"),
                "exact negotiated owner and product key are required");
            var receipt = typeof(WorldContentSlotPolicy).GetMethod("AcknowledgesScrollRequest",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            Assert(receipt != null, "same-bit rejection acknowledges exact pending intent without visual mutation");
            bool Ack(uint sent, uint received, bool exact, uint rev, uint current, long seq, long last, bool same)
                => (bool)receipt.Invoke(null, new object[] { sent, received, exact, rev, current, seq, last, same });
            Assert(Ack(9, 9, true, 14, 14, 7, 7, true) &&
                Ack(9, 9, true, 15, 14, 8, 7, false) &&
                !Ack(9, 8, true, 14, 14, 7, 7, true) && !Ack(9, 9, false, 14, 14, 7, 7, true) &&
                !Ack(9, 9, true, 13, 14, 7, 7, true) && !Ack(9, 9, true, 14, 14, 6, 7, true) &&
                !Ack(9, 9, true, 14, 14, 7, 7, false),
                "only same current route/item request resolves, even on a no-change rejection; stale custody/serial denied");
            var availability = typeof(WorldContentSlotPolicy).GetMethod("GroundScrollAvailability",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            Assert(availability != null, "ground scroll distinguishes legacy and temporarily blocked route");
            int Availability(bool cap, bool known, bool supported, bool leader, bool ready)
                => (int)availability.Invoke(null, new object[] { cap, known, supported, leader, ready });
            Assert(Availability(false, false, false, false, false) == 0 &&
                Availability(true, true, false, true, false) == 0 &&
                Availability(true, false, false, true, true) == 1 &&
                Availability(true, true, false, false, true) == 1 &&
                Availability(true, true, true, true, false) == 1 &&
                Availability(true, true, true, true, true) == 2,
                "only proven old routes fall back; unknown assignment, freeze/pending drop and leaderless wait");
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var sync = dll.MainModule.GetType("SailwindCoop.Sync.ItemSync");
            bool Calls(string method, string target) => sync.Methods.Single(m => m.Name == method).Body.Instructions.Any(
                i => i.Operand is MethodReference m && m.Name == target);
            Assert(Calls("OnItemRequest", "ReceiveWorldContentScrollPresentation") &&
                Calls("ReceiveWorldContentScrollPresentation", "IsServerPushInDedicated") &&
                Calls("ReceiveWorldContentScrollPresentation", "AcceptScrollSnapshot") &&
                Calls("ApplyPublicScrollReply", "ApplyInstruments") &&
                !Calls("ApplyPublicScrollReply", "ApplyWirePose") && !Calls("ApplyPublicScrollReply", "ApplyScalarState"),
                "the server-originated presentation route may only apply native instruments");
            Assert(Calls("RequestWorldContentScrollPresentation", "TryGetWorldContentScrollPresentation") &&
                Calls("RequestWorldContentScrollPresentation", "Send") &&
                Calls("RequestWorldContentScrollPresentation", "PublicScrollCurrentRevision") &&
                !Calls("RequestWorldContentScrollPresentation", "BuildRequest"),
                "explicit free toggle sends only a visual request, not generic pose/scalars");
            Assert(Calls("ReceiveWorldContentScrollPresentation", "get_SupportsPublicScrollProtocol"),
                "the reserved route-status packet is ignored without a negotiated protocol");
            Assert(Calls("TryGetWorldContentScrollPresentation", "get_SupportsPublicScrolls"),
                "mixed old-leader routes stay local-only and never send new action");
            Assert(Calls("GetWorldContentScrollPresentationAvailability", "GroundScrollAvailability") &&
                Calls("RequestWorldContentScrollPresentation", "GetWorldContentScrollPresentationAvailability") &&
                Calls("RetirePublicScrollPages", "PublicScrollIsFreeNative") &&
                Calls("ObservePublicScrollRoute", "RetirePublicScrollPages") &&
                Calls("TryGetWorldContentScrollPresentation", "PublicScrollIsFreeNative"),
                "visual free-page retirement and accepted bit are independent of whether input is frozen");
            var instruments = dll.MainModule.GetType("SailwindCoop.Sync.ItemComponents");
            var nativeApply = instruments.Methods.Single(m => m.Name == "ApplyNativeScroll");
            Assert(nativeApply.Body.Instructions.Any(i => i.Operand is MethodReference m &&
                m.Name == "TryGetWorldContentScrollPresentation") &&
                instruments.Methods.Single(m => m.Name == "CompleteScrollLoad").Body.Instructions.Any(
                    i => i.Operand is MethodReference m && m.Name == "ApplyNativeScroll"),
                "interleaved ordinary closed/open and delayed native load cannot undo the accepted free visual bit");
            Assert(Calls("SetHolder", "ForgetPublicScrollPresentation") &&
                Calls("NotifyPickup", "ForgetPublicScrollPresentationForItem") &&
                Calls("NotifyDrop", "ForgetPublicScrollPresentationForItem"),
                "pickup/drop/remote custody edges retire the previous free visual state");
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

        Test("Consumable bridge: only the server's own receipt for this player counts", () => WithRuntimeAssembly(asm =>
        {
            var type = asm.GetType("SailwindCoop.Net.ModPacketReliableMsg", true);
            var check = asm.GetType("SailwindCoop.ModApi.ModApiRuntime", true).GetMethod("IsServerReceipt", V5Static);
            bool Accepts(uint peer = 1, ushort message = 0xFB11, string target = "ToSpecificPlayer", ushort scope = 0, bool payload = true)
            {
                object msg = Activator.CreateInstance(type);
                type.GetField("PeerNetId").SetValue(msg, peer);
                type.GetField("MessageId").SetValue(msg, message);
                type.GetField("ScopeRef").SetValue(msg, scope);
                type.GetField("Payload").SetValue(msg, payload ? new byte[1] : null);
                var route = type.GetField("RoutingTarget");
                route.SetValue(msg, Enum.Parse(route.FieldType, target));
                return (bool)check.Invoke(null, new[] { msg });
            }
            Assert(Accepts(), "a server receipt");
            Assert(!Accepts(peer: 2) && !Accepts(peer: 0), "another player cannot confirm a purchase");
            Assert(!Accepts(message: 0xFB10) && !Accepts(target: "ToBubbleMembers") && !Accepts(scope: 1) && !Accepts(payload: false),
                "a request, a broadcast, a scoped or an empty packet is no receipt");
        }));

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

        Test("Consumable bridge: receipts and direct native projection wired", () =>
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
                       Calls(route, "OnSessionTeardown", route, "ClearConsumableSession"),
                    "the feature must not leak receipts across transports or across sessions");
                Assert(Calls("CoopModApiBridgeEntry", "DeclareWorldContent", route, "DeclareWorldContent") &&
                       Calls(route, "DeclareWorldContent", "ModConsumable", "WorldContentPrefabFingerprint") &&
                       Calls(route, "DeclareWorldContent", "SharedPrefabRegistry", "ReserveWorldContent") &&
                       Calls("DedicatedClientSession", "HandleHelloExtAck", route, "OnWorldContentHandshake") &&
                       Calls(route, "IsConsumableSessionReady", route, "IsWorldContentReady") &&
                       Calls(route, "TryRequestConsumable", route, "ResolveWorldContent") &&
                       Calls(route, "ResolveWorldContent", "WorldContentSlotPolicy", "TryResolve") &&
                       Calls(route, "HandleConsumablePacket", "ModConsumable", "TryReadWorldContent") &&
                       Calls("ItemSync", "IsConsumableItem", route, "IsWorldContentItem"),
                    "world content needs an authorized layout, per-mod negotiation and a real item projection");
                Assert(Calls(route, "TryRequestConsumable", "DedicatedClientSession", "Send") &&
                       Calls(route, "FinishConsumable", "ItemSync", "ApplyConsumableReceipt") &&
                       Calls(route, "TryBindConsumable", "ItemSync", "TryBindConsumable"),
                    "missing server request or client receipt integration");
                Assert(Calls("ItemSync", "ApplyConsumableReceipt", "ItemSync", "RemoveConsumedProjection") &&
                       Calls("ItemSync", "TryBindConsumable", "ItemSync", "TrackConsumable"),
                    "native grant/consume path is disconnected");
                Assert(Calls(route, "HandleConsumablePacket", route, "IsServerReceipt"), "receipts must pass the sender check");
                // Players may still have a payment without a known outcome in their profile.
                var profile = asm.MainModule.Types.Single(t => t.Name == "CoopProfile");
                int Uses(IEnumerable<MethodDefinition> methods, string journal, string name) => methods.Where(m => m.HasBody)
                    .SelectMany(m => m.Body.Instructions).Count(i => i.Operand is MethodReference r &&
                        r.Name == name && r.DeclaringType.Name == journal);
                foreach (string journal in new[] { "ConsumableEscrow", "ClassicCarrierEscrow", "DogPurchaseJournal", "TradeSaleJournal", "CargoTradeJournal" })
                    // Merging clears the previous character's rows first, then reads this profile's.
                    Assert(Uses(profile.Methods.Where(m => m.Name == "MergeInto"), journal, "LoadProfile") == 2 &&
                        Uses(profile.NestedTypes.SelectMany(t => t.Methods).Concat(profile.Methods), journal, "SaveProfile") == 1,
                        "the profile must read and write unresolved payments: " + journal);
                // Classic P2P is gone from the whole Mod API: nothing there may reach its transport again.
                Assert(!asm.MainModule.Types.Where(t => t.Namespace == "SailwindCoop.ModApi").SelectMany(t => t.NestedTypes.Concat(new[] { t }))
                    .SelectMany(t => t.Methods).Where(m => m.HasBody).SelectMany(m => m.Body.Instructions)
                    .Any(i => i.Operand is MethodReference r && r.DeclaringType.Name == "CoopNet"), "the Mod API calls the Classic transport");
            }
        });
    }
}
