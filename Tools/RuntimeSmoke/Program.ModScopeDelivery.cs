using System;
using System.Collections.Generic;
using System.Linq;

internal static partial class Program
{
    private static void VerifyModScopeDelivery(bool replace) => WithRuntimeAssembly(asm =>
    {
        var type = asm.GetType("SailwindCoop.ModApi.ModScopeService", true);
        var port = asm.GetType("SailwindCoop.ModApi.IModScopePort", true);
        var queue = new Queue<Action>();
        bool owned = false;
        object Answer(string method, object[] args)
        {
            switch (method)
            {
                case "get_IsSolo": return false;
                case "get_IsReady":
                case "get_HasPublishedWorldSession":
                case "ItemExists": return true;
                case "get_SimulatedBoats": return Array.Empty<ushort>();
                case "ControlsItem": return owned;
                case "Post": queue.Enqueue((Action)args[0]); return null;
                default: throw new Exception("Unexpected scope port call: " + method);
            }
        }
        object service = Activator.CreateInstance(type, V5Instance, null,
            new object[] { 9u, "com.smoke.scope-delivery", new V5Port(port, Answer).GetTransparentProxy() }, null);
        object[] keys = { V5Key(asm, "Item", 31u), V5Key(asm, "Item", 32u) };
        bool Owns(object key) => (bool)V5Call(service, "IsAuthorityFor", key);
        void Tick()
        {
            V5Call(service, "Tick", 1f);
            while (queue.Count > 0) queue.Dequeue()();
        }
        Assert(keys.All(k => !Owns(k)), "Both items must start watched and unowned");
        var acquired = new List<object>();
        var lost = new List<object>();
        var observed = new List<bool>();
        V5Listen(service, "AuthorityChanged", (key, granted) =>
        {
            if (!(bool)granted) { lost.Add(key); return; }
            acquired.Add(key);
            if (acquired.Count != 1) return;
            owned = false; // A synchronous mod callback drops the other item, too.
            if (replace)
            {
                V5Call(service, "Reset"); // Same cut as replacing the handshake.
                Assert(keys.All(k => !Owns(k)), "The replacement session may reuse both item ids");
            }
        });
        V5Listen(service, "AuthorityChanged", (key, granted) => observed.Add((bool)granted));
        owned = true;
        Tick();
        Assert(acquired.Count == 1, "The remaining key must not receive the old grant; got " + acquired.Count + " grants");
        Tick();
        Assert(replace ? lost.Count == 0 : lost.SequenceEqual(acquired),
            "The same session reports a real withdrawal once; the replacement inherits no authority event");
        Assert(observed.SequenceEqual(replace ? Array.Empty<bool>() : new[] { true, false }),
            "An ended session stops even pending listeners; ordinary transitions reach all subscribers in order");
        owned = true;
        Tick();
        Tick();
        Assert(acquired.Skip(1).Count() == 2 && keys.All(k => acquired.Skip(1).Contains(k)),
            "Both grants must still be published once when authority returns");
        Assert(observed.Count(x => x) == (replace ? 2 : 3), "The second listener sees new grants exactly once");
        if (replace)
        {
            owned = false;
            V5Call(service, "Tick", 1f);
            Action oldReport = queue.Dequeue();
            V5Call(service, "Reset");
            Assert(keys.All(k => !Owns(k)), "The reused IDs start unowned again");
            owned = true;
            V5Call(service, "Tick", 1f);
            int before = acquired.Count;
            oldReport();
            Assert(acquired.Count == before, "A previously queued report cannot deliver new-session events");
            Tick();
            Assert(acquired.Count == before + 2, "The current report was not cancelled by its predecessor");
        }
    });
}
