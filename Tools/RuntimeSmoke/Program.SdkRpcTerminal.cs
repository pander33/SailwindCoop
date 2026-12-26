using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;

internal static partial class Program
{
    private static Func<T, U, byte[]> SdkSoloHandler<T, U>(Action observed) => (_, __) => { observed(); return new byte[] { 1 }; };

    private static void VerifySdkRpcTerminal() => WithRuntimeAssembly(asm =>
    {
        Type runtime = asm.GetType("SailwindCoop.ModApi.ModApiRuntime", true);
        object handle = V5Register(asm, "com.smoke.rpc.terminal");
        uint id = (uint)handle.GetType().GetProperty("ModId").GetValue(handle);
        Type reader = asm.GetType("SailwindCoop.ModApi.ModPayloadReader", true);
        Type pendingType = runtime.GetNestedType("PendingRpcEntry", BindingFlags.NonPublic);
        var pending = (IDictionary)runtime.GetField("PendingRpcs", V5Static).GetValue(null);
        var seen = new List<string>();
        const ushort method = 17;
        void Call(uint key, string name, bool throws = false)
        {
            object p = Activator.CreateInstance(pendingType, true);
            pendingType.GetField("Mod").SetValue(p, handle);
            pendingType.GetField("DeadlineRealtime").SetValue(p, key == 103u ? 5f : float.PositiveInfinity);
            pendingType.GetField("MessageId").SetValue(p, method);
            pendingType.GetField("Callback").SetValue(p, WorldOpsAction(reader, value =>
            {
                seen.Add(name + ":" + (value == null ? "closed" : V5Call(value, "ReadByte").ToString()));
                if (throws) throw new InvalidOperationException("intentional callback fault");
            }));
            pending[key] = p;
        }
        bool Reply(uint key)
        {
            object packet = V5New(asm.GetType("SailwindCoop.Net.ModPacketReliableMsg", true),
                "ModId", id, "MessageId", method, "Payload", new byte[] { 2, (byte)key, 0, 0, 0, 42 });
            object context = Activator.CreateInstance(asm.GetType("SailwindCoop.ModApi.ModPacketContext", true),
                new object[] { 1u, id, method, true, 0u, 0u });
            return (bool)runtime.GetMethod("TryHandleRpcReliablePacket", V5Static).Invoke(null, new[] { handle, packet, context });
        }
        Call(101, "accepted", throws: true);
        Call(102, "pending");
        Assert(Reply(101) && !Reply(101) && !pending.Contains(101u) && seen.Count == 0,
            "The reply is accepted once, queued for main-thread delivery, not still pending.");
        Call(103, "timedout");
        runtime.GetMethod("ExpireRpcsLocked", V5Static).Invoke(null, new object[] { 6f });
        Assert(!Reply(103), "A late response cannot reclaim an already queued timeout");
        int executedSoloHandler = 0;
        var ctx = asm.GetType("SailwindCoop.ModApi.ModPacketContext", true);
        var solo = typeof(Program).GetMethod(nameof(SdkSoloHandler), V5Static).MakeGenericMethod(ctx, reader)
            .Invoke(null, new object[] { (Action)(() => executedSoloHandler++) });
        var router = handle.GetType().GetProperty("Net").GetValue(handle);
        V5Call(router, "RegisterRpcHandler", method, solo);
        V5Call(router, "SendRpcToBubbleLeader", method, null, WorldOpsAction(reader, value => seen.Add(value == null ? "solo:closed" : "solo:ran")), 5000L);
        var close = runtime.GetMethod("OnSessionTeardown", V5Static);
        close.Invoke(null, new object[] { "disconnected before update" });
        close.Invoke(null, new object[] { "idempotent close" });
        Assert(!Reply(102) && pending.Count == 0 && executedSoloHandler == 0 &&
            string.Join(",", seen) == "accepted:42,timedout:closed,solo:closed,pending:closed",
            "Every former request must complete once, keeping an accepted value even at teardown. Actual: " + string.Join(",", seen));
    });
}
