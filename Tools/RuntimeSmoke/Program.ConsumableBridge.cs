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
            Assert(Calls("RequestWorldContentScrollPresentation", "RequestWorldContentScrollPresentationWithToken") &&
                Calls("RequestWorldContentScrollPresentationWithToken", "TryGetWorldContentScrollPresentation") &&
                Calls("RequestWorldContentScrollPresentationWithToken", "Send") &&
                Calls("RequestWorldContentScrollPresentationWithToken", "PublicScrollCurrentRevision") &&
                !Calls("RequestWorldContentScrollPresentationWithToken", "BuildRequest"),
                "explicit free toggle sends only a visual request, not generic pose/scalars");
            Assert(Calls("ReceiveWorldContentScrollPresentation", "get_SupportsPublicScrollProtocol"),
                "the reserved route-status packet is ignored without a negotiated protocol");
            Assert(Calls("TryGetWorldContentScrollPresentation", "get_SupportsPublicScrolls"),
                "mixed old-leader routes stay local-only and never send new action");
            Assert(Calls("GetWorldContentScrollPresentationAvailability", "GroundScrollAvailability") &&
                Calls("RequestWorldContentScrollPresentationWithToken", "GetWorldContentScrollPresentationAvailability") &&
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
        Test("Herald mirror: current scope and accepted item revision reflection seam", () =>
        {
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var sync = dll.MainModule.GetType("SailwindCoop.Sync.ItemSync");
            var bridge = dll.MainModule.GetType("SailwindCoop.ModApi.CoopModApiBridgeEntry");
            bool Calls(TypeDefinition t,string method,string target) => t.Methods.Single(m=>m.Name==method).Body.Instructions.Any(i=>i.Operand is MethodReference c&&c.Name==target);
            Assert(Calls(sync,"TryGetHeraldMirrorItem","PublicScrollCurrentRevision") && Calls(sync,"TryGetHeraldMirrorItem","PublicScrollRetired") &&
                Calls(sync,"TryGetHeraldMirrorItem","CanProjectHeraldGroundScroll") && Calls(sync,"TryGetHeraldMirrorItem","IsCurrentItemEntry"),
                "the optional view must use the tracked post-pickup revision, exact Herald template, and current non-retired object");
            Assert(Calls(bridge,"TryGetHeraldMirrorRoute","get_HasPublishedWorldSession") && Calls(bridge,"TryGetHeraldMirrorRoute","get_HasBubbleAssignment") &&
                Calls(bridge,"TryGetHeraldMirrorItem","TryGetHeraldMirrorItem"),"optional reflection helpers bind only to a published live scoped replica");
            bool ChecksUnityInstance(TypeDefinition t,string method)
            {
                var instructions=t.Methods.Single(m=>m.Name==method).Body.Instructions.ToList();
                int instance=instructions.FindIndex(i=>i.Operand is MethodReference c&&c.Name=="get_Instance"&&
                    c.DeclaringType.FullName=="SailwindCoop.Runtime.CoopBehaviour");
                int dedicated=instructions.FindIndex(i=>i.Operand is MethodReference c&&c.Name=="get_Dedicated");
                return instance>=0 && dedicated>instance && instructions.Skip(instance+1).Take(dedicated-instance-1).Any(i=>
                    i.Operand is MethodReference c&&c.DeclaringType.FullName=="UnityEngine.Object"&&c.Name=="op_Equality");
            }
            Assert(ChecksUnityInstance(bridge,"TryGetHeraldMirrorRoute") && ChecksUnityInstance(sync,"TryGetHeraldMirrorItem"),
                "both reflection witnesses must reject a destroyed Unity singleton before dereferencing dedicated state");
            Assert(Calls(bridge,"TryGetHeraldMirrorCustody","TryGetHeraldMirrorCustody") &&
                Calls(sync,"TryGetHeraldMirrorCustody","TryGetHeraldMirrorItem") &&
                Calls(sync,"TryGetHeraldMirrorCustody","PublicScrollIsFreeNative") &&
                Calls(sync,"TryGetHeraldMirrorCustody","InPersonalInventory") &&
                Calls(sync,"TryGetHeraldMirrorCustody","DeckAuthorityHeld"),
                "custody witness is fail-closed for retired, belt/container, pending, frozen or nonexact native instances");
        });
        Test("WorldContent: public scroll composer waits for its own exact receipt token", () =>
        {
            const System.Reflection.BindingFlags f = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static;
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var sync = dll.MainModule.GetType("SailwindCoop.Sync.ItemSync");
            var request = sync.Methods.SingleOrDefault(m => m.Name == "RequestWorldContentScrollPresentationWithToken");
            var result = sync.Methods.SingleOrDefault(m => m.Name == "GetWorldContentScrollPresentationRequestResult");
            Assert(request != null && request.IsPublic && request.ReturnType.Name == "UInt64" &&
                request.Parameters.Select(p => p.ParameterType.Name).SequenceEqual(new[] { "ShipItem", "Boolean" }) &&
                result != null && result.IsPublic && result.ReturnType.Name == "Int32" &&
                result.Parameters.Select(p => p.ParameterType.Name).SequenceEqual(new[] { "ShipItem", "UInt64" }),
                "without an own correlated result token a remote page-open bit can accidentally authorize a local composer");
            var tracker = typeof(WorldContentSlotPolicy).GetNestedType("ScrollReceipt", f);
            Assert(tracker != null, "exact local token lifecycle");
            object book = Activator.CreateInstance(tracker);
            object Call(string method, params object[] args) => tracker.GetMethod(method, f).Invoke(book, args);
            void Start(ulong token, uint wire, bool desired) => Call("Begin", token, wire, desired);
            int Result(ulong token, bool exact = true) => (int)Call("Result", token, exact);
            void Reply(uint wire, bool exact, uint revision, uint live, long serial, long last, bool previous, bool actual)
                => Call("Resolve", wire, exact, revision, live, serial, last, previous, actual);
            Start(100, 9, true);
            Assert(Result(0) == 0 && Result(99) == 0 && Result(100, false) == 0 && Result(100) == 1, "token belongs to exact current entry only");
            Reply(0, true, 11, 11, 8, 7, false, true); // remote observer opens, no local ack
            Reply(8, true, 11, 11, 8, 8, true, true); // old local request
            Reply(9, false, 11, 11, 8, 8, true, true); // replaced object entry
            Reply(9, true, 10, 11, 8, 8, true, true); // old item revision
            Reply(9, true, 11, 11, 7, 8, true, true); // old serial
            Reply(9, true, 11, 11, 8, 8, true, false); // contradicts same serial
            Assert(Result(100) == 1, "remote desired bit, old or invalid receipts leave local composer pending");
            Reply(9, true, 11, 11, 8, 8, true, true);
            Assert(Result(100) == 2, "server exact same-state acknowledgement accepts a no-change local open");
            Reply(0, true, 11, 11, 9, 8, true, false);
            Reply(9, true, 11, 11, 10, 9, false, false);
            Assert(Result(100) == 2, "terminal receipt cannot be changed by later public updates");
            Start(101, 10, true);
            Assert(Result(100) == 0 && Result(101) == 1, "new send cancels the previous token");
            Reply(10, true, 11, 11, 10, 10, false, false);
            Assert(Result(101) == 3, "own definitive opposite-bit rejection, not public open/close state");
            Call("Clear");
            Assert(Result(101) == 0, "custody/route/reset/retire clears rejection as well");
            Start(102, 11, false);
            Reply(11, true, 11, 11, 11, 10, true, false);
            Assert(Result(102) == 2 && WorldContentSlotPolicy.AcceptScrollSnapshot(true, true, 11, 11, 11, 10, 11),
                "higher closed serial after previous open at same item revision must apply");
            Call("Clear");
            Reply(11, true, 11, 11, 11, 11, false, false);
            Assert(Result(102) == 0, "late exact acknowledgement cannot resurrect a retired composer");
            bool Calls(string method, string target) => sync.Methods.Single(m => m.Name == method).Body.Instructions.Any(
                i => i.Operand is MethodReference m && m.Name == target);
            Assert(Calls("RequestWorldContentScrollPresentation", request.Name) &&
                Calls(request.Name, "Begin") && Calls(request.Name, "Send") &&
                Calls(result.Name, "Result") && Calls(result.Name, "PublicScrollIsFreeNative") &&
                Calls("ReceiveWorldContentScrollPresentation", "Resolve") &&
                Calls("ForgetPublicScrollPresentation", "CancelPublicScrollRequest") &&
                Calls("RetirePublicScrollPages", "CancelPublicScrollRequest") &&
                Calls("ClearPublicScrollPresentations", "CancelPublicScrollRequest") &&
                Calls("CancelPublicScrollRequest", "Clear"),
                "existing public API delegates; only receipt handler resolves; exact custody, reset and retire clear token");
            var counter = sync.Fields.SingleOrDefault(x => x.Name == "_nextPublicScrollToken");
            Assert(counter != null && counter.IsStatic &&
                !sync.Methods.Single(m => m.Name == "ClearPublicScrollPresentations").Body.Instructions.Any(
                    i => i.Operand is FieldReference fld && fld.Name == counter.Name),
                "local token generation is not reset when a session or item instance is reused");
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

        string navDir = System.IO.Path.Combine(ResolveGameRootDir(FindRepoRoot()), "BepInEx", "plugins", "Kemys_Navigation_Tools");
        string navDll = System.IO.Path.Combine(navDir, "Inclinometer.dll");
        if (System.IO.File.Exists(navDll) && System.IO.File.Exists(System.IO.Path.Combine(navDir, "navigation_suite_assets")))
            Test("Content admission vendor: exact installed Kemy DLL proves separate MonoBehaviour and three native registrations", () =>
            {
                string Digest(string file) { using var f=System.IO.File.OpenRead(file); using var h=System.Security.Cryptography.SHA256.Create();
                    return BitConverter.ToString(h.ComputeHash(f)).Replace("-",""); }
                Assert(Digest(navDll)=="3E9077E5E86D136FE4EB50BBFEF005E93A16724CA2289C3B1FF3254C6D51D7F5" &&
                    Digest(System.IO.Path.Combine(navDir,"navigation_suite_assets"))=="5BAEDBCE0E62A68B6295BEA8683D111F8765A62445E12E90462014FF286AFC31",
                    "metadata regression expects the audited Kemy release");
                using var vendor=AssemblyDefinition.ReadAssembly(navDll);
                var patch=vendor.MainModule.GetType("KemyNavTools.PreloadDirectoryPatch");
                var setup=patch.Methods.Single(m=>m.Name=="Postfix").Body.Instructions;
                Assert(vendor.MainModule.Mvid==new Guid("8b2287aa-4e2c-46b5-b0a2-d04f20dd6765"),"audited runtime module");
                string[] roles={"Inclinometer","Compass","Binnacle"};
                for(int i=0;i<roles.Length;i++)
                {
                    var physics=vendor.MainModule.GetType("KemyNavTools."+roles[i]+"Physics");
                    var configure=vendor.MainModule.GetType("KemyNavTools."+roles[i]+"Setup").Methods.Single(m=>m.Name=="Configure").Body.Instructions;
                    Assert(physics.BaseType.FullName=="UnityEngine.MonoBehaviour" && patch.Properties.Any(p=>p.Name==roles[i]+"PrefabRef") &&
                        configure.Any(x=>x.Operand is GenericInstanceMethod g&&g.Name=="AddComponent"&&g.GenericArguments[0].FullName==physics.FullName) &&
                        setup.Any(x=>x.Operand is int slot&&slot==830+i), "slot "+(830+i)+" is a native item with a separate vendor component, not a vendor ShipItem subclass");
                }
            });
        else Console.WriteLine("SKIP installed Kemy navigation check: DLL or asset bundle not found");
        Test("Content admission runtime: actual Signal Flares bridge declaration cannot advertise unbound stock", () => WithRuntimeAssembly(asm =>
        {
            var bridge = asm.GetType("SailwindCoop.ModApi.CoopModApiBridgeEntry", true);
            uint id = (uint)bridge.GetMethod("RegisterMod").Invoke(null, new object[] {
                "com.pander33.sailwind.signalflares", "Signal Flares", "1.1.0", (ushort)2, (byte)2, 0x53460208u });
            Assert(id != 0, "exact schema-2 declaration");
            var runtime = asm.GetType("SailwindCoop.ModApi.ModApiRuntime", true);
            var rows = (Array)runtime.GetMethod("BuildHandshakeRecords", V5Static).Invoke(null, null);
            var row = rows.Cast<object>().Single(r => (uint)r.GetType().GetField("ModId").GetValue(r) == id);
            Assert((uint)row.GetType().GetField("PrefabFingerprint").GetValue(row) == 0 &&
                ((uint)row.GetType().GetField("Flags").GetValue(row) & 0x8000u) == 0,
                "registration without RegisterConsumablePrefabs must not advertise stock on a real built plugin");
        }));

        Test("Signal Flares schema-2 registration tolerates version changes", () => WithRuntimeAssembly(asm =>
        {
            const string guid = "com.pander33.sailwind.signalflares";
            var runtime = asm.GetType("SailwindCoop.ModApi.ModApiRuntime", true);
            var fingerprint = runtime.GetMethod("ConsumableFingerprint", V5Static);
            var policy = fingerprint.GetParameters()[3].ParameterType;
            uint Fingerprint(string v, ushort schema, byte req, uint config) =>
                (uint)fingerprint.Invoke(null, new object[] { guid, v, schema, Enum.ToObject(policy, req), config });
            foreach (string version in new[] { "1.1.0", "1.1.1" })
                Assert(Fingerprint(version, 2, 2, 0x53460208u) == 0x5FF05FF7u &&
                    Fingerprint(version, 1, 2, 0x53460208u) == 0 && Fingerprint(version, 2, 0, 0x53460208u) == 0 &&
                    Fingerprint(version, 2, 2, 123u) == 0x5FF05FF7u, "schema and requirement independent of config hash for " + version);
            var vendor = runtime.GetMethod("VendorReleaseMatches", V5Static);
            bool Owns(string r, Version meta, Version dll) => (bool)vendor.Invoke(null, new object[] { r, meta, dll });
            foreach (string v in new[] { "1.1.0", "1.1.1" })
            {
                var otherPatch = v == "1.1.0" ? "1.1.1" : "1.1.0";
                Assert(Owns(v, new Version(v), new Version(v + ".0")) &&
                    Owns(v, new Version(otherPatch), new Version(v + ".0")) &&
                    Owns(v, new Version(v), new Version(otherPatch + ".0")) &&
                    Owns(v, new Version(v), new Version(v + ".1")) &&
                    !Owns(v, null, new Version(v)) && !Owns(v, new Version(v), null) &&
                    !Owns("", new Version(v), new Version(v)),
                    "vendor metadata must exist but patch and CLR revisions may differ: " + v);
            }
            foreach (string other in new[] { "1.0.0", "1.1.2", "1.1.1.0", "1.1.1-preview" })
                Assert(Fingerprint(other, 2, 2, 0x53460208u) == 0x5FF05FF7u &&
                    Fingerprint(other, 3, 2, 0x53460208u) == 0, "schema determines the fingerprint for " + other);
        }));

        Test("Signal Flares public bridge rejects missing stock without entering Unity", () => WithRuntimeAssembly(asm =>
        {
            const string guid = "com.pander33.sailwind.signalflares";
            var bridge = asm.GetType("SailwindCoop.ModApi.CoopModApiBridgeEntry", true);
            var bind = bridge.GetMethod("RegisterConsumablePrefabs");
            Type item = bind.GetParameters()[1].ParameterType.GetElementType();
            bool Bind(Array stock) => (bool)bind.Invoke(null, new object[] { guid, stock });
            Assert(!Bind(null) && !Bind(Array.CreateInstance(item, 8)), "unregistered stock is not a Unity lookup");
            bridge.GetMethod("RegisterMod").Invoke(null, new object[] { guid, "Flares", "1.1.1", (ushort)2, (byte)2, 0x53460208u });
            foreach (int length in new[] { 0, 7, 8, 9 })
                Assert(!Bind(Array.CreateInstance(item, length)), "incomplete stock of length " + length);
            Assert(!Bind(null), "null stock after registration");
        }));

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
                       !Calls(route, "DeclareWorldContent", "ModConsumable", "WorldContentPrefabFingerprint") &&
                       Calls(route, "DeclareWorldContent", "SharedPrefabRegistry", "ReserveWorldContent") &&
                       Calls("DedicatedClientSession", "HandleHelloExtAck", route, "OnWorldContentHandshake") &&
                       Calls(route, "IsConsumableSessionReady", route, "IsWorldContentReady") &&
                       Calls(route, "TryRequestConsumable", route, "ResolveWorldContent") &&
                       Calls(route, "ResolveWorldContent", "WorldContentSlotPolicy", "TryResolve") &&
                       Calls(route, "HandleConsumablePacket", "ModConsumable", "TryReadWorldContent") &&
                       Calls("ItemSync", "IsConsumableItem", route, "IsWorldContentItem"),
                    "world content needs an authorized layout, per-mod negotiation and a real item projection");
                Assert(Calls(route, "TryRequestConsumable", route, "SendConsumableRequest") &&
                       Calls(route, "SendConsumableRequest", "DedicatedClientSession", "Send") &&
                       Calls(route, "FinishConsumable", "ItemSync", "ApplyConsumableReceipt") &&
                       Calls(route, "TryBindConsumable", "ItemSync", "TryBindConsumable"),
                    "missing server request or client receipt integration");
                Assert(Calls(route, "TryRecoverHeraldScroll", route, "SendConsumableRequest") &&
                       Calls("ItemSync", "QueueHeraldBeltGrant", "ItemSync", "RepairColdBootstrapBelt"),
                    "Herald recovery needs a server request and native belt projection");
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
