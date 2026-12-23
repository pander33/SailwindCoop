using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Formatters.Binary;
using Mono.Cecil;
using Mono.Cecil.Cil;
using SailwindCoop.Net;
using SailwindCoop.Runtime;

internal static class FastReconnectTests
{
    internal static void Run(Action<string, Action> test, Func<string> findRepoRoot,
        Func<string, string> resolveGameRootDir, Action<Action<Assembly>> withRuntime)
    {
        test("fast reconnect policy validates resume tokens, versions, hosts, and 300 s window", () => {
            var worldA = new Guid("11223344556677889900aabbccddeeff");
            var worldB = new Guid("ffeeddccbbaa00998877665544332211");
            string tokenA = FastReconnectPolicy.BuildWorldToken(worldA, 41);
            Assert(tokenA == "resume:v1:11223344556677889900aabbccddeeff:41", "unexpected token format: " + tokenA);
            Assert(FastReconnectPolicy.BuildWorldToken(Guid.Empty, 41) == "", "empty guid produced token");
            Assert(FastReconnectPolicy.BuildWorldToken(worldA, -1) == "", "negative version produced token");

            Assert(FastReconnectPolicy.TryParseWorldToken(tokenA, out Guid parsedGuid, out int parsedVersion) &&
                parsedGuid == worldA && parsedVersion == 41, "failed to parse built token");
            foreach (string bad in new[]
            {
                null,
                "",
                "resume:v2:" + worldA.ToString("N") + ":41",
                "resume:v1:" + Guid.Empty.ToString("N") + ":41",
                "resume:v1:" + worldA.ToString("D") + ":41",
                "resume:v1:" + worldA.ToString("N"),
                "resume:v1:" + worldA.ToString("N") + ":041",
                "resume:v1:" + worldA.ToString("N") + ":-1",
                "resume:v1:" + worldA.ToString("N") + ":41:extra",
                "resume:v1:not-a-guid:41",
            })
                Assert(!FastReconnectPolicy.TryParseWorldToken(bad, out _, out _), "accepted invalid token: " + bad);

            Assert(FastReconnectPolicy.TokensMatch(tokenA, FastReconnectPolicy.BuildWorldToken(worldA, 41)),
                "matching world tokens rejected");
            Assert(!FastReconnectPolicy.TokensMatch(tokenA, FastReconnectPolicy.BuildWorldToken(worldB, 41)),
                "different world guids matched");
            Assert(!FastReconnectPolicy.TokensMatch(tokenA, FastReconnectPolicy.BuildWorldToken(worldA, 42)),
                "different game versions matched");
            Assert(!FastReconnectPolicy.TokensMatch(tokenA, ""), "empty host token matched");

            var hostLan = new JoinTarget(JoinTransport.Lan, "Host.Example", 7777, "Guest");
            var sameLan = new JoinTarget(JoinTransport.Lan, "host.example", 7777, "OtherName");
            var diffPort = new JoinTarget(JoinTransport.Lan, "host.example", 7778, "Guest");
            var hostSteam = new JoinTarget(JoinTransport.Steam, "76561198000000042", 0, "Guest", "Skipper");
            var sameSteam = new JoinTarget(JoinTransport.Steam, "76561198000000042", 0, "Guest");

            Assert(FastReconnectPolicy.MaxOfflineSeconds == 300.0, "unexpected MaxOfflineSeconds");
            Assert(FastReconnectPolicy.DedicatedTemplateMatches("AB1234", "ab1234") &&
                !FastReconnectPolicy.DedicatedTemplateMatches("ab1234", "abcd") &&
                !FastReconnectPolicy.DedicatedTemplateMatches("", ""),
                "dedicated reconnect must require the same non-empty template hash");
            Assert(FastReconnectPolicy.CanAttemptFastReconnect(sameLan, hostLan, tokenA,
                playing: true, currentlyLoading: false, leavingWorld: false, waitingForOwnSave: false,
                inHostWorldCopy: true, discardLoadedWorld: false, hasSharedPrefabProblem: false,
                restartPending: false, elapsedOfflineSec: 0.0), "valid 0 s LAN fast reconnect rejected");
            Assert(FastReconnectPolicy.CanAttemptFastReconnect(sameSteam, hostSteam, tokenA,
                playing: true, currentlyLoading: false, leavingWorld: false, waitingForOwnSave: false,
                inHostWorldCopy: true, discardLoadedWorld: false, hasSharedPrefabProblem: false,
                restartPending: false, elapsedOfflineSec: 300.0), "valid 300 s Steam boundary fast reconnect rejected");

            Assert(!FastReconnectPolicy.CanAttemptFastReconnect(sameLan, hostLan, tokenA,
                true, false, false, false, true, false, false, false, 300.001), "expired >300 s window allowed");
            Assert(!FastReconnectPolicy.CanAttemptFastReconnect(sameLan, hostLan, tokenA,
                true, false, false, false, true, false, false, false, -0.1), "negative offline window allowed");
            Assert(!FastReconnectPolicy.CanAttemptFastReconnect(sameLan, hostLan, tokenA,
                true, false, false, false, true, false, false, false, double.NaN), "NaN offline window allowed");
            Assert(!FastReconnectPolicy.CanAttemptFastReconnect(sameLan, hostLan, tokenA,
                true, false, false, false, true, false, false, false, double.PositiveInfinity), "+Infinity offline window allowed");
            Assert(!FastReconnectPolicy.CanAttemptFastReconnect(diffPort, hostLan, tokenA,
                true, false, false, false, true, false, false, false, 5.0), "mismatched host allowed");
            Assert(!FastReconnectPolicy.CanAttemptFastReconnect(sameLan, hostLan, "",
                true, false, false, false, true, false, false, false, 5.0), "empty token allowed");
            Assert(!FastReconnectPolicy.CanAttemptFastReconnect(sameLan, hostLan, tokenA,
                false, false, false, false, true, false, false, false, 5.0), "not playing allowed");
            Assert(!FastReconnectPolicy.CanAttemptFastReconnect(sameLan, hostLan, tokenA,
                true, true, false, false, true, false, false, false, 5.0), "currentlyLoading allowed");
            Assert(!FastReconnectPolicy.CanAttemptFastReconnect(sameLan, hostLan, tokenA,
                true, false, true, false, true, false, false, false, 5.0), "leavingWorld allowed");
            Assert(!FastReconnectPolicy.CanAttemptFastReconnect(sameLan, hostLan, tokenA,
                true, false, false, true, true, false, false, false, 5.0), "waitingForOwnSave allowed");
            Assert(!FastReconnectPolicy.CanAttemptFastReconnect(sameLan, hostLan, tokenA,
                true, false, false, false, false, false, false, false, 5.0), "solo world (!inHostWorldCopy) allowed");
            Assert(!FastReconnectPolicy.CanAttemptFastReconnect(sameLan, hostLan, tokenA,
                true, false, false, false, true, true, false, false, 5.0), "discardLoadedWorld allowed");
            Assert(!FastReconnectPolicy.CanAttemptFastReconnect(sameLan, hostLan, tokenA,
                true, false, false, false, true, false, true, false, 5.0), "hasSharedPrefabProblem allowed");
            Assert(!FastReconnectPolicy.CanAttemptFastReconnect(sameLan, hostLan, tokenA,
                true, false, false, false, true, false, false, true, 5.0), "restartPending allowed");
            Assert(!FastReconnectPolicy.CanAttemptFastReconnect(sameLan, hostLan, tokenA,
                true, false, false, false, true, false, false, false, 5.0, recovering: true), "recovering allowed");
        });

        test("Retained guest copy drops old host-private rows without changing the saved source",
            () => withRuntime(VerifyClassicGuestSnapshot));
        test("WorldServer reserves the Escape clock during joining but holds gameplay until publication",
            () => withRuntime(VerifySessionGuards));
        test("Dedicated and Embedded only accept WorldServer template chunks during bootstrap",
            () => withRuntime(VerifyWorldServerTemplateIngress));
        test("Dedicated and Embedded ignore retired save and pause frames at scoped network ingress",
            () => withRuntime(VerifyScopedSnapshotIngress));
        test("Water probes ignore unsent operations and clear the last send on session reset",
            () => withRuntime(VerifyWaterSendObservation));
        test("fast reconnect, fallback, handshake and reconciliation without a Classic host sender", VerifyFastReconnectWiring);
        test("WorldPortCatalog resolves 32 ports, ships/houses, 50% sell refund, and compass LocationHint",
            () => VerifyWorldPortCatalog(findRepoRoot(), resolveGameRootDir(findRepoRoot())));
    }

    private static void VerifyClassicGuestSnapshot(Assembly plugin)
    {
        const string marker = "SailwindCoop.LiveHostSession";
        var saved = new Dictionary<string, string>
        {
            [marker] = Guid.NewGuid().ToString("N"),
            ["SailwindCoop.EO.FeeReputation.Steam.76561234567890123"] = "30,40,50,100",
            ["SailwindCoop.ClassicCarrier.v1.11223344556677889900aabbccddeeff.76561234567890123.latest"] = "receipt",
            ["SailwindCoop.ClassicCarrierEscrow.v1.11.22.11223344556677889900aabbccddeeff"] = "pending",
            ["SailwindCoop.EoRental1.0110000100001234.11223344556677889900aabbccddeeff"] = "rental",
            ["third.party.key"] = "untouched",
        };
        var native = Assembly.Load(plugin.GetReferencedAssemblies().Single(refId => refId.Name == "Assembly-CSharp"));
        var save = native.GetType("SaveContainer", true);
        var field = save.GetField("modData");
        var disk = FormatterServices.GetUninitializedObject(save);
        field.SetValue(disk, saved);
        using var source = new MemoryStream();
        var formatter = new BinaryFormatter();
        formatter.Serialize(source, disk);
        var helper = plugin.GetType("SailwindCoop.Sync.ClassicGuestSnapshot", true)
            .GetMethod("RemovePrivateEntries", BindingFlags.Static | BindingFlags.NonPublic);
        source.Position = 0;
        var copy = (Dictionary<string, string>)field.GetValue(formatter.Deserialize(source));
        helper.Invoke(null, new object[] { copy });
        Assert(copy.Count == 1 && copy["third.party.key"] == "untouched", "retain unrelated guest metadata");
        helper.Invoke(null, new object[] { null });
        source.Position = 0;
        var reread = (Dictionary<string, string>)field.GetValue(formatter.Deserialize(source));
        Assert(reread.Count == saved.Count && saved.All(row => reread[row.Key] == row.Value),
            "old pending records on the source disk image must remain unchanged");
    }

    private static void VerifySessionGuards(Assembly plugin)
    {
        const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var root = plugin.GetType("SailwindCoop.Runtime.CoopBehaviour", true);
        var link = plugin.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
        var runtime = FormatterServices.GetUninitializedObject(root);
        bool Get(string name) => (bool)root.GetProperty(name, Hidden).GetValue(runtime);
        void Flag(string name, bool on) => root.GetField(name, Hidden).SetValue(runtime, on);
        void Expect(bool clock, bool awaiting, string stage) => Assert(
            Get("IsDedicatedActive") == clock && Get("ClientAwaitingWorldSync") == awaiting, stage);
        Expect(false, false, "Solo uses its native clock and does not wait on a network world");

        // This disconnected historical object is never composed by production. Its old Client role
        // alone used to hold a Solo frame indefinitely even without a WorldServer connection.
        var classicProperty = root.GetProperty("Net");
        var classic = FormatterServices.GetUninitializedObject(classicProperty.PropertyType);
        var role = classicProperty.PropertyType.GetProperty("Role");
        role.SetValue(classic, Enum.Parse(role.PropertyType, "Client"));
        var playing = Type.GetType("GameState, Assembly-CSharp", true).GetField("playing",
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        var previousPlaying = playing.GetValue(null);
        try
        {
            classicProperty.SetValue(runtime, classic);
            playing.SetValue(null, true);
            Expect(false, false, "an orphan Classic adapter does not freeze a Solo frame");
        }
        finally
        {
            classicProperty.SetValue(runtime, null);
            playing.SetValue(null, previousPlaying);
        }

        foreach (bool owner in new[] { false, true })
        {
            object client = FormatterServices.GetUninitializedObject(link);
            root.GetProperty("Dedicated").SetValue(runtime, client);
            link.GetProperty("IsLocalEmbeddedOwner", Hidden).SetValue(client, owner);
            var state = link.GetProperty("State");
            void Phase(string name) => state.SetValue(client, Enum.Parse(state.PropertyType, name));
            foreach (string phase in new[] { "Connecting", "Handshaking", "CheckingMods", "FetchingTemplate",
                "WaitingSpawnSelection", "LoadingBootstrap", "WaitingCatchUp", "WaitingLiveGrant", "Playing" })
            {
                Phase(phase);
                Expect(true, true, phase + " before live publication holds both the clock and gameplay");
            }
            link.GetField("_joinCommitted", Hidden).SetValue(client, true);
            Expect(true, false, "published world keeps the clock but releases ordinary gameplay");
            link.GetField("_projectingScopedJoin", Hidden).SetValue(client, true);
            Expect(true, true, "provisional catch-up must not admit gameplay");
            link.GetField("_projectingScopedJoin", Hidden).SetValue(client, false);
            Phase("Failed");
            Expect(false, false, "terminal failure releases the network clock");
            Flag("_fastReconnectInFlight", true);
            Expect(false, true, "in-place recovery can still hold gameplay after link loss");
            Flag("_fastReconnectInFlight", false);
            Flag("_fastReconnectFallbackPending", true);
            Phase("Idle");
            Expect(false, true, "a queued reconnect fallback keeps gameplay held without a running connection");
            Flag("_fastReconnectFallbackPending", false);
            root.GetProperty("Dedicated").SetValue(runtime, null);
            Expect(false, false, "after teardown the next Solo world is not held");
        }
    }

    private static void VerifyWorldServerTemplateIngress(Assembly plugin)
    {
        const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var sessionType = plugin.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
        var context = plugin.GetType("SailwindCoop.Sync.CoopSessionContext", true);
        var netType = plugin.GetType("SailwindCoop.Net.MsgType", true);
        foreach (bool owner in new[] { false, true })
        {
            object client = Activator.CreateInstance(sessionType, Activator.CreateInstance(context), null, null, null);
            sessionType.GetProperty("IsLocalEmbeddedOwner", Hidden).SetValue(client, owner);
            var state = sessionType.GetProperty("State");
            state.SetValue(client, Enum.Parse(state.PropertyType, "FetchingTemplate"));
            object synth = sessionType.GetProperty("Bootstrap").GetValue(client);
            object chunks = synth.GetType().GetField("_templateChunks", Hidden).GetValue(synth);
            byte[] expected = { 8, 13, 21, 34 };
            chunks.GetType().GetMethod("Begin", Hidden).Invoke(chunks, new object[] { expected.Length, 1 });

            var dispatch = sessionType.GetMethod("HandleMessage", Hidden);
            object Message(string name) => Activator.CreateInstance(plugin.GetType("SailwindCoop.Net." + name + "Msg", true));
            void Receive(string name, object packet) =>
                dispatch.Invoke(client, new[] { Enum.Parse(netType, name), packet, null });
            int forwarded = 0;
            var callback = sessionType.GetField("OnGameMessage");
            var parameters = callback.FieldType.GetMethod("Invoke").GetParameters().Select(p =>
                System.Linq.Expressions.Expression.Parameter(p.ParameterType, p.Name)).ToArray();
            var observer = System.Linq.Expressions.Expression.Invoke(
                System.Linq.Expressions.Expression.Constant(new Action(() => forwarded++)));
            callback.SetValue(client, System.Linq.Expressions.Expression.Lambda(callback.FieldType, observer, parameters).Compile());

            Receive("AvatarChange", Message("AvatarChange"));
            Assert(forwarded == 1, "control: real gameplay fallback reaches the observer");
            foreach (string phase in new[] { "FetchingTemplate", "WaitingCatchUp", "Playing" })
            {
                state.SetValue(client, Enum.Parse(state.PropertyType, phase));
                foreach (string name in new[] { "SaveSnapshotBegin", "SaveSnapshotChunk", "SaveSnapshotEnd", "ClientWorldLoaded", "PauseRequest" })
                    Receive(name, Message(name));
                Assert(forwarded == 1 && state.GetValue(client).ToString() == phase,
                    "no retired save or pause event, load or session change in " + phase + ", owner=" + owner);
            }
            state.SetValue(client, Enum.Parse(state.PropertyType, "FetchingTemplate"));
            object frame = Message("TemplateChunk");
            frame.GetType().GetField("ChunkIndex").SetValue(frame, 0);
            frame.GetType().GetField("Data").SetValue(frame, expected);
            Receive("TemplateChunk", frame);
            object[] answer = { null };
            Assert((bool)chunks.GetType().GetMethod("Finish", Hidden).Invoke(chunks, answer) &&
                ((byte[])answer[0]).SequenceEqual(expected) && forwarded == 1,
                "same live WorldServer ingress still assembles the requested bytes, owner=" + owner);
        }
    }

    private static void VerifyWaterSendObservation(Assembly plugin)
    {
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var session = plugin.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
        var context = plugin.GetType("SailwindCoop.Sync.CoopSessionContext", true);
        object client = Activator.CreateInstance(session, Activator.CreateInstance(context), null, null, null);
        var last = session.GetProperty("LastSentNativeWaterIntent", hidden);
        uint Sent() => (uint)last.PropertyType.GetField("Operation", hidden).GetValue(last.GetValue(client));
        uint operation = (uint)session.GetMethod("NextNativeWaterOperation", hidden).Invoke(client, null);
        Assert(operation != 0 && Sent() == 0, "Proposal failure after allocation cannot look like a send");
        var scope = Activator.CreateInstance(plugin.GetType("SailwindCoop.Net.NativeWaterProjection+Scope", true),
            hidden, null, new object[] { 1UL, 2u, 3u, 4u }, null);
        var intent = Activator.CreateInstance(last.PropertyType, hidden, null,
            new object[] { scope, 4u, operation, 17u, 10, 23u, 11 }, null);
        var pack = last.PropertyType.DeclaringType.GetMethod("Pack", BindingFlags.Static | BindingFlags.NonPublic,
            null, new[] { last.PropertyType }, null);
        session.GetMethod("Send").Invoke(client, new[] { pack.Invoke(null, new[] { intent }), LiteNetLib.DeliveryMethod.ReliableOrdered });
        Assert(Sent() == 0, "A disconnected client cannot report a sent water request");
        last.SetValue(client, intent);
        Assert(Sent() == operation, "The probe can read the operation of a recorded intent");
        session.GetMethod("ResetNativeWater", hidden).Invoke(client, null);
        Assert(Sent() == 0, "A later join cannot inherit the last water request");
    }

    private static void VerifyScopedSnapshotIngress(Assembly plugin)
    {
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var session = plugin.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
        var context = plugin.GetType("SailwindCoop.Sync.CoopSessionContext", true);
        var write = plugin.GetType("SailwindCoop.Net.Protocol", true).GetMethod("Write");
        foreach (bool owner in new[] { false, true })
        {
            object client = Activator.CreateInstance(session, Activator.CreateInstance(context), null, null, null);
            object Field(string name) => session.GetField(name, hidden).GetValue(client);
            session.GetProperty("IsLocalEmbeddedOwner", hidden).SetValue(client, owner);
            session.GetProperty("SupportsScopedAuthorityV1", hidden).SetValue(client, true);
            session.GetProperty("RequiresAtomicNativeWater", hidden).SetValue(client, true);
            var state = session.GetProperty("State");
            state.SetValue(client, Enum.Parse(state.PropertyType, "WaitingCatchUp"));
            var peer = (LiteNetLib.NetPeer)FormatterServices.GetUninitializedObject(typeof(LiteNetLib.NetPeer));
            session.GetField("_serverPeer", hidden).SetValue(client, peer);
            var attempt = Field("_joinAttempt");
            var at = attempt.GetType();
            at.GetField("_now", hidden).SetValue(attempt, new Func<double>(() => 0d));
            var ticket = at.GetMethod("Begin", hidden).Invoke(attempt, null);
            Assert((bool)at.GetMethod("TryRequestScene", hidden).Invoke(attempt, null) &&
                (bool)at.GetMethod("SceneLoaded", hidden).Invoke(attempt, new[] { ticket }),
                "control: real pending scoped catch-up");
            var listener = (LiteNetLib.INetEventListener)client;
            // Directly call the actual transport listener without starting a socket or Unity.
            var manager = new LiteNetLib.NetManager(listener) { AutoRecycle = true };
            var before = (System.Collections.IList)Field("_scopedBefore");
            var after = (System.Collections.IList)Field("_scopedAfter");
            LiteNetLib.NetPacketReader Receive(object msg)
            {
                var encoded = (LiteNetLib.Utils.NetDataWriter)write.Invoke(null, new[] { msg });
                var reader = (LiteNetLib.NetPacketReader)Activator.CreateInstance(typeof(LiteNetLib.NetPacketReader),
                    hidden, null, new object[] { manager, null }, null);
                reader.SetSource(encoded);
                listener.OnNetworkReceive(peer, reader, 0, LiteNetLib.DeliveryMethod.ReliableOrdered);
                return reader;
            }

            // A real authoritative baseline control that reaches the reliable-cut mailbox without Unity.
            object Value(string name, params object[] args) =>
                Activator.CreateInstance(plugin.GetType("SailwindCoop.Net." + name, true), hidden, null, args, null);
            object sample = Value("NativeWaterCommitWire+Detached", Value("NativeWaterProjection+Scope", 1UL, 2u, 3u, 4u),
                4u, 5u, Value("NativeWaterProjection+Endpoint", 6u, 10, 7u, 1f), false, null);
            var pack = sample.GetType().DeclaringType.GetMethod("Pack", BindingFlags.Static | BindingFlags.NonPublic,
                null, new[] { sample.GetType() }, null);
            var realFrame = Receive(pack.Invoke(null, new[] { sample }));
            int bytes = (int)Field("_scopedBufferedBytes");
            Assert(realFrame.EndOfData && before.Count == 1 && after.Count == 0 && bytes == realFrame.Position,
                "control: expected the current gameplay frame in the reliable cut; read=" + realFrame.Position + ", remaining=" + realFrame.AvailableBytes + ", queues=" + before.Count + "/" + after.Count + ", bytes=" + bytes);
            foreach (string name in new[] { "SaveSnapshotBegin", "SaveSnapshotChunk", "SaveSnapshotEnd", "ClientWorldLoaded", "PauseRequest" })
            {
                var old = Receive(Activator.CreateInstance(plugin.GetType("SailwindCoop.Net." + name + "Msg", true)));
                Assert(before.Count == 1 && after.Count == 0 && (int)Field("_scopedBufferedBytes") == bytes &&
                    old.Position == 1 && old.AvailableBytes > 0 && (bool)at.GetMethod("IsCurrent", hidden)
                        .Invoke(attempt, new[] { ticket }) && state.GetValue(client).ToString() == "WaitingCatchUp",
                    name + " must stop after the header, without modifying scoped catch-up or its mailbox; owner=" + owner);
            }
        }
    }

    private static void VerifyFastReconnectWiring()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var coop = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.CoopBehaviour");
            var transfer = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.SaveTransferSync");
            var coopNet = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Net.CoopNet");
            var peerSession = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Net.PeerSession");
            var shipyard = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ShipyardSync");
            var items = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ItemSync");
            var dicePatches = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.DiceSavePatches");
            var houseDoors = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.HouseDoorSync");

            var avatarSender = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.AvatarSnapshotSender");
            var shattered = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ShatteredSeasCompat");
            var originCatchUp = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.OriginCatchUp");
            var windTotem = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.WindTotemSync");
            var charts = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ChartSync");
            var sleep = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.SleepSync");
            var sleepPatches = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.SleepPatches");
            var anchor = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.AnchorSync");
            var bilge = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.BilgePumpSync");
            var forageSync = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ForageSync");
            var controls = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ControlsSync");
            var mooring = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.MooringSync");
            var interactions = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.InteractionSync");
            var gameMenuPause = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.GameMenuPause");
            var recoveryPatches = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.RecoveryPatches");
            var missions = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.MissionSync");
            var vittles = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.VittlesCompat");
            var clothesline = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ClotheslineCompat");
            var economyCompat = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.EconomyOverhaulCompat");
            var nandCompat = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.NandCommandCompat");
            var diceInput = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.DiceTableInput");
            var itemCatch = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ItemCatchSync");

            var removed = new[] { "HandleHostProceed", "TryFastResumePeer", "StreamSaveToClient",
                "StreamSaveToClientInner", "EnsureHostLiveSessionGuid", "SendFastResumeTo", "SendFastResumeRejectTo",
                "ReadHostSaveBytes", "StampLiveSessionToken", "TickSend", "SendSaveTo" };
            Assert(!coop.Methods.Concat(transfer.Methods).Any(m => removed.Contains(m.Name)),
                "no full-slot host-save stream, token producer, pause queue or outbound sender remains");
            var inert = new[] { "OnBegin", "OnChunk", "OnEnd" };
            Assert(inert.All(n => Method(transfer, n).Body.Instructions.All(i => i.OpCode == OpCodes.Ret || i.OpCode == OpCodes.Nop)) &&
                !plugin.MainModule.Types.SelectMany(AllMethods).Where(m => m.HasBody).SelectMany(m => m.Body.Instructions)
                    .Any(i => i.Operand is MethodReference called && called.DeclaringType.FullName == transfer.FullName &&
                        (inert.Contains(called.Name) || called.Name == ".ctor" && called.Parameters.Count != 0)),
                "the public Classic save ABI must be inert, and the shipped plugin must not register or call any of its packet handlers");
            Assert(Calls(Method(coop, "ReloadGameScenes"), "NotifyWorldChanging") &&
                Calls(Method(coop, "TeardownSession"), "NotifyWorldChanging") &&
                AllMethods(dicePatches).Any(m => m.HasBody && Calls(m, "NotifyWorldChanging")),
                "World load, new game, ReloadGameScenes, and TeardownSession must discard any previously persisted host marker");

            var execFallback = Method(coop, "ExecuteFastReconnectFallback");
            Assert(Calls(Method(coop, "HandleDedicatedJoinFinished"), "HandleFastReconnectFallbackRequired") &&
                Calls(Method(coop, "CanFastReconnectTo"), "CanAttemptFastReconnect") &&
                Method(coop, "CanFastReconnectTo").Body.Instructions.Any(i => i.OpCode == OpCodes.Ldc_R8 && i.Operand is double d && double.IsPositiveInfinity(d)),
                "WorldServer reload-required must actuate the regular reconnect fallback and refuse an unset offline clock");
            Assert(Calls(execFallback, "TeardownSession") && Calls(execFallback, "BeginWorldJoin") &&
                Calls(Method(coop, "BeginWorldJoin"), "LeaveWorld"),
                "ExecuteFastReconnectFallback must tear down socket and enter BeginWorldJoin -> LeaveWorld");
            Assert(Method(coop, "TeardownSession").Body.Instructions.Any(i => i.OpCode == OpCodes.Stfld &&
                i.Operand is FieldReference f && f.Name == "_clientCoopWorldLoaded"),
                "TeardownSession must clear _clientCoopWorldLoaded");
            Assert(Calls(Method(coop, "RequestWorldJoin"), "CanFastReconnectTo") &&
                Calls(Method(coop, "StartReconnectAttempt"), "CanFastReconnectTo"),
                "Both manual RequestWorldJoin and StartReconnectAttempt must gate on CanFastReconnectTo");

            // The retained transport's validator still reads its provider and stores its result.
            // Production does not install a Classic token provider when resuming a WorldServer.
            Assert(peerSession.Fields.Any(f => f.Name == "ClientWorldId"),
                "PeerSession missing ClientWorldId field");
            var validateHello = Method(coopNet, "ValidateHello");
            var handleHello = Method(coopNet, "HandleHello");
            Assert(Calls(validateHello, "Invoke") &&
                validateHello.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "WorldIdProvider"),
                "CoopNet.ValidateHello lost WorldIdProvider check");
            Assert(handleHello.Body.Instructions.Any(i => i.OpCode == OpCodes.Stfld && i.Operand is FieldReference f && f.Name == "ClientWorldId"),
                "CoopNet.HandleHello must store PeerSession.ClientWorldId");
            var tokenWriters = plugin.MainModule.Types.SelectMany(AllMethods).Where(m => m.HasBody &&
                m.Body.Instructions.Any(i => i.OpCode == OpCodes.Stfld && i.Operand is FieldReference f &&
                    f.DeclaringType.FullName == coopNet.FullName && f.Name == "WorldIdProvider")).ToArray();
            Assert(tokenWriters.Length != 0 && tokenWriters.All(m => m.DeclaringType == coopNet && m.IsConstructor),
                "only the retained transport's own initializer can install the Classic WorldIdProvider, not any gameplay or resume route");

            // State, interaction & world-baseline reconciliation wiring.
            Assert(Calls(Method(coop, "HandleDedicatedInPlaceReconnectCompleted"), "get_WorldEpoch") &&
                Calls(Method(coop, "HandleDedicatedInPlaceReconnectCompleted"), "get_TemplateSha256"),
                "only the accepted WorldServer session supplies the world and template identity for an in-place rejoin");

            var sessionGateway = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.SessionGateway");
            var send = Method(sessionGateway, "Send");
            Assert(sessionGateway.Methods.All(m => m.Parameters.All(p => p.ParameterType.Name != "CoopNet") &&
                (!m.HasBody || !m.Body.Instructions.Any(i => i.Operand is MethodReference call &&
                    (call.DeclaringType.Name == "CoopNet" || call.DeclaringType.Name == "NetPeer" && call.Name == "Send")))),
                "WorldServer gateway must never route through CoopNet or send directly to a peer");
            Assert(Calls(Method(sessionGateway, "IsAwaitingWorldSync"), "get_ClientAwaitingWorldSync") &&
                Calls(Method(sessionGateway, "IsGameplayConnected"), "IsAwaitingWorldSync") &&
                Calls(Method(sessionGateway, "IsBubbleMember"), "get_HasBubbleAssignment") &&
                Calls(Method(sessionGateway, "DrivesRemoteBoat"), "get_HasBubbleAssignment") &&
                Calls(Method(sessionGateway, "CanReceiveModState"), "get_IsDedicatedCatchingUp") &&
                Calls(send, "IsGameplayConnected") &&
                Calls(Method(sessionGateway, "IsGameplayConnected"), "get_IsDedicatedPlaying") &&
                Calls(Method(sessionGateway, "IsGameplayConnected"), "get_IsConnected") && send.Body.Instructions.Any(i => i.Operand is MethodReference target &&
                    target.DeclaringType.Name == "DedicatedClientSession" && target.Name == "Send") &&
                Calls(Method(sessionGateway, "RelayBubble"), "BlockHandoverItemMessage") &&
                Calls(Method(sessionGateway, "RelayBubble"), "get_CurrentEnvelopeSenderNetId"),
                "Gameplay sends need Playing, assigned authority and relay handover protection");

            Assert(Calls(Method(coop, "get_PlayingCoop"), "get_ClientAwaitingWorldSync") &&
                Calls(Method(coop, "Update"), "get_ClientAwaitingWorldSync") &&
                Calls(Method(coop, "FixedUpdate"), "get_ClientAwaitingWorldSync") &&
                Calls(Method(coop, "OnGameMessage"), "get_ClientAwaitingWorldSync") &&
                Calls(Method(avatarSender, "LateUpdate"), "get_ClientAwaitingWorldSync") &&
                GatesAwaitingWorldSync(Method(items, "get_IsClientSession")) &&
                items.Methods.Where(m => m.Name == "RefreshItems" && m.HasBody).Any(m => Calls(m, "get_ClientAwaitingWorldSync")),
                "ClientAwaitingWorldSync must gate pre-resume gameplay sync across runtime and ItemSync");
            var request = Method(items, "OnItemRequest");
            Assert(CalledBefore(request, "IsBubbleLeader", "ApplyAcceptedItemRequest") &&
                CalledBefore(request, "SenderNetId", "ApplyAcceptedItemRequest") &&
                CalledBefore(request, "LocalNetId", "ApplyAcceptedItemRequest"),
                "a request is applied after the leader check and after its sender is read");
            Assert(Method(coop, "CancelReconnect").Body.Instructions.Any(i =>
                i.Operand is FieldReference f && f.Name == "_fastReconnectFallbackPending"),
                "CancelReconnect must handle pending fast-reconnect fallback");

            var clearItems = Method(items, "Clear");
            var recordShared = Method(items, "RecordHostSharedId");
            Assert(Calls(clearItems, "PreserveHostIdsForOfflineRejoin") && !Calls(clearItems, "get_Role") &&
                recordShared.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "_hostIds") &&
                recordShared.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "_lastKnownSharedIds"),
                "ItemSync.Clear and RecordHostSharedId must preserve runtime shared IDs unconditionally across Net.Stop");

            var prepRejoin = Method(items, "PrepareInPlaceRejoin");
            var releaseHands = Method(items, "ReleaseClientHandsAndControlsForRejoin");
            var reassignBelt = Method(items, "ReassignBeltIdsAndReconcileShared");
            Assert(Calls(prepRejoin, "PreserveHostIdsForOfflineRejoin") &&
                Calls(prepRejoin, "ReleaseClientHandsAndControlsForRejoin") &&
                Calls(prepRejoin, "ReassignBeltIdsAndReconcileShared") &&
                Calls(releaseHands, "FindObjectsOfType") &&
                AllMethods(items).Any(m => m.HasBody && Calls(m, "UnStickyClick") && Calls(m, "Unclick") && Calls(m, "OnUnactivate")) &&
                (Calls(reassignBelt, "Broadcast") || Calls(reassignBelt, "Send")),
                "PrepareInPlaceRejoin must preserve host IDs, release held items/controls, and reassign/reconcile belt items");
            Assert(Method(items, "SendManifest").Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "_tombstones"),
                "ItemSync.SendManifest must replay host _tombstones");
            Assert(Calls(Method(items, "ReleaseUnsharedCollision"), "CollectPersonalBeltIds"),
                "ItemSync.ReleaseUnsharedCollision must exclude personal belt IDs");
            var onGameMessage = Method(coop, "OnGameMessage");
            var client = plugin.MainModule.Types.Single(t => t.Name == "DedicatedClientSession");
            Assert(!Calls(onGameMessage, "ResendBoatState") &&
                Calls(client.Methods.Single(m => m.Name == "NotifyWorldSceneLoaded" && m.Parameters.Count == 1), "TryCompleteCatchUp") &&
                Calls(Method(client, "TryCompleteCatchUp"), "TryApplyScopedJoin"),
                "only WorldServer's scene/catch-up barrier may make the guest ready, not a Classic load ACK");
            Assert(Calls(Method(items, "SetSaveBaseline"), "Add") &&
                Method(items, "SetSaveBaseline").Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "_lastLoadedSaveIdentity"),
                "ItemSync.SetSaveBaseline must persist _lastLoadedSaveIdentity across disconnects");
            Assert(Calls(Method(coop, "ReloadGameScenes"), "ResetLoadedWorldBaseline") &&
                !Calls(Method(coop, "StartHostSession"), "ResetLoadedWorldBaseline"),
                "scene reload must reset the baseline; refused hosting must not touch the loaded world");

            // Pre-resume host/client gameplay isolation & Shattered Seas local-only boat tolerance.
            Assert(Calls(onGameMessage, "IsCurrentDedicatedDispatch") && !Calls(onGameMessage, "CanPeerExchangeItems") &&
                !Calls(onGameMessage, "get_Net"),
                "only the current WorldServer peer, never a retained Classic roster, may authorize a game callback");
            Assert(coopNet.Fields.Any(f => f.Name == "SuppressClientGameplaySend") &&
                Calls(Method(coopNet, "Broadcast"), "ClientGameplaySendSuppressed") &&
                Calls(Method(coopNet, "SendMod"), "ClientGameplaySendSuppressed") &&
                Calls(Method(coopNet, "SendUnreliableFiltered"), "ClientGameplaySendSuppressed"),
                "the explicit legacy compatibility carrier retains its optional suppression hook");
            var liveClient = plugin.MainModule.GetType("SailwindCoop.Runtime.DedicatedClientSession");
            var outboundGate = Method(liveClient, "CanSendScopedMessage");
            Assert(new[] { "Send", "SendWalletTransfer", "SendMarketEnvelope" }.All(name =>
                    Calls(Method(liveClient, name), "CanSendScopedMessage")) &&
                Calls(outboundGate, "AllowedBeforeLive") &&
                Calls(outboundGate, "get_HasPublishedWorldSession") &&
                new[] { "_joinCommitted", "_scopedLiveReceived", "_projectingScopedJoin" }.All(name =>
                    Method(liveClient, "get_HasPublishedWorldSession").Body.Instructions.Any(
                    i => i.Operand is FieldReference f && f.Name == name)) &&
                !Method(coop, "Awake").Body.Instructions.Any(i =>
                    i.Operand is FieldReference f && f.Name == "SuppressClientGameplaySend"),
                "the actual Dedicated transport must fence gameplay sends until the verified live grant, not depend on Classic");
            Assert(Calls(Method(items, "NotifyPickup"), "get_IsConnectedSession") &&
                Calls(Method(items, "NotifyDrop"), "get_IsConnectedSession") &&
                Calls(Method(items, "OnLocalInventory"), "get_IsConnectedSession") &&
                Calls(Method(items, "ForwardUnseal"), "get_IsClientSession") &&
                Calls(Method(items, "NotifyClientAuthored"), "get_IsClientSession") &&
                Calls(Method(items, "get_IsSessionActive"), "get_IsConnectedSession") &&
                Calls(Method(originCatchUp, "IsClient"), "get_PlayingCoop"),
                "ItemSync Harmony hooks and OriginCatchUp must gate client execution on IsClientSession / PlayingCoop");
            Assert(Calls(Method(shattered, "Apply"), "Patch") &&
                Calls(Method(shattered, "LoadBundle"), "TryGetValue") &&
                Calls(Method(shattered, "LoadBundle"), "LoadFromFile"),
                "Shattered Seas still installs bundle reuse and falls back to native load for an uncached path");
            Assert(Calls(Method(items, "ForwardUnseal"), "get_HasWorldServerItemContext") &&
                Calls(Method(items, "ForwardUnseal"), "get_IsClientSession"),
                "ForwardUnseal must allow vanilla only outside a server world and hold unseals while awaiting world sync");
            Assert(Calls(Method(items, "DestroyClientEntry"), "DetachFromContainersBeforeDestroy") &&
                Calls(Method(items, "DetachFromContainersBeforeDestroy"), "RefreshCrateWindow") &&
                Calls(Method(items, "ApplyScalarState"), "HideInventory"),
                "DestroyClientEntry must detach items from CrateInventory/CargoCarrier and ApplyScalarState must refresh resealed crates");
            Assert(Calls(Method(windTotem, "RemoteOrb"), "get_IsConnectedSession") &&
                Calls(Method(windTotem, "NotifyOrb"), "get_IsConnectedSession") &&
                GatesAwaitingWorldSync(Method(windTotem, "get_IsConnectedSession")) &&
                Calls(Method(charts, "Prepare"), "get_IsConnectedSession") &&
                Calls(Method(charts, "NotifyChanged"), "get_IsConnectedSession") &&
                GatesAwaitingWorldSync(Method(charts, "get_IsConnectedSession")),
                "WindTotemSync/OrbCarrySync and ChartSync must gate pre-resume hooks on !ClientAwaitingWorldSync");
            var detach = Method(items, "DetachFromContainersBeforeDestroy");
            var releaseHeld = Method(items, "ReleaseHeldFromPointer");
            Assert(Calls(detach, "HideUI") &&
                Calls(detach, "HideInventory") &&
                Calls(detach, "SetParent") &&
                Calls(detach, "ChangePage") &&
                Calls(detach, "ReleaseHeldFromPointer") &&
                CalledBefore(releaseHeld, "OnDrop", "DropItem"),
                "DetachFromContainersBeforeDestroy must clean up containers/UIs and call OnDrop before DropItem");
            Assert(Calls(Method(coop, "HandleDedicatedInPlaceReconnectCompleted"), "EndSoloSleepForRejoin") &&
                GatesAwaitingWorldSync(Method(sleep, "get_Connected")) &&
                Calls(Method(sleepPatches, "PreWakeUp"), "get_OwnsSleep"),
                "SleepSync and SleepPatches must allow vanilla solo wake-up and clean solo sleep on fast resume");
            Assert(GatesAwaitingWorldSync(Method(anchor, "get_Connected")) &&
                GatesAwaitingWorldSync(Method(bilge, "get_Ready")) &&
                GatesAwaitingWorldSync(Method(houseDoors, "get_Connected")) &&
                GatesAwaitingWorldSync(Method(forageSync, "get_Active")) &&
                GatesAwaitingWorldSync(Method(controls, "NotifyWheelInput")) &&
                GatesAwaitingWorldSync(Method(controls, "NotifyLocalWinchChanged")) &&
                GatesAwaitingWorldSync(Method(mooring, "NotifyLocal")) &&
                GatesAwaitingWorldSync(Method(interactions, "NotifyLocalInteract")) &&
                Calls(Method(windTotem, "Clear"), "ResetWindInputStream") &&
                Calls(Method(windTotem, "ResetWindInputStream"), "Reset"),
                "Gameplay Harmony hooks must stay gated during ClientAwaitingWorldSync and WindTotemSync.Clear must reset stream");
            var escapeSession = Method(gameMenuPause, "get_InSession");
            var awaitingWorld = Method(coop, "get_ClientAwaitingWorldSync");
            Assert(Calls(escapeSession, "get_IsDedicatedActive") && !Calls(escapeSession, "get_Net") &&
                !Calls(escapeSession, "get_ClientAwaitingWorldSync") && !Calls(awaitingWorld, "get_Net") &&
                Calls(Method(coop, "HandleDedicatedInPlaceReconnectCompleted"), "HandOffToSession"),
                "Escape reserves the clock throughout the current WorldServer join and hands it off on resume, without consulting Classic");
            Assert(Method(sleep, "EndSoloSleepForRejoin").Body.Instructions.Count(i =>
                i.Operand is MethodReference m && m.Name == "StopAllCoroutines") >= 2,
                "EndSoloSleepForRejoin must stop Sleep.WakeUp's slow Blackout coroutine after waking");
            Assert(Calls(detach, "DisconnectHangable") &&
                Calls(detach, "RemoveJoint") &&
                Calls(detach, "TakeOutOfCooker"),
                "DetachFromContainersBeforeDestroy must disconnect HangableItem / ShipItemLampHook joints and StoveCookTrigger occupants");
            Assert(Calls(Method(recoveryPatches, "get_Client"), "get_IsDedicatedPlaying") &&
                GatesAwaitingWorldSync(Method(missions, "get_IsConnectedClient")) &&
                GatesAwaitingWorldSync(Method(interactions, "ShouldBlockLocally")) &&
                GatesAwaitingWorldSync(Method(vittles, "get_Guest")) &&
                GatesAwaitingWorldSync(Method(clothesline, "get_Guest")) &&
                GatesAwaitingWorldSync(Method(economyCompat, "get_IsClient")) &&
                GatesAwaitingWorldSync(Method(nandCompat, "BeforeSharedCommand")),
                "Remaining recovery, mission, interaction, and mod-compat client guards must check !ClientAwaitingWorldSync");
            var endSoloSleep = Method(sleep, "EndSoloSleepForRejoin");
            Assert(endSoloSleep.Body.Instructions.Count(i =>
                i.Operand is MethodReference m && m.Name == "StopAllCoroutines") >= 3 &&
                endSoloSleep.Body.Instructions.Any(i => i.Operand is FieldReference f &&
                    f.DeclaringType.Name == "Blackout" && f.Name == "currentAlpha"),
                "EndSoloSleepForRejoin must clear lingering WakeUp fade coroutines even when sleep flags already cleared");
            Assert(Calls(Method(coop, "EmoteWheelAllowed"), "get_PlayingCoop") &&
                diceInput.Methods.Where(m => m.Name == "Handle" && m.HasBody).Any(m => Calls(m, "get_PlayingCoop") && Calls(m, "Clear")) &&
                itemCatch.Methods.Where(m => m.Name == "CanCatchNow" && m.HasBody).Any(m => Calls(m, "get_PlayingCoop")),
                "EmoteWheelAllowed, DiceTableInput.Handle, and ItemCatchSync.CanCatchNow must gate on PlayingCoop");

            var coopStatus = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.CoopStatus");
            var furst = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.FurstMateCompat");
            var modSyncType = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ModSync");
            var savePatches = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.SavePatches");
            var shipSync = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ShipyardSync");
            var paintings = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.CustomPaintingsCompat");
            var coopStatusInSession = Method(coopStatus, "get_InSession");
            var coopStatusIsCaptain = Method(coopStatus, "get_IsCaptain");
            Assert(coopStatus.IsPublic && coopStatusInSession.IsPublic && coopStatusInSession.IsStatic &&
                coopStatusIsCaptain.IsPublic && coopStatusIsCaptain.IsStatic &&
                coopStatusInSession.ReturnType.MetadataType == MetadataType.Boolean &&
                coopStatusIsCaptain.ReturnType.MetadataType == MetadataType.Boolean &&
                Calls(coopStatusInSession, "get_IsActive") && Calls(coopStatusInSession, "get_State") &&
                !Calls(coopStatusInSession, "get_Net") && !Calls(coopStatusIsCaptain, "get_Net") &&
                Calls(coopStatusIsCaptain, "get_IsDedicatedPlaying") &&
                Calls(coopStatusIsCaptain, "IsHostOrBubbleLeader"),
                "CoopStatus keeps its public boolean reflection contract on the live WorldServer session");
            Assert(Calls(Method(furst, "get_Guest"), "get_PlayingCoop") &&
                Calls(Method(furst, "GuestSkipPrefix"), "get_GuestWorld") &&
                Calls(Method(furst, "get_GuestWorld"), "get_IsDedicatedCatchingUp") &&
                Calls(Method(furst, "get_GuestWorld"), "HasRemoteModFeature") &&
                !Calls(Method(furst, "get_GuestWorld"), "get_LoadingHostWorld"),
                "Pet guest hooks remain gated by a negotiated WorldServer scope, without suppressing a standalone save load");
            Assert(Calls(Method(modSyncType, "get_VerifiedIdenticalMods"), "AreModListsIdentical"),
                "ModSync.VerifiedIdenticalMods must use ModCatalog.AreModListsIdentical");
            var preSaveInst = Method(savePatches, "PreSaveGame").Body.Instructions.ToList();
            int guestConnIdx = preSaveInst.FindIndex(i => i.Operand is MethodReference m && m.Name == "GuestConnected");
            int playingIdx = preSaveInst.FindIndex(i => i.Operand is FieldReference f && f.DeclaringType.Name == "GameState" && f.Name == "playing");
            int saveProfileIdx = preSaveInst.FindIndex(i => i.Operand is MethodReference m && m.Name == "SaveFromGame");
            Assert(guestConnIdx >= 0 && playingIdx > guestConnIdx && saveProfileIdx < 0 &&
                Calls(Method(savePatches, "GuestConnected"), "get_CurrentMainMenuExitMode"),
                "a native save in a retained or unpromoted guest copy never writes the local profile");
            var updateInst = Method(coop, "Update").Body.Instructions.ToList();
            int awaitingIdx = updateInst.FindIndex(i => i.Operand is MethodReference m && m.Name == "get_ClientAwaitingWorldSync");
            int timeScaleIdx = awaitingIdx >= 0
                ? updateInst.FindIndex(awaitingIdx + 1, i => i.Operand is MethodReference m && m.Name == "get_timeScale")
                : -1;
            int preSyncAllowIdx = awaitingIdx >= 0 && timeScaleIdx > awaitingIdx
                ? updateInst.FindIndex(awaitingIdx + 1, timeScaleIdx - awaitingIdx - 1,
                    i => i.Operand is MethodReference m && m.Name == "AllowVoiceKeybinds")
                : -1;
            int preSyncPreviewIdx = preSyncAllowIdx >= 0
                ? updateInst.FindIndex(preSyncAllowIdx + 1, timeScaleIdx - preSyncAllowIdx - 1,
                    i => i.Operand is MethodReference m && m.Name == "TickIdlePreview")
                : -1;
            Assert(updateInst.Count(i => i.Operand is MethodReference m && m.Name == "TickIdlePreview") >= 3 &&
                preSyncPreviewIdx > preSyncAllowIdx,
                "CoopBehaviour.Update pre-sync ClientAwaitingWorldSync branch must call Voice.TickIdlePreview(AllowVoiceKeybinds())");

            Assert(Calls(Method(paintings, "get_CanReceive"), "get_Active") &&
                Calls(Method(paintings, "OnState"), "get_CanReceive") &&
                Calls(Method(paintings, "OnImageRequest"), "get_CanReceive") &&
                Calls(Method(paintings, "OnImageChunk"), "get_CanReceive"),
                "CustomPaintingsCompat must accept paintings only from a WorldServer session with the negotiated feature");

            var paintingSendSites = new[] { Method(paintings, "TickTransfers"), Method(paintings, "RequestImage") };
            Assert(paintingSendSites.All(m =>
                    Calls(m, "SendMod") && !m.Body.Instructions.Any(i => i.Operand is MethodReference r && r.DeclaringType.Name == "PeerExt")),
                "CustomPaintingsCompat transfers and requests must go through the negotiated session, never straight to a peer");

            var dedicated = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.DedicatedClientSession");
            var cloneMgr = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.DynamicBoatCloneManager");
            var needsFps = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.NeedsFrameRatePatches");
            var handleMsg = Method(dedicated, "HandleMessage");
            var handleHelloAck = Method(dedicated, "HandleHelloExtAck");
            var handleBootstrapEnd = Method(dedicated, "HandleJoinBootstrapEnd");
            Assert(dedicated.Methods.Any(m => m.Name == "ArmInPlaceReconnect") &&
                dedicated.Methods.Any(m => m.Name == "get_InPlaceReconnectMode") &&
                Calls(handleMsg, "HandleHelloExtAck") &&
                Calls(handleMsg, "HandleJoinBootstrapEnd") &&
                Calls(handleBootstrapEnd, "ReconcileClonesInPlace") &&
                Calls(handleHelloAck, "DedicatedTemplateMatches") &&
                Calls(handleBootstrapEnd, "IsOfflineWindowOpen"),
                "DedicatedClientSession missing in-place fast reconnect wiring or ReconcileClonesInPlace");
            Assert(cloneMgr.Methods.Any(m => m.Name == "PruneClonesNotInManifests") &&
                Calls(Method(cloneMgr, "ReconcileClonesInPlace"), "PruneClonesNotInManifests"),
                "DynamicBoatCloneManager missing PruneClonesNotInManifests / ReconcileClonesInPlace");
            Assert(Calls(Method(cloneMgr, "CaptureAllVanillaStockRigsIfNeeded"), "EnsurePrototypeCaptured") &&
                Calls(Method(cloneMgr, "EnsureClone"), "CloneFromPrototype") &&
                Calls(Method(savePatches, "PreLoadGame"), "OnBeforeLoadGame"),
                "DynamicBoatCloneManager must capture pristine prototypes before LoadGame and clone from them");
            Assert(Calls(Method(coop, "StartDedicatedClientSessionCore"), "ArmInPlaceReconnect") &&
                Calls(Method(coop, "PrepareToLeaveWorld"), "RestoreDedicatedSlotState") &&
                coop.Methods.Any(m => m.Name == "HandleDedicatedInPlaceReconnectCompleted"),
                "CoopBehaviour missing Dedicated fast-reconnect arming/completion/slot-restore wiring");
            Assert(Calls(Method(needsFps, "FoodDebtStep"), "NeedsDeltaTime"),
                "NeedsFrameRatePatches.FoodDebtStep must check SleepSync.NeedsDeltaTime() to prevent AFK starvation");
            var detached = Method(coop, "get_DetachedFromDedicatedWorld");
            Assert(Calls(Method(needsFps, "NeedsTickAllowed"), "get_DetachedFromDedicatedWorld") &&
                Calls(detached, "get_IsDedicatedWorldContext") &&
                Calls(detached, "get_IsDedicatedPlaying") &&
                detached.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "_loadedDedicatedWorldCopy"),
                "NeedsFrameRatePatches.NeedsTickAllowed must freeze needs in a detached dedicated world copy");
            var debugPanel = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.DebugPanel");
            var hostGate = Method(debugPanel, "HostGateFail");
            var itemSyncType = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ItemSync");
            var notifyDebugSpawn = Method(itemSyncType, "NotifyLocalDebugSpawn");
            Assert(Calls(Method(debugPanel, "SpawnItem"), "HostGateFail") &&
                Calls(Method(debugPanel, "SpawnItem"), "NotifyLocalDebugSpawn") &&
                Calls(hostGate, "get_CanUseDebugTools") &&
                Calls(hostGate, "get_IsDedicatedPlaying") &&
                Calls(notifyDebugSpawn, "get_IsDedicatedPlaying") &&
                Calls(notifyDebugSpawn, "IsBubbleLeader") &&
                Calls(notifyDebugSpawn, "Add"),
                "DebugPanel.SpawnItem must allow dedicated admins regardless of bubble leader and notify ItemSync");
            Assert(Calls(Method(debugPanel, "AdvanceTime"), "SendAdminDebug") &&
                Calls(Method(debugPanel, "ForceStorm"), "SendAdminDebug") &&
                Calls(Method(debugPanel, "TeleportNearestPort"), "RequestAdminTeleport") &&
                Calls(Method(debugPanel, "TeleportToIsland"), "RequestAdminTeleport") &&
                Calls(Method(debugPanel, "TeleportPlayerToPort"), "RequestAdminTeleport") &&
                Calls(Method(debugPanel, "RequestAdminTeleport"), "SendAdminDebug") &&
                Calls(Method(coop, "HandleVesselLifecycleState"), "CompleteAdminTeleport") &&
                Calls(Method(debugPanel, "SendAdminDebug"), "TrySendDedicatedAdminCommand") &&
                Calls(Method(dedicated, "HandleWorldAdminReply"), "ForceStormAtRealPosition"),
                "DebugPanel world admin operations must run through the dedicated server admin channel");

            // Cycle 1 Unity client hardening invariants.
            var gameMenuUi = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.GameMenuUI");
            var envSync = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.EnvironmentSync");
            Assert(Calls(Method(coop, "get_ClientAwaitingWorldSync"), "get_IsDedicatedActive") &&
                Calls(Method(coop, "get_ClientAwaitingWorldSync"), "get_IsDedicatedPlaying"),
                "ClientAwaitingWorldSync must freeze sync steps while Dedicated session is active and not yet Playing");
            Assert(Calls(handleBootstrapEnd, "ReconcileVanillaVesselsInPlace") &&
                Calls(handleBootstrapEnd, "ApplyBootstrapPlayerInPlace") &&
                Calls(handleBootstrapEnd, "ReconcileDedicatedBootstrapItemsInPlace"),
                "DedicatedClientSession.HandleJoinBootstrapEnd must reconcile vanilla vessels, player needs/wallet/reputation, and items on in-place reconnect");
            Assert(Calls(Method(cloneMgr, "DestroyCloneEntry"), "EvacuateAndDisembarkVessel") &&
                Calls(Method(recoveryPatches, "ForceDisembarkAndPlacePlayer"), "EvacuateAndDisembarkVessel"),
                "Clone destroy and recovery disembark must use shared EvacuateAndDisembarkVessel");
            Assert(Calls(Method(gameMenuUi, "Hosting"), "get_ViewIsBubbleHosting") &&
                Calls(Method(gameMenuUi, "Hosting"), "BuildCrewSubPage"),
                "GameMenuUI.Hosting must expose Crew & Fleet sub-page when ViewIsBubbleHosting is active");
            Assert(Calls(Method(envSync, "OnWorldClockState"), "InvokeSunNewDayHandlers") &&
                Method(envSync, "OnWorldClockState").Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "_lastWorldClockLogicMs"),
                "EnvironmentSync.OnWorldClockState must track _lastWorldClockLogicMs and invoke Sun.OnNewDay handlers");
            Assert(Calls(Method(sleep, "UpdateLocalInputActivity"), "HasActivePointerControl"),
                "SleepSync.UpdateLocalInputActivity must detect active held GoPointer controls to avoid false AFK");

            // Cycle 2 Unity client hardening invariants.
            var itemSync = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ItemSync");
            var envPatches = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.MooringCarryPatches");
            var anchorPatches = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.AnchorPatches");
            var refitPatches = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ShipyardRefitPatches");
            var farBoats = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.FarBoatRenderer");

            var tryCompleteCatchUp = Method(dedicated, "TryCompleteCatchUp");
            var applyCatchUp = Method(dedicated, "ApplyCatchUpProjection");
            Assert(Calls(tryCompleteCatchUp, "ApplyCatchUpProjection") &&
                !Calls(applyCatchUp, "FlushDeferredDedicatedBeltConsumes") &&
                Calls(tryCompleteCatchUp, "FlushDeferredDedicatedBeltConsumes") &&
                Calls(Method(itemSync, "ReconcileDedicatedBootstrapItemsInPlace"), "SpawnClientItem") &&
                Calls(Method(itemSync, "ReconcileDedicatedBootstrapItemsInPlace"), "BindClientSpawn") &&
                Calls(Method(itemSync, "PrepareInPlaceRejoin"), "SendReadyPing"),
                "Dedicated item in-place reconnect must spawn/update server items and flush deferred belt consumes after Playing");
            Assert(Calls(Method(itemSync, "PrepareInPlaceRejoin"), "get_IsDedicatedActive") &&
                Calls(Method(itemSync, "GetTrackedRevision"), "get_Version"),
                "PrepareInPlaceRejoin must gate SendReadyPing on !IsDedicatedActive and GetTrackedRevision must consider Gate.Version");
            bool EvacuatesWithDropFlag(string wrapper, bool expectDrop)
            {
                var instructions = Method(cloneMgr, wrapper).Body.Instructions.ToList();
                int call = instructions.FindIndex(i => i.Operand is MethodReference m && m.Name == "EvacuateVesselCore");
                return call > 0 && instructions[call - 1].OpCode.Code == (expectDrop ? Code.Ldc_I4_1 : Code.Ldc_I4_0);
            }
            Assert(Calls(Method(cloneMgr, "EnsureVesselFromManifest"), "ApplyVesselAppearanceAndDamage") &&
                Calls(Method(cloneMgr, "ReconcileVanillaVesselsInPlace"), "ApplyVesselAppearanceAndDamage") &&
                Calls(Method(cloneMgr, "ReconcileVanillaVesselsInPlace"), "UnownAndResetVanillaVessel") &&
                EvacuatesWithDropFlag("EvacuateAndDisembarkVessel", expectDrop: true) &&
                EvacuatesWithDropFlag("ProjectNativeRescueShore", expectDrop: false) &&
                Calls(Method(cloneMgr, "EvacuateVesselCore"), "DropHeldItemsForVessel") &&
                Calls(Method(cloneMgr, "EvacuateVesselCore"), "StandUp"),
                "Legacy evacuation still drops held items; only confirmed native shore recovery retains them. Both share safe disembark and StandUp.");
            var onClock = Method(envSync, "OnWorldClockState");
            int setGlobalIdx = -1;
            int newDayIdx = -1;
            for (int idx = 0; idx < onClock.Body.Instructions.Count; idx++)
            {
                var instr = onClock.Body.Instructions[idx];
                if (setGlobalIdx < 0 && instr.OpCode.Code == Code.Stfld &&
                    instr.Operand is FieldReference gf && gf.Name == "globalTime")
                    setGlobalIdx = idx;
                if (instr.Operand is MethodReference mr && mr.Name == "NewDaySheets")
                    newDayIdx = idx;
            }
            Assert(setGlobalIdx >= 0 && newDayIdx > setGlobalIdx,
                "EnvironmentSync.OnWorldClockState must update Sun.sun.globalTime before firing DayLogs.NewDaySheets");
            Assert(Calls(Method(envPatches, "PrePickup"), "Prefix") &&
                Calls(Method(envPatches, "PreDockItemClick"), "Prefix") &&
                Calls(Method(envPatches, "PreAdjusterAltActivate"), "Prefix") &&
                Calls(Method(anchorPatches, "PrePickup"), "Prefix") &&
                Calls(Method(refitPatches, "PreAdmit"), "Run"),
                "DedicatedBoatAccess Harmony prefixes must execute inside PatchGuard");
            Assert(Calls(Method(farBoats, "Remove"), "Remove") &&
                Method(farBoats, "Remove").Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "_nextCloneInstantiateRetry"),
                "FarBoatRenderer.Remove must clear _nextCloneInstantiateRetry");

            // Cycle 3 clean-room hardening invariants.
            var bubbleCtrl = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.BubbleClientController");
            var synth = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ClientBootstrapSynthesizer");
            var dispatch = coop;
            Assert(Calls(Method(cloneMgr, "EnsureVesselFromManifest"), "Set") &&
                Calls(Method(cloneMgr, "MarkBootstrapApplied"), "Set") &&
                Calls(Method(cloneMgr, "ApplyManifestToVanillaVesselIfLoaded"), "ApplyVesselAppearanceAndDamage") &&
                Calls(Method(bubbleCtrl, "RegisterBootstrapVessels"), "Set") &&
                Calls(Method(bubbleCtrl, "RegisterPrewarmVessels"), "ApplyManifestToVanillaVesselIfLoaded") &&
                Calls(Method(bubbleCtrl, "RegisterPurchasedVessel"), "ApplyManifestToVanillaVesselIfLoaded") &&
                Calls(Method(dispatch, "HandleVesselLifecycleState"), "Set"),
                "Vessel Generation tracking must synchronize BoatGenerationBook.Session on bootstrap, prewarm, cold join, clone reconnect, and vanilla recovery");
            Assert(synth.Methods.Any(m => m.Name == "OnJoinBootstrapEnd" && Calls(m, "SeedBootstrapItemRevisions")) &&
                Calls(Method(bubbleCtrl, "ProcessPendingColdWakeups"), "ReconcileColdWakeupDeckItems") &&
                Calls(Method(itemSync, "OnBubbleAuthorityChanged"), "GetTrackedRevision"),
                "Cold join and cold wake-up must seed bootstrap item revisions and reconcile cached/live DeckItems");
            var reefControls = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ControlsSync");
            Assert(Calls(applyCatchUp, "ApplyBootstrapSailState") &&
                Calls(Method(cloneMgr, "EnsureVesselFromManifest"), "ApplyManifestReefState") &&
                Calls(Method(bubbleCtrl, "ApplyBoatSubsystems"), "ApplyReplicatedRopeLength") &&
                Calls(Method(farBoats, "ApplyCompactSails"), "ApplyReplicatedRopeLength") &&
                Method(reefControls, "ApplyReplicatedRopeLength").Body.Instructions.Any(i =>
                    i.OpCode == OpCodes.Stfld && i.Operand is FieldReference f && f.Name == "currentUnroll"),
                "Bootstrap, clone, handover and distant sails must use the shared reef visual update");

            // Post-merge review hardening invariants.
            var moneyHandUi = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.MoneyHandUI");
            var stopCore = Method(dedicated, "StopCore");
            Assert(Calls(Method(dedicated, "Stop"), "StopCore") &&
                Calls(Method(dedicated, "EndLink"), "StopCore") &&
                stopCore.Body.Instructions.Any(i =>
                    i.Operand is MethodReference mr && mr.DeclaringType.Name == "HouseOwnershipSync" && mr.Name == "Clear"),
                "Both cancellation and connection failure must reach HouseOwnershipSync.Clear(resetScene)");
            var teardownMethod = Method(coop, "TeardownSession");
            Assert(teardownMethod.Body.Instructions.Any(i =>
                    i.Operand is MethodReference mr && mr.DeclaringType.Name == "RecoveryPatches" && mr.Name == "Cancel"),
                "CoopBehaviour.TeardownSession must call RecoveryPatches.Cancel()");
            Assert(Calls(Method(moneyHandUi, "Update"), "CanHandTransferTo"),
                "MoneyHandUI.Update must gate initiation through WalletSync.CanHandTransferTo");
            Assert(Calls(Method(itemSync, "OnDespawnObject"), "get_IsDedicatedPlaying"),
                "ItemSync.OnDespawnObject must allow direct dedicated despawns on bubble leaders");

            var catchUpInst = tryCompleteCatchUp.Body.Instructions.ToList();
            var projectionInst = applyCatchUp.Body.Instructions.ToList();
            int stateSetIdx = projectionInst.FindIndex(i =>
                (i.Operand is MethodReference mr && mr.Name == "set_State") ||
                (i.Operand is FieldReference fr && fr.Name.IndexOf("<State>", StringComparison.Ordinal) >= 0));
            int modFlushIdx = projectionInst.FindIndex(i =>
                i.Operand is FieldReference fr && fr.Name == "_pendingModBaselines");
            int modCompleteIdx = catchUpInst.FindIndex(i =>
                i.Operand is MethodReference mr && mr.Name == "OnDedicatedCatchUpComplete");
            int projectIdx = catchUpInst.FindIndex(i =>
                i.Operand is MethodReference mr && mr.Name == "ApplyCatchUpProjection");
            Assert(stateSetIdx >= 0 && modFlushIdx > stateSetIdx && projectIdx >= 0 && modCompleteIdx > projectIdx,
                "Catch-up must enter Playing for projection, flush pending baselines, then report Mod API completion");

            Assert(Calls(Method(coop, "get_CanUseSoloWorldFiles"), "get_CurrentMainMenuExitMode"),
                "profile file ownership must exclude staged and retained guest scenes");
            Assert(Calls(teardownMethod, "CleanupAbortedRecoveryState"),
                "CoopBehaviour.TeardownSession must call RecoveryPatches.CleanupAbortedRecoveryState when aborting recovery");
            Assert(Calls(Method(coop, "HandleVesselLifecycleState"), "OnDedicatedVesselRegistered") &&
                Calls(Method(coop, "HandleVesselLifecycleState"), "OnDedicatedVesselRemoved"),
                "CoopBehaviour.HandleVesselLifecycleState must notify ModApiRuntime on vessel add and remove");

            // Multi-repo Iteration 1 + Iteration 2 hardening invariants.
            var embeddedHost = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.EmbeddedHostController");
            var boatContexts = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.BoatContexts`1");
            var anchorSync = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.AnchorSync");
            var mooringBinder = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.BoatCloneMooringAnchorBinder");
            var handleMessage = Method(dedicated, "HandleMessage");
            Assert(!Calls(handleMessage, "ReconcileAllMooringsAndAnchorsInPlace") &&
                   !Calls(handleBootstrapEnd, "ReconcileAllMooringsAndAnchorsInPlace") &&
                   CalledBefore(applyCatchUp, "set_State", "ReconcileAllMooringsAndAnchorsInPlace"),
                "ReconcileAllMooringsAndAnchorsInPlace must run in catch-up projection after State becomes Playing, never in LoadingBootstrap HandleMessage");
            Assert(Calls(Method(savePatches, "WriteWorld"), "StripDynamicClonesFromSaveContainer") &&
                Calls(Method(savePatches, "WriteWorld"), "CollectRemotePersonalSaveExclusionIds") &&
                Calls(Method(savePatches, "PreSaveGame"), "PrepareEmbeddedBubbleWorldForVanillaSave") &&
                CalledBefore(Method(embeddedHost, "FlushNetworkAndWriteCheckpoint"), "FlushNetworkForCheckpoint", "WriteEmbeddedCheckpoint") &&
                Calls(Method(embeddedHost, "FlushNetworkForCheckpoint"), "ApplyDirectEmbeddedClientFlush") &&
                CalledBefore(Method(embeddedHost, "FlushNetworkForCheckpoint"), "TryCaptureEmbeddedOwnerCheckpoint", "ApplyDirectEmbeddedClientFlush") &&
                !Calls(Method(embeddedHost, "FlushNetworkForCheckpoint"), "GetEmbeddedClientFlushCounters") &&
                !Calls(Method(embeddedHost, "FlushNetworkForCheckpoint"), "FlushToServerNow") &&
                CalledBefore(Method(embeddedHost, "SyncWorldToSaveCore"), "FlushNetworkForCheckpoint", "ExportWorldToSave") &&
                CalledBefore(Method(embeddedHost, "SyncWorldToSaveCore"), "FlushNetworkAndWriteCheckpoint", "ExportWorldToSave") &&
                CalledBefore(Method(embeddedHost, "ExportWorldToSave"), "StageWorldToSave", "Publish") &&
                CalledBefore(Method(embeddedHost, "StageWorldToSave"), "CaptureVanillaExportSnapshot", "StageDatabaseToSave") &&
                Calls(Method(boatContexts, "Refresh"), "get_SetEpoch") &&
                Calls(Method(cloneMgr, "ReconcileAllMooringsAndAnchorsInPlace"), "ReconcileAllInPlace") &&
                Calls(Method(mooringBinder, "ReconcileVesselInPlace"), "ApplyAuthoritativeAnchorState") &&
                Calls(Method(anchorSync, "ApplyAuthoritativeAnchorState"), "IsAnchorStartComplete") &&
                Calls(Method(itemSync, "Tick"), "RetryPendingBootstrapMemberships"),
                "Iteration 1-3 fixes: WriteWorld clone+belt stripping, EmbeddedHost exact owner capture + direct application, BoatContexts SetEpoch, anchor pre-Start guard, and pending bootstrap item retries must be wired");
            Assert(!Calls(Method(itemSync, "ReconcileDedicatedBootstrapItemsInPlace"), "op_Multiply"),
                "ReconcileDedicatedBootstrapItemsInPlace must keep world-space house item rotations without double-multiplying by houseSo.transform.rotation");
            int getStateIdx = catchUpInst.FindIndex(i =>
                i.Operand is MethodReference mr && mr.Name == "get_State");
            Assert(getStateIdx >= 0 && getStateIdx + 1 < projectIdx &&
                   catchUpInst[getStateIdx + 1].OpCode == OpCodes.Ldc_I4_5,
                "TryCompleteCatchUp must require State == DedicatedClientState.WaitingCatchUp (5) before transitioning to Playing");
        }
    }

    private static void VerifyWorldPortCatalog(string repoDir, string isoRoot)
    {
        string pluginPath = ItemReliabilityTests.PluginPath();
        string pluginDir = Path.GetDirectoryName(pluginPath);
        string managedDir = Path.Combine(isoRoot, "Sailwind_Data", "Managed");
        string bepDir = Path.Combine(isoRoot, "BepInEx", "core");
        ResolveEventHandler resolver = (sender, args) =>
        {
            string name = new AssemblyName(args.Name).Name + ".dll";
            foreach (string dir in new[] { pluginDir, managedDir, bepDir, Path.Combine(repoDir, "libs") })
            {
                string cand = Path.Combine(dir, name);
                if (File.Exists(cand)) return Assembly.LoadFrom(cand);
            }
            return null;
        };
        AppDomain.CurrentDomain.AssemblyResolve += resolver;
        try
        {
            Assembly asm = Assembly.Load(File.ReadAllBytes(pluginPath));
            Type catalogType = asm.GetType("SailwindCoop.WorldServer.WorldPortCatalog", throwOnError: true);
            Array ports = (Array)catalogType.GetField("Ports", BindingFlags.Public | BindingFlags.Static).GetValue(null);
            Assert(ports != null && ports.Length == 32, "Expected 32 canonical ports, found " + (ports?.Length ?? -1));

            MethodInfo tryGetPort = catalogType.GetMethod("TryGetPort", BindingFlags.Public | BindingFlags.Static);
            object[] portArgs = new object[] { 0, null };
            Assert((bool)tryGetPort.Invoke(null, portArgs), "TryGetPort(0) failed");
            Assert((string)portArgs[1].GetType().GetField("Name").GetValue(portArgs[1]) == "Gold Rock City", "Unexpected Port 0 name");

            MethodInfo isHouse = catalogType.GetMethod("IsHouseSceneIndex", BindingFlags.Public | BindingFlags.Static);
            for (ushort h = 201; h <= 206; h++)
                Assert((bool)isHouse.Invoke(null, new object[] { h }), "House scene missing: " + h);
            Assert(!(bool)isHouse.Invoke(null, new object[] { (ushort)200 }) &&
                !(bool)isHouse.Invoke(null, new object[] { (ushort)207 }) &&
                !(bool)isHouse.Invoke(null, new object[] { (ushort)10 }), "Non-house accepted as house");

            MethodInfo isShip = catalogType.GetMethod("IsPurchasableShipSceneIndex", BindingFlags.Public | BindingFlags.Static);
            foreach (ushort shipIdx in new ushort[] { 10, 20, 30, 40, 50, 70, 80, 90, 252 })
                Assert((bool)isShip.Invoke(null, new object[] { shipIdx }), "Purchasable ship missing: " + shipIdx);
            Assert(!(bool)isShip.Invoke(null, new object[] { (ushort)201 }) &&
                !(bool)isShip.Invoke(null, new object[] { (ushort)999 }), "Invalid ship scene accepted");

            MethodInfo sellRefund = catalogType.GetMethod("GetSellRefundGold", BindingFlags.Public | BindingFlags.Static);
            Assert((int)sellRefund.Invoke(null, new object[] { 20, 16000 }) == 8000, "Expected 50% refund for recorded price");
            Assert((int)sellRefund.Invoke(null, new object[] { 20, 0 }) == 37, "Expected 50% fallback catalog refund");

            Assembly unityCore = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => string.Equals(a.GetName().Name, "UnityEngine.CoreModule", StringComparison.OrdinalIgnoreCase))
                ?? Assembly.Load("UnityEngine.CoreModule");
            Type vec3Type = unityCore.GetType("UnityEngine.Vector3", throwOnError: true);
            MethodInfo locHint = catalogType.GetMethod("FormatLocationHint", BindingFlags.Public | BindingFlags.Static);

            object atGoldRock = Activator.CreateInstance(vec3Type, -43634.7f, 0f, -44085.9f);
            Assert((string)locHint.Invoke(null, new object[] { atGoldRock }) == "at Gold Rock City", "Expected harbor LocationHint");

            object offshoreNorth = Activator.CreateInstance(vec3Type, -43634.7f, 0f, -42085.9f);
            Assert((string)locHint.Invoke(null, new object[] { offshoreNorth }) == "2.0 km N of Gold Rock City",
                "Expected offshore LocationHint '2.0 km N of Gold Rock City', got " + locHint.Invoke(null, new object[] { offshoreNorth }));

            // Cycle 1 JoinBootstrapCodec house crew ownership v3 round-trip via compiled assembly.
            Type codecType = asm.GetType("SailwindCoop.WorldServer.JoinBootstrapCodec", throwOnError: true);
            Type dataType = asm.GetType("SailwindCoop.WorldServer.JoinBootstrapData", throwOnError: true);
            Type playerType = asm.GetType("SailwindCoop.WorldServer.PlayerRecord", throwOnError: true);
            object bs = Activator.CreateInstance(dataType);
            dataType.GetField("WorldId").SetValue(bs, "rt-house-crew");
            object pl = Activator.CreateInstance(playerType);
            playerType.GetField("PlayerId").SetValue(pl, Guid.NewGuid());
            dataType.GetField("Player").SetValue(bs, pl);
            Guid houseCrewA = Guid.NewGuid();
            Guid houseCrewB = Guid.NewGuid();
            dataType.GetField("AllPurchasedHouses").SetValue(bs, new ushort[] { 201, 204 });
            dataType.GetField("AllPurchasedHouseCrewIds").SetValue(bs, new[] { houseCrewA, houseCrewB });
            byte[] encoded = (byte[])codecType.GetMethod("Encode").Invoke(null, new[] { bs });
            object decoded = codecType.GetMethod("Decode").Invoke(null, new object[] { encoded });
            ushort[] decHouses = (ushort[])dataType.GetField("AllPurchasedHouses").GetValue(decoded);
            Guid[] decCrews = (Guid[])dataType.GetField("AllPurchasedHouseCrewIds").GetValue(decoded);
            Assert(decHouses != null && decHouses.Length == 2 && decHouses[0] == 201 && decHouses[1] == 204,
                "AllPurchasedHouses v3 round-trip failed");
            Assert(decCrews != null && decCrews.Length == 2 && decCrews[0] == houseCrewA && decCrews[1] == houseCrewB,
                "AllPurchasedHouseCrewIds v3 round-trip failed");
        }
        finally
        {
            AppDomain.CurrentDomain.AssemblyResolve -= resolver;
        }
    }

    private static MethodDefinition Method(TypeDefinition type, string name) => type.Methods.Single(m => m.Name == name);
    private static bool Calls(MethodDefinition method, string name) => method.Body.Instructions.Any(i =>
        i.Operand is MethodReference called && called.Name == name);
    private static bool GatesAwaitingWorldSync(MethodDefinition method) =>
        Calls(method, "get_ClientAwaitingWorldSync") ||
        Calls(method, "IsAwaitingWorldSync") ||
        Calls(method, "IsGameplayConnected") ||
        Calls(method, "IsBubbleMember") ||
        Calls(method, "get_IsDedicatedPlaying") ||
        Calls(method, "CanReceiveModState");
    private static IEnumerable<MethodDefinition> AllMethods(TypeDefinition type) =>
        type.Methods.Concat(type.NestedTypes.SelectMany(AllMethods));
    private static bool CalledBefore(MethodDefinition method, string first, string second)
    {
        var calls = method.Body.Instructions.Select(i => i.Operand as MethodReference).ToList();
        int a = calls.FindIndex(c => c?.Name == first);
        return a >= 0 && calls.FindIndex(c => c?.Name == second) > a;
    }
    private static void Assert(bool condition, string reason) { if (!condition) throw new Exception(reason); }
}
