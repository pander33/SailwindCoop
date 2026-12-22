#if !LEGACY_CONSUMER
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Remoting.Messaging;
using System.Runtime.Remoting.Proxies;
using B = SailwindCoop.ModBridge.CoopModBridge;
using Key = SailwindCoop.ModBridge.CoopModBridge.StateKey;
using Counters = OpenWorldSample.BoundWorldCounters;

internal static partial class ScopeBridgeSmoke
{
    // Independent author registrations + the real binding scheduler/CAS/receipt/cache. The port
    // supplies the world clock, assignments and transport that an offline SDK check doesn't have.
    private sealed class CounterPort : RealProxy
    {
        private readonly Type _type;
        private readonly Func<string, object[], object> _answer;
        internal CounterPort(Type type, Func<string, object[], object> answer) : base(type) { _type = type; _answer = answer; }
        public override IMessage Invoke(IMessage message)
        {
            var c = (IMethodCallMessage)message;
            try { return new ReturnMessage(c.MethodName == "GetType" ? _type : _answer(c.MethodName, c.Args), c.Args, c.Args.Length, c.LogicalCallContext, c); }
            catch (Exception e) { return new ReturnMessage(e, c); }
        }
    }

    private sealed class CounterPeer
    {
        private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        private readonly Assembly _asm;
        internal readonly object Core;
        private float _time;
        internal double Hours;
        internal bool Active = true, WorldLead, BoatLead, Connected = true;
        internal int Join = 1;
        internal Guid Vessel;
        internal readonly ushort Boat;
        internal readonly Counters Sample;
        internal readonly List<SentCounter> Sends = new List<SentCounter>();

        internal sealed class SentCounter { internal Guid Request; internal ushort Id; internal byte[] Payload; internal uint Expected; }

        internal CounterPeer(Assembly asm, string name, ushort boat, Guid vessel)
        {
            _asm = asm; Boat = boat; Vessel = vessel;
            if (!B.TryCreateSelfSynced(name, name, "1.0", 1, B.PolicyClientOptional, 0, 0)) throw new Exception("registration");
            object[] a = { name, null };
            asm.GetType("SailwindCoop.ModApi.CoopModApi", true).GetMethod("TryGetModHandle").Invoke(null, a);
            object handle = a[1]; var slot = handle.GetType().GetField("StateBindings", Flags);
            var contract = asm.GetType("SailwindCoop.ModApi.IModStateBindingPort", true);
            Core = Activator.CreateInstance(slot.FieldType, Flags, null, new object[] { new CounterPort(contract, Answer).GetTransparentProxy(),
                (Func<double?>)(() => Connected ? (double?)Hours : null) }, null);
            slot.SetValue(handle, Core);
            Sample = new Counters(name, i => i == Boat ? Vessel : Guid.Empty, MayWrite,
                (key, id) => (bool)Call("MarkChanged", Native(key), id), (guid, scope, id) => {
                    int join = Join;
                    var m = Core.GetType().GetMethod("OpenConfirmedBindingView", Flags);
                    var read = (Delegate)m.Invoke(Core, new object[] { Enum.ToObject(_asm.GetType("SailwindCoop.Net.ModStateScope", true), scope),
                        id, (Func<double?>)(() => Connected && join == Join ? (double?)Hours : null) });
                    return read == null ? null : (Func<Key, Tuple<byte[], bool>>)(key => (Tuple<byte[], bool>)read.DynamicInvoke(Native(key)));
                });
        }

        private object Call(string method, params object[] a) { return Core.GetType().GetMethod(method, Flags).Invoke(Core, a); }
        private object Native(Key k)
        {
            var type = _asm.GetType("SailwindCoop.ModApi.ModStateKeyRef", true);
            return k.Scope == B.ScopeGlobal ? type.GetMethod("Global").Invoke(null, null) : type.GetMethod("Vessel").Invoke(null, new object[] { k.BoatIndex });
        }

        private bool MayWrite(Key k) { return Connected && Active && (k.Scope == B.ScopeGlobal ? WorldLead : BoatLead && k.BoatIndex == Boat); }
        private object Answer(string method, object[] a)
        {
            if (method == "IsLoaded") return true;
            if (method == "IsAuthorityFor") return MayWrite(new Key { Scope = (byte)Convert.ToInt32(a[0].GetType().GetProperty("Scope").GetValue(a[0], null)),
                BoatIndex = (ushort)a[0].GetType().GetProperty("BoatIndex").GetValue(a[0], null) });
            if (method != "Submit") throw new Exception("counter callback " + method + ": " + string.Join(" ", a));
            var request = Guid.NewGuid();
            foreach (object w in (IEnumerable)a[0]) {
                var t = w.GetType();
                Sends.Add(new SentCounter { Request = request, Id = (ushort)t.GetField("KeyId", Flags).GetValue(w),
                    Payload = (byte[])t.GetField("Value", Flags).GetValue(w), Expected = (uint)t.GetField("ExpectedRevision", Flags).GetValue(w) });
            }
            return request;
        }

        internal Delegate Callback(byte scope, ushort id, string name)
        {
            var bindings = (IDictionary)Core.GetType().GetField("_bindings", Flags).GetValue(Core);
            var b = bindings[((uint)scope << 16) | id];
            return (Delegate)b.GetType().GetProperty(name).GetValue(b, null);
        }

        internal void OldApply(Delegate apply, byte[] payload)
        {
            apply.DynamicInvoke(Native(Key.Vessel(Boat)), payload, 0.0);
        }

        internal void Tick() { _time += 3; Call("Tick", Hours, _time); }
        internal void Store(ushort id, byte[] payload, uint rev)
        {
            Call("OnStored", Native(id == Counters.DayId ? Key.Global() : Key.Vessel(Boat)), id, payload, rev, payload == null);
        }
        internal void Ack(SentCounter w, uint rev, bool win)
        {
            Call("OnReceipt", w.Request, Enum.ToObject(_asm.GetType("SailwindCoop.Net.OperationReceiptStatus", true), win ? 0 : 3), new uint[] { rev });
        }
        internal void Restart()
        {
            Sample.Stop(); Call("EndSession"); Join++;
            if (!Sample.Start()) throw new Exception("new bindings");
        }
    }

    private static void VerifyAuthorCounters(Assembly plugin)
    {
        Check(B.HasConfirmedBindingView && B.OpenConfirmedBindingView(Id, B.ScopeVessel, Counters.BoatId) == null,
            "optional confirmed read capability opens no registration or session offline");
        Check(Counters.RunsIn(B.TopologyDedicated) && Counters.RunsIn(B.TopologyEmbeddedBubble) &&
            !Counters.RunsIn(B.TopologyOffline) && !Counters.RunsIn(B.TopologyLegacyP2P),
            "counters run on a standalone server and for the player who hosts the world, never in Solo or Classic");
        Guid hull = Guid.NewGuid(), secondHull = Guid.NewGuid();
        var a = new CounterPeer(plugin, "examples.tests.counter-a", 3, hull) { Hours = 48, BoatLead = true, WorldLead = true };
        var b = new CounterPeer(plugin, "examples.tests.counter-b", 9, secondHull) { Hours = 48, BoatLead = true };
        Check(a.Sample.Start() && b.Sample.Start(), "two SDK authors bind to independent current WorldServer views");
        int n;
        Check(a.Sample.TryVisit(3) && b.Sample.TryVisit(9) && !a.Sample.TryVisit(9) && !a.Sample.TryVisit(3) && !a.Sample.TryReadBoat(3, out n),
            "two archipelagos queue their own hulls; immediate reads do not present queued visits as confirmed");
        a.Tick(); b.Tick();
        var aBoat = a.Sends[0]; var bBoat = b.Sends[0];
        Check(aBoat.Id == Counters.BoatId && bBoat.Id == Counters.BoatId && aBoat.Expected == 0 && bBoat.Expected == 0 &&
            BitConverter.ToInt32(aBoat.Payload, 25) == 1 && BitConverter.ToInt32(bBoat.Payload, 25) == 1, "first visits are CAS(0) on independent vessel scopes");
        a.Ack(aBoat, 1, true); b.Ack(bBoat, 1, true);
        Check(a.Sample.TryReadBoat(3, out n) && n == 1 && b.Sample.TryReadBoat(9, out n) && n == 1, "applied receipts expose both committed counts");
        Check(!b.Sample.ObserveCalendar(48) && a.Sample.ObserveCalendar(48) && !a.Sample.TryReadDays(out n), "only the world executor queues a day high-water mark");
        a.Tick(); var day2 = a.Sends[1]; a.Ack(day2, 1, true);
        b.Store(Counters.DayId, day2.Payload, 1); b.Tick();
        Check(a.Sample.TryReadDays(out n) && n == 2 && b.Sample.TryReadDays(out n) && n == 2, "day two reaches the other bubble without an observer write");
        a.Hours = b.Hours = 168; b.WorldLead = true;
        Check(a.Sample.ObserveCalendar(168) && b.Sample.ObserveCalendar(168), "overlapping view of an executor handoff can prepare the same missed days");
        a.Tick(); b.Tick(); var aa = a.Sends[2]; var bb = b.Sends[1];
        Check(aa.Expected == 1 && bb.Expected == 1 && BitConverter.ToInt32(aa.Payload, 9) == 7 && BitConverter.ToInt32(bb.Payload, 9) == 7,
            "both attempts name the same prior revision and absolute day seven, not two increments");
        a.Ack(aa, 2, true); b.Ack(bb, 2, false); b.Store(Counters.DayId, aa.Payload, 2); b.Tick(); a.WorldLead = false;
        Check(!b.Sample.ObserveCalendar(168) && !b.Sample.ObserveCalendar(96) && b.Sample.TryReadDays(out n) && n == 7,
            "duplicate, backwards calendar and losing CAS do not credit another day");
        Check(b.Sample.TryVisit(9), "next boat visit was staged before lease loss");
        int sends = b.Sends.Count; b.BoatLead = false; b.Tick();
        Check(b.Sends.Count == sends, "revoked capture cannot send a stale update or a tombstone");
        b.Store(Counters.BoatId, bBoat.Payload, 1); b.Tick(); b.Active = false;
        Check(b.Sample.TryReadBoat(9, out n) && n == 1 && !b.Sample.TryVisit(9) && !b.Sample.ObserveCalendar(192),
            "inactive observer can read accepted counts but cannot initiate either write");
        var retiredApply = b.Callback(B.ScopeVessel, Counters.BoatId, "Apply");
        b.Active = true; b.BoatLead = true; b.Sample.VesselTopologyChanged(); b.Vessel = hull; b.Store(Counters.BoatId, aBoat.Payload, 2); b.Tick();
        Check(b.Sample.TryReadBoat(9, out n) && n == 1 && !b.Sample.TryVisit(3), "boat is identified by its persistent UUID, not the other instance's index");
        b.OldApply(retiredApply, new byte[20]);
        Check(b.Sample.TryReadBoat(9, out n) && n == 1, "late Apply cannot replace the accepted value on a new hull");
        b.Vessel = secondHull;
        Check(!b.Sample.TryReadBoat(9, out n) && !b.Sample.TryVisit(9), "a recycled index cannot display or overwrite the other hull's record");
        b.Restart(); b.Hours = 168;
        Check(!b.Sample.TryReadBoat(9, out n) && !b.Sample.TryReadDays(out n), "process/session restart retains no per-player counters");
        b.Store(Counters.DayId, aa.Payload, 2); b.Store(Counters.BoatId, bBoat.Payload, 1); b.Tick();
        Check(!b.Sample.ObserveCalendar(168) && b.Sample.TryReadDays(out n) && n == 7 && b.Sample.TryReadBoat(9, out n) && n == 1,
            "replayed saved records after rejoin retain each missed day exactly once");
        b.Hours = 24; b.Store(Counters.DayId, day2.Payload, 3); b.Tick();
        Check(!b.Sample.TryReadDays(out n) && !b.Sample.ObserveCalendar(24), "future persisted stamp cannot disclose or replace a superseded projection");
        b.Store(Counters.DayId, null, 4); b.Tick();
        Check(!b.Sample.TryReadDays(out n), "tombstones clear current reads even while an older stamp was waiting");
        a.Sample.Stop(); b.Sample.Stop();
    }
}
#endif
