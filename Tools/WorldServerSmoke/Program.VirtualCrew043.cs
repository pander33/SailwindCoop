using System;
using System.IO;
using SailwindCoop.Server;
using System.Linq;
using System.Collections.Generic;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using Wire=SailwindCoop.Net.VirtualCrewPayrollWire;

internal static partial class Program
{
    private static ServerConfig CrewConfig(string name)=>new ServerConfig{WorldId=name,Port=0,UseRealStarterWorld=false,ShareMods=false,
        DurableCommandWorld=true,CheckpointIntervalSeconds=600};
    private static Wire.Image CrewImage(params string[] ids)=>new Wire.Image {Members=ids.Select(i=>new KeyValuePair<string,string>(i,"{\"id\":\""+i+"\"}")).ToList(),Extra="{\"postings\":{\"dhow\":[\"ana\"]}}"};
    private static Wire.Data CrewOffer(uint rev,Wire.Image img)=>new Wire.Data{Kind=Wire.Action.Replace,Revision=rev,Roster=Wire.EncodeImage(img)};
    private static void RunVirtualCrew043Tests(string root)
    {
        Test("Virtual Crew 0.4.3: first adoption waits for an old crew client, later admission requires the payroll adapter only from crew users", () =>
        {
            var cfg=CrewConfig("virtual-crew-admission");var tr=new ModApiSmokeTransport();
            using var h=new WorldServerHost(Path.Combine(root,cfg.WorldId),tr,cfg);
            var rec=MakeModRec(Wire.GuidName,ModRequirementPolicy.ClientOptional,Wire.Schema,0u,"0.4.3");rec.Flags=Wire.Flag;
            var vc=new[]{new ModCapabilityEntry{Guid=Wire.Vendor,Version="0.4.3",FeatureFlags=(ulong)ModFeatures.VirtualCrewTrade}};
            var captain=IdentityCrypto.GenerateIdentity();var earlier=IdentityCrypto.GenerateIdentity();
            uint old=AuthenticateModClient(h,tr,90,earlier,"Prior co-op",Array.Empty<ModRegistrationRecord>(),out var denied,capabilities:vc,gameVersion:"1.0.7");
            Assert(!denied,"fresh old world is still usable");
            uint net=AuthenticateModClient(h,tr,91,captain,"Qualified",new[]{rec},out denied,capabilities:vc,gameVersion:"1.0.7");
            var offer=CrewOffer(0,CrewImage("ana"));Guid req=Guid.NewGuid();
            void Offer(){foreach(var bytes in Wire.Pages(h.Database.WorldEpoch,req,Wire.Encode(offer)))SendModWireMsg(h,91,new ModPacketReliableMsg{RoutingTarget=ModRoutingTarget.ToWorldServer,ModId=Wire.Mod,MessageId=Wire.Ingress,PeerNetId=net,Payload=bytes});}
            Offer();var wal=new VirtualCrewPayrollWal(h.WalTx);
            Assert(wal.Get(captain.PlayerId).Revision==0&&(h.Database.RequiredDurableFeatures&DurableWorldFeatures.VirtualCrewPayrollV1)==0,"do not switch a running old client to double payroll");
            h.OnPeerDisconnected(90,"fixture old client leaves");Offer();Assert(wal.Get(captain.PlayerId).Revision==1,"same pending hire can proceed when all actual crew clients qualify");
            AuthenticateModClient(h,tr,92,earlier,"Old",Array.Empty<ModRegistrationRecord>(),out denied,capabilities:vc,gameVersion:"1.0.7");Assert(denied,"old co-op plus real vendor cannot run a second payroll");
            var bad=new[]{new ModCapabilityEntry{Guid=Wire.Vendor,Version="0.4.2",FeatureFlags=(ulong)ModFeatures.VirtualCrewTrade}};
            AuthenticateModClient(h,tr,93,IdentityCrypto.GenerateIdentity(),"Unknown",new[]{rec},out denied,capabilities:bad,gameVersion:"1.0.7");Assert(denied,"mismatched vendor version cannot use local payroll in canonical world");
            AuthenticateModClient(h,tr,94,IdentityCrypto.GenerateIdentity(),"No crew",Array.Empty<ModRegistrationRecord>(),out denied,gameVersion:"1.0.7");Assert(!denied,"unmodded guest may join after adoption");
        });
        Test("Virtual Crew 0.4.3: WAL admission and physical marker cannot disagree before replay or offline transfer", () =>
        {
            string src=NewPlayableWorld(root,"vc-unmarked-wal");Assert(CheckpointWriter.TryLoadLatestValidReadOnly(src,out _,out _,out var cut),"base generation");
            var feature=DurableWorldFeatures.VirtualCrewPayrollV1;var plain=DedicatedWorldProfile.RequiredFeatures;
            using(var wal=new WalJournal(src))
            {
                wal.OpenAndScan(cut.LastOperationId,out _);wal.BindDurableCommandGate(()=>true,()=>plain);
                var rec=new WalRecord{OpKind=(ushort)WalOpKind.VirtualCrewPayrollV1,UtcMs=1,Facts=new byte[]{1}};
                bool refused=false;try{wal.Append(rec);}catch(InvalidOperationException){refused=true;}
                Assert(refused,"the writer itself refuses the unfenced operation");
                wal.BindDurableCommandGate(()=>true,()=>plain|feature);wal.Append(rec);
            }
            var before=M4FileSnapshot(Path.Combine(src,"operations"));AssertLayoutRefused(()=>WalJournal.ScanReadOnly(src,0,out _));AssertLayoutRefused(()=>WalJournal.ScanReadOnlyForTransfer(src,cut.LastOperationId));
            AssertLayoutRefused(()=>{using var live=M5OrdinaryStartup(src).Open(new NullTransport());});Assert(M4SameFiles(Path.Combine(src,"operations"),before),"all readers leave evidence intact");
        });
        Test("Virtual Crew 0.4.3: optional player payroll endpoint is negotiated from the real join; private profile on distant peers", () =>
        {
            var cfg=CrewConfig("virtual-crew-handshake");var transport=new ModApiSmokeTransport();
            using var host=new WorldServerHost(Path.Combine(root,cfg.WorldId),transport,cfg);
            var record=MakeModRec(Wire.GuidName,ModRequirementPolicy.ClientOptional,Wire.Schema,0u,"0.4.3");record.Flags=Wire.Flag|Wire.GuestSaleFlag;
            var legacyRecord=MakeModRec(Wire.GuidName,ModRequirementPolicy.ClientOptional,Wire.Schema,0u,"0.4.3");legacyRecord.Flags=Wire.Flag;
            var caps=new[]{new ModCapabilityEntry{Guid=Wire.Vendor,Version="0.4.3",FeatureFlags=(ulong)ModFeatures.VirtualCrewTrade}};
            var a=IdentityCrypto.GenerateIdentity();var b=IdentityCrypto.GenerateIdentity();var different=IdentityCrypto.GenerateIdentity();
            uint na=AuthenticateModClient(host,transport,79,a,"Captain",new[]{record},out bool denied,capabilities:caps,gameVersion:"1.0.7");
            Assert(!denied&&host.SessionsByNetIdInternal[na].EffectiveModApis.Any(e=>e.ModId==record.ModId&&
                (e.NegotiatedFlags&(Wire.Flag|Wire.GuestSaleFlag))==(Wire.Flag|Wire.GuestSaleFlag)),"0.4.3 guest sale is negotiated");
            uint nb=AuthenticateModClient(host,transport,80,b,"Away",new[]{legacyRecord},out denied,capabilities:caps,gameVersion:"1.0.7");
            Assert(!denied&&host.SessionsByNetIdInternal[nb].EffectiveModApis.Any(e=>e.ModId==record.ModId&&
                (e.NegotiatedFlags&(Wire.Flag|Wire.GuestSaleFlag))==Wire.Flag),"legacy captain remains on its original route");
            uint nx=AuthenticateModClient(host,transport,81,different,"Optional",Array.Empty<ModRegistrationRecord>(),out denied,gameVersion:"1.0.7");
            Assert(!denied&&!host.SessionsByNetIdInternal[nx].EffectiveModApis.Any(e=>(e.NegotiatedFlags&Wire.Flag)!=0),"an unmodded guest joins normally");
            SendModWireMsg(host,79,new PlayerStateMsg{NetId=na,Frame=CoordFrame.World,Pos=new UnityEngine.Vector3(50,0,50),Rot=UnityEngine.Quaternion.identity});
            SendModWireMsg(host,80,new PlayerStateMsg{NetId=nb,Frame=CoordFrame.World,Pos=new UnityEngine.Vector3(25000,0,100),Rot=UnityEngine.Quaternion.identity});
            host.Tick(host.ClockMs+600);
            void Send(uint sid,uint net,Wire.Data data,Guid req,ModRoutingTarget target=ModRoutingTarget.ToWorldServer)
            {foreach(var bytes in Wire.Pages(host.Database.WorldEpoch,req,Wire.Encode(data)))SendModWireMsg(host,sid,new ModPacketReliableMsg{RoutingTarget=target,ModId=Wire.Mod,
                MessageId=Wire.Ingress,PeerNetId=net,BubbleEpoch=host.SessionsByNetIdInternal[net].Routing.BubbleEpoch,Payload=bytes});}
            Guid id=Guid.NewGuid();var offer=CrewOffer(0,CrewImage("ana","lee"));Send(79,na,offer,id);
            var service=new VirtualCrewPayrollWal(host.WalTx);
            Assert(service.Get(a.PlayerId).Revision==1&&service.Get(b.PlayerId).Revision==0,"only authenticated captain owns the roster");
            Assert(!transport.Sent.Any(p=>p.SessionId!=79&&p.Msg is ModPacketReliableMsg m&&m.ModId==Wire.Mod&&m.MessageId==Wire.Egress),"private native metadata not broadcast");
            Send(79,na,offer,id);Send(80,na,CrewOffer(1,CrewImage("spoof")),Guid.NewGuid());Send(79,na,CrewOffer(1,CrewImage("leak")),Guid.NewGuid(),ModRoutingTarget.ToSpecificPlayer);
            Assert(Wire.DecodeImage(service.Get(a.PlayerId).Roster).Members.Count==2&&service.Get(a.PlayerId).Revision==1,"lost ACK, claimed actor or direct relay cannot change another roster");
            Send(80,nb,CrewOffer(0,CrewImage("friend")),Guid.NewGuid());Assert(service.Get(b.PlayerId).Revision==1,"distant player independent of host bubble");
        });
        Test("Virtual Crew 0.4.3: an unconfirmed sale cannot charge a captain through the roster endpoint", () =>
        {
            var cfg=CrewConfig("virtual-crew-no-sale");using var h=new WorldServerHost(Path.Combine(root,cfg.WorldId),new NullTransport(),cfg);
            var p=h.Database.GetOrCreatePlayer(Guid.NewGuid(),"Trader","");p.Currencies=new[]{100,0,0,0};var wal=new VirtualCrewPayrollWal(h.WalTx);
            // Old prototype: a peer claimed an actual/pending fee in a self-reported cargo record.
            // Neither a valid hire nor a malformed sale proposal is an accepted checkout.
            byte[] invented=Wire.Write(w=>{void Str(string x){var b=System.Text.Encoding.UTF8.GetBytes(x);w.Write(b.Length);w.Write(b);}
                w.Write((ushort)1);Str("ana");Str("{\"id\":\"ana\"}");Str("{}");for(int i=0;i<4;i++)w.Write(0);
                w.Write((ushort)1);w.Write(7);w.Write(Guid.NewGuid().ToByteArray());w.Write(9);w.Write(5);w.Write(0);w.Write(89);w.Write(0);w.Write(7);w.Write(true);Str("{}");});
            try{wal.Update(p.PlayerId,Guid.NewGuid(),new Wire.Data{Kind=Wire.Action.Replace,Revision=0,Roster=invented},9,10,h.Checkpoints.FenceOptionalFeature,h.Economy);}catch(InvalidDataException){}
            Assert(p.Currencies[0]==100&&wal.Get(p.PlayerId).Revision==0,"a rejected/late sale neither bills the wallet nor finalizes a roster");
            var req=Guid.NewGuid();var hire=CrewOffer(0,CrewImage("ana"));wal.Update(p.PlayerId,req,hire,9,11,h.Checkpoints.FenceOptionalFeature,h.Economy);
            wal.Update(p.PlayerId,req,hire,9,12,h.Checkpoints.FenceOptionalFeature,h.Economy);
            Assert(p.Currencies[0]==100&&wal.Get(p.PlayerId).Revision==1,"native hiring has no fee or second cargo debit");
        });
        // Fenced World Pack delivery requires local Windows NTFS; the other payroll tests remain portable.
        TestOnWindows("Virtual Crew 0.4.3: partial portable export refuses roster loss; full Embedded to Dedicated World Pack retains payroll and membership", () =>
        {
            string dir=Path.Combine(root,"vcpack");Directory.CreateDirectory(dir);
            string key=M4LocalOwner(dir,out var owner);var choice=EmbeddedOwnedWorld.SelectNew(Path.Combine(dir,"worlds"),key);
            string source=choice.WorldDirectory;
            using(var h=PlayableWorldStartup.PrepareEmbedded(source,PlayableWorldSelection.ForOwnedWorld(choice)).Open(new NullTransport()))
            {
                var player=h.Database.GetOrCreatePlayer(owner,"Owner","");player.Currencies=new[]{25,0,0,0};
                var w=new VirtualCrewPayrollWal(h.WalTx);int day=Math.Max(0,h.Database.GameDay);w.Update(owner,Guid.NewGuid(),CrewOffer(0,CrewImage("ana")),day,10,h.Checkpoints.FenceOptionalFeature,h.Economy);
                Assert(w.PayOneDay(owner,day+1,11,h.Economy,h.Checkpoints.FenceOptionalFeature),"actual payday");
                Assert(h.TryFinalizeShutdown(out var error),"stopped source: "+error);
            }
            Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(source,out var snapshot,out _,out var cut),"checkpoint");
            bool Refuses(Action f){try{f();return false;}catch(InvalidDataException ex){return ex.Message.Contains("Virtual Crew");}}
            Assert(Refuses(()=>OwnerExportView.Create(snapshot,owner)),"host Save and stop / managed native copies must refuse before silently projecting a missing roster");
            var config=new ServerConfig{WorldId=choice.WorldId,ImportOwnerPlayerId=owner};
            string worldJson=Path.Combine(dir,"partial.json"),ownerJson=Path.Combine(dir,"owner.json");
            Assert(Refuses(()=>PortableWorldTransferCli.WriteWorldOnly(source,worldJson,config))&&Refuses(()=>PortableWorldTransferCli.WriteCopy(source,ownerJson,config,owner))&&!File.Exists(worldJson)&&!File.Exists(ownerJson),"both actual CLI projection modes refuse without creating output");
            string dest=TransferOwnedModWorld(dir,source,choice.WorldId,cut.DurableFingerprint(),key);
            using var target=M5OrdinaryStartup(dest).Open(new NullTransport());var row=new VirtualCrewPayrollWal(target.WalTx).Get(owner);
            Assert(row.Salaries[0]==10&&Wire.DecodeImage(row.Roster).Members.Single().Key=="ana"&&target.Database.Players[owner].Currencies[0]==15,"same roster, salary ledger and debit after shell change");
        });
        Test("Virtual Crew 0.4.3: absent player remains on canonical payroll across multiple days, late join, funds changing and clock rollback", () =>
        {
            var cfg=CrewConfig("virtual-crew-calendar");using var h=new WorldServerHost(Path.Combine(root,cfg.WorldId),new NullTransport(),cfg);
            var player=h.Database.GetOrCreatePlayer(Guid.NewGuid(),"Solo","");player.Currencies=new[]{25,0,0,1000};
            var wal=new VirtualCrewPayrollWal(h.WalTx);var q=CrewOffer(0,CrewImage("ana","lee"));h.Database.GameDay=10;
            wal.Update(player.PlayerId,Guid.NewGuid(),q,10,100,h.Checkpoints.FenceOptionalFeature,h.Economy);
            Assert(!wal.PayOneDay(player.PlayerId,10,101,h.Economy,h.Checkpoints.FenceOptionalFeature),"no backdated enlistment charges");
            var held=wal.Update(player.PlayerId,Guid.NewGuid(),CrewOffer(1,CrewImage()),11,101,h.Checkpoints.FenceOptionalFeature,h.Economy);
            Assert(held.Kind==Wire.Action.RetryPayday&&held.Revision==1,"a closing payroll day defers, rather than losing a hire or evading the owed wage");
            h.Database.GameDay=11;h.Tick(h.ClockMs+500);h.Tick(h.ClockMs+600);
            Assert(player.Currencies.SequenceEqual(new[]{5,0,0,1000})&&wal.Get(player.PlayerId).Salaries[0]==20,"midnight charges absent captain once");
            h.Database.GameDay=12;h.Tick(h.ClockMs+1100);Assert(wal.Get(player.PlayerId).UnpaidDays==1&&player.Currencies[0]==0,"partial payday uses only existing money; ignores gold");
            h.Database.GameDay=10;h.Tick(h.ClockMs+1200);h.Database.GameDay=12;h.Tick(h.ClockMs+1300);Assert(wal.Get(player.PlayerId).PaidDay==12&&wal.Get(player.PlayerId).Salaries[0]==25,"backward clock never reopens paid days");
            player.Currencies[1]=170;h.Database.GameDay=13;h.Tick(h.ClockMs+1600);Assert(player.Currencies[1]==10&&wal.Get(player.PlayerId).Salaries[1]==160&&wal.Get(player.PlayerId).UnpaidDays==0,"native currency selection and paid-in-full reset");
            var ended=wal.Update(player.PlayerId,Guid.NewGuid(),CrewOffer(1,CrewImage()),13,110,h.Checkpoints.FenceOptionalFeature,h.Economy);
            Assert(ended.Revision==2&&wal.Get(player.PlayerId).Roster.SequenceEqual(ended.Roster),"explicit fire persisted");
            h.Database.GameDay=20;h.Tick(h.ClockMs+2000);Assert(!wal.PayOneDay(player.PlayerId,20,110,h.Economy,h.Checkpoints.FenceOptionalFeature),"empty roster never charged");
        });
        Test("Virtual Crew 0.4.3: WAL crash replay preserves the exact captain, paid day and vessel posting; retry never bills twice", () =>
        {
            var cfg=CrewConfig("virtual-crew-replay");string world=Path.Combine(root,cfg.WorldId);Guid actor=Guid.NewGuid(),id=Guid.NewGuid();
            var img=CrewImage("ana");var q=CrewOffer(0,img);
            using(var h=new WorldServerHost(world,new NullTransport(),cfg))
            {
                var p=h.Database.GetOrCreatePlayer(actor,"Captain","");p.Currencies=new[]{3,0,22,0};h.Database.GameDay=10;
                Assert(h.WriteEmbeddedCheckpoint()!=null,"predecessor checkpoint");
                var wal=new VirtualCrewPayrollWal(h.WalTx);wal.Update(actor,id,q,10,10,h.Checkpoints.FenceOptionalFeature,h.Economy);
                Assert(p.Currencies[0]==3&&wal.PayOneDay(actor,11,11,h.Economy,h.Checkpoints.FenceOptionalFeature)&&p.Currencies[2]==2,"only the actual payday debits the native salary currency");
                wal.Update(actor,id,q,11,12,h.Checkpoints.FenceOptionalFeature,h.Economy);h.SimulateCrashDispose();
            }
            using(var h=new WorldServerHost(world,new NullTransport(),cfg))
            {
                var wal=new VirtualCrewPayrollWal(h.WalTx);var dto=wal.Get(actor);var saved=Wire.DecodeImage(dto.Roster);
                Assert(h.ReplayedWalRecords==2&&dto.Revision==1&&dto.LastRosterRequest==id&&dto.PaidDay==11&&dto.Salaries[2]==20&&saved.Extra==img.Extra&&h.Database.Players[actor].Currencies.SequenceEqual(new[]{3,0,2,0}),"exact same profile and wallet after crash");
                Assert(!wal.PayOneDay(actor,11,20,h.Economy,h.Checkpoints.FenceOptionalFeature),"duplicate midnight after reload has no effect");
            }
        });
    }
}
