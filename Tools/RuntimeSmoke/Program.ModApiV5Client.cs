using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.Remoting.Messaging;
using System.Runtime.Remoting.Proxies;

internal static partial class Program
{
    /// <summary>Implements one of the plugin's internal interfaces with a function, so the smoke can stand in for the game.</summary>
    private class V5Port : RealProxy
    {
        private readonly Type _contract;
        private readonly Func<string, object[], object> _answer;
        internal V5Port(Type contract, Func<string, object[], object> answer) : base(contract) { _contract = contract; _answer = answer; }

        public override IMessage Invoke(IMessage message)
        {
            var call = (IMethodCallMessage)message;
            object[] args = call.Args;
            if (call.MethodName == "GetType") return new ReturnMessage(_contract, args, 0, call.LogicalCallContext, call);
            try { return new ReturnMessage(_answer(call.MethodName, args), args, args.Length, call.LogicalCallContext, call); }
            catch (Exception e) { return new ReturnMessage(e, call); }
        }
    }

    private static object V5Call(object target, string method, params object[] args)
    {
        MethodInfo found = target.GetType().GetMethods(V5Instance).SingleOrDefault(m => m.Name == method && m.GetParameters().Length == args.Length);
        if (found == null) throw new Exception(target.GetType().Name + "." + method + " is missing");
        try { return found.Invoke(target, args); }
        catch (TargetInvocationException e) { throw e.InnerException; }
    }

    private static object V5Key(Assembly asm, string kind, params object[] args)
    {
        Type type = asm.GetType("SailwindCoop.ModApi.ModStateKeyRef");
        Assert(type != null, "ModStateKeyRef is missing");
        return type.GetMethod(kind).Invoke(null, args);
    }

    private static object V5Register(Assembly asm, string guid, bool self = true)
    {
        Type specType = asm.GetType("SailwindCoop.ModApi.ModRegistrationSpec", true);
        object spec = Activator.CreateInstance(specType);
        specType.GetProperty("ModGuid").SetValue(spec, guid);
        specType.GetProperty("ModVersion").SetValue(spec, "1.0.0");
        specType.GetProperty("SynchronizesItself").SetValue(spec, self);
        return asm.GetType("SailwindCoop.ModApi.ModApiRuntime", true).GetMethod("RegisterMod", V5Static).Invoke(null, new[] { spec });
    }

    private static object V5Vector(Assembly asm, float x, float y, float z) =>
        Activator.CreateInstance(asm.GetType("SailwindCoop.ModApi.ModPlayerInfo", true).GetField("RealPosition").FieldType, x, y, z);

    /// <summary>Subscribes a recorder to an event with two arguments of the plugin's own types.</summary>
    private static void V5Listen(object target, string name, Action<object, object> record)
    {
        EventInfo ev = target.GetType().GetEvent(name, V5Instance);
        Assert(ev != null, name + " is missing");
        Type[] args = ev.EventHandlerType.GetGenericArguments();
        MethodInfo relay = typeof(Program).GetMethod("V5Relay", V5Static).MakeGenericMethod(args);
        ev.AddEventHandler(target, (Delegate)relay.Invoke(null, new object[] { record }));
    }

    private static Action<TFirst, TSecond> V5Relay<TFirst, TSecond>(Action<object, object> record) => (a, b) => record(a, b);

    private static void VerifyModApiV5Scopes() => WithRuntimeAssembly(asm =>
    {
        Type serviceType = asm.GetType("SailwindCoop.ModApi.ModScopeService");
        Assert(serviceType != null, "ModScopeService is missing");
        Type runtime = asm.GetType("SailwindCoop.ModApi.ModApiRuntime", true);
        Type wire = asm.GetType("SailwindCoop.Net.ModScopeWire", true);
        Guid me = Guid.NewGuid(), mate = Guid.NewGuid(), stranger = Guid.NewGuid();
        object global = V5Key(asm, "Global"), farm = V5Key(asm, "Scene", "farm"), other = V5Key(asm, "Scene", "other");
        object boat = V5Key(asm, "Vessel", (ushort)3), item = V5Key(asm, "Item", 77u), self = V5Key(asm, "Player", me);
        object[] all = { global, farm, boat, item, self, V5Key(asm, "Player", stranger) };
        Assert(farm.Equals(V5Key(asm, "Scene", " farm ")) && !farm.Equals(other) && !global.Equals(default), "Keys compare by content");

        // A server can advertise the endpoint globally, but only the local acknowledgement
        // decides whether this particular participant may use that mod.
        Type endpointType = asm.GetType("SailwindCoop.ModApi.ModEndpointRegistry", true);
        object endpoints = Activator.CreateInstance(endpointType);
        Type entryType = asm.GetType("SailwindCoop.Net.NegotiatedModApiEntry", true);
        object endpointDelta = V5New(asm.GetType("SailwindCoop.Net.ModStateDeltaEntry", true),
            "Value", new byte[] { 1, 1, 0, 9, 0, 0, 0, 1, 0 });
        void Advertise(uint flags)
        {
            object row = V5New(entryType, "ModId", 9u, "SchemaVersion", (ushort)1, "NegotiatedFlags", flags);
            V5Call(endpoints, "ResetForDedicatedHandshake", V5Array(entryType, row), 5u, me);
            V5Call(endpoints, "ApplySystemServerEndpointsEntry", endpointDelta);
        }
        bool SeesEndpoint() => (bool)V5Call(endpoints, "HasServerEndpoint", 9u) &&
            (ushort)V5Call(endpoints, "GetServerEndpointSchemaVersion", 9u) == 1 &&
            (bool)V5Call(endpoints, "HasActiveRemotePeer", 9u, (ushort)1, 5u) &&
            (bool)V5Call(endpoints, "IsPeerCompatible", 9u, (ushort)1, 1u);
        Advertise(1u); Assert(SeesEndpoint(), "An optional mod sees its advertised endpoint");
        Advertise(0x200u | 1u | 0x400u);
        Assert(!(bool)V5Call(endpoints, "HasServerEndpoint", 9u) &&
            (ushort)V5Call(endpoints, "GetServerEndpointSchemaVersion", 9u) == 0 &&
            !(bool)V5Call(endpoints, "HasActiveRemotePeer", 9u, (ushort)1, 5u) &&
            !(bool)V5Call(endpoints, "IsPeerCompatible", 9u, (ushort)1, 1u),
            "A later endpoint advertisement cannot reactivate a locally inactive mod");
        Advertise(1u); Assert(SeesEndpoint(), "A fresh active negotiation restores the endpoint");

        // The registered handle: Solo, then a session that has not started yet.
        object scopes = V5Register(asm, "com.smoke.v5scopes").GetType().GetProperty("Scopes").GetValue(V5Register(asm, "com.smoke.v5scopes"));
        bool Handle(object key) => (bool)V5Call(scopes, "IsAuthorityFor", key);
        Assert(all.All(Handle), "Solo owns everything");
        runtime.GetMethod("OnDedicatedHandshakeAck", V5Static).Invoke(null, new object[] { null, 5u, me });
        Assert(!all.Any(Handle), "Nothing is owned while joining");
        runtime.GetMethod("OnSessionTeardown", V5Static).Invoke(null, new object[] { "smoke" });
        Assert(all.All(Handle), "Solo owns everything again");

        // The same service with a stand-in for the game and the server.
        bool solo = false, ready = false, simulates = false, ownsItem = false, deckOwned = false;
        var sent = new List<string>();
        var queue = new Queue<Action>();
        Type portType = asm.GetType("SailwindCoop.ModApi.IModScopePort", true);
        object Answer(string method, object[] args)
        {
            switch (method)
            {
                case "get_IsSolo": return solo;
                case "get_IsReady":
                case "get_HasPublishedWorldSession": return ready;
                case "get_LocalPlayerId": return me;
                case "get_SimulatedBoats": return simulates ? new ushort[] { 3 } : new ushort[0];
                case "SimulatesBoat": return simulates && (ushort)args[0] == 3;
                case "ItemExists": return true;
                case "ControlsItem": return ownsItem && (uint)args[0] == 77u || deckOwned && (uint)args[0] >= 1000u && (uint)args[0] < 1064u;
                case "IsCrewmate": return (Guid)args[0] == mate;
                case "ToReal": return args[0];
                case "Post": queue.Enqueue((Action)args[0]); return null;
                case "Send":
                    ushort subType = (ushort)args[0].GetType().GetField("SubType").GetValue(args[0]);
                    var payload = (byte[])args[0].GetType().GetField("Payload").GetValue(args[0]);
                    object[] read = subType == 103 ? new object[] { payload, 0u, "", 0f, 0f, 0f, false } : new object[] { payload, 0u, false };
                    Assert((bool)wire.GetMethod(subType == 103 ? "TryReadSceneRequest" : "TryReadExecutorReady", V5Static).Invoke(null, read), "Readable request");
                    Assert((uint)read[1] == 9u, "The request names the mod");
                    sent.Add(subType == 103 ? (string)read[2] + "@" + read[3] + (((bool)read[6]) ? "+" : "-") : "ready=" + read[2]);
                    return null;
                default: throw new Exception("Unexpected call " + method);
            }
        }
        object port = new V5Port(portType, Answer).GetTransparentProxy();
        object service = Activator.CreateInstance(serviceType, V5Instance, null, new[] { 9u, "com.smoke.v5scopes", port }, null);
        var events = new List<string>();
        V5Listen(service, "AuthorityChanged", (key, granted) =>
            events.Add((key.Equals(global) ? "world" : key.Equals(farm) ? "farm" : key.Equals(boat) ? "boat" : key.Equals(item) ? "item" : "?") + ((bool)granted ? "+" : "-")));
        bool Owns(object key) => (bool)V5Call(service, "IsAuthorityFor", key);
        void Tick()
        {
            V5Call(service, "Tick", 1f);
            while (queue.Count > 0) queue.Dequeue()();
        }
        void Expect(string what, params string[] expected)
        {
            Tick(); Tick();
            Assert(events.OrderBy(e => e, StringComparer.Ordinal).SequenceEqual(expected), what + ": " + string.Join(",", events));
            events.Clear();
        }
        void ExpectSent(string what, params string[] expected)
        {
            Assert(sent.OrderBy(s => s).SequenceEqual(expected.OrderBy(s => s)), what + ": " + string.Join(",", sent));
            sent.Clear();
        }
        void Grant(object scope, string key, bool granted) =>
            V5Call(service, "OnAuthorityMessage", Enum.ToObject(asm.GetType("SailwindCoop.Net.ModStateScope", true), scope), key, granted);

        V5Call(service, "SetWorldExecutorReady", true);
        var place = (IDisposable)V5Call(service, "AcquireScene", "farm", V5Vector(asm, 10f, 0f, 0f));
        var again = (IDisposable)V5Call(service, "AcquireScene", "farm", V5Vector(asm, 99f, 0f, 0f));
        Assert(!Owns(item), "Not in the world yet");
        Expect("Joining changes nothing");
        ExpectSent("Nothing can be sent while joining");

        ready = true;
        Expect("The server has not answered yet");
        ExpectSent("Requests follow the session start", "ready=True", "farm@10+");
        Assert(!Owns(global) && !Owns(farm) && !Owns(boat) && !Owns(item) && Owns(self) && !Owns(all[5]), "Only the own player state is certain");

        Grant(V5Scope(asm, "Global"), "", true);
        Grant(V5Scope(asm, "Scene"), "farm", true);
        simulates = ownsItem = true;
        Assert(Owns(global) && Owns(farm) && !Owns(other) && Owns(boat) && Owns(item), "Granted state is owned at once");
        Expect("One event for each change", "boat+", "farm+", "item+", "world+");
        Grant(V5Scope(asm, "Scene"), "farm", true);
        Expect("A repeated answer is no change");

        Assert((bool)V5Call(service, "IsCrewmate", me) && (bool)V5Call(service, "IsCrewmate", mate) && !(bool)V5Call(service, "IsCrewmate", stranger),
            "The crew includes the player");

        // The link drops; the same world is joined again.
        ready = false;
        Assert(!new[] { global, farm, boat, item, self }.Any(Owns), "Nothing is owned while reconnecting");
        V5Call(service, "Reset");
        simulates = ownsItem = false;
        Expect("The lost responsibility is reported", "farm-", "world-");
        ready = true;
        Expect("Old answers do not survive a reconnect");
        ExpectSent("Requests are sent again", "ready=True", "farm@10+");

        again.Dispose();
        ExpectSent("The place is still in use");
        Grant(V5Scope(asm, "Scene"), "farm", true);
        Expect("The place is granted again", "farm+");
        place.Dispose(); place.Dispose();
        ExpectSent("The last user releases the place", "farm@10-");
        Assert(Owns(farm), "The server may still need this player for another visitor of the group");
        Grant(V5Scope(asm, "Scene"), "farm", false);
        Expect("The server ends it", "farm-");
        Grant(V5Scope(asm, "Global"), "", true);
        Expect("The world is granted again", "world+");
        V5Call(service, "SetWorldExecutorReady", true);
        V5Call(service, "SetWorldExecutorReady", false);
        ExpectSent("Only a change of readiness is sent", "ready=False");
        Expect("A player who is not ready stops at once", "world-");
        V5Call(service, "SetWorldExecutorReady", true); // Too fast for the server to have chosen somebody else.
        ExpectSent("Ready again", "ready=True");
        Expect("The grant is still valid", "world+");

        // The network budget is for shore watches, never ordinary on-vessel
        // notifications; mod bindings must see every retained item's transition.
        for (uint id = 1000; id < 1064; id++)
            Assert(!Owns(V5Key(asm, "Item", id)), "Observed vessel item starts unowned");
        deckOwned = true;
        Expect("All 64 on-vessel keys report acquisition", Enumerable.Repeat("?+", 64).ToArray());
        deckOwned = false;
        Expect("All 64 on-vessel keys report withdrawal", Enumerable.Repeat("?-", 64).ToArray());

        solo = true;
        Assert(all.All(Owns), "Solo owns everything");
    });

    private static byte V5Scope(Assembly asm, string name) =>
        (byte)Enum.Parse(asm.GetType("SailwindCoop.Net.ModStateScope", true), name);

    private static Func<TKey, TResult> V5Func<TKey, TResult>(Func<object, object> body) => key => (TResult)body(key);
    private static Action<TKey, byte[], double> V5Apply<TKey>(Action<object, byte[], double> body) => (key, data, hours) => body(key, data, hours);

    private static object V5Binding(Assembly asm, Func<object, byte[]> capture, Action<object, byte[], double> apply, Func<object, bool> canApply = null, Action reset = null)
    {
        Type type = asm.GetType("SailwindCoop.ModApi.ModStateBinding");
        Assert(type != null, "ModStateBinding is missing");
        Type key = asm.GetType("SailwindCoop.ModApi.ModStateKeyRef", true);
        object binding = Activator.CreateInstance(type);
        object Func(Type result, Func<object, object> body) =>
            typeof(Program).GetMethod("V5Func", V5Static).MakeGenericMethod(key, result).Invoke(null, new object[] { body });
        type.GetProperty("Capture").SetValue(binding, Func(typeof(byte[]), k => capture(k)));
        type.GetProperty("Apply").SetValue(binding, typeof(Program).GetMethod("V5Apply", V5Static).MakeGenericMethod(key).Invoke(null, new object[] { apply }));
        if (canApply != null) type.GetProperty("CanApply").SetValue(binding, Func(typeof(bool), k => canApply(k)));
        if (reset != null) type.GetProperty("Reset").SetValue(binding, reset);
        return binding;
    }

    private static byte[] V5Stored(double hours, params byte[] data) =>
        new byte[] { 1 }.Concat(BitConverter.GetBytes(hours)).Concat(data).ToArray();

    private static void VerifyModApiV5Binding() => WithRuntimeAssembly(asm =>
    {
        Type coreType = asm.GetType("SailwindCoop.ModApi.ModStateBindingCore");
        Assert(coreType != null, "ModStateBindingCore is missing");
        Type portType = asm.GetType("SailwindCoop.ModApi.IModStateBindingPort", true);
        Type statusType = asm.GetType("SailwindCoop.Net.OperationReceiptStatus", true);
        object Enumeration(string type, object value) => Enum.ToObject(asm.GetType(type, true), value);

        var denied = new HashSet<object>();
        var unloaded = new HashSet<object>();
        var writes = new List<string>();          // "key=value?expected", one entry for each transaction, joined by "|".
        var payloads = new List<byte[]>();
        var requests = new List<Guid>();
        var warnings = new List<string>();
        int faults = 0;
        object Answer(string method, object[] args)
        {
            switch (method)
            {
                case "IsAuthorityFor": return !denied.Contains(args[0]);
                case "IsLoaded": return !unloaded.Contains(args[0]);
                case "Fault": faults++; return null;
                case "Warn": warnings.Add((string)args[0]); return null;
                case "Submit":
                    var parts = new List<string>();
                    foreach (object write in (System.Collections.IEnumerable)args[0])
                    {
                        object Read(string name) => write.GetType().GetField(name, V5Instance).GetValue(write);
                        var value = (byte[])Read("Value");
                        payloads.Add(value);
                        parts.Add(Read("Key") + "/" + Read("KeyId") + "=" + (value == null ? "-" : string.Join(".", value.Skip(9))) + "?" + Read("ExpectedRevision"));
                    }
                    writes.Add(string.Join("|", parts));
                    requests.Add(Guid.NewGuid());
                    return requests.Last();
                default: throw new Exception("Unexpected call " + method);
            }
        }
        object core = Activator.CreateInstance(coreType, V5Instance, null, new[] { new V5Port(portType, Answer).GetTransparentProxy() }, null);

        var local = new Dictionary<object, byte[]>();
        var applied = new List<string>();
        int captures = 0, resets = 0;
        Action<object> onCapture = null, onApply = null;
        object binding = V5Binding(asm,
            key => { captures++; onCapture?.Invoke(key); return local.TryGetValue(key, out byte[] value) ? value : null; },
            (key, data, hours) =>
            {
                applied.Add(key + "=" + (data == null ? "-" : string.Join(".", data)) + "+" + hours);
                onApply?.Invoke(key);
                if (data == null) local.Remove(key); else local[key] = data;
            },
            reset: () => { resets++; local.Clear(); });
        foreach (string scope in new[] { "Item", "Scene", "Global" })
            V5Call(core, "Bind", Enumeration("SailwindCoop.Net.ModStateScope", V5Scope(asm, scope)), (ushort)1, binding);

        double hour = 10.0; float time = 100f;
        void Tick(float seconds = 0.1f) { time += seconds; V5Call(core, "Tick", hour, time); }
        void Run(int seconds) { for (int i = 0; i < seconds * 10; i++) Tick(); }
        bool Mark(object key) => (bool)V5Call(core, "MarkChanged", key, (ushort)1);
        void Stored(object key, uint revision, byte[] value) => V5Call(core, "OnStored", key, (ushort)1, value, revision, value == null);
        void Receipt(string status, uint[] revisions = null, int back = 1) =>
            V5Call(core, "OnReceipt", requests[requests.Count - back], Enum.Parse(statusType, status), revisions);
        void Wrote(string what, params string[] expected)
        {
            Assert(writes.SequenceEqual(expected), what + ": " + string.Join(" ; ", writes));
            writes.Clear();
        }
        void Got(string what, params string[] expected)
        {
            Assert(applied.SequenceEqual(expected), what + ": " + string.Join(" ; ", applied));
            applied.Clear();
        }
        object Item(uint id) => V5Key(asm, "Item", id);
        Tick();

        // Ten changes within a second become one write of the last value.
        object a = Item(1u);
        for (byte i = 1; i <= 10; i++) { local[a] = new[] { i }; Assert(Mark(a), "The owner may change it"); Tick(0.05f); }
        Run(3);
        Wrote("One write for ten changes", "Item:1/1=10?0");
        Assert(payloads[0][0] == 1 && BitConverter.ToDouble(payloads[0], 1) == 10.0, "The value carries its format and the game hour");
        local[a] = new byte[] { 11 }; Assert(Mark(a), "A change during a write is accepted");
        Run(3);
        Wrote("The next write waits for the answer");
        Receipt("Applied", new uint[] { 5u });
        Stored(a, 5u, payloads[0]); // The server sends the own write back.
        Run(3);
        Wrote("The answer names the next expected version", "Item:1/1=11?5");
        Stored(a, 6u, payloads[1]); Receipt("Applied", new uint[] { 6u });
        Run(1);
        Got("The own value is not applied again");

        // Somebody else is responsible.
        object b = Item(2u);
        denied.Add(b); local[b] = new byte[] { 1 };
        Assert(!Mark(b), "Only the responsible player writes"); Run(3);
        Wrote("Nothing is written without responsibility");

        // A value for an object that is not loaded yet; time passes in the meantime.
        object c = Item(3u);
        unloaded.Add(c); hour = 10.0;
        Stored(c, 7u, V5Stored(10.0, 42)); Run(3);
        Got("Not loaded yet");
        Assert(!Mark(c), "An owner reads the stored value before the first change");
        hour = 34.0; unloaded.Remove(c); Run(3);
        Got("Applied once, with the hours that passed", "Item:3=42+24");
        Assert(Mark(c), "Now the owner may change it");
        Run(2); Wrote("The change follows the stored version", "Item:3/1=42?7"); Receipt("Applied", new uint[] { 8u });
        V5Call(core, "OnObjectLoaded", c); Run(1);
        Got("A new object for the same item gets the state again", "Item:3=42+0");

        // Apply that reports a change of its own.
        bool marked = true;
        onApply = key => marked = Mark(key);
        Stored(c, 9u, V5Stored(34.0, 43)); Run(3); onApply = null;
        Got("Applied", "Item:3=43+0");
        Assert(!marked, "MarkChanged inside Apply is ignored");
        Wrote("Apply never causes a write");

        // Two owners changed the same key: the server's value wins, the other keys of the transaction are kept.
        local[a] = new byte[] { 12 }; local[c] = new byte[] { 44 };
        Assert(Mark(a) && Mark(c), "Both change"); Run(2);
        Wrote("Changes travel together", "Item:1/1=12?6|Item:3/1=44?9");
        Receipt("Conflict", new uint[] { 6u, 10u });
        Assert(!Mark(c), "The local value is out of date");
        Run(2);
        Wrote("Only the key without a conflict is repeated", "Item:1/1=12?6");
        Receipt("Applied", new uint[] { 11u });
        Stored(c, 10u, V5Stored(34.0, 99)); Run(3);
        Got("The server's value is applied", "Item:3=99+0");
        Wrote("The rejected change is not repeated");
        Assert(Mark(c), "Changes are possible again"); Run(2);
        Wrote("From the server's version", "Item:3/1=99?10"); Receipt("Applied", new uint[] { 12u });

        // The value arrives before the conflict answer.
        local[c] = new byte[] { 45 }; Mark(c); Run(2); writes.Clear();
        Stored(c, 13u, V5Stored(34.0, 98)); Receipt("Conflict", new uint[] { 13u }); Run(3);
        Got("Applied once", "Item:3=98+0"); Wrote("No repeat");

        // Exceptions in the mod.
        onApply = key => throw new InvalidOperationException("smoke");
        faults = 0;
        Stored(a, 14u, V5Stored(34.0, 50)); Run(4);
        Assert(applied.Count == 1 && faults == 1, "A failed Apply is not repeated at once");
        captures = 0;
        Assert(!Mark(a), "The key stays closed until Apply succeeds"); Run(4);
        Assert(applied.Count == 2 && captures == 0, "Repeated after five seconds, nothing captured");
        Wrote("The stored value stays intact");
        onApply = null; applied.Clear(); Run(6);
        Got("The next attempt succeeds", "Item:1=50+0");
        onCapture = key => throw new InvalidOperationException("smoke");
        Assert(Mark(a), "Open again"); captures = 0; Run(5); onCapture = null; Run(2);
        Assert(captures == 1, "A failed Capture waits for the next change");
        Wrote("Nothing is written after a failed Capture");
        Assert(Mark(a), "The next change"); Run(2); Wrote("It is written", "Item:1/1=50?14"); Receipt("Applied", new uint[] { 15u });

        // Size limit.
        warnings.Clear();
        local[a] = new byte[8184]; Mark(a); Run(3);
        Wrote("Too large"); Assert(warnings.Count == 1 && warnings[0].Contains("8183") && warnings[0].Contains("Item:1"), "The reason is logged: " + string.Join(";", warnings));
        local[a] = new byte[8183]; Mark(a); Run(3);
        Assert(writes.Count == 1 && payloads.Last().Length == 8192, "The largest value fits"); writes.Clear(); Receipt("Applied", new uint[] { 16u });

        // An unknown format is left alone.
        warnings.Clear();
        Stored(a, 17u, new byte[] { 2, 1, 2, 3 }); Stored(a, 18u, new byte[] { 2 }); Run(6);
        Got("An unknown format is not applied"); Assert(!Mark(a) && warnings.Count == 1, "Nor overwritten, and reported once");
        Stored(a, 19u, V5Stored(34.0, 7)); Run(1); Got("A known value repairs it", "Item:1=7+0");

        // Losing responsibility sends the rest at once; a refusal restores the server's value.
        object farm = V5Key(asm, "Scene", "farm");
        Stored(farm, 20u, V5Stored(34.0, 1)); Run(1); applied.Clear();
        local[farm] = new byte[] { 2 }; Mark(farm);
        denied.Add(farm); V5Call(core, "OnAuthorityChanged", farm, false);
        Wrote("The last change is sent immediately", "Scene:farm/1=2?20");
        Assert(!Mark(farm), "The former owner is done");
        Receipt("Rejected"); Run(2);
        Got("The refused change is taken back", "Scene:farm=1+0");
        Wrote("And not repeated");
        denied.Remove(farm);

        // A refusal for the current owner is repeated, more slowly and on its own.
        local[farm] = new byte[] { 3 }; Mark(farm); local[a] = new byte[] { 8 }; Mark(a); Run(2); writes.Clear();
        Receipt("Rejected"); Run(4);
        Assert(writes.Count == 2 && writes.All(w => !w.Contains("|")), "Repeated separately: " + string.Join(" ; ", writes)); writes.Clear();
        Receipt("Applied", new uint[] { 21u }); Receipt("Applied", new uint[] { 22u }, back: 2); Run(2);

        // Removal, by the owner and by the server.
        local.Remove(farm); Mark(farm); Run(2);
        Assert(writes.Count == 1 && writes[0].StartsWith("Scene:farm/1=-?"), "Null removes the entry: " + string.Join(";", writes)); writes.Clear();
        Receipt("Applied", new uint[] { 30u });
        local[farm] = new byte[] { 4 }; Mark(farm); Run(2); Wrote("A removed entry starts over", "Scene:farm/1=4?0"); Receipt("Applied", new uint[] { 31u });
        Stored(farm, 32u, null); Run(1); Got("The server removed it", "Scene:farm=-+0");
        Mark(farm); Run(2); Wrote("Nothing to remove");

        // The echoed delete can precede its acknowledgement on another lane. It must not
        // discard a new local edit that is already waiting behind that transaction.
        Stored(farm, 33u, V5Stored(34.0, 5)); Run(1); applied.Clear();
        local.Remove(farm); Assert(Mark(farm), "Remove the old value"); Run(2);
        Wrote("Remove the old value", "Scene:farm/1=-?33");
        local[farm] = new byte[] { 6 }; Assert(Mark(farm), "The replacement waits behind the delete");
        Stored(farm, 34u, null); Receipt("Applied", new uint[] { 34u }); Run(2);
        Got("An own deletion does not override the replacement");
        Wrote("The queued replacement recreates the key", "Scene:farm/1=6?0");
        byte[] oldPayload = (byte[])payloads.Last().Clone();
        Receipt("Applied", new uint[] { 35u });
        Stored(farm, 36u, V5Stored(34.0, 7)); Run(1); Got("Another writer updates the value", "Scene:farm=7+0");
        Stored(farm, 37u, oldPayload); Run(1);
        Got("A later remote value matching a completed write is not its echo", "Scene:farm=6+0");

        local[farm] = new byte[] { 9 }; Mark(farm); Run(2);
        Wrote("Submit before another writer", "Scene:farm/1=9?37");
        byte[] samePayload = (byte[])payloads.Last().Clone();
        local[farm] = new byte[] { 10 }; Mark(farm);
        Stored(farm, 38u, samePayload); Receipt("Conflict", new uint[] { 38u }); Run(2);
        Got("A matching delta from the winning writer is applied after our conflict", "Scene:farm=9+0");
        Wrote("No second write after losing the race");

        // At most sixteen keys in one transaction.
        for (uint i = 100; i < 120; i++) { local[Item(i)] = new byte[] { 1 }; Assert(Mark(Item(i)), "Many keys"); }
        Run(3);
        Assert(writes.Select(w => w.Split('|').Length).OrderByDescending(n => n).SequenceEqual(new[] { 16, 4 }), "Sixteen keys at most: " + writes.Count); writes.Clear();

        // The end of the session.
        Guid old = requests.Last();
        V5Call(core, "EndSession");
        Assert(resets == 3 && local.Count == 0, "Every binding is reset");
        V5Call(core, "OnReceipt", old, Enum.Parse(statusType, "Conflict"), null); Run(3);
        Got("Old answers have no effect"); Wrote("And cause no write");
        Stored(a, 1u, V5Stored(34.0, 5)); Run(1);
        Got("The next world starts from its own versions", "Item:1=5+0");
        Assert(faults >= 2, "Errors of the mod are counted against it");

        // A server clock packet or disconnect can precede an immediate authority-loss flush.
        // No guessed stamp when no current sample; the newer cut is not replaced by the last Tick's hours.
        double? flushHour = null;
        var freshPort = new V5Port(portType, Answer).GetTransparentProxy();
        object flushCore = Activator.CreateInstance(coreType, V5Instance, null,
            new object[] { freshPort, new Func<double?>(() => flushHour) }, null);
        V5Call(flushCore, "Bind", Enumeration("SailwindCoop.Net.ModStateScope", V5Scope(asm, "Item")), (ushort)1, binding);
        local[a] = new byte[] { 81 };
        V5Call(flushCore, "Tick", 10.0, 100f);
        Assert((bool)V5Call(flushCore, "MarkChanged", a, (ushort)1), "Stage a duration before authority change");
        int beforeFlush = payloads.Count;
        V5Call(flushCore, "OnAuthorityChanged", a, false);
        Assert(payloads.Count == beforeFlush, "No flush uses a lost session's cached hours");
        flushHour = 14.5;
        V5Call(flushCore, "OnAuthorityChanged", a, false);
        Assert(payloads.Count == beforeFlush + 1 && BitConverter.ToDouble(payloads.Last(), 1) == 14.5 &&
            payloads.Last().Last() == 81, "The immediate capture and header use the new world cut, not the previous tick");

        // A newly assigned owner must not save against a future value that it hasn't applied yet.
        double projected = -1;
        var ordered = V5Binding(asm, _ => new byte[] { 95 }, (_, data, elapsed) => projected = elapsed);
        ordered.GetType().GetProperty("WaitForWriteClock", V5Instance).SetValue(ordered, true);
        V5Call(flushCore, "Bind", Enumeration("SailwindCoop.Net.ModStateScope", V5Scope(asm, "Item")), (ushort)7, ordered);
        denied.Remove(a);
        V5Call(flushCore, "OnStored", a, (ushort)7, V5Stored(50, 93), 1u, false);
        V5Call(flushCore, "Tick", 48.0, 101f);
        V5Call(flushCore, "OnAuthorityChanged", a, true);
        Assert(!(bool)V5Call(flushCore, "MarkChanged", a, (ushort)7) && projected == -1,
            "The newly assigned holder cannot overwrite a future baseline before its matching clock cut");
        V5Call(flushCore, "Tick", 51.0, 102f);
        Assert(projected == 1 && (bool)V5Call(flushCore, "MarkChanged", a, (ushort)7),
            "After the matching clock the real authority can write and receives the original nonnegative elapsed contract");

        // A callback can synchronously unregister, rebind or end the session. A clock-ordered view
        // is not current while Apply is executing or after a retired callback returns.
        object orderedCore = Activator.CreateInstance(coreType, V5Instance, null, new object[] { freshPort }, null);
        object itemScope = Enumeration("SailwindCoop.Net.ModStateScope", V5Scope(asm, "Item"));
        Func<object, object> asOrdered = x => { x.GetType().GetProperty("WaitForWriteClock", V5Instance).SetValue(x, true); return x; };
        Action<ushort, object> bindOrdered = (id, x) => V5Call(orderedCore, "Bind", itemScope, id, x);
        Func<ushort, Func<uint, bool>> view = id => (Func<uint, bool>)V5Call(orderedCore, "OpenClockOrderedItemView", id, new Func<bool>(() => true));
        const ushort ko = 8; int staleApplies = 0;
        var replacement = asOrdered(V5Binding(asm, _ => null, (_, data, elapsed) => {}));
        var replacedCanApply = asOrdered(V5Binding(asm, _ => null, (_, data, elapsed) => staleApplies++,
            _ => { bindOrdered(ko, replacement); return true; }));
        bindOrdered(ko, replacedCanApply);
        var retired = view(ko);
        V5Call(orderedCore, "OnStored", a, ko, V5Stored(3, 5), 1u, false);
        V5Call(orderedCore, "Tick", 4d, 1f);
        Assert(staleApplies == 0 && !retired(1), "Rebind inside CanApply cannot publish the discarded item state");

        Func<uint, bool> during = null; bool wasHidden = false;
        int allApplies = 0;
        var reentrantApply = asOrdered(V5Binding(asm, _ => null, (_, data, elapsed) => {
            allApplies++;
            if (allApplies != 1) return;
            wasHidden = !during(1);
            V5Call(orderedCore, "OnStored", a, ko, V5Stored(9, 6), 2u, false);
        }, _ => true));
        bindOrdered(ko, reentrantApply); during = view(ko);
        V5Call(orderedCore, "OnStored", a, ko, V5Stored(4, 5), 1u, false);
        V5Call(orderedCore, "Tick", 5d, 2f);
        Assert(allApplies == 1 && wasHidden && !during(1), "A newer revision during Apply stays pending; the old completion cannot mark it current");
        V5Call(orderedCore, "Tick", 9d, 3f);
        Assert(allApplies == 2 && during(1), "Only the new normal Apply publishes the current view");

        int beforeRebindCapture = payloads.Count;
        var reentrantCapture = asOrdered(V5Binding(asm, _ => { bindOrdered(ko, replacement); return new byte[] { 70 }; }, (_, data, elapsed) => {}));
        bindOrdered(ko, reentrantCapture);
        Assert((bool)V5Call(orderedCore, "MarkChanged", a, ko), "A legitimately dirty item can enter Capture");
        V5Call(orderedCore, "Tick", 10d, 6f);
        Assert(payloads.Count == beforeRebindCapture, "Only the exact live ordered binding can submit a captured value");

        // The second Capture changes the earlier already-captured binding. Keep the compatible
        // batch member; no retired temporal value leaves the old session/binding in its transaction.
        const ushort firstKey = 9, secondKey = 10;
        bindOrdered(firstKey, asOrdered(V5Binding(asm, _ => new byte[] { 91 }, (_, data, elapsed) => {})));
        bindOrdered(secondKey, asOrdered(V5Binding(asm, _ => { bindOrdered(firstKey, replacement); return new byte[] { 92 }; }, (_, data, elapsed) => {})));
        V5Call(orderedCore, "MarkChanged", a, firstKey);
        V5Call(orderedCore, "Tick", 10d, 6.1f);
        V5Call(orderedCore, "MarkChanged", a, secondKey);
        V5Call(orderedCore, "Tick", 12d, 9f);
        Assert(payloads.Count == beforeRebindCapture + 1 && payloads.Last().Last() == 92,
            "Later reentrant Capture cannot send another key's retired ordered value from the same batch");
        using (var module = Mono.Cecil.AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
            Assert(!V5WithNested(module.MainModule.GetType("SailwindCoop.ModApi.ModStateBindingCore")).SelectMany(t => t.Methods).Where(m => m.HasBody)
                .SelectMany(m => m.Body.Instructions).Any(i => i.Operand is Mono.Cecil.MemberReference r && r.FullName.Contains("UnityEngine")), "The core needs no game");
    });

    private static void VerifyVesselMirrorIdentity() => WithRuntimeAssembly(asm =>
    {
        Type runtime = asm.GetType("SailwindCoop.ModApi.ModApiRuntime", true);
        Type entry = asm.GetType("SailwindCoop.Net.ModStateDeltaEntry", true);
        Type mirror = asm.GetType("SailwindCoop.ModApi.ModStateMirror", true);
        Type key = runtime.GetNestedType("ModStateCacheKey", BindingFlags.NonPublic);
        object handle = V5Register(asm, "com.smoke.vesselmirror");
        object entities = handle.GetType().GetProperty("Entities").GetValue(handle);
        ushort[] Hulls(int prefab) => (ushort[])V5Call(entities, "GetVesselBoatIndices", prefab);
        object cache = handle.GetType().GetField("StateCache", V5Instance).GetValue(handle);
        uint mod = (uint)handle.GetType().GetProperty("ModId").GetValue(handle);
        byte scope = V5Scope(asm, "Vessel");
        const ushort index = 1000;
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        bool ReadByIndex(uint revision, byte data)
        {
            object state = handle.GetType().GetProperty("State").GetValue(handle);
            object[] args = { index, (ushort)4, null, 0u };
            bool found = (bool)V5Call(state, "TryGetVessel", args);
            return revision == 0 ? !found : found && (uint)args[3] == revision && ((byte[])args[2]).Single() == data;
        }
        void Lifecycle(string action, Guid id) => runtime.GetMethod("OnDedicatedVessel" + action, V5Static)
            .Invoke(null, action == "Registered" ? new object[] { index, id, 300 } : new object[] { index, id });
        void Delta(Guid id, uint revision, byte data, bool deleted = false)
        {
            object row = V5New(entry, "ModId", mod, "Scope", scope, "KeyId", (ushort)4, "EntityGuid", id,
                "EntityUInt", (uint)index, "Revision", revision, "Value", new byte[] { data });
            if (deleted) entry.GetField("DeltaFlags").SetValue(row, Enum.Parse(entry.GetField("DeltaFlags").FieldType, "Deleted"));
            runtime.GetMethod("ApplyDeltaEntryLocked", V5Static).Invoke(null, new[] { row, false, false });
        }
        bool Read(Guid id, uint revision, byte data, ushort boat = index)
        {
            object query = V5New(key, "Scope", scope, "KeyId", (ushort)4, "VesselId", id, "BoatIndex", boat, "SceneKey", "");
            object[] args = { cache, query, null, 0u };
            bool found = (bool)mirror.GetMethod("TryLookup", V5Static).Invoke(null, args);
            return revision == 0 ? !found && args[2] == null && (uint)args[3] == 0 :
                found && (uint)args[3] == revision && ((byte[])args[2]).Single() == data;
        }
        runtime.GetMethod("OnDedicatedCatchUpComplete", V5Static)
            .Invoke(null, new object[] { "mirror", 2u, Guid.NewGuid(), null });
        Delta(Guid.Empty, 1, 21);
        Assert(ReadByIndex(1, 21), "Legacy index-only entries remain readable without a mapping");
        Lifecycle("Registered", a);
        Assert(ReadByIndex(0, 0), "Known identities cannot read anonymous values");
        Delta(a, 12, 42);
        Assert(ReadByIndex(12, 42) && Read(a, 12, 42, 1001) && Read(b, 0, 0), "Only an unknown GUID permits index fallback");
        Lifecycle("Removed", a);
        Delta(a, 13, 42);
        Assert(ReadByIndex(0, 0) && Read(a, 0, 0), "Late state cannot resurrect a sold vessel on a vacant index");
        Lifecycle("Registered", b);
        Assert(Read(b, 0, 0) && Read(Guid.Empty, 0, 0), "A sold vessel leaves no index alias");
        Delta(b, 13, 0, true);
        Delta(b, 12, 42);
        Assert(Read(b, 0, 0) && Read(b, 0, 0, 1001), "Deletion blocks older values across index changes");
        Delta(b, 14, 77);
        Lifecycle("Removed", a);
        Delta(a, 15, 42);
        Assert(Read(b, 14, 77) && Read(Guid.Empty, 14, 77) && ReadByIndex(14, 77), "Late removal and delta cannot displace B");
        Delta(Guid.Empty, 16, 21);
        runtime.GetMethod("OnDedicatedVesselRegistered", V5Static).Invoke(null, new object[] { (ushort)1001, b, 300 });
        Lifecycle("Removed", b);
        Assert(ReadByIndex(0, 0) && Read(Guid.Empty, 14, 77, 1001), "Moving a GUID retires the old alias without losing state");
        Lifecycle("Registered", b);
        Lifecycle("Registered", a);
        Assert(Read(Guid.Empty, 0, 0), "Direct replacement also clears the previous index alias");

        Delta(a, 17, 81);
        Type manifest = asm.GetType("SailwindCoop.Net.VesselManifestDto", true);
        runtime.GetMethod("OnDedicatedBubblePrewarm", V5Static).Invoke(null, new object[] {
            V5Array(manifest, V5New(manifest, "BoatIndex", index, "VesselId", b, "PrefabIndex", 1309)) });
        Assert(Hulls(1309).SequenceEqual(new ushort[] { index }) && Hulls(300).Length == 0,
            "Prewarm replacement changes the template without keeping the old hull");
        Lifecycle("Removed", b);
        Assert(ReadByIndex(0, 0) && Read(a, 0, 0), "Removing a prewarmed replacement cannot reveal the previous vessel");

        Lifecycle("Registered", a);
        Delta(a, 18, 82);
        object bootstrap = V5New(asm.GetType("SailwindCoop.WorldServer.JoinBootstrapData", true));
        var vessels = (System.Collections.IList)bootstrap.GetType().GetField("Vessels").GetValue(bootstrap);
        vessels.Add(V5New(asm.GetType("SailwindCoop.WorldServer.VesselRecord", true), "BoatIndex", index, "VesselId", b));
        runtime.GetMethod("SeedDedicatedBootstrapVessels", V5Static).Invoke(null, new[] { bootstrap });
        Delta(b, 19, 83);
        Lifecycle("Removed", Guid.Empty);
        Delta(b, 20, 84);
        Assert(ReadByIndex(0, 0) && Read(a, 0, 0) && Read(b, 0, 0),
            "Refresh removal by index retires the current GUID and cannot reveal the previous vessel");

        Lifecycle("Registered", a);
        runtime.GetMethod("OnDedicatedVesselRegistered", V5Static).Invoke(null, new object[] { (ushort)1001, b, 300 });
        Delta(a, 21, 91);
        object bRow = V5New(entry, "ModId", mod, "Scope", scope, "KeyId", (ushort)4, "EntityGuid", b,
            "EntityUInt", 1001u, "Revision", 22u, "Value", new byte[] { 92 });
        runtime.GetMethod("ApplyDeltaEntryLocked", V5Static).Invoke(null, new[] { bRow, false, false });
        object swapBootstrap = V5New(asm.GetType("SailwindCoop.WorldServer.JoinBootstrapData", true));
        var swapVessels = (System.Collections.IList)swapBootstrap.GetType().GetField("Vessels").GetValue(swapBootstrap);
        swapVessels.Add(V5New(asm.GetType("SailwindCoop.WorldServer.VesselRecord", true), "BoatIndex", index, "VesselId", b, "PrefabIndex", 300));
        swapVessels.Add(V5New(asm.GetType("SailwindCoop.WorldServer.VesselRecord", true), "BoatIndex", (ushort)1001, "VesselId", a, "PrefabIndex", 301));
        runtime.GetMethod("SeedDedicatedBootstrapVessels", V5Static).Invoke(null, new[] { swapBootstrap });
        Assert(Read(b, 22, 92, index) && Read(Guid.Empty, 22, 92, index) &&
            Read(a, 21, 91, 1001) && Read(Guid.Empty, 21, 91, 1001),
            "Swapping two live vessel indices in one bootstrap batch preserves both states and updates aliases");
        Delta(b, 23, 93);
        Assert(Hulls(300).SequenceEqual(new ushort[] { index }) && Hulls(301).SequenceEqual(new ushort[] { 1001 }),
            "Bootstrap swaps carry hull identity across later mod-state deltas");
        Lifecycle("Removed", b);
        Delta(Guid.NewGuid(), 24, 94);
        Assert(Hulls(0).SequenceEqual(new ushort[] { 1001 }), "A state delta alone cannot identify a ship template");
        runtime.GetMethod("OnSessionTeardown", V5Static).Invoke(null, new object[] { "test" });
    });

    private static void VerifyModApiV5BindingWiring() => WithRuntimeAssembly(asm =>
    {
        Type runtime = asm.GetType("SailwindCoop.ModApi.ModApiRuntime", true);
        Type deltaType = asm.GetType("SailwindCoop.Net.ModStateDeltaMsg", true), entryType = asm.GetType("SailwindCoop.Net.ModStateDeltaEntry", true);
        object handle = V5Register(asm, "com.smoke.v5bindings");
        object state = handle.GetType().GetProperty("State").GetValue(handle);
        object core = handle.GetType().GetField("StateBindings", V5Instance).GetValue(handle);
        object scene = Enum.Parse(asm.GetType("SailwindCoop.Net.ModStateScope", true), "Scene");
        uint modId = (uint)handle.GetType().GetProperty("ModId").GetValue(handle);
        var applied = new List<string>();
        int resets = 0;
        object Binding(string name) => V5Binding(asm, key => null, (key, data, hours) => applied.Add(name + key + "=" + data[0] + "+" + hours), reset: () => resets++);
        void Store(string place, uint revision, byte value) => runtime.GetMethod("HandleWireMessage", V5Static).Invoke(null, new object[]
        {
            Enum.Parse(asm.GetType("SailwindCoop.Net.MsgType", true), "ModStateDelta"),
            V5New(deltaType, "ModId", modId, "Entries", V5Array(entryType, V5New(entryType, "ModId", modId, "Scope", V5Scope(asm, "Scene"),
                "KeyId", (ushort)4, "EntitySceneKey", place, "Revision", revision, "WritePolicy", (byte)5, "Value", V5Stored(1.0, value)))),
            null,
        });

        V5Call(state, "Bind", scene, (ushort)4, Binding("first:"));
        Assert(!(bool)V5Call(state, "MarkChanged", V5Key(asm, "Scene", "farm"), (ushort)4), "Solo saves nothing through a binding");
        runtime.GetMethod("OnDedicatedHandshakeAck", V5Static).Invoke(null, new object[] { null, 5u, Guid.NewGuid() });
        Assert(resets == 1, "Joining forgets the previous world");
        Store("farm", 3u, 8);
        Assert(applied.Count == 0, "Nothing runs while a message is being read");
        V5Call(core, "Tick", 5.0, 1f);
        Assert(string.Join(";", applied) == "first:Scene:farm=8+4", "A change from the server reaches the binding: " + string.Join(";", applied));
        applied.Clear();
        V5Call(state, "Bind", scene, (ushort)4, Binding("late:"));
        V5Call(core, "Tick", 6.0, 2f);
        Assert(string.Join(";", applied) == "late:Scene:farm=8+5", "A binding made later gets the known values: " + string.Join(";", applied));
        runtime.GetMethod("OnSessionTeardown", V5Static).Invoke(null, new object[] { "smoke" });
        Assert(resets == 2, "Leaving forgets the world");
    });
}
