using System;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void PlayerHomeVerifiedSoloSeed()
    {
        Guid buyer=Guid.NewGuid(), other=Guid.NewGuid();
        var db=WorldDatabase.CreateDefault(Guid.NewGuid().ToString("N"));
        db.InitializeDurableCommandWorld(DedicatedWorldProfile.RequiredFeatures);
        var p=db.GetOrCreatePlayer(buyer,"Owner","",false);p.Currencies[3]=37;
        var ids=new[]{"tavern@32220_-5702","A / B"};
        PlayerHomeDeeds.SeedVerifiedSolo(db,buyer,ids);
        Assert(db.LastOperationId==0 && p.Currencies[3]==37 && PlayerHomeDeeds.ValidSoloGenesis(db,buyer) &&
            PlayerHomeDeeds.MatchesSoloTitles(db,buyer,ids) && !PlayerHomeDeeds.MatchesSoloTitles(db,other,ids) &&
            !PlayerHomeDeeds.MatchesSoloTitles(db,buyer,new[]{ids[0]}), "fresh genesis adopts all and only this owner's previously paid houses");
        bool denied=false;
        try {OwnerExportView.Create(db,buyer);}
        catch(System.IO.InvalidDataException ex){denied=ex.Message.Contains("Player Home");}
        Assert(denied, "plain .save export may not claim the host's external file");
        var next=WorldDatabase.CreateDefault(Guid.NewGuid().ToString("N"));
        next.InitializeDurableCommandWorld(DedicatedWorldProfile.RequiredFeatures);
        PlayerHomeDeeds.SeedVerifiedSolo(next,buyer,ids);
        OwnerExportView.RequireCarryoverExportable(db,next,buyer);
        Assert(!PlayerHomeDeeds.SameSeededSoloTitles(db,next,other), "guest carryover needs both native titles on the same host");
        var qualified=OwnerExportView.CreateForUnchangedHomeFile(db,buyer,ids);
        qualified.RequireHostedExportable();
        Assert(qualified.Database!=db && db.RequiredDurableFeatures.HasFlag(DurableWorldFeatures.PlayerHomeDeedsV1) &&
            !PlayerHomeDeeds.ValidSoloGenesis(db,other), "a detached projection cannot downgrade the continuing world or change buyer");
    }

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
