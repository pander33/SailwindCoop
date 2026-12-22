using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.Remoting.Messaging;
using System.Runtime.Remoting.Proxies;

internal static partial class Program
{
    /// <summary>Implements one of the plugin's internal interfaces with a function, so the smoke can stand in for the game.</summary>
    private sealed class V5Port : RealProxy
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

        // The registered handle: Solo, then a session that has not started yet.
        object scopes = V5Register(asm, "com.smoke.v5scopes").GetType().GetProperty("Scopes").GetValue(V5Register(asm, "com.smoke.v5scopes"));
        bool Handle(object key) => (bool)V5Call(scopes, "IsAuthorityFor", key);
        Assert(all.All(Handle), "Solo owns everything");
        runtime.GetMethod("OnDedicatedHandshakeAck", V5Static).Invoke(null, new object[] { null, 5u, me });
        Assert(!all.Any(Handle), "Nothing is owned while joining");
        runtime.GetMethod("OnSessionTeardown", V5Static).Invoke(null, new object[] { "smoke" });
        Assert(all.All(Handle), "Solo owns everything again");

        // The same service with a stand-in for the game and the server.
        bool solo = false, ready = false, simulates = false, ownsItem = false;
        var sent = new List<string>();
        var queue = new Queue<Action>();
        Type portType = asm.GetType("SailwindCoop.ModApi.IModScopePort", true);
        object Answer(string method, object[] args)
        {
            switch (method)
            {
                case "get_IsSolo": return solo;
                case "get_IsReady": return ready;
                case "get_LocalPlayerId": return me;
                case "get_SimulatedBoats": return simulates ? new ushort[] { 3 } : new ushort[0];
                case "SimulatesBoat": return simulates && (ushort)args[0] == 3;
                case "ItemExists": return true;
                case "ControlsItem": return ownsItem && (uint)args[0] == 77u;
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

        solo = true;
        Assert(all.All(Owns), "Solo owns everything");
    });

    private static byte V5Scope(Assembly asm, string name) =>
        (byte)Enum.Parse(asm.GetType("SailwindCoop.Net.ModStateScope", true), name);
}
