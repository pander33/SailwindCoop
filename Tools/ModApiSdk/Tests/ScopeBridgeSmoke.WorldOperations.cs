#if !LEGACY_CONSUMER
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Remoting.Messaging;
using System.Runtime.Remoting.Proxies;
using UnityEngine;
using B = SailwindCoop.ModBridge.CoopModBridge;

internal static partial class ScopeBridgeSmoke
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic;

    private static void OperationsUnavailable()
    {
        bool called = false;
        Guid id = Guid.NewGuid();
        Action<byte, uint[], string> completion = (status, items, reason) => called = true;
        var operation = new B.WorldOperation().Charge(2, 75);
        Check(!B.IsWorldOperationAvailable(Id) && !B.SubmitWorldOperation(Id, id, operation, completion) &&
            !B.QueryWorldOperation(Id, id, completion) && !called, "no Solo operation or fabricated result");
    }

    private static void VerifyWorldOperationBridge(Assembly plugin, object handle)
    {
        Check(B.HasWorldOperations && B.BridgeApiVersion == 1 && B.RequiredBridgeApiVersion == 1,
            "WorldOperation signatures are additive on ABI 1");
        OperationsUnavailable();
        var field = handle.GetType().GetField("WorldOperations", Instance);
        object original = field.GetValue(handle);
        var probe = new OperationPort(plugin);
        field.SetValue(handle, probe.Client);
        try
        {
            Guid id = Guid.NewGuid(), bad = Guid.NewGuid();
            var updates = new List<byte>();
            uint[] ids = null;
            string reason = null;
            Action<byte, uint[], string> complete = (s, allocated, why) => { updates.Add(s); ids = allocated; reason = why; };
            byte[] written = { 7, 9 };
            var op = new B.WorldOperation().Consume(21).Update(22, amount: 4f).Charge(2, 75);
            int boat = op.CreateOnBoat(101, 3, new Vector3(8, 2, 3), new Quaternion(0, 0, 0, 1));
            int shore = op.CreateOnShore(102, new Vector3(5, 2, 3), new Quaternion(0, 0, 0, 1), 2f);
            op.CreatedItemState(boat, 3, written).PutState(B.StateKey.Scene("town"), 4, written, 12, B.VisibilityOwnerOnly);
            written[0] = 100;
            Check(boat == 0 && shore == 1, "new source descriptors use stable creation indices");

            probe.Negotiated = false;
            OperationsUnavailable();
            Check(probe.Sent.Count == 0, "an older or recipe-free WorldServer cannot send through a bound bridge");
            probe.Negotiated = true;
            Check(B.IsWorldOperationAvailable(Id) && !B.IsWorldOperationAvailable("tests.unknown.mod") &&
                !B.SubmitWorldOperation(Id, Guid.Empty, op, complete) &&
                !B.SubmitWorldOperation(Id, id, null, complete) && !B.QueryWorldOperation(Id, id, null) &&
                !B.SubmitWorldOperation(Id, bad,
                    new B.WorldOperation().PutState(new B.StateKey { Scope = B.ScopeGlobal, ItemId = 9 }, 1, written, 0),
                    complete) && probe.Sent.Count == 0, "unregistered, incomplete and ambiguous requests cannot enter the transport");

            Check(B.SubmitWorldOperation(Id, id, op, complete) && probe.Sent.Count == 1 && updates.Count == 0,
                "valid C# 5 operation drives the real typed runtime once with no speculative result");
            object q = probe.Sent[0];
            Check((Guid)Field(q, "Id") == id && !(bool)Field(q, "StatusOnly") && (uint)Field(q, "BubbleEpoch") == 19u &&
                (uint)Field(((Array)Field(q, "Consumed")).GetValue(0), "Revision") == 17u &&
                (float)Field(((Array)Field(q, "Updated")).GetValue(0), "Amount") == 4f &&
                (int)Field(q, "ChargeRegion") == 2 && (int)Field(q, "ChargeAmount") == 75,
                "one exact ID carries item revisions, update and charge");
            var created = (Array)Field(q, "Created");
            Check((ushort)Field(created.GetValue(0), "BoatIndex") == 3 &&
                ((Vector3)Field(created.GetValue(0), "Pos")).x == 8f &&
                Field(created.GetValue(1), "BoatIndex") == null &&
                ((Vector3)Field(created.GetValue(1), "Pos")).x == 105f,
                "creation order, deck-local and converted shore coordinates are not altered by the bridge");
            var effects = (Array)Field(q, "States");
            object scoped = Field(effects.GetValue(1), "Write");
            Check((byte)Field(effects.GetValue(0), "CreatedIndex") == boat &&
                ((byte[])Field(Field(effects.GetValue(0), "Write"), "Value"))[0] == 7 &&
                ((byte[])Field(scoped, "Value"))[0] == 7 && (uint)Field(scoped, "ExpectedRevision") == 12u &&
                (string)Field(scoped, "EntitySceneKey") == "town" &&
                Convert.ToByte(Field(scoped, "Visibility")) == B.VisibilityOwnerOnly,
                "created item state, scoped CAS and detached state bytes survive the bridge");

            Guid firstAttempt = (Guid)Field(q, "Attempt");
            Check(!B.SubmitWorldOperation(Id, id, op, complete) && !B.QueryWorldOperation(Id, id, complete),
                "a pending write is not replayed or replaced by another attempt");
            probe.Ready = false;
            probe.Tick();
            Check(updates.Count == 1 && updates[0] == B.ReceiptUnknownOrArchived && ids.Length == 0 &&
                reason.Length > 0 && probe.Sent.Count == 1, "disconnect is uncertainty, not success, and no send is retried");
            probe.Ticket++;
            probe.Ready = true;
            probe.Assigned = false;
            Check(!B.IsWorldOperationAvailable(Id) && !B.SubmitWorldOperation(Id, id, op, complete) &&
                B.QueryWorldOperation(Id, id, complete) && probe.Sent.Count == 2 &&
                (bool)Field(probe.Sent[1], "StatusOnly") && (Guid)Field(probe.Sent[1], "Id") == id,
                "the original receipt can be read on a new admitted route without enabling writes");
            Check(!probe.Reply(q, firstAttempt, 401, 402) && probe.Reply(q, (Guid)Field(probe.Sent[1], "Attempt"), 401, 402),
                "an old attempt cannot satisfy the read on the new route");
            probe.Tick();
            Check(updates.Count == 2 && updates[1] == B.ReceiptApplied && ids.Length == 2 &&
                ids[0] == 401 && ids[1] == 402 && reason == "test committed", "only the exact settled receipt reaches the source caller");
            probe.Assigned = true;
            Check(!B.SubmitWorldOperation(Id, id, op, complete) && probe.Sent.Count == 2,
                "receipt recovery never enables a repeat under the original ID");
            Check(B.HasWorldOperationRetry && !B.RetryWorldOperation(Id, id, new B.WorldOperation().Charge(2, 76), complete) &&
                probe.Sent.Count == 2, "other terms are never sent under a known ID");
            Check(B.RetryWorldOperation(Id, id, op, complete) && probe.Sent.Count == 3 && (Guid)Field(probe.Sent[2], "Id") == id &&
                probe.Reply(q, (Guid)Field(probe.Sent[2], "Attempt"), 401, 402), "an explicit repeat keeps the ID and terms");
            probe.Tick();
            Check(updates.Count == 3 && updates[2] == B.ReceiptApplied && ids[0] == 401 && ids[1] == 402, "a repeat brings the original receipt");
            Check(B.IsWorldOperationKeyConflict(B.ReceiptUnknownOrArchived,
                    (string)probe.Wire.GetField("KeyConflictError", Static).GetRawConstantValue()) &&
                !B.IsWorldOperationKeyConflict(B.ReceiptUnknownOrArchived, reason) && !B.IsWorldOperationKeyConflict(B.ReceiptRejected, ""),
                "the bridge recognizes the server's used-ID answer");

            // Bound-state helpers encode the 9-byte BindState envelope through the bridge.
            Guid boundFailId = Guid.NewGuid();
            byte[] housePayload = Guid.NewGuid().ToByteArray();
            byte[] timerPayload = BitConverter.GetBytes(6.0d);
            var boundOp = new B.WorldOperation().Charge(0, 500);
            int createdBound = boundOp.CreateOnBoat(101, 3, new Vector3(1, 0, 1), new Quaternion(0, 0, 0, 1));
            boundOp.PutBoundState(B.StateKey.Scene("harbor_house"), 4, housePayload, 0u)
                .CreatedItemBoundState(createdBound, 1, timerPayload);
            probe.SharedHours = null;
            Check(!B.SubmitWorldOperation(Id, boundFailId, boundOp, complete) && probe.Sent.Count == 3,
                "PutBoundState refuses cleanly when shared world clock is unavailable");
            probe.SharedHours = 36.25d;
            Guid boundOkId = Guid.NewGuid();
            Check(B.SubmitWorldOperation(Id, boundOkId, boundOp, complete) && probe.Sent.Count == 4,
                "PutBoundState and CreatedItemBoundState submit through the C# 5 bridge");
            var boundStates = (Array)Field(probe.Sent[3], "States");
            byte[] houseWire = (byte[])Field(Field(boundStates.GetValue(0), "Write"), "Value");
            byte[] timerWire = (byte[])Field(Field(boundStates.GetValue(1), "Write"), "Value");
            Check(houseWire.Length == 9 + housePayload.Length && houseWire[0] == 1 && BitConverter.ToDouble(houseWire, 1) == 36.25d,
                "PutBoundState stamps BindState format header and confirmed world hours");
            Check((byte)Field(boundStates.GetValue(1), "CreatedIndex") == createdBound &&
                timerWire.Length == 9 + timerPayload.Length && timerWire[0] == 1 &&
                BitConverter.ToDouble(timerWire, 1) == 36.25d && BitConverter.ToDouble(timerWire, 9) == 6.0d,
                "CreatedItemBoundState binds timestamped envelope to created item index");
        }
        finally { field.SetValue(handle, original); }
    }

    private static object Field(object target, string name) { return target.GetType().GetField(name, Instance).GetValue(target); }

    // Managed fixture only: substitute the live route port, not the bridge or the typed builder/client.
    private sealed class OperationPort : RealProxy
    {
        private readonly Type _contract, _route;
        private readonly Type _wire;
        private readonly object _session = new object();
        private readonly Guid _player = Guid.NewGuid();
        internal Type Wire { get { return _wire; } }
        internal readonly object Client;
        internal readonly List<object> Sent = new List<object>();
        internal bool Ready = true, Negotiated = true, Assigned = true;
        internal long Ticket = 3;
        internal double? SharedHours = 36.25d;

        internal OperationPort(Assembly plugin) : base(plugin.GetType("SailwindCoop.ModApi.IModWorldOperationPort", true))
        {
            _contract = plugin.GetType("SailwindCoop.ModApi.IModWorldOperationPort", true);
            _route = plugin.GetType("SailwindCoop.ModApi.ModWorldOperationRoute", true);
            _wire = plugin.GetType("SailwindCoop.Net.ModWorldOperationWire", true);
            Client = Activator.CreateInstance(plugin.GetType("SailwindCoop.ModApi.ModWorldOperationsClient", true),
                Instance, null, new[] { GetTransparentProxy() }, null);
        }

        private object Route()
        {
            return Activator.CreateInstance(_route, Instance, null,
                new object[] { _session, Ticket, 14UL, "test-world", 7UL, _player, 2, 4u,
                    Assigned ? 5u : 0u, Assigned ? 19u : 0u }, null);
        }

        public override IMessage Invoke(IMessage message)
        {
            var call = (IMethodCallMessage)message;
            object[] args = call.Args;
            try
            {
                object result;
                switch (call.MethodName)
                {
                    case "GetType": result = _contract; break;
                    case "TryGetRoute": args[1] = Route(); result = Ready && Negotiated && (!(bool)args[0] || Assigned); break;
                    case "ObserveItemRevision": result = (uint)args[1] == 21u ? 17u : 42u; break;
                    case "ToRealShore": var p = (Vector3)args[1]; result = new Vector3(p.x + 100f, p.y, p.z); break;
                    case "ReadSharedGameHours": result = SharedHours; break;
                    case "get_Now": result = 0d; break;
                    case "Fault": result = null; break;
                    case "TrySend":
                        var request = _wire.GetNestedType("Request", BindingFlags.NonPublic);
                        var decoder = _wire.GetMethod("TryRead", Static, null, new[] { typeof(byte[]), request.MakeByRefType() }, null);
                        object[] keys = { args[2], null };
                        if (!(bool)decoder.Invoke(null, keys)) throw new InvalidOperationException("The fixture received malformed bytes.");
                        Sent.Add(keys[1]); result = true; break;
                    default: throw new InvalidOperationException("Unexpected operation port method " + call.MethodName);
                }
                return new ReturnMessage(result, args, args.Length, call.LogicalCallContext, call);
            }
            catch (Exception e) { return new ReturnMessage(e, call); }
        }

        internal bool Reply(object intent, Guid attempt, params uint[] created)
        {
            Type t = _wire.GetNestedType("Reply", BindingFlags.NonPublic);
            object r = Activator.CreateInstance(t, true);
            t.GetField("Id", Instance).SetValue(r, Field(intent, "Id"));
            t.GetField("Attempt", Instance).SetValue(r, attempt);
            var outcome = t.GetField("Status", Instance);
            outcome.SetValue(r, Enum.ToObject(outcome.FieldType, B.ReceiptApplied));
            t.GetField("Durable", Instance).SetValue(r, true);
            t.GetField("Intent", Instance).SetValue(r, _wire.GetMethod("IntentHash", Static).Invoke(null, new[] { intent }));
            t.GetField("Created", Instance).SetValue(r, created);
            t.GetField("Error", Instance).SetValue(r, "test committed");
            return (bool)Client.GetType().GetMethod("Observe", Instance).Invoke(Client, new[] { Route(), r });
        }

        internal void Tick()
        {
            var callbacks = new List<Action>();
            Client.GetType().GetMethod("Collect", Instance).Invoke(Client, new object[] { false, callbacks });
            foreach (Action run in callbacks) run();
        }
    }
}
#endif
