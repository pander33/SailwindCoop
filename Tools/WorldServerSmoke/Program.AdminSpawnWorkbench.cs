using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestAdminSpawnCatalogAndBatch(string tempRoot)
    {
        string world = Path.Combine(tempRoot, "admin-spawn-batch");
        var cfg = new ServerConfig { WorldId = "admin-spawn-batch", Port = 0, CheckpointIntervalSeconds = 600, DurableCommandWorld = true };
        var actor = Guid.NewGuid();
        var run = Guid.NewGuid();
        var op = Guid.NewGuid();
        uint[] ids; uint failedId, transientId; Guid failedOp=Guid.NewGuid();
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            var db = host.Database;
            db.Players[actor] = new PlayerRecord { PlayerId = actor, HasCompletedInitialSpawn = true };
            Assert(host.WriteEmbeddedCheckpoint()!=null,"baseline checkpoint");
            uint initial = db.NextItemId;
            int count = db.Items.Count;
            var catalog = AdminSpawnCatalog.Build(host.ItemCatalog, db, null, false, false);
            Assert(catalog.Any(e => e.Key == "vanilla:oakum" && !e.CanSpawn), "unqualified native catalog was accepted");
            Assert(catalog.All(e => !e.CanSpawn), "descriptive item catalog was used as permission");
            var list = AdminSpawnCatalog.Build(host.ItemCatalog, db, null, true, true);
            var entry = list.Single(e => e.Key == "vanilla:oakum");
            Assert(entry.CanSpawn && entry.NativeId == NativeCaulkCatalog.OakumPrefab, "qualified native row unavailable");
            var guard=new AdminSpawnReceiptGuard();
            Assert(guard.Submit(op,run)&&!guard.Submit(Guid.NewGuid(),run),"unresolved spawn was repeatable");
            guard.Observe(AdminWorkbenchPhase.Apply,new AdminWorkbenchReply(AdminWorkbenchCode.Unknown){OperationId=op,RunId=run});
            guard.Observe(AdminWorkbenchPhase.Status,new AdminWorkbenchReply(AdminWorkbenchCode.Conflict){OperationId=op,RunId=Guid.NewGuid()});
            Assert(guard.Unresolved,"unknown or mismatched status cleared unresolved operation");
            guard.Observe(AdminWorkbenchPhase.Status,new AdminWorkbenchReply(AdminWorkbenchCode.Applied,"",AdminSpawnWire.EncodeIds(new[]{5u})){OperationId=op,RunId=Guid.NewGuid()});
            Assert(!guard.Unresolved,"durable status did not resolve operation");
            var input = new AdminSpawnInput { Key = entry.Key, Count = 2, Owner = AdminSpawnOwner.Personal };
            Assert(AdminSpawnWire.TryReadSpawn(AdminSpawnWire.EncodeSpawn(input), out var decoded) &&
                decoded.Key == input.Key && decoded.Count == input.Count, "spawn DTO round trip");
            var bad = AdminSpawnWire.EncodeSpawn(input).Concat(new byte[] { 0 }).ToArray();
            Assert(!AdminSpawnWire.TryReadSpawn(bad, out _), "trailing spawn bytes accepted");
            var plan = new AdminSpawnPlan(entry, ItemPlacementKind.WorldShore, Guid.Empty, 0,
                actor, Guid.Empty, ItemAccessMode.Personal, new Vector3[] { new Vector3(100, 1, 100), new Vector3(102, 1, 100) });
            Assert(!host.Economy.CommitAdminSpawnBatch(actor, Guid.Empty, op, plan, 123, out _, out _, out _),
                "missing run identity accepted");
            Assert(db.NextItemId == initial && db.Items.Count == count, "rejected spawn changed items");
            Assert(!host.Economy.CommitAdminSpawnBatch(actor, run, op, plan, 123,out _,out _,out _),"unfenced spawn accepted");
            host.Checkpoints.FenceOptionalFeature(db,DurableWorldFeatures.AdminWorkbenchV1);
            Assert(host.Economy.CommitAdminSpawnBatch(actor, run, op, plan, 123, out var receipt, out var isNew, out var error) &&
                isNew && receipt.Ids.Length == 2, "atomic spawn failed: " + error);
            ids = receipt.Ids;
            Assert(ids.Distinct().Count() == 2 && ids.All(id => db.Items[id].OwnerPlayerId == actor &&
                db.Items[id].PrefabIndex == entry.NativeId && db.Items[id].MissionIndex == -1), "canonical spawn facts lost");
            Assert(host.Economy.CommitAdminSpawnBatch(actor, run, op, plan, 124, out var replay, out isNew, out error) &&
                !isNew && replay.Ids.SequenceEqual(ids) && db.Items.Count == count + 2, "retry duplicated spawn");
            var changed = new AdminSpawnPlan(entry, ItemPlacementKind.WorldShore, Guid.Empty, 0,
                actor, Guid.Empty, ItemAccessMode.Personal, new Vector3[] { new Vector3(100, 1, 101) });
            Assert(!host.Economy.CommitAdminSpawnBatch(actor, run, op, changed, 125, out _, out _, out _),
                "changed operation payload accepted");
            Assert(AdminSpawnLedger.TryGetProvenance(db, ids[0], out var batch) && batch.Actor == actor && batch.OperationId == op,
                "spawn provenance not persisted");
            var copied=new WorldDatabase();
            copied.LoadWorldState(db.CloneSnapshot().SerializeWorldState());
            Assert(AdminSpawnLedger.TryGetProvenance(copied,ids[0],out var copiedReceipt)&&
                copiedReceipt.Ids.SequenceEqual(ids)&&copiedReceipt.Actor==actor&&copied.Items.ContainsKey(ids[1]),
                "full world state snapshot lost provenance");
            // A live item can allocate an identity after the last checkpoint without
            // a durable transaction. Protocol 152 unpaid trade items are one such case.
            // A crash discards this uncommitted row; the later committed admin ID
            // must not be reconstructed from the older allocator watermark.
            transientId=db.AllocateItemId();
            db.Items.Add(transientId,new ItemRecord{ItemId=transientId,PrefabIndex=80,Placement=ItemPlacementKind.WorldShore,UnpaidPurchase=true});
            Assert(!db.CloneCommittedSnapshot().Items.ContainsKey(transientId),"unpaid item fixture must be absent from committed snapshot");
            failedId=db.NextItemId;
            host.Wal.AfterFrameFlushForTest=()=>throw new IOException("injected termination after durable admin spawn frame");
            ExpectWalFence(()=>host.Economy.CommitAdminSpawnBatch(actor,run,failedOp,changed,126,out _,out _,out _));
            Assert(!db.Items.ContainsKey(failedId)&&!AdminSpawnLedger.TryGet(db,failedOp,out _),
                "uncertain WAL append published an item or receipt in memory");
            host.SimulateCrashDispose();
        }
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            Assert(AdminSpawnLedger.TryGet(host.Database, op, out var receipt) && receipt.RunId == run &&
                receipt.Actor == actor && receipt.Ids.SequenceEqual(ids) && ids.All(host.Database.Items.ContainsKey),
                "durable receipt and item IDs did not survive restart");
            Assert(AdminSpawnLedger.TryGet(host.Database,failedOp,out var crashReceipt)&&
                crashReceipt.Ids.SequenceEqual(new[]{failedId})&&host.Database.Items.ContainsKey(failedId),
                "committed frame recovery lost its exact spawn identity");
            Assert(!host.Database.Items.ContainsKey(transientId)&&host.Database.NextItemId>failedId,"replay revived transient allocation or reused committed ID");
        }
    }
    private static void TestAdminSpawnCatalogQualifiedProviders(string tempRoot)
    {
        var db=WorldDatabase.CreateDefault("admin-catalog-proof");
        var labels=new ItemCatalogService();
        var digest=Enumerable.Repeat((byte)0xab,32).ToArray();
        var content=new WorldContentCatalog{Digest=digest};
        var package=new WorldContentCatalog.ModPackage{Registration=new ModRegistrationRecord{
            ModId=5,ModGuid="org.sailwind.catalog.test",ModVersion="1.0",Requirement=ModRequirementPolicy.WorldCritical,SchemaVersion=2}};
        content.Mods.Add(5,package);
        var box=new WorldContentCatalog.Product{Key="box",Mod=package,Kind=WorldContentCatalog.ProductKind.ConsumableBox,Box=24680,Unit=24681,Capacity=7};
        var cargo=new WorldContentCatalog.Product{Key="cargo",Mod=package,Kind=WorldContentCatalog.ProductKind.Cargo,Box=24682,Unit=24682,Capacity=1};
        var starter=new WorldContentCatalog.Product{Key="starter",Mod=package,Kind=WorldContentCatalog.ProductKind.SingleItem,Box=24683,Unit=24683,Capacity=1,StarterBelt=true};
        foreach(var p in new[]{box,cargo,starter})
        {
            content.Prefabs.Add(p.Box,p);if(p.Box!=p.Unit)content.Prefabs.Add(p.Unit,p);
            package.Offers.Add(p.Key,new WorldContentCatalog.Offer{Key=p.Key,Product=p});
        }
        var rows=AdminSpawnCatalog.Build(labels,db,content,false,false,id=>true);
        Assert(rows.Where(r=>r.Provider==package.Registration.ModGuid).All(r=>!r.CanSpawn),"unpinned provider accepted");
        db.Sidecars[WorldContentCatalog.PinKey]=digest;
        rows=AdminSpawnCatalog.Build(labels,db,content,false,false,id=>false);
        Assert(rows.Where(r=>r.Provider==package.Registration.ModGuid).All(r=>!r.CanSpawn),"unadmitted peer catalog accepted");
        var flarePin=new ModRegistrationRecord{ModId=ModConsumable.ModId,ModGuid=ModConsumable.ModGuid,ModVersion=ModConsumable.ModVersion,SchemaVersion=ModConsumable.Schema,
            Requirement=ModRequirementPolicy.WorldCritical,ConfigFingerprint=ModConsumable.ConfigFingerprint,PrefabFingerprint=ModConsumable.PrefabFingerprint};
        rows=AdminSpawnCatalog.Build(labels,db,content,false,false,id=>id==5,true,flarePin,true,true,true);
        Assert(rows.Single(r=>r.NativeId==24680).Amount==7&&rows.Single(r=>r.NativeId==24681).Amount==1&&
            rows.Single(r=>r.NativeId==24682).CanSpawn&&!rows.Single(r=>r.NativeId==24683).CanSpawn,"provider canonical state/start entitlement");
        Assert(rows.Count(r=>r.Provider==ModConsumable.ModGuid&&r.CanSpawn)==8&&
            rows.Single(r=>r.NativeId==ModConsumable.FirstBox).Amount==ModConsumable.Capacity,"flare capacity proof");
        Assert(rows.Count(r=>r.Provider==KemyNavigationWire.Guid&&!r.CanSpawn)==3,"unsupported Kemy initial state not reported");
        Assert(rows.Any(r=>r.Key=="vanilla:raw-food-31"&&r.CanSpawn)&&rows.Any(r=>r.Key=="vanilla:empty-bottle-10"&&r.CanSpawn),"native meals contract not exposed");
        var reply=AdminSpawnWire.EncodeListReply(rows.Length,rows.Take(AdminSpawnWire.PageSize).ToArray());
        Assert(AdminSpawnWire.TryReadListReply(reply,out int total,out var decoded)&&total==rows.Length&&decoded.Length==AdminSpawnWire.PageSize,"catalog page round trip");
        Assert(!AdminSpawnWire.TryReadListReply(reply.Concat(new byte[]{1}).ToArray(),out _,out _),"catalog reply accepted trailing bytes");
    }

    private static void TestAdminSpawnHostPreview(string tempRoot)
    {
        var cfg=new ServerConfig{WorldId="admin-spawn-preview",Port=0,DurableCommandWorld=true,UseRealStarterWorld=false};
        var identity=IdentityCrypto.GenerateIdentity();
        var transport=new ModApiSmokeTransport();
        using var host=new WorldServerHost(Path.Combine(tempRoot,cfg.WorldId),transport,cfg);
        var pos=EconomyEngine.MerchantAnchor(0);
        var player=host.Database.GetOrCreatePlayer(identity.PlayerId,"Operator","");
        player.HasCompletedInitialSpawn=true;player.SupportPos=pos;
        uint net=AuthenticateModClient(host,transport,92,identity,"Operator",Array.Empty<ModRegistrationRecord>(),out bool rejected);
        Assert(!rejected,"host preview fixture admitted");
        var actor=host.Sessions.ByNetId[net];actor.SupportsDedicatedCaulk=true;
        player.HasCompletedInitialSpawn=true;
        SendModWireMsg(host,92,new PlayerStateMsg{NetId=net,Frame=CoordFrame.World,Pos=pos,Rot=Quaternion.identity});
        host.Tick(host.ClockMs+500L);
        var count=host.Database.Items.Count;var next=host.Database.NextItemId;
        var workbenchRun=Guid.NewGuid();
        AdminWorkbenchRequest Request(string key)=>new AdminWorkbenchRequest{RunId=workbenchRun,OperationId=AdminWorkbenchWire.NewOperationId(workbenchRun),
            Payload=AdminSpawnWire.EncodeSpawn(new AdminSpawnInput{Key=key,Count=2,Owner=AdminSpawnOwner.Personal})};
        Assert(host.PrepareAdminItemSpawn(actor,Request("166")).Reply.Code==AdminWorkbenchCode.Unsupported,"bare prefab accepted");
        var staleReq=Request("vanilla:oakum"); var stale=host.PrepareAdminItemSpawn(actor,staleReq);
        Assert(stale.Reply.Code==AdminWorkbenchCode.Prepared,"preview failed: "+stale.Reply.Message);
        Assert(host.Database.Items.Count==count&&host.Database.NextItemId==next,"prepare changed ledger/allocator");
        var staleState=stale.State;
        var oldPos=player.SupportPos;
        player.SupportPos+=new Vector3(3,0,0);
        Assert(host.ApplyAdminItemSpawn(actor,staleReq,staleState).Code==AdminWorkbenchCode.Conflict&&host.Database.Items.Count==count,
            "stale accepted support mutated world");
        player.SupportPos=oldPos;
        var req=Request("vanilla:oakum");
        var prepared=host.PrepareAdminItemSpawn(actor,req);
        Assert(prepared.Reply.Code==AdminWorkbenchCode.Prepared,"second preview failed: "+prepared.Reply.Message);
        Assert(AdminSpawnWire.TryReadPreview(prepared.Reply.Payload,out var preview),"server preview payload");
        // Protocol 152's live sale tombstone is not the final durable cut. The
        // checkpoint can restore BeforeSale at this exact position, so both a
        // fresh prepare and an already prepared Apply must reject overlap.
        uint pendingSaleId=host.Database.AllocateItemId();
        var beforeSale=new ItemRecord{ItemId=pendingSaleId,PrefabIndex=80,Placement=ItemPlacementKind.WorldShore,
            LocalPos=preview.Positions[0],LastConfirmedPos=preview.Positions[0]};
        var pendingSale=beforeSale.Clone();
        pendingSale.Placement=ItemPlacementKind.Tombstone; pendingSale.BeforeSale=beforeSale;
        host.Database.Items.Add(pendingSaleId,pendingSale);
        var recovered=host.Database.CloneCommittedSnapshot();
        Assert(recovered.Items[pendingSaleId].Placement==ItemPlacementKind.WorldShore,
            "fixture must be a real recoverable sales preimage");
        Assert(host.PrepareAdminItemSpawn(actor,Request("vanilla:oakum")).Reply.Code==AdminWorkbenchCode.Conflict,
            "preview ignored a pending-sale preimage occupying the exact position");
        Assert(host.ApplyAdminItemSpawn(actor,req,prepared.State).Code==AdminWorkbenchCode.Conflict&&
            host.Database.Items.Count==count+1,"already prepared spawn ignored newly pending sale");
        host.Database.Items.Remove(pendingSaleId); // fixture only
        uint pendingPurchaseId=host.Database.AllocateItemId();
        host.Database.Items.Add(pendingPurchaseId,new ItemRecord{
            ItemId=pendingPurchaseId,PrefabIndex=80,Placement=ItemPlacementKind.WorldShore,
            LocalPos=preview.Positions[0],UnpaidPurchase=true
        });
        Assert(!host.Database.CloneCommittedSnapshot().Items.ContainsKey(pendingPurchaseId)&&
            host.PrepareAdminItemSpawn(actor,Request("vanilla:oakum")).Reply.Code==AdminWorkbenchCode.Conflict,
            "live unpaid purchase still occupies placement until settlement");
        host.Database.Items.Remove(pendingPurchaseId); // fixture only
        req=Request("vanilla:oakum"); prepared=host.PrepareAdminItemSpawn(actor,req);
        Assert(prepared.Reply.Code==AdminWorkbenchCode.Prepared,"clear space after pending trades");
        transport.Sent.Clear();
        var reply=host.ApplyAdminItemSpawn(actor,req,prepared.State);
        Assert(reply.Code==AdminWorkbenchCode.Applied&&AdminSpawnWire.TryReadIds(reply.Payload,out var ids)&&ids.Length==2&&
            host.Database.Items.Count==count+2&&ids.All(id=>transport.Sent.Any(s=>s.Msg is SpawnObjectMsg sp&&(uint)sp.InstanceId==id)),
            "committed batch not projected: "+reply.Message);
        transport.Sent.Clear();
        var retry=host.ApplyAdminItemSpawn(actor,req,prepared.State);
        Assert(retry.Code==AdminWorkbenchCode.Applied&&host.Database.Items.Count==count+2&&
            !transport.Sent.Any(s=>s.Msg is SpawnObjectMsg),"same receipt republished/duplicated item");
    }

}