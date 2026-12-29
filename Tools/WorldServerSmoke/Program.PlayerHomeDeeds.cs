using System;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void PlayerHomeRejectsUnpaidOwnership()
    {
        var db = new WorldDatabase();
        var compat = new ServerModCompatCoordinator(db, new ServerConfig());
        var buyer = new ModCompatSenderContext { IsPlaying = true, NetId = 2, PlayerId = Guid.NewGuid(), SessionId = 10,
            BubbleId = 1, IsBubbleLeader = true, ModFeatures = ModFeatures.PlayerHome };
        Assert(!compat.HandleModMessage(new PlayerHomeStateMsg { OwnedIds = new[] { "tavern@10_20" } },
            buyer, new CapturingTransport(), new[]{ buyer }), "A post-purchase client list is not a paid, owned deed.");
        Assert(!db.Sidecars.ContainsKey(ServerModCompatCoordinator.SidecarPlayerHome), "Legacy claims are read-only.");
    }
}
