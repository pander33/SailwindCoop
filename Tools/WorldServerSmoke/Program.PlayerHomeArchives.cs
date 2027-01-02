using System;
using System.IO;
using System.Text;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;
using Wire = SailwindCoop.Net.ModWorldOperationWire;

internal static partial class Program
{
    private static void TestPlayerHomeFullPack(string parent)
    {
        string root=Path.Combine(parent,"deeds-full-transfer"); Directory.CreateDirectory(root);
        var key=M4LocalOwner(root,out Guid buyer); var identity=IdentityCrypto.ReadExistingKeyFile(key);
        var choice=EmbeddedOwnedWorld.SelectNew(Path.Combine(root,"worlds"),key);
        var mod=MakeModRec(PlayerHomeDeed.Adapter,ModRequirementPolicy.ClientOptional);
        mod.SchemaVersion=PlayerHomeDeed.Schema; mod.Flags|=Wire.RegistrationFlag|ModScopeWire.ScopeAwareRegistration|PlayerHomeDeed.Flag;
        var caps=new[]{V5Cap(PlayerHomeDeed.Vendor,"1.0.0",(ulong)ModFeatures.PlayerHome)};
        const string home="tavern@32220_-5702"; var buy=DeedRequest(home,buyer,75); uint stored=0;
        try
        {
            var transport=new ModApiSmokeTransport();
            using(var h=PlayableWorldStartup.PrepareEmbedded(choice.WorldDirectory,PlayableWorldSelection.ForOwnedWorld(choice)).Open(transport))
            {
                uint net=AdmitOwnedWorldMod(h,transport,40,identity,mod,capabilities:caps,game:"1.0.7");
                h.Economy.ResolveActiveWallet(h.Database.Players[buyer],out _)[3]=100;
                h.StepClustering(500000L,true); buy.Attempt=Guid.NewGuid();
                buy.BubbleEpoch=h.Clusterer.CurrentBubbles.Values.Single(x=>x.MemberNetIds.Contains(net)).BubbleEpoch;
                var r=ExchangeWorldOperation(h,transport,40,net,mod.ModId,buy);
                Assert(r.Durable && r.Status==OperationReceiptStatus.Applied,"Pay once at the real Embedded server entry: "+r.Error);
                stored=h.Database.AllocateItemId();
                h.Database.Items[stored]=new ItemRecord{ItemId=stored,PrefabIndex=90,Placement=ItemPlacementKind.WorldShore,
                    LastConfirmedPos=new Vector3(32220,4,-5702),Amount=3,Health=.625f};
                Assert(h.TryFinalizeShutdown(out var error),"Close complete owned world with title: "+error);
            }
            Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(choice.WorldDirectory,out _,out _,out var cut),"Before World Pack.");
            string target=TransferOwnedModWorld(root,choice.WorldDirectory,choice.WorldId,cut.DurableFingerprint(),key);
            transport=new ModApiSmokeTransport();
            using var joined=M5OrdinaryStartup(target).Open(transport);
            uint net2=AdmitOwnedWorldMod(joined,transport,41,identity,mod,capabilities:caps,game:"1.0.7");
            var result=ExchangeWorldOperation(joined,transport,41,net2,mod.ModId,
                new Wire.Request{Id=buy.Id,Attempt=Guid.NewGuid(),StatusOnly=true});
            Assert(result.Durable && result.Status==OperationReceiptStatus.Applied &&
                joined.Economy.ResolveActiveWallet(joined.Database.Players[buyer],out _)[3]==25 &&
                joined.ModApi.TryGetScene(PlayerHomeDeed.Scene(home),mod.ModId,PlayerHomeDeed.Key,out var value,out _) &&
                PlayerHomeDeed.Read(value,out var keyId,out var owner,out var price,out var adopted) &&
                keyId==home && buyer==owner && price==75 && !adopted,"Same receipt, payer, title and gold balance on Dedicated.");
            Assert(joined.Database.Items.TryGetValue(stored,out var item) && item.Placement==ItemPlacementKind.WorldShore &&
                item.LastConfirmedPos==new Vector3(32220,4,-5702) && item.Amount==3 && item.Health==.625f,"Full world includes the original house floor item.");
            Assert(joined.TryFinalizeShutdown(out var closed),"Close restored world normally: "+closed);
        }
        finally {Array.Clear(identity.PrivateKey,0,identity.PrivateKey.Length);}
    }

    private static void TestPlayerHomePortableLayout(string root)
    {
        string world=NewPlayableWorld(root,"home-deeds-portable");
        var cfg=ServerConfig.ReadRequiredPrimaryConfig(Path.Combine(world,"server.config.json"),true,out _);
        string regular=Path.Combine(root,"home-prior.json"), lossy=Path.Combine(root,"home-unsupported.json");
        SailwindCoop.Server.PortableWorldTransferCli.WriteWorldOnly(world,regular,cfg);
        var before=File.ReadAllText(regular);
        var prior=PortableTransferReader.Parse(File.ReadAllBytes(regular));
        Assert(prior.RequiredFeatures==DedicatedWorldProfile.RequiredFeatures,"Control: ordinary partial export still opens.");

        using(var host=M5OrdinaryStartup(world).Open(new NullTransport()))
        {
            host.Checkpoints.FenceOptionalFeature(host.Database,PlayerHomeDeeds.Features);
            Assert(host.TryFinalizeShutdown(out var error),"Close world with canonical Player Home marker: "+error);
        }
        Refused(()=>SailwindCoop.Server.PortableWorldTransferCli.WriteWorldOnly(world,lossy,cfg),"Do not publish a portable file that drops the paid title.");
        Assert(!File.Exists(lossy),"Lossy export refused before publication.");

        const string separator="\",\"payload\":";
        int start=before.IndexOf(separator,StringComparison.Ordinal)+separator.Length;
        var body=before.Substring(start,before.Length-start-1);
        var newBody=body.Replace("\"requiredFeatures\":"+(int)prior.RequiredFeatures+",",
            "\"requiredFeatures\":"+(int)(prior.RequiredFeatures|PlayerHomeDeeds.Features)+",",StringComparison.Ordinal);
        Assert(newBody!=body,"Actual prior JSON contains the required feature field.");
        var digest=CheckpointWriter.ComputeSha256Hex(Encoding.UTF8.GetBytes(newBody)).ToUpperInvariant();
        var adjusted=before.Substring(0,start-separator.Length-64)+digest+separator+newBody+"}";
        string reason=null;
        try { PortableTransferReader.Parse(Encoding.UTF8.GetBytes(adjusted)); }
        catch(InvalidDataException e) { reason=e.Message; }
        Assert(reason?.Contains("Player Home deeds")==true,"Expected the deed loss explanation, got: "+reason);
    }

}
