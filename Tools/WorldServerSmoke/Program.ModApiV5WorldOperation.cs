using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestModApiV5WorldOperation(string tempRoot)
    {
        var request = new ModWorldOperationWire.Request { Id = Guid.NewGuid(), BubbleEpoch = 5,
            Consumed = new[] { new ModWorldOperationWire.Item { Id = 91, Revision = 3 } },
            Updated = new[] { new ModWorldOperationWire.Item { Id = 20, Revision = 12, Amount = 2.5f } },
            ChargeRegion = 2, ChargeAmount = 500 };
        byte[] image = ModWorldOperationWire.Encode(request);
        Assert(ModWorldOperationWire.TryRead(image, out ModWorldOperationWire.Request decoded) &&
            decoded.Consumed[0].Revision == 3 && decoded.Updated[0].Amount == 2.5f && decoded.ChargeAmount == 500,
            "World operation preserves the complete request.");
        ExerciseWorldOperation(tempRoot);
        ExerciseOpenWorldClientOperations(tempRoot);
        byte[] intent = ModWorldOperationWire.IntentHash(request);
        request.Consumed[0].Revision++; request.BubbleEpoch++;
        Assert(intent.SequenceEqual(ModWorldOperationWire.IntentHash(request)), "Re-observing the world does not change a player's intent.");
        request.ChargeAmount++;
        Assert(!intent.SequenceEqual(ModWorldOperationWire.IntentHash(request)), "A different charge cannot reuse the original receipt.");
        // Extreme cancelling coordinates and negative amounts must be rejected at wire level.
        var badSceneEnv = ModScopeWire.WriteSceneRequest(123u, "island.a", 1e38f, -1e38f, 0f, true);
        Assert(!ModScopeWire.TryReadSceneRequest(badSceneEnv.Payload, out _, out _, out _, out _, out _, out _),
            "Scene request rejects extreme canceling coordinates that would overflow Distance2.");
        bool negRejected = false;
        try { ModWorldOperationWire.Encode(new ModWorldOperationWire.Request { Id = Guid.NewGuid(), Created = new[] { new ModWorldOperationWire.Spawn { PrefabIndex = 80, Amount = -1f, Rot = UnityEngine.Quaternion.identity } } }); }
        catch (InvalidDataException) { negRejected = true; }
        Assert(negRejected, "WorldOperation wire rejects negative spawn amount.");
    }
}
