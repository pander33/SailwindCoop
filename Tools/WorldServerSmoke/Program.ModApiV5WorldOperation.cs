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
        byte[] intent = ModWorldOperationWire.IntentHash(request);
        request.Consumed[0].Revision++; request.BubbleEpoch++;
        Assert(intent.SequenceEqual(ModWorldOperationWire.IntentHash(request)), "Re-observing the world does not change a player's intent.");
        request.ChargeAmount++;
        Assert(!intent.SequenceEqual(ModWorldOperationWire.IntentHash(request)), "A different charge cannot reuse the original receipt.");
    }
}
