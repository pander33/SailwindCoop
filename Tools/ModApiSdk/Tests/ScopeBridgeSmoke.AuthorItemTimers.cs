#if !LEGACY_CONSUMER
using System;
using System.Collections;
using System.Reflection;
using B = SailwindCoop.ModBridge.CoopModBridge;
using Timers = OpenWorldSample.BoundItemTimers;

internal static partial class ScopeBridgeSmoke
{
    private sealed class ClockInput
    {
        private readonly Type _type;
        private readonly object _cut;
        private object _source = new object();
        private long _ticket = 1, _seq;
        internal bool Published = true;

        internal ClockInput(Assembly plugin)
        {
            _type = plugin.GetType("SailwindCoop.Sync.WorldServerCalendarCut", true);
            _cut = Activator.CreateInstance(_type, true);
        }

        private object Call(string method, params object[] args)
        {
            return _type.GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic).Invoke(_cut, args);
        }

        internal void Send(double hours)
        {
            // The input is a confirmed server packet, not native or local solar time.
            int day = (int)Math.Floor(hours / 24);
            Call("Observe", _source, _ticket, ++_seq, day, (float)(hours - day * 24));
        }

        internal double Now()
        {
            object[] a = { _source, _ticket, Published, 0.0 };
            return (bool)Call("TryRead", a) ? (double)a[3] : double.NaN;
        }

        internal void Rejoin() { _ticket++; _seq = 0; }
        internal void ReplaceSource() { _source = new object(); _seq = 0; }
        internal void Clear() { Call("Clear"); }
    }

    // Use the very timer implementation shipped in the SDK. Feed the registered ABI delegates
    // two independent observers' world-clock cuts; no Unity scene, sleep or network is synthesized.
    private static void VerifyAuthorItemTimers(Assembly plugin, object handle)
    {
        const ushort key = 13;
        const uint item = 24;
        double absent;
        Check(B.HasSharedGameHours && !B.TryGetSharedGameHours(out absent) && absent == 0,
            "the optional getter binds but no published game clock is invented offline");
        var firstClock = new ClockInput(plugin);
        var otherClock = new ClockInput(plugin);
        int requested = 0;
        bool canMark = false;
        var source = new Timers(firstClock.Now, id => { requested++; return canMark && id == item; }, (mod, keyId) => id => true);
        Check(source.Bind(Id, key), "author timer binds on the shipped runtime");
        var core = handle.GetType().GetField("StateBindings", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(handle);
        var bindings = (IDictionary)core.GetType().GetField("_bindings", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(core);
        uint bindingId = ((uint)B.ScopeItem << 16) | key;
        object k = plugin.GetType("SailwindCoop.ModApi.ModStateKeyRef", true).GetMethod("Item").Invoke(null, new object[] { item });
        Func<string, Delegate> callback = n => { object b = bindings[bindingId]; return (Delegate)b.GetType().GetProperty(n).GetValue(b); };
        double left;
        Check(!source.TryStart(item, 6) && requested == 0, "no timer action before the first WorldServer calendar packet");
        firstClock.Send(47.5);
        firstClock.Published = false;
        Check(!source.TryStart(item, 6) && requested == 0, "a staged packet cannot authorize a provisional join");
        firstClock.Published = true;
        Check(!source.TryStart(0, 6) && !source.TryStart(item, double.NaN) && requested == 0 &&
            !source.TryStart(item, 6) && !source.TryRead(item, out left) && requested == 1, "invalid and non-authoritative starts never change an item");
        canMark = true;
        Check(source.TryStart(item, 6) && requested == 2, "one authorized item change requests one capture");
        firstClock.Send(48.5);
        byte[] raw = (byte[])callback("Capture").DynamicInvoke(k);
        Check(raw.Length == 8 && BitConverter.ToDouble(raw, 0) == 5 && source.TryRead(item, out left) && left == 5,
            "capture after midnight saves current duration in the existing eight-byte format");
        otherClock.Send(50.25);
        int observerWrites = 0;
        var guest = new Timers(otherClock.Now, id => { observerWrites++; return false; }, (mod, keyId) => id => true);
        Check(guest.Bind(Id, key), "second observer attaches the same sample binding");
        callback("Apply").DynamicInvoke(k, raw, 1.75);
        Check(guest.TryRead(item, out left) && left == 3.25, "late observer counts time away once");
        otherClock.Send(51.25);
        Check(guest.TryRead(item, out left) && left == 2.25 && guest.TryRead(item, out left) && left == 2.25,
            "the display advances while online and a repeated read at the paused clock is stable");
        otherClock.Send(50);
        Check(guest.TryRead(item, out left) && left == 2.25 && observerWrites == 0,
            "a backwards clock correction does not extend an active timer or dirty the observer");
        callback("Apply").DynamicInvoke(k, raw, 2.75);
        byte[] handedOver = (byte[])callback("Capture").DynamicInvoke(k);
        Check(guest.TryRead(item, out left) && left == 2.25 && BitConverter.ToDouble(handedOver, 0) == left && observerWrites == 0,
            "re-apply and later capture do not double-count elapsed time or enqueue writes");
        Check(!guest.TryStart(item, 10) && guest.TryRead(item, out left) && left == 2.25,
            "a refused reset leaves the previous timer unchanged");
        otherClock.Published = false;
        Check(!guest.TryRead(item, out left) && !guest.TryStart(item, 6) && observerWrites == 1, "missing world clock neither fabricates time nor schedules a start");
        otherClock.Published = true; otherClock.Send(72);
        callback("Apply").DynamicInvoke(k, handedOver, 20.75);
        Check(guest.TryRead(item, out left) && left == 0 && !guest.TryRead(item + 1, out left), "a sleep or long absence expires only its own item");
        otherClock.Send(50);
        Check(guest.TryRead(item, out left) && left == 0 && observerWrites == 1, "an expired timer stays expired on a backwards correction");
        callback("Apply").DynamicInvoke(k, null, 0.0);
        Check(!guest.TryRead(item, out left), "server deletion removes the timer");
        callback("Apply").DynamicInvoke(k, raw, 0.0);
        callback("Reset").DynamicInvoke();
        otherClock.Rejoin();
        Check(double.IsNaN(otherClock.Now()) && !guest.TryRead(item, out left), "new ticket and session reset cannot read the preceding clock or timer");
        otherClock.Send(1.25);
        Check(otherClock.Now() == 1.25, "first sample of a different join can start earlier than the previous world");
        otherClock.ReplaceSource();
        Check(double.IsNaN(otherClock.Now()), "a new client instance cannot inherit an identical ticket number");
        otherClock.Send(15); otherClock.Clear();
        Check(double.IsNaN(otherClock.Now()) && B.UnbindState(Id, B.ScopeItem, key), "teardown clears the shared calendar and unbind releases the sample");
        VerifyAuthorTimerDeliveryOrder(plugin, handle);
    }

    // Exercise the runtime's real OnStored -> Tick -> author Apply path. Only scene-object
    // readiness is supplied by the harness. No sleeps, ticks or writes are synthesized by a mod.
    private static void VerifyAuthorTimerDeliveryOrder(Assembly plugin, object handle)
    {
        const ushort timer = 14, ordinary = 15;
        const uint item = 77;
        var clock = new ClockInput(plugin);
        int writes = 0, legacyCount = 0; double legacyElapsed = -1;
        var core = handle.GetType().GetField("StateBindings", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(handle);
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        // Real per-registration view. Substitute only publication/clock availability in this scene-free test.
        Func<string, ushort, Func<uint, bool>> open = (mod, keyId) => (Func<uint, bool>)core.GetType()
            .GetMethod("OpenClockOrderedItemView", flags).Invoke(core, new object[] { keyId, (Func<bool>)(() => !double.IsNaN(clock.Now())) });
        var guest = new Timers(clock.Now, id => { writes++; return false; }, open);
        Check(guest.Bind(Id, timer) &&
            B.BindState(Id, B.ScopeItem, ordinary, k => null, (k, b, e) => { legacyElapsed = e; legacyCount++; }, k => true, null),
            "clock-ordered timer and ordinary binding coexist on the same item");
        var offline = B.OpenClockOrderedItemView(Id, timer);
        Check(offline != null && !offline(item) && B.OpenClockOrderedItemView(Id, ordinary) == null &&
            B.OpenClockOrderedItemView("missing", timer) == null, "view is exact to the registration and obtains no authority or state offline");
        var bindings = (IDictionary)core.GetType().GetField("_bindings", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(core);
        uint prefix = (uint)B.ScopeItem << 16;
        var temporal = bindings[prefix | timer];
        var ready = temporal.GetType().GetProperty("CanApply");
        ready.SetValue(temporal, ready.GetValue(bindings[prefix | ordinary], null), null); // As if item 77 were present.
        var stored = core.GetType().GetMethod("OnStored", flags);
        var tick = core.GetType().GetMethod("Tick", flags);
        var end = core.GetType().GetMethod("EndSession", flags);
        object key = plugin.GetType("SailwindCoop.ModApi.ModStateKeyRef", true).GetMethod("Item").Invoke(null, new object[] { item });
        Func<double, double, byte[]> stamped = (hours, remaining) => {
            byte[] data = new byte[17]; data[0] = 1;
            BitConverter.GetBytes(hours).CopyTo(data, 1); BitConverter.GetBytes(remaining).CopyTo(data, 9); return data;
        };
        Action<ushort, uint, byte[]> store = (id, rev, data) =>
            stored.Invoke(core, new object[] { key, id, data, rev, data == null });
        float realtime = 10;
        Action<double> pulse = at => { clock.Send(at); tick.Invoke(core, new object[] { clock.Now(), ++realtime }); };
        double left;
        pulse(48);
        store(timer, 1, stamped(50, 2)); store(ordinary, 1, stamped(50, 2));
        tick.Invoke(core, new object[] { clock.Now(), ++realtime });
        Check(!guest.TryRead(item, out left) && legacyCount == 1 && legacyElapsed == 0,
            "a future BulkState stays pending only for the timer; ordinary Apply still gets nonnegative elapsed immediately");
        pulse(49);
        Check(!guest.TryRead(item, out left) && writes == 0, "an older Interactive sample cannot anchor this timer early");
        pulse(50);
        Check(guest.TryRead(item, out left) && left == 2, "50 + 2 is due at 52 regardless of state/clock lane arrival order");
        pulse(51.5);
        Check(guest.TryRead(item, out left) && left == .5, "a clock-ordered Apply subtracts elapsed hours exactly once");
        pulse(52);
        Check(guest.TryRead(item, out left) && left == 0, "the timer expires precisely at its writer's deadline");
        store(timer, 2, stamped(52, 12));
        object key2 = plugin.GetType("SailwindCoop.ModApi.ModStateKeyRef", true).GetMethod("Item").Invoke(null, new object[] { item + 1 });
        stored.Invoke(core, new object[] { key2, timer, stamped(53, 20), 1u, false }); pulse(53);
        Check(guest.TryRead(item, out left) && left == 11 && guest.TryRead(item + 1, out left) && left == 20,
            "both exact items have known, independent timer projections");
        store(timer, 3, stamped(60, 2)); // Future delta arrives while the previous projection is still alive.
        Check(!guest.TryRead(item, out left) && guest.TryRead(item + 1, out left) && left == 20 && writes == 0,
            "an immediately pending newer value hides the old timer, not another item's projection");
        var authority = core.GetType().GetMethod("OnAuthorityChanged", flags);
        authority.Invoke(core, new object[] { key, false }); authority.Invoke(core, new object[] { key, true });
        pulse(59);
        Check(!guest.TryRead(item, out left) && writes == 0, "handoff while awaiting the matching clock does not display or save the old timer");
        pulse(60);
        Check(guest.TryRead(item, out left) && left == 2, "the newer timer becomes visible only after its successful Apply");
        store(timer, 4, stamped(70, 2)); store(timer, 5, null);
        Check(!guest.TryRead(item, out left), "tombstones immediately hide the prior timer before callbacks");
        pulse(61);
        Check(!guest.TryRead(item, out left), "a newer removal supersedes a future timer without waiting for its old stamp");
        store(timer, 6, stamped(71, 2)); pulse(82);
        Check(guest.TryRead(item, out left) && left == 0 && writes == 0, "a sleep jump past a pending timer applies it already expired without writing");
        store(timer, 7, stamped(100, 8)); pulse(83);
        end.Invoke(core, null); clock.Rejoin(); pulse(105);
        Check(!guest.TryRead(item, out left) && writes == 0, "rejoin drops a pending preceding-session clock-ordered value");
        store(timer, 1, stamped(104, 3)); pulse(105);
        Check(guest.TryRead(item, out left) && left == 2, "ordinary baseline after rejoin applies from the new session independently");
        clock.Published = false;
        Check(!guest.TryRead(item, out left), "losing the current route immediately hides even an otherwise applied timer");
        clock.Published = true;
        var replacement = new Timers(clock.Now, id => { writes++; return false; }, open);
        Check(replacement.Bind(Id, timer), "a replacement timer binding can register at the same schema key");
        ready.SetValue(bindings[prefix | timer], ready.GetValue(bindings[prefix | ordinary], null), null);
        store(timer, 1, stamped(105, 7)); pulse(105);
        Check(!guest.TryRead(item, out left) && replacement.TryRead(item, out left) && left == 7 && writes == 0,
            "a stale registration's view never revives when the replacement applies the very same item");
        Check(B.UnbindState(Id, B.ScopeItem, timer) && B.UnbindState(Id, B.ScopeItem, ordinary) &&
            !replacement.TryRead(item, out left), "unbinding releases both bindings and invalidates their last view");
    }
}
#endif
