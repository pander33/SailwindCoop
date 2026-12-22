#if !LEGACY_CONSUMER
using System;
using System.Collections;
using System.Reflection;
using B = SailwindCoop.ModBridge.CoopModBridge;
using Timers = OpenWorldSample.BoundItemTimers;

internal static partial class ScopeBridgeSmoke
{
    // Use the very timer implementation shipped in the SDK. Feed the registered ABI delegates
    // two independent observers' world-clock cuts; no Unity scene, sleep or network is synthesized.
    private static void VerifyAuthorItemTimers(Assembly plugin, object handle)
    {
        const ushort key = 13;
        const uint item = 24;
        double now = 47.5; int requested = 0;
        bool canMark = false;
        var source = new Timers(() => now, id => { requested++; return canMark && id == item; });
        Check(source.Bind(Id, key), "author timer binds on the shipped runtime");
        var core = handle.GetType().GetField("StateBindings", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(handle);
        var bindings = (IDictionary)core.GetType().GetField("_bindings", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(core);
        uint bindingId = ((uint)B.ScopeItem << 16) | key;
        object k = plugin.GetType("SailwindCoop.ModApi.ModStateKeyRef", true).GetMethod("Item").Invoke(null, new object[] { item });
        Func<string, Delegate> callback = n => { object b = bindings[bindingId]; return (Delegate)b.GetType().GetProperty(n).GetValue(b); };
        double left;
        Check(!source.TryStart(0, 6) && !source.TryStart(item, double.NaN) && requested == 0 &&
            !source.TryStart(item, 6) && !source.TryRead(item, out left) && requested == 1, "invalid and non-authoritative starts never change an item");
        canMark = true;
        Check(source.TryStart(item, 6) && requested == 2, "one authorized item change requests one capture");
        now = 48.5;
        byte[] raw = (byte[])callback("Capture").DynamicInvoke(k);
        Check(raw.Length == 8 && BitConverter.ToDouble(raw, 0) == 5 && source.TryRead(item, out left) && left == 5,
            "capture after midnight saves current duration in the existing eight-byte format");
        now = 50.25;
        int observerWrites = 0;
        var guest = new Timers(() => now, id => { observerWrites++; return false; });
        Check(guest.Bind(Id, key), "second observer attaches the same sample binding");
        callback("Apply").DynamicInvoke(k, raw, 1.75);
        Check(guest.TryRead(item, out left) && left == 3.25, "late observer counts time away once");
        now = 51.25;
        Check(guest.TryRead(item, out left) && left == 2.25 && guest.TryRead(item, out left) && left == 2.25,
            "the display advances while online and a repeated read at the paused clock is stable");
        callback("Apply").DynamicInvoke(k, raw, 2.75);
        byte[] handedOver = (byte[])callback("Capture").DynamicInvoke(k);
        Check(guest.TryRead(item, out left) && left == 2.25 && BitConverter.ToDouble(handedOver, 0) == left && observerWrites == 0,
            "re-apply and later capture do not double-count elapsed time or enqueue writes");
        Check(!guest.TryStart(item, 10) && guest.TryRead(item, out left) && left == 2.25,
            "a refused reset leaves the previous timer unchanged");
        now = double.NaN;
        Check(!guest.TryRead(item, out left) && !guest.TryStart(item, 6) && observerWrites == 1, "missing world clock neither fabricates time nor schedules a start");
        now = 72;
        callback("Apply").DynamicInvoke(k, handedOver, 20.75);
        Check(guest.TryRead(item, out left) && left == 0 && !guest.TryRead(item + 1, out left), "a sleep or long absence expires only its own item");
        callback("Apply").DynamicInvoke(k, null, 0.0);
        Check(!guest.TryRead(item, out left), "server deletion removes the timer");
        callback("Apply").DynamicInvoke(k, raw, 0.0);
        callback("Reset").DynamicInvoke();
        Check(!guest.TryRead(item, out left) && B.UnbindState(Id, B.ScopeItem, key), "session reset clears projected timers and unbind releases the sample");
    }
}
#endif
