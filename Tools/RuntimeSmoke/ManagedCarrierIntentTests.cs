using System;
using System.IO;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void VerifyManagedCarrierIntent(string temp)
    {
        Guid world = Guid.NewGuid(), player = Guid.NewGuid(), other = Guid.NewGuid(), request = Guid.NewGuid();
        var intent = CarrierIntent.Open(temp, 3, world, player, 7);
        Assert(intent.Pending == null && intent.Record(new CarrierIntent.Selection
        { Request = request, Quote = Guid.NewGuid(), Item = 71, Revision = 14, Port = 9, Withdraw = true, Fee = 22, Currency = 2 }),
            "persist exact approved carrier operation before the first send");
        var recovered = CarrierIntent.Open(temp, 3, world, player, 7);
        Assert(recovered.Pending?.Request == request && recovered.Pending.Item == 71 && recovered.Pending.Revision == 14 &&
            recovered.Pending.Port == 9 && recovered.Pending.Withdraw && recovered.Pending.Fee == 22 && recovered.Pending.Currency == 2,
            "reconnect retains exact item, direction, location, revision and confirmed amount");
        Assert(!recovered.Record(recovered.Pending) && !recovered.Resolve(Guid.NewGuid()) &&
            CarrierIntent.Open(temp, 3, world, other, 7).Pending == null &&
            CarrierIntent.Open(temp, 4, world, player, 7).Pending == null,
            "duplicate approval and receipts for a different request, actor or game slot cannot settle this intent");
        bool wrongEpoch = false;
        try { CarrierIntent.Open(temp, 3, world, player, 8); }
        catch (AggregateException ex) { wrongEpoch = ex.InnerExceptions.Count == 1 && ex.InnerExceptions[0] is InvalidDataException; }
        Assert(wrongEpoch, "historical intent from a different world generation cannot be reused");
        Assert(recovered.Resolve(request) && CarrierIntent.Open(temp, 3, world, player, 7).Pending == null,
            "settled request does not replay; resolution is durable");
    }
}
