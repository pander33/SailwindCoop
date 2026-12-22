using System;
using System.Linq;

internal static partial class Program
{
    private static void VerifyWorldOperationRetry() => WithRuntimeAssembly(asm =>
    {
        Type result = asm.GetType("SailwindCoop.ModApi.ModWorldOperationResult", true);
        Type operation = asm.GetType("SailwindCoop.ModApi.ModWorldOperationBuilder", true);
        string changed = (string)asm.GetType("SailwindCoop.Net.ModWorldOperationWire", true).GetField("KeyConflictError", V5Static).GetRawConstantValue();
        var p = new WorldOperationProbe(asm);
        bool Again(Guid id, Action<object> build) => (bool)V5Call(p.Client, "Retry", id, WorldOpsAction(operation, build), WorldOpsAction(result, p.Results.Add));
        bool Pay(Guid id, int amount = 500) => Again(id, b => V5Call(b, "Charge", 2, amount));
        object F(object o, string key) => WorldOperationProbe.Field(o, key);

        Guid lost = Guid.NewGuid();
        Assert(p.Charge(lost) && !Pay(lost), "nothing is repeated while the first answer may still arrive");
        p.TimeoutTick();
        Assert(p.LastStatus == "UnknownOrArchived" && !p.Charge(lost) && !Pay(lost, 501) && p.Packets.Count == 1,
            "an ordinary submit never repeats, and other terms are not a repeat");
        Guid firstAttempt = p.LastAttempt;
        Assert(Pay(lost) && p.Packets.Count == 2 && (Guid)F(p.Packets[1], "Id") == lost && p.LastAttempt != firstAttempt &&
            p.WrittenIntent(lost).SequenceEqual(IntentOf(asm, p.Packets[1])), "the same ID and terms go out as a new exchange");
        Assert(p.Reply(lost, "Applied", p.Route), "the server answers with the original receipt");
        p.Tick();
        Assert(p.LastStatus == "Applied", "one receipt settles both attempts");

        // A new process knows only the saved key: it asks first, then offers the saved terms.
        Guid saved = Guid.NewGuid();
        p.Revisions[31] = 4;
        Assert(p.Query(saved) && p.Reply(saved, "UnknownOrArchived", p.Route), "status of a saved key");
        p.Tick();
        Assert(!p.Charge(saved) && Again(saved, b => V5Call(b, "Consume", 31u)), "a query does not block the repeat");
        p.TimeoutTick();
        p.Revisions.Remove(31u);
        Assert(!p.Submit(Guid.NewGuid(), b => V5Call(b, "Consume", 31u)) && Again(saved, b => V5Call(b, "Consume", 31u)) &&
            (uint)F(((Array)F(p.Packets.Last(), "Consumed")).GetValue(0), "Revision") == uint.MaxValue,
            "an input the first attempt took does not stop the repeat, but a new operation needs a visible input");
        Assert(p.ReplyWithEvidence(saved, "Conflict", p.Route, false, error: changed), "a refusal without a receipt");
        p.Tick();
        Assert(p.LastStatus == "UnknownOrArchived" && (bool)WorldOperationProbe.Value(p.Results.Last(), "IsKeyConflict"),
            "a used ID with other terms is told apart from a missing answer");
        Assert(p.Query(saved) && p.ReplyWithEvidence(saved, "Conflict", p.Route, false, error: "The player's area has changed."), "another passing conflict");
        p.Tick();
        Assert(!(bool)WorldOperationProbe.Value(p.Results.Last(), "IsKeyConflict"), "a passing conflict is not a used ID");
        byte[] first = p.WrittenIntent(saved);
        first[0] ^= 1;
        Assert(p.Query(saved) && p.ReplyWithEvidence(saved, "Applied", p.Route, true, intent: first), "the receipt of an earlier process is not held to the repeated terms");
        p.Tick();
        Assert(p.LastStatus == "Applied", "a used ID ends with its first receipt");

        // Bound state carries the time of the first offer. The world clock has moved on when the answer is found missing.
        Type key = asm.GetType("SailwindCoop.ModApi.ModStateKeyRef", true), vis = asm.GetType("SailwindCoop.Net.ModVisibility", true);
        Action<object> buyPlace = b => V5Call(V5Call(b, "Charge", 0, 500), "PutBoundState", key.GetMethod("Scene").Invoke(null, new object[] { "harbor_house" }),
            (ushort)4, new byte[16], 0u, Enum.Parse(vis, "Public"));
        Guid place = Guid.NewGuid();
        Assert(p.Submit(place, buyPlace), "a purchase with bound state is sent");
        p.TimeoutTick();
        p.SharedGameHours += 12;
        Assert(Again(place, buyPlace) && IntentOf(asm, p.Packets.Last()).SequenceEqual(p.WrittenIntent(place)),
            "a repeat of bound state is the same offer, not a later one");
        p.TimeoutTick();
        p.SharedGameHours = null;
        Assert(Again(place, buyPlace), "the repeat needs no clock of its own");
        p.TimeoutTick();
        p.SharedGameHours = 90;

        // The floating origin moved: the same place comes back from local coordinates with another rounding.
        Guid ashore = Guid.NewGuid();
        Action<object> At(float local) => b => V5Call(b, "CreateOnShore", 102, p.Vector(local, 2, 3), p.Rotation, 1f);
        Assert(p.Submit(ashore, At(5f)), "an item for the shore is sent");
        p.TimeoutTick();
        p.Origin = 200.01f;
        Assert(Again(ashore, At(-95f)) && IntentOf(asm, p.Packets.Last()).SequenceEqual(p.WrittenIntent(ashore)), "a repeat keeps the first exact place");
        p.TimeoutTick();
        int sent = p.Packets.Count;
        Assert(!Again(ashore, At(-94f)) && !Again(ashore, At(-94.8f)) && p.Packets.Count == sent, "another place is not a repeat");
        p.Origin = 200f;
        Guid fresh = Guid.NewGuid();
        Assert(p.Submit(fresh, At(-95f)) && !p.WrittenIntent(fresh).SequenceEqual(p.WrittenIntent(ashore)), "a new operation takes its own place");
        p.TimeoutTick();

        p.Epoch++;
        Assert(!Pay(lost), "a key stays in its world");
    });

    private static byte[] IntentOf(System.Reflection.Assembly asm, object request) =>
        (byte[])asm.GetType("SailwindCoop.Net.ModWorldOperationWire", true).GetMethod("IntentHash", V5Static).Invoke(null, new[] { request });
}
