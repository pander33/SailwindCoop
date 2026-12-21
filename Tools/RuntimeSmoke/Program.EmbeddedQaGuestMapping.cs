using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using LiteNetLib;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static partial class Program
{
    private static void RunEmbeddedQaGuestMappingTests()
    {
        Test("Private B mapping follows the stock connected callback without opening a slot", VerifyEmbeddedQaGuestMappingBoundary);
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        if (plugin.MainModule.GetType("SailwindCoop.WorldServer.EmbeddedQaGuestCarrierWindow") == null) return;
        Test("Only the elected ordinary object can consume one exact pending map", () => VerifyEmbeddedQaGuestMapping(false));
        Test("Expired, dropped, late and replaced ordinary maps cannot bind B", () => VerifyEmbeddedQaGuestMapping(true));
    }

    private static void VerifyEmbeddedQaGuestMappingBoundary()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        TypeDefinition World(string name) => plugin.MainModule.GetType("SailwindCoop.WorldServer." + name);
        MethodDefinition Find(TypeDefinition t, string n) => t.Methods.Single(m => m.Name == n || m.Name.EndsWith("." + n, StringComparison.Ordinal));
        var transport = World("LiteNetLibWorldTransport");
        var candidates = World("EmbeddedStartCandidates");
        var window = World("EmbeddedQaGuestCarrierWindow");
        bool Calls(MethodDefinition m, string n) => m.Body.Instructions.Any(i => i.Operand is MethodReference r && r.Name == n);
        var connected = Find(transport, "OnPeerConnected");
        if (window == null)
        {
            Assert(!Calls(connected, "CompleteUnityQaGuestStockMapping") &&
                !candidates.Methods.Any(m => m.Name == "TryArmUnityQaGuestOrdinaryMapping"),
                "ordinary editions compile without the private hook or input");
            return;
        }

        int map = connected.Body.Instructions.ToList().FindLastIndex(i =>
            i.Operand is FieldReference f && (f.Name == "_peersById" || f.Name == "_peerIdsByLiteId"));
        int stock = connected.Body.Instructions.ToList().FindIndex(i =>
            i.Operand is MethodReference m && m.Name == "Invoke");
        int bridge = connected.Body.Instructions.ToList().FindIndex(i =>
            i.Operand is MethodReference m && m.Name == "CompleteUnityQaGuestStockMapping");
        var raw = Find(transport, "OnConnectionRequest");
        var cap = Find(transport, "TryBindUnityQaOrdinaryLoopback").Body.Instructions.Single(i =>
            i.OpCode.Code == Code.Stfld && i.Operand is FieldReference f && f.Name == "_maxClients");
        Assert(map >= 0 && stock > map && bridge > stock && cap.Previous.OpCode.Code == Code.Ldc_I4_1 &&
            !raw.Body.Instructions.Any(i => i.Operand is MethodReference m &&
                (m.Name.Contains("GuestStock") || m.Name.Contains("OrdinaryMapping"))) &&
            Calls(Find(transport, "OnPeerDisconnected"), "ForgetUnityQaGuestUnmappedPeer"),
            "two exact maps follow the normal callback; ordinary acceptance, rejection and the one-peer limit still own the carrier");
        Assert(Calls(Find(candidates, "TryArmUnityQaGuestOrdinaryMapping"), "HasOnlyUnityQaOwnerForNewGuest") &&
            Calls(Find(candidates, "TryArmUnityQaGuestOrdinaryMapping"), "TryArmUnityQaGuestStockMapping") &&
            Calls(Find(transport, "TryArmUnityQaGuestStockMapping"), "TryArmOrdinaryMapping") &&
            transport.NestedTypes.SelectMany(t => t.Methods).Where(m => m.HasBody).Any(m => Calls(m, "TryGetPeerById")) &&
            Calls(Find(window, "TryBindPublishedOrdinaryMapping"), "TryBindCarrier") &&
            Calls(Find(window, "TryBindPublishedOrdinaryMapping"), "TryBindOrdinarySession") &&
            Calls(Find(transport, "CompleteUnityQaGuestStockMapping"), "IsFreshUnityQaGuestAcceptance") &&
            Calls(Find(window, "DropPending"), "Dispose"),
            "the existing controller lease and real pending NetPeer object own the only private input and disposal");
        Assert(!window.Methods.Where(m => m.HasBody).SelectMany(m => m.Body.Instructions).Any(i =>
            i.Operand is MethodReference m && new[] { "Accept", "Start", "DisconnectPeer", "AuthorizeJoin",
                "AddWhitelist", "GrantAdmin", "CompleteAuthenticatedJoin" }.Contains(m.Name)),
            "the private bridge is not a request, authentication, or role path");
    }

    private static void VerifyEmbeddedQaGuestMapping(bool stale) => WithRuntimeAssembly(assembly =>
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        Type Get(string n) => assembly.GetType("SailwindCoop." + n, throwOnError: true);
        object New(Type t, params object[] a) => Activator.CreateInstance(t, all & ~BindingFlags.Static, null, a, null);
        object Call(Type t, object target, string n, params object[] a) => t.GetMethod(n, all).Invoke(target, a);
        object Read(object target, string n) => target.GetType().GetField(n, all).GetValue(target);
        void Set(object target, string n, object v) => target.GetType().GetField(n, all).SetValue(target, v);
        object Prop(object target, string n) => target.GetType().GetProperty(n, all).GetValue(target);
        Delegate Returns(Type t, Func<object> read) =>
            Expression.Lambda(typeof(Func<>).MakeGenericType(t),
                Expression.Convert(Expression.Invoke(Expression.Constant(read)), t)).Compile();
        Array One(string type, object one)
        {
            var a = Array.CreateInstance(Get(type), 1); a.SetValue(one, 0); return a;
        }

        var transportType = Get("WorldServer.EmbeddedWorldServer");
        var hostType = Get("WorldServer.WorldServerHost");
        var sessionType = Get("WorldServer.WorldClientSession");
        var windowType = Get("WorldServer.EmbeddedQaGuestCarrierWindow");
        var leaseType = Get("Runtime.EmbeddedQaGuestMembershipLease");
        var mailboxType = Get("Runtime.EmbeddedQaGuestPlanMailbox");
        var selectionType = mailboxType.GetNestedType("Selection", all);
        var cutType = Get("Runtime.EmbeddedQaGuestOwnerCut");
        var pairType = Get("Runtime.EmbeddedUnityQaStagePin");
        var statusType = Get("Runtime.EmbeddedHostStatus");
        var identityType = Get("WorldServer.IdentityStore");
        string run = Guid.NewGuid().ToString("N"), world = Guid.NewGuid().ToString("N");
        string temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
        string directory = Path.Combine(temp, "SailwindCoop.PrivateMapSmoke-" + run);
        string aKey = new string('b', 64), bKey = new string('c', 64), witness = new string('0', 64);
        var crypto = Get("WorldServer.IdentityCrypto");
        Guid a = (Guid)Call(crypto, null, "DerivePlayerId", Enumerable.Repeat((byte)0xbb, 32).ToArray());
        Guid b = (Guid)Call(crypto, null, "DerivePlayerId", Enumerable.Repeat((byte)0xcc, 32).ToArray());
        var config = New(Get("WorldServer.ServerConfig"));
        Set(config, "WorldId", world); ((List<string>)Read(config, "WhitelistIds")).Add(aKey);

        var p = New(Get("Net.ModPlugin")); Set(p, "Guid", "com.sailwind.coop.qa.embedded-manifest-witness"); Set(p, "Version", "1.0.0");
        var f = New(Get("Net.ModListFile")); Set(f, "Path", "SailwindCoop.EmbeddedOwnerManifestQa.dll");
        Set(f, "Size", 1); Set(f, "Hash", new byte[32]);
        var mod = New(Get("Net.ModEntry")); Set(mod, "Folder", "EmbeddedOwnerManifestQa"); Set(mod, "Complete", true);
        Set(mod, "Plugins", One("Net.ModPlugin", p)); Set(mod, "Files", One("Net.ModListFile", f));
        var catalog = New(Get("WorldServer.ServerModCatalogSnapshot"));
        Set(catalog, "Entries", One("Net.ModEntry", mod));

        Assert(!Directory.Exists(directory), "unique synthetic scratch");
        try
        {
            // Ordinary WorldClientSession(s) are constructed by the real
            // common host callback through its in-memory carrier, never by
            // filling phase or authority fields. The A cut is a test pin only.
            using var transport = (IDisposable)New(transportType, directory, config);
            var host = Prop(transport, "Host");
            var sessions = (IDictionary)Prop(Prop(host, "Sessions"), "ById");
            var identity = Prop(host, "Identity");
            object[] pair = { run, new string('d', 64), null };
            Assert((bool)Call(pairType, null, "TryCreateExpected", pair), "test A/B profile pin");
            var pin = New(Get("Runtime.EmbeddedUnityQaOwnerPin"), run, 0, a, aKey);
            var guest = New(Get("Runtime.EmbeddedUnityQaGuestSlotProof"), pair[2], 2, b, bKey);
            var status = New(statusType, Enum.Parse(statusType.GetNestedType("Core", all), "Retained"),
                Enum.Parse(statusType.GetNestedType("Owner", all), "PublishedRoute"),
                24972, 1, 1, 7L, false, true);
            var key = New(Get("Net.ScopedJoinKey"), Read(host, "_scopedRunId"), 300u, 3u, 1UL, 2L, 9UL, 5u);
            object[] cut = { status, new object(), new object(), new object(), new object(), 24972, 1L, world,
                key, a, 17u, pin, pair[2], null };
            Assert((bool)Call(cutType, null, "TryCapture", cut), "test current A cut does not claim gameplay");

            void Case(string scenario)
            {
                var mailbox = New(mailboxType);
                object[] choose = { cut[13], cut[13], 2, guest, null };
                Assert((bool)Call(mailboxType, mailbox, "TrySelect", choose), "exact selected B plan");
                object choice = choose[4];
                long ticks = 30;
                bool selected = true, elected = true, once = false;
                var clock = new Func<long>(() => ticks);
                object[] issue = { mailbox, choice, Returns(identityType, () => identity),
                    Returns(cutType, () => cut[13]), clock, 20L, null };
                Assert((bool)Call(leaseType, null, "TryIssueCore", issue), "current, non-grant lease");
                using var membership = (IDisposable)issue[6];
                var window = New(windowType, clock, 5L);
                object peer = new object(), foreign = new object(), ticket = null;
                var slot = Expression.Parameter(selectionType, "selection");
                var res = Expression.Parameter(typeof(object), "ticket");
                var sid = Expression.Parameter(typeof(uint), "session");
                Delegate Predicate(Func<object, bool> read) => Expression.Lambda(typeof(Func<,>).MakeGenericType(selectionType, typeof(bool)),
                    Expression.Invoke(Expression.Constant(read), Expression.Convert(slot, typeof(object))), slot).Compile();
                var scope = Predicate(x => selected && ReferenceEquals(choice, x));
                var current = Predicate(x => (bool)Call(leaseType, membership, "IsCurrent", x));
                var checks = new Func<object, object, uint, bool>((x, r, id) =>
                    (bool)Call(leaseType, membership, "MatchesCurrentCarrier", x, r, id));
                var bound = Expression.Lambda(typeof(Func<,,,>).MakeGenericType(selectionType, typeof(object), typeof(uint), typeof(bool)),
                    Expression.Invoke(Expression.Constant(checks), Expression.Convert(slot, typeof(object)), res, sid), slot, res, sid).Compile();
                object[] reserve = { choice, cut[13], new Func<bool>(() => elected), scope, current, bound, catalog, witness, null };
                Assert((bool)Call(windowType, window, "TryReserve", reserve), "one existing reservation");
                ticket = reserve[8];

                var endpoint = "127.0.0.1:24973";
                uint id = 0;
                const long acceptedAt = 481L;
                long observedStamp = scenario == "WrongStamp" ? acceptedAt + 1L : acceptedAt;
                var inputId = Expression.Parameter(typeof(uint), "id");
                bool Bind(object exact) => (bool)Call(windowType, window, "TryBindPublishedOrdinaryMapping", exact, id, observedStamp);
                object ReadStock(uint k)
                {
                    if (scenario == "ReplaceInside" && !once)
                    {
                        once = true;
                        // Synthetic same-ID world-server event replaces the
                        // ordinary map while the old observed object is held.
                        object previous = sessions[k];
                        Call(hostType, host, "OnPeerConnected", k, endpoint);
                        return previous;
                    }
                    if (scenario == "Reentrant" && !once)
                    {
                        once = true;
                        Assert(!Bind(peer), "the exact accepted event is already consumed during a reentrant map read");
                    }
                    return sessions[k];
                }
                var read = new Func<uint, object>(ReadStock);
                var mapped = Expression.Lambda(typeof(Func<,>).MakeGenericType(typeof(uint), sessionType),
                    Expression.Convert(Expression.Invoke(Expression.Constant(read), inputId), sessionType), inputId).Compile();
                var finish = new Func<uint, bool>(k => (bool)Call(windowType, window, "TryTrackMapped", ticket, peer, sessions[k]));
                bool Arm(object exactTicket) => (bool)Call(windowType, window, "TryArmOrdinaryMapping", exactTicket, choice,
                    peer, acceptedAt, membership, new Func<bool>(() => elected), mapped, finish);

                Assert(!Arm(New(ticket.GetType())), "a different opaque reservation cannot arm this route");
                if (scenario != "Unarmed")
                    Assert(Arm(ticket) && !Arm(ticket), "one reservation owns one expected physical object");
                if (scenario == "PreDisconnect")
                {
                    Call(windowType, window, "ForgetAcceptedBeforeMapping", foreign);
                    Assert((bool)Prop(window, "HasPending"), "an unrelated disconnect cannot dispose the choice");
                    Call(windowType, window, "ForgetAcceptedBeforeMapping", peer);
                }
                if (scenario == "Stopped") Call(windowType, window, "Retire");
                if (scenario == "Expired") ticks += 5;
                if (scenario == "Withdrawn") selected = false;

                id = (uint)Call(transportType, transport, "ConnectLocalPeer", endpoint);
                object actual = sessions[id];
                if (scenario == "LateChallenge")
                {
                    object probe = New(Get("Net.HelloExtMsg"));
                    Set(probe, "ProtocolVersion", Get("Net.Protocol").GetField("Version", all).GetRawConstantValue());
                    Set(probe, "WorldId", world);
                    Call(transportType, transport, "DeliverFromPeer", id, (byte)0, DeliveryMethod.ReliableOrdered, probe);
                    Assert((bool)Read(actual, "ChallengeIssued"), "an actual ordinary mode-zero challenge already ran");
                }
                Assert(!Bind(foreign), "same session number is not the selected carrier object");
                if (scenario == "Reentrant" || scenario == "Stock")
                {
                    Assert(Bind(peer) && !Bind(peer) && checks(choice, ticket, id) &&
                        Read(actual, "Stage").ToString() == "Connected" && (Guid)Read(actual, "PlayerId") == Guid.Empty &&
                        (uint)Read(actual, "NetId") == 0u && !(bool)Read(actual, "ChallengeIssued") &&
                        !(bool)Call(identityType, identity, "IsExplicitlyWhitelisted", b, bKey) &&
                        (int)Prop(host, "PlayingCount") == 0,
                        "the lease followed a real ordinary provisional object, never authored a challenge or changed admission");
                    Call(windowType, window, "ForgetMapped", peer, id + 1);
                    Assert(checks(choice, ticket, id), "a different mapped generation cannot retire the live observation");
                    Call(windowType, window, "ForgetMapped", peer, id);
                    Assert(!checks(choice, ticket, id) && !(bool)Prop(window, "HasPending") && !Bind(peer),
                        "the selected map's exact disconnect disposes its lease and cannot revive it");
                }
                else
                {
                    Assert(!Bind(peer) && !checks(choice, ticket, id) &&
                        (scenario == "Unarmed" || !(bool)Prop(window, "HasPending")),
                        "missing, stale, replaced or already-issued ordinary map cannot bind membership");
                    if (scenario == "WrongStamp")
                    {
                        observedStamp = acceptedAt;
                        Assert(!Bind(peer), "the original stamp cannot revive a consumed or replaced normal acceptance");
                    }
                    Call(windowType, window, "Retire");
                }
                Call(transportType, transport, "DisconnectLocalPeer", id, "synthetic cleanup");
            }

            foreach (string value in stale
                ? new[] { "Expired", "PreDisconnect", "Stopped", "Withdrawn", "LateChallenge", "ReplaceInside", "WrongStamp" }
                : new[] { "Unarmed", "Stock", "Reentrant" })
                Case(value);
        }
        finally
        {
            if (Directory.Exists(directory) && string.Equals(Path.GetDirectoryName(Path.GetFullPath(directory)), temp,
                    StringComparison.OrdinalIgnoreCase) && (File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0)
                Directory.Delete(directory, true);
        }
    });
}
