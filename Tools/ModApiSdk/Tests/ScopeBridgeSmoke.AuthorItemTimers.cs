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
        var source = new Timers(firstClock.Now, id => { requested++; return canMark && id == item; });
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
        var guest = new Timers(otherClock.Now, id => { observerWrites++; return false; });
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
    }
}
#endif
