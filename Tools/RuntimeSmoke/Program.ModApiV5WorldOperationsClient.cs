using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Mono.Cecil;

internal static partial class Program
{
    private static void RunModApiV5WorldOperationsClientTests()
    {
        Test("Mod API v5 client builds one bounded operation with observed revisions and stable coordinates", VerifyWorldOperationBuilder);
        Test("Mod API v5 client wraps PutBoundState and CreatedItemBoundState in BindState envelopes", VerifyWorldOperationBoundState);
        Test("Mod API v5 accepts opaque world IDs and fences each exact spelling", VerifyWorldOperationTextWorlds);
        Test("Mod API v5 client resolves the same receipt after reconnect without replaying a purchase", VerifyWorldOperationReconnect);
        Test("Mod API v5 client fences preparation, teardown and ambiguous send failures", VerifyWorldOperationSendBoundaries);
        Test("Mod API v5 client only settles a durably proven result for the exact exchange and intent", VerifyWorldOperationReceiptEvidence);
        Test("Mod API v5 client handles more than 128 definitive refusals without blocking writes", () =>
            WithRuntimeAssembly(asm =>
            {
                var p = new WorldOperationProbe(asm);
                for (int i = 0; i < 130; ++i)
                {
                    var id = Guid.NewGuid();
                    Assert(p.Charge(id) && p.Reply(id, "Rejected", p.Route), "The matching refusal arrived.");
                    p.Tick();
                    Assert(p.LastStatus == "Rejected" && !p.Charge(id), "Refused ID stays settled.");
                }
                Assert(p.Charge(Guid.NewGuid()), "A new authorized payment can still be submitted.");
            }));
        Test("Mod API v5 client reserves opcodes per negotiated endpoint and handshake", () =>
            WithRuntimeAssembly(asm =>
            {
                var runtime = asm.GetType("SailwindCoop.ModApi.ModApiRuntime", true);
                var entry = asm.GetType("SailwindCoop.Net.NegotiatedModApiEntry", true);
                var ack = runtime.GetMethod("OnDedicatedHandshakeAck", V5Static);
                var reserved = runtime.GetMethod("IsWorldOperationMessage", V5Static);
                bool Check(uint mod, ushort id) => (bool)reserved.Invoke(null, new object[] { mod, id });
                var player = Guid.NewGuid();
                var row = V5New(entry, "ModId", 9u, "SchemaVersion", (ushort)1, "NegotiatedFlags", 0x800u);
                ack.Invoke(null, new object[] { V5Array(entry, row), 5u, player });
                Assert(Check(9, 0xFB12) && Check(9, 0xFB13) && !Check(8, 0xFB12) && !Check(9, 10),
                    "Only the elected mod's two IDs are reserved.");
                ack.Invoke(null, new object[] { null, 5u, player });
                Assert(!Check(9, 0xFB12) && !Check(9, 0xFB13), "A legacy reconnect releases both IDs.");
            }));
        Test("Mod API v5 client repeats a lost operation under its original key and terms", VerifyWorldOperationRetry);
        Test("Mod API v5 client isolates read-only recovery from pending and uncertain writes", VerifyWorldOperationReadBudget);
        Test("Mod API v5 client scopes unresolved writes and frees room on a durable no-effect receipt", VerifyWorldOperationCapacity);
        Test("Mod API v5 client bounds the process lifetime without evicting an unresolved write", VerifyWorldOperationLifetimeBudget);
        Test("Mod API v5 client verifies the writer's ordered interactive receipt lane", VerifyWorldOperationReceiptLane);
        Test("Mod API v5 client publishes only a negotiated WorldServer route and keeps Solo unavailable", VerifyWorldOperationLiveWiring);
    }

    private static Delegate WorldOpsAction(Type parameter, Action<object> callback) =>
        (Delegate)typeof(Program).GetMethod(nameof(WorldOpsRelay), V5Static).MakeGenericMethod(parameter)
            .Invoke(null, new object[] { callback });

    private static Action<T> WorldOpsRelay<T>(Action<object> callback) => value => callback(value);

    private sealed class WorldOperationProbe
    {
        private readonly Type _routeType, _wire, _operation, _reply;
        private readonly object _client;
        private readonly Assembly _assembly;
        private readonly object _session = new object();
        internal object Client => _client;
        internal string World = Guid.NewGuid().ToString("N");
        internal Guid Player = Guid.NewGuid();
        internal long Ticket = 3;
        internal ulong Epoch = 7, Session = 14;
        internal uint Actor = 4, Bubble = 5, BubbleEpoch = 19;
        internal int Profile = 2;
        internal bool Published = true, Negotiated = true, Assigned = true, CanSend = true, ThrowAfterHandoff;
        internal double Time;
        internal double? SharedGameHours = 42.5d;
        internal float Origin = 100f;
        internal readonly List<object> Packets = new List<object>();
        internal readonly List<object> Results = new List<object>();
        internal readonly List<string> Faults = new List<string>();
        internal readonly Dictionary<uint, uint> Revisions = new Dictionary<uint, uint>();

        internal WorldOperationProbe(Assembly asm, object diagnosticHistory = null)
        {
            _assembly = asm;
            _routeType = asm.GetType("SailwindCoop.ModApi.ModWorldOperationRoute", true);
            _operation = asm.GetType("SailwindCoop.ModApi.ModWorldOperationBuilder", true);
            _wire = asm.GetType("SailwindCoop.Net.ModWorldOperationWire", true);
            _reply = _wire.GetNestedType("Reply", BindingFlags.NonPublic);
            Type port = asm.GetType("SailwindCoop.ModApi.IModWorldOperationPort", true);
            _client = Activator.CreateInstance(asm.GetType("SailwindCoop.ModApi.ModWorldOperationsClient", true),
                V5Instance, null, diagnosticHistory == null ? new[] { new V5Port(port, Answer).GetTransparentProxy() } :
                    new[] { new V5Port(port, Answer).GetTransparentProxy(), diagnosticHistory }, null);
        }

        internal bool Available => (bool)_client.GetType().GetProperty("IsAvailable").GetValue(_client);
        internal object Route => Activator.CreateInstance(_routeType, V5Instance, null,
            new object[] { _session, Ticket, Session, World, Epoch, Player, Profile, Actor,
                Assigned ? Bubble : 0u, Assigned ? BubbleEpoch : 0u }, null);
        internal object Vector(float x, float y, float z) => V5Vector(_assembly, x, y, z);
        internal object Rotation => Activator.CreateInstance(_operation.GetMethod("CreateOnBoat").GetParameters()[3].ParameterType,
            0f, 0f, 0f, 1f);

        private object Answer(string method, object[] args)
        {
            switch (method)
            {
                case "TryGetRoute": args[1] = Route; return Published && Negotiated && (!(bool)args[0] || Assigned);
                case "get_Now": return Time;
                case "ToRealShore": return Vector(X(args[1]) + Origin, 2f, 3f);
                case "ReadSharedGameHours": return SharedGameHours;
                case "ObserveItemRevision": return Revisions.TryGetValue((uint)args[1], out uint version) ? (uint?)version : null;
                case "Fault": Faults.Add((string)args[0]); return null;
                case "TrySend":
                    if (!CanSend) return false;
                    var bytes = (byte[])args[2];
                    var read = _wire.GetMethods(V5Static).Single(m => m.Name == "TryRead" && m.GetParameters()[1].ParameterType.GetElementType().Name == "Request");
                    object[] input = { bytes, null };
                    if (!(bool)read.Invoke(null, input)) throw new Exception("client handed off noncanonical bytes");
                    Assert((bool)Field(input[1], "StatusOnly") == (bool)args[1], "status flag agrees with the private transport");
                    Packets.Add(input[1]);
                    if (ThrowAfterHandoff) throw new InvalidOperationException("ambiguous test transport");
                    return true;
                default: throw new Exception("Unexpected call " + method);
            }
        }

        internal bool Submit(Guid id, Action<object> build) => (bool)V5Call(_client, "Submit", id,
            WorldOpsAction(_operation, build),
            WorldOpsAction(_assembly.GetType("SailwindCoop.ModApi.ModWorldOperationResult", true), Results.Add));

        internal bool Charge(Guid id) => Submit(id, b => V5Call(b, "Charge", 2, 500));

        internal bool Query(Guid id) => (bool)V5Call(_client, "QueryStatus", id,
            WorldOpsAction(_assembly.GetType("SailwindCoop.ModApi.ModWorldOperationResult", true), Results.Add));

        internal void TimeoutTick() { Time += 31; Tick(); }

        internal List<Action> Collect(bool ending = false)
        {
            var callbacks = new List<Action>();
            V5Call(_client, "Collect", ending, callbacks);
            return callbacks;
        }

        internal void Tick(bool ending = false)
        {
            foreach (Action invoke in Collect(ending)) invoke();
        }

        internal Guid LastAttempt => (Guid)Field(Packets.Last(), "Attempt");

        internal byte[] WrittenIntent(Guid id)
        {
            object request = Packets.FirstOrDefault(x => (Guid)Field(x, "Id") == id && !(bool)Field(x, "StatusOnly"));
            return request == null ? new byte[32] :
                (byte[])_wire.GetMethod("IntentHash", V5Static).Invoke(null, new[] { request });
        }

        internal bool Reply(Guid id, string status, object route, params uint[] created) => ReplyWithEvidence(id, status, route,
            status != "UnknownOrArchived" && status != "Pending", created: created);

        internal bool ReplyWithEvidence(Guid id, string status, object route, bool durable,
            Guid? attempt = null, byte[] intent = null, uint[] created = null, string error = null)
        {
            var lastRequest = Packets.LastOrDefault(x => (Guid)Field(x, "Id") == id);
            object reply = Activator.CreateInstance(_reply, true);
            _reply.GetField("Id", V5Instance).SetValue(reply, id);
            _reply.GetField("Attempt", V5Instance).SetValue(reply, attempt ?? (lastRequest == null ? Guid.Empty : (Guid)Field(lastRequest, "Attempt")));
            var outcome = _reply.GetField("Status", V5Instance);
            outcome.SetValue(reply, Enum.Parse(outcome.FieldType, status));
            _reply.GetField("Durable", V5Instance).SetValue(reply, durable);
            _reply.GetField("Intent", V5Instance).SetValue(reply, intent ?? (durable ? WrittenIntent(id) : Array.Empty<byte>()));
            _reply.GetField("Created", V5Instance).SetValue(reply, created ?? Array.Empty<uint>());
            if (error != null) _reply.GetField("Error", V5Instance).SetValue(reply, error);
            return (bool)V5Call(_client, "Observe", route, reply);
        }

        internal static object Field(object obj, string name) => obj.GetType().GetField(name, V5Instance).GetValue(obj);
        internal static float X(object vector) => (float)Field(vector, "x");
        internal static object Value(object obj, string name) => obj.GetType().GetProperty(name).GetValue(obj);
        internal string LastStatus => Value(Results.Last(), "Status").ToString();
    }

    private static void VerifyWorldOperationBuilder() => WithRuntimeAssembly(asm =>
    {
        var p = new WorldOperationProbe(asm);
        Guid id = Guid.NewGuid();
        p.Published = false;
        bool built = false;
        Assert(!p.Available && !p.Submit(id, _ => built = true) && !p.Query(id) && !built && p.Packets.Count == 0,
            "a provisional join cannot even construct a mutating operation");
        p.Published = true;
        p.Negotiated = false;
        Assert(!p.Available && !p.Charge(id) && !p.Query(id), "older server negotiation stays off");
        p.Negotiated = true;
        p.Revisions.Add(21, 17);
        p.Revisions.Add(22, 42);
        byte[] source = { 7, 6 };
        object retained = null;
        bool queued = p.Submit(id, b =>
        {
            retained = b;
            V5Call(b, "Consume", 21u);
            V5Call(b, "Update", 22u, 4f, null);
            int boat = (int)V5Call(b, "CreateOnBoat", 101, (ushort)3, p.Vector(8, 2, 3), p.Rotation, 2f);
            int shore = (int)V5Call(b, "CreateOnShore", 102, p.Vector(5, 2, 3), p.Rotation, 1f);
            V5Call(b, "Charge", 2, 500);
            V5Call(b, "CreatedItemState", boat, (ushort)3, source);
            V5Call(b, "State", WorldOpsAction(b.GetType().GetMethod("State").GetParameters()[0].ParameterType.GetGenericArguments()[0], tx =>
            {
                var put = tx.GetType().GetMethods().Single(m => m.Name == "PutGlobal" && m.GetParameters().Length == 4);
                object policy = Enum.Parse(put.GetParameters()[2].ParameterType, "AnyAuthenticatedPeer");
                put.Invoke(tx, new object[] { (ushort)9, source, policy, 0u });
            }));
            Assert(boat == 0 && shore == 1, "creation indices are stable and zero-based");
            source[0] = 100;
        });
        Assert(queued && p.Packets.Count == 1 && p.Results.Count == 0, "one complete grant request, no speculative local completion");
        ExpectFailure(() => V5Call(retained, "Charge", 1, 23));
        var request = p.Packets.Single();
        object F(object o, string key) => WorldOperationProbe.Field(o, key);
        var created = (Array)F(request, "Created");
        var states = (Array)F(request, "States");
        Assert((Guid)F(request, "Id") == id && (Guid)F(request, "Attempt") != Guid.Empty && (uint)F(request, "BubbleEpoch") == p.BubbleEpoch &&
            (uint)F(((Array)F(request, "Consumed")).GetValue(0), "Revision") == 17 &&
            (uint)F(((Array)F(request, "Updated")).GetValue(0), "Revision") == 42 &&
            (int)F(request, "ChargeAmount") == 500 && (int)F(request, "ChargeRegion") == 2,
            "item revisions are taken from the current route and wallet charge is a term of the same request");
        Assert(WorldOperationProbe.X(F(created.GetValue(0), "Pos")) == 8f &&
            WorldOperationProbe.X(F(created.GetValue(1), "Pos")) == 105f,
            "boat coordinates remain relative and shore coordinates use the current floating origin");
        Assert((byte)F(states.GetValue(0), "CreatedIndex") == 0 &&
            ((byte[])F(F(states.GetValue(0), "Write"), "Value"))[0] == 7 &&
            (uint)F(F(states.GetValue(1), "Write"), "ExpectedRevision") == 0 &&
            ((byte[])F(F(states.GetValue(1), "Write"), "Value"))[0] == 7,
            "state uses the creation placeholder and keeps detached bytes and explicit CAS");
    });

    private static void VerifyWorldOperationBoundState() => WithRuntimeAssembly(asm =>
    {
        var p = new WorldOperationProbe(asm);
        Type keyRefType = asm.GetType("SailwindCoop.ModApi.ModStateKeyRef", true);
        object sceneKey = keyRefType.GetMethod("Scene", BindingFlags.Public | BindingFlags.Static).Invoke(null, new object[] { "harbor_house" });
        Type visType = asm.GetType("SailwindCoop.Net.ModVisibility", true);
        object visPublic = Enum.Parse(visType, "Public");
        byte[] ownerBytes = Guid.NewGuid().ToByteArray();
        byte[] timerBytes = BitConverter.GetBytes(6.0d);

        // Invalid ModStateKeyRef (Item(0), Player(Guid.Empty)) must throw immediately in PutBoundState.
        object badItemKey = keyRefType.GetMethod("Item", BindingFlags.Public | BindingFlags.Static).Invoke(null, new object[] { 0u });
        object badPlayerKey = keyRefType.GetMethod("Player", BindingFlags.Public | BindingFlags.Static).Invoke(null, new object[] { Guid.Empty });
        Assert(!p.Submit(Guid.NewGuid(), b => V5Call(b, "PutBoundState", badItemKey, (ushort)1, ownerBytes, 0u, visPublic)) &&
            !p.Submit(Guid.NewGuid(), b => V5Call(b, "PutBoundState", badPlayerKey, (ushort)1, ownerBytes, 0u, visPublic)) &&
            p.Packets.Count == 0, "PutBoundState rejects invalid Item(0) and Player(Guid.Empty) keys before sending.");

        // Missing world clock must refuse cleanly before sending any bytes.
        p.SharedGameHours = null;
        Guid failedId = Guid.NewGuid();
        Assert(!p.Submit(failedId, b =>
        {
            V5Call(b, "PutBoundState", sceneKey, (ushort)4, ownerBytes, 0u, visPublic);
        }) && p.Packets.Count == 0, "PutBoundState refuses cleanly when shared world clock is unavailable.");

        // With confirmed clock, both PutBoundState and CreatedItemBoundState encode [1][double hours][data].
        p.SharedGameHours = 42.5d;
        Guid okId = Guid.NewGuid();
        Assert(p.Submit(okId, b =>
        {
            int idx = (int)V5Call(b, "CreateOnBoat", 101, (ushort)3, p.Vector(1, 0, 1), p.Rotation, 1f);
            V5Call(b, "PutBoundState", sceneKey, (ushort)4, ownerBytes, 0u, visPublic);
            V5Call(b, "CreatedItemBoundState", idx, (ushort)1, timerBytes);
        }) && p.Packets.Count == 1, "Bound state operations send when world clock is confirmed.");

        var req = p.Packets.Single();
        var states = (Array)WorldOperationProbe.Field(req, "States");
        Assert(states.Length == 2, "Two bound state writes encoded.");
        byte[] houseWire = (byte[])WorldOperationProbe.Field(WorldOperationProbe.Field(states.GetValue(0), "Write"), "Value");
        byte[] timerWire = (byte[])WorldOperationProbe.Field(WorldOperationProbe.Field(states.GetValue(1), "Write"), "Value");
        Assert(houseWire.Length == 9 + ownerBytes.Length && houseWire[0] == 1 && BitConverter.ToDouble(houseWire, 1) == 42.5d &&
            houseWire.Skip(9).SequenceEqual(ownerBytes), "PutBoundState encodes exact BindState envelope.");
        Assert(timerWire.Length == 9 + timerBytes.Length && timerWire[0] == 1 && BitConverter.ToDouble(timerWire, 1) == 42.5d &&
            timerWire.Skip(9).SequenceEqual(timerBytes), "CreatedItemBoundState encodes exact BindState envelope.");

        // Verify the wire bytes decode cleanly through ModStateBindingCore without format warnings.
        var coreType = asm.GetType("SailwindCoop.ModApi.ModStateBindingCore", true);
        var portType = asm.GetType("SailwindCoop.ModApi.IModStateBindingPort", true);
        var scopeType = asm.GetType("SailwindCoop.Net.ModStateScope", true);
        var warnings = new List<string>();
        var applied = new List<KeyValuePair<byte[], double>>();
        object portProxy = new V5Port(portType, (m, a) =>
        {
            switch (m)
            {
                case "IsAuthorityFor": return true;
                case "IsLoaded": return true;
                case "Warn": warnings.Add((string)a[0]); return null;
                default: return null;
            }
        }).GetTransparentProxy();
        object core = Activator.CreateInstance(coreType, V5Instance, null, new object[] { portProxy, null }, null);
        object scopeScene = Enum.Parse(scopeType, "Scene");
        object binding = V5Binding(asm, _ => null, (_, d, e) => applied.Add(new KeyValuePair<byte[], double>(d, e)));
        coreType.GetMethod("Bind", V5Instance).Invoke(core, new[] { scopeScene, (ushort)4, binding });
        coreType.GetMethod("OnStored", V5Instance).Invoke(core, new object[] { sceneKey, (ushort)4, houseWire, 1u, false });
        coreType.GetMethod("Tick", V5Instance).Invoke(core, new object[] { 44.0d, 1.0f });
        Assert(warnings.Count == 0 && applied.Count == 1 && applied[0].Key.SequenceEqual(ownerBytes) &&
            Math.Abs(applied[0].Value - 1.5d) < 1e-6, "PutBoundState envelope feeds ModStateBindingCore with exact elapsed time and zero warnings.");
    });

    private static void VerifyWorldOperationTextWorlds() => WithRuntimeAssembly(asm =>
    {
        var p=new WorldOperationProbe(asm);
        foreach (var invalid in new[]{null,"","  ",new string('x',129)})
        {
            p.World=invalid; Assert(!p.Available && !p.Query(Guid.NewGuid()),"A missing or over-limit world cannot bind a receipt.");
        }
        p.World=new string('x',128); Assert(p.Available,"The protocol permits 128 characters.");
        const string world="Old-Ankh Market / Ω";
        p.World=world;
        var id=Guid.NewGuid();
        Assert(p.Charge(id),"A legitimate opaque Dedicated world ID can submit.");
        p.Published=false;p.Tick(ending:true);p.Published=true;p.Ticket++;p.Session++;p.Actor++;
        foreach(var different in new[]{"old-Ankh Market / Ω",world+" ","Old-Ankh Market / O"})
        {
            p.World=different;Assert(!p.Query(id),"Receipt identity uses exact, unnormalized text.");
        }
        p.World=world;
        Assert(!p.Charge(id) && p.Query(id) && p.Reply(id,"Applied",p.Route),"Reconnect reads the same opaque world's receipt without resending the purchase.");
        p.Tick();
        var guid=Guid.NewGuid();var other=Guid.NewGuid();
        p.World=guid.ToString("D");Assert(p.Charge(other),"A GUID-shaped ID remains valid.");
        p.Published=false;p.Tick(ending:true);p.Published=true;p.Ticket++;p.Session++;
        p.World=guid.ToString("N");Assert(!p.Query(other),"Different wire strings are not collapsed by GUID parsing.");
    });

    private static void VerifyWorldOperationReconnect() => WithRuntimeAssembly(asm =>
    {
        var p = new WorldOperationProbe(asm);
        Guid id = Guid.NewGuid();
        Assert(p.Submit(id, b => V5Call(b, "CreateOnBoat", 101, (ushort)3, p.Vector(1, 2, 3), p.Rotation, 1f)), "original request");
        object old = p.Route;
        p.Published = false;
        p.Tick(ending: true);
        Assert(p.Results.Count == 1 && p.LastStatus == "UnknownOrArchived" && p.Packets.Count == 1,
            "disconnect reports uncertain outcome without resending");
        p.Published = true;
        p.Ticket++;
        p.Session++;
        p.Actor++;
        p.Epoch++;
        Assert(!p.Query(id) && !p.Charge(id), "a replacement epoch of the same world cannot resolve or reuse the key");
        p.Epoch--;
        p.Profile++;
        Assert(!p.Query(id), "another local slot cannot resolve the operation");
        p.Profile--;
        Guid player = p.Player;
        p.Player = Guid.NewGuid();
        Assert(!p.Query(id), "another authenticated player cannot resolve the operation");
        p.Player = player;
        Assert(!p.Charge(id), "known unresolved purchase cannot be submitted again");
        p.Assigned = false;
        Assert(p.Query(id) && p.Packets.Count == 2 && !p.Available, "status is allowed on the live route even while the next bubble is not assigned");
        object query = p.Packets[1];
        Assert((bool)WorldOperationProbe.Field(query, "StatusOnly") && (Guid)WorldOperationProbe.Field(query, "Id") == id &&
            (Guid)WorldOperationProbe.Field(query, "Attempt") != (Guid)WorldOperationProbe.Field(p.Packets[0], "Attempt") &&
            (uint)WorldOperationProbe.Field(query, "BubbleEpoch") == 0 &&
            ((Array)WorldOperationProbe.Field(query, "Created")).Length == 0, "only the saved request ID was read");
        Assert(!p.Reply(id, "Applied", old, 77) && !p.Reply(Guid.NewGuid(), "Applied", p.Route, 77) &&
            !p.Reply(id, "Applied", p.Route) && p.Reply(id, "DuplicateCached", p.Route, 77) &&
            !p.Reply(id, "DuplicateCached", p.Route, 77),
            "old route, mismatched key, wrong creation count and duplicate packet cannot complete the callback");
        p.Tick();
        p.Tick();
        var last = p.Results.Last();
        var ids = (uint[])WorldOperationProbe.Value(last, "CreatedItemIds");
        ids[0] = 99;
        Assert(p.Results.Count == 2 && p.LastStatus == "DuplicateCached" &&
            ((uint[])WorldOperationProbe.Value(last, "CreatedItemIds")).SequenceEqual(new[] { 77u }) &&
            p.Packets.Count == 2, "one detached saved receipt, no second purchase");
    });

    private static void VerifyWorldOperationSendBoundaries() => WithRuntimeAssembly(asm =>
    {
        var p = new WorldOperationProbe(asm);
        Guid id = Guid.NewGuid();
        Assert(!p.Submit(id, b =>
        {
            Assert(!p.Charge(id), "author cannot reenter with the key under construction");
            p.BubbleEpoch++;
            V5Call(b, "Charge", 2, 500);
        }) && p.Packets.Count == 0, "ownership cut changing during the build aborts the request");
        Assert(!p.Submit(id, b => V5Call(b, "Consume", 123u)) && p.Packets.Count == 0, "never invent a missing item revision");
        Assert(!p.Submit(id, b =>
        {
            for (int n = 0; n < 17; n++) V5Call(b, "CreateOnBoat", 101, (ushort)3, p.Vector(1, 2, 3), p.Rotation, 1f);
        }) && p.Packets.Count == 0, "per-kind limit cannot turn a build into a partial operation");
        Assert(!p.Submit(id, b =>
        {
            int created = (int)V5Call(b, "CreateOnBoat", 101, (ushort)3, p.Vector(1, 2, 3), p.Rotation, 1f);
            V5Call(b, "CreatedItemState", created, (ushort)1, new byte[8192]);
            V5Call(b, "CreatedItemState", created, (ushort)2, new byte[8192]);
        }) && p.Packets.Count == 0, "aggregate byte limit aborts before sending");
        p.CanSend = false;
        Assert(!p.Charge(id) && p.Packets.Count == 0, "proved non-delivery leaves the ID available");
        p.CanSend = true;
        p.ThrowAfterHandoff = true;
        Assert(p.Charge(id) && !p.Charge(id) && p.Packets.Count == 1 && p.Faults.Contains("WorldOperationSend"),
            "an exception after accepting a packet does not turn it into non-delivery");
        p.TimeoutTick();
        Assert(p.LastStatus == "UnknownOrArchived" && p.Packets.Count == 1 && !p.Charge(id),
            "timeout retains the uncertainty fence and emits no command");
        p.ThrowAfterHandoff = false;
        Assert(p.Query(id) && p.Reply(id, "Applied", p.Route), "status can recover the state after timeout");
        List<Action> callbacks = p.Collect();
        p.Ticket++;
        callbacks.Single()();
        Assert(p.LastStatus == "UnknownOrArchived", "a callback queued before a route replacement cannot project the old receipt");
    });

    private static void VerifyWorldOperationReceiptEvidence() => WithRuntimeAssembly(asm =>
    {
        var p = new WorldOperationProbe(asm);
        Guid id = Guid.NewGuid();
        Assert(p.Charge(id), "one user-directed operation");
        Guid writeAttempt = p.LastAttempt;
        p.TimeoutTick();
        Assert(p.LastStatus == "UnknownOrArchived" && p.Query(id), "lost outcome only permits a fresh status exchange");
        Guid readAttempt = p.LastAttempt;
        byte[] otherIntent = p.WrittenIntent(id);
        otherIntent[0] ^= 1;
        Assert(readAttempt != writeAttempt && !p.ReplyWithEvidence(id, "Pending", p.Route, false, writeAttempt) &&
            !p.ReplyWithEvidence(id, "Applied", p.Route, true, writeAttempt) &&
            !p.ReplyWithEvidence(id, "Applied", p.Route, false) &&
            !p.ReplyWithEvidence(id, "Applied", p.Route, true, intent: otherIntent),
            "stale exchange, missing durable evidence and different terms do not complete the current receipt");
        Assert(p.ReplyWithEvidence(id, "Rejected", p.Route, false), "a transient response is only a hint for the current exchange");
        p.Tick();
        Assert(p.LastStatus == "UnknownOrArchived" && !p.Charge(id) && p.Query(id), "non-durable rejection is not the final result");
        Assert(p.LastAttempt != readAttempt && !p.ReplyWithEvidence(id, "UnknownOrArchived", p.Route, false, readAttempt) &&
            p.Reply(id, "Conflict", p.Route), "only the new exchange can resolve the recorded conflict");
        p.Tick();
        Assert(p.LastStatus == "Conflict" && !p.Charge(id) && p.Packets.Count == 3,
            "durable no-effect is definitive but cannot be replayed as a new charge");
    });

    private static void VerifyWorldOperationReadBudget() => WithRuntimeAssembly(asm =>
    {
        var p = new WorldOperationProbe(asm);
        Guid lastRead = Guid.Empty;
        for (int group = 0; group < 9; ++group)
        {
            var reads = new List<Guid>();
            for (int i = 0; i < 16; ++i)
            {
                Guid id = Guid.NewGuid(); reads.Add(id);
                lastRead = id;
                Assert(p.Query(id), "cold status request uses its own pending window");
            }
            Assert(!p.Query(Guid.NewGuid()), "cold status concurrency is bounded");
            if (group == 0)
            {
                for (int i = 0; i < 16; ++i) Assert(p.Charge(Guid.NewGuid()), "read queue did not occupy a write slot");
                Assert(!p.Charge(Guid.NewGuid()), "write concurrency is independently bounded");
            }
            foreach (Guid read in reads) Assert(p.Reply(read, "UnknownOrArchived", p.Route), "only read unknown records");
            p.Tick();
            Assert(!p.Charge(reads[0]), "a recent recovery key is not a new command key");
        }
        p.TimeoutTick();
        Assert(!p.Charge(lastRead) && p.Charge(Guid.NewGuid()), "cold reads do not permanently block new writes or authorize resubmitting a recovery key");
    });

    private static void VerifyWorldOperationCapacity() => WithRuntimeAssembly(asm =>
    {
        var p = new WorldOperationProbe(asm);
        var ids = new List<Guid>();
        for (int group = 0; group < 8; group++)
        {
            for (int i = 0; i < 16; i++)
            {
                Guid id = Guid.NewGuid();
                ids.Add(id);
                Assert(p.Charge(id), "bounded command slot");
            }
            Assert(!p.Charge(Guid.NewGuid()), "pending limit");
            p.TimeoutTick();
        }
        Assert(p.Packets.Count == 128 && p.Results.Count == 128 && !p.Charge(Guid.NewGuid()) && !p.Charge(ids[0]),
            "unresolved limit fails closed instead of forgetting an old ID");
        Assert(p.Query(ids[0]) && p.Reply(ids[0], "UnknownOrArchived", p.Route), "queries for existing keys remain possible at capacity");
        p.Tick();
        Assert(!p.Charge(Guid.NewGuid()), "archived receipt is not proof of no mutation");
        Assert(p.Query(Guid.NewGuid()), "cold status remains available while all write slots are unresolved");
        Assert(p.Query(ids[0]) && p.Reply(ids[0], "Rejected", p.Route), "server resolves the same key with durable no-effect");
        p.Tick();
        Assert(!p.Charge(ids[0]) && p.Charge(Guid.NewGuid()), "definitive receipt frees capacity without reusing its key");
        p.Epoch++;
        Assert(!p.Query(ids[1]) && !p.Charge(ids[1]) && p.Charge(Guid.NewGuid()),
            "old unresolved keys cannot cross epochs, but an abandoned epoch cannot fill the new one");
    });

    private static void VerifyWorldOperationLifetimeBudget() => WithRuntimeAssembly(asm =>
    {
        var p = new WorldOperationProbe(asm);
        string firstWorld = p.World; Guid firstId = Guid.NewGuid();
        for (int world = 0; world < 8; ++world)
        {
            for (int group = 0; group < 8; ++group)
            {
                for (int i = 0; i < 16; ++i)
                    Assert(p.Charge(world == 0 && group == 0 && i == 0 ? firstId : Guid.NewGuid()), "scoped pending write");
                p.TimeoutTick();
            }
            p.World = Guid.NewGuid().ToString("N");
        }
        Assert(p.Packets.Count == 1024 && !p.Charge(Guid.NewGuid()) && p.Query(Guid.NewGuid()),
            "lifetime cap stops only new writes and never silently evicts ambiguity");
        p.Tick(ending: true);
        p.World = firstWorld;
        Assert(!p.Charge(firstId) && p.Query(firstId) && p.Reply(firstId, "Conflict", p.Route),
            "the original scope can still resolve the oldest key at lifetime capacity");
        p.Tick();
        p.World = Guid.NewGuid().ToString("N");
        Assert(p.Charge(Guid.NewGuid()), "a durable conflict frees one process write slot");
    });

    private static void VerifyWorldOperationReceiptLane()
    {
        WithRuntimeAssembly(asm =>
        {
            var client = asm.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
            var lane = client.GetMethod("IsModWorldOperationReceiptLane", V5Static);
            var method = lane.GetParameters()[1].ParameterType;
            var peer = asm.GetType("SailwindCoop.Net.PeerExt", true);
            byte interactive = (byte)peer.GetField("InteractiveChannel").GetRawConstantValue();
            foreach (var value in Enum.GetValues(method))
                for (byte channel = 0; channel < 4; channel++)
                    Assert((bool)lane.Invoke(null, new object[] { channel, value }) ==
                        (channel == interactive && value.ToString() == "ReliableOrdered"), "receipt lane");
        });
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var clientType = plugin.MainModule.GetType("SailwindCoop.Runtime.DedicatedClientSession");
        var ingress = clientType.Methods.Single(m => m.Name.EndsWith(".OnNetworkReceive", StringComparison.Ordinal));
        Assert(ingress.Body.Instructions.Any(i => i.Operand is MethodReference m &&
            m.Name == "IsModWorldOperationReceiptLane"), "the actual receive boundary must enforce the lane");
    }

    private static void VerifyWorldOperationLiveWiring()
    {
        WithRuntimeAssembly(asm =>
        {
            object handle = V5Register(asm, "com.smoke.v5worldoperations");
            object world = WorldOperationProbe.Value(handle, "World");
            Assert(!(bool)WorldOperationProbe.Value(world, "IsAvailable"), "genuine Solo has no native atomic transaction fallback");
        });
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var runtime = plugin.MainModule.GetType("SailwindCoop.ModApi.ModApiRuntime");
        var port = runtime.NestedTypes.Single(t => t.Name == "ModWorldOperationsPort");
        bool Calls(TypeDefinition t, string method, string target) => t.Methods.Single(m => m.Name == method)
            .Body.Instructions.Any(i => i.Operand is MethodReference c && c.Name == target);
        Assert(Calls(port, "TryGetRoute", "IsGameplayConnected") && Calls(port, "TryGetRoute", "TryGetNegotiated") &&
            Calls(port, "TryGetRoute", "WithActiveLease") && Calls(port, "ObserveItemRevision", "TryGet") &&
            Calls(port, "TrySend", "Send"), "mutations attach to the published WorldServer and canonical slot, not the native game");
        Assert(Calls(runtime, "OnReliablePacket", "IsWorldOperationMessage") && Calls(runtime, "OnWorldOperationPacket", "IsServerPeer") &&
            Calls(runtime, "SendReliableInternal", "IsWorldOperationMessage") &&
            Calls(runtime, "OnSessionTeardown", "CollectWorldOperations"), "reserved packets have one verified ingress and teardown drains the callbacks");
    }
}
