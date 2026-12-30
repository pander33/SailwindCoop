using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    // Sign and measured body are deliberately simulated; the real checkout/WAL, market,
    // condition calculator, persisted wallet, clone registry and replay are not.
    private sealed class RentalBillSigns : RentalSigns, IRentalReturnAuthority
    {
        internal Guid Vessel;
        internal RentalReturnBasis Observation;
        internal ulong Stamp = 17;
        internal bool UnencumberedAndAtHome;
        public bool TryObserveReturn(WorldClientSession payer, Guid vessel, uint gen, out RentalReturnBasis basis, out ulong stamp)
        { basis = Observation; stamp = Stamp; return UnencumberedAndAtHome && vessel == Vessel && IsLive(payer); }
    }

    private static void TestRentalBasisPreviousReader(M5OwnedPackFixture active, Guid payer)
    {
        string prior = Environment.GetEnvironmentVariable("SAILWIND_RENTAL_RNT1_BASELINE_DLL");
        if (string.IsNullOrEmpty(prior)) return;
        string world = Path.Combine(active.Root,"rnb-upgrade");
        using (var src=CheckpointWriter.OpenExistingStoppedWorld(active.Source)) M5OwnedPackFixture.CopyFixture(src,world);
        // Positive control: this historical build actually supports RNT1, not just ordinary worlds.
        Assert(RunOldServer(prior,out var report,new[]{"--inspect-world-json",world,"--no-pause"})==0,
            "previous reader must understand this actual RNT1 leased world: "+report);
        var order = new RentalIntent(Guid.NewGuid(),70,true);
        int expectedBalance;
        using(var host=M5OrdinaryStartup(world).Open(new NullTransport()))
        {
            var db=host.Database; var lease=RentalLease.Decode(db.Sidecars[RentalLease.Prefix+"70"]);
            var player=db.Players[payer]; var vessel=db.Vessels[lease.Vessel]; expectedBalance=player.Currencies[1];
            player.IsOnline=true; player.CurrentNetId=18; player.SupportKind=SupportAnchorKind.Shore;
            Assert(lease.Terms.Verified(out var home),"leased berth"); player.SupportPos=home.PlayerDockPos;
            vessel.AnchorSet=true; var peer=new WorldClientSession { NetId=18, SessionId=19, PlayerId=payer,
                IdentityPubKeyHex=new string('a',64),Stage=PeerJoinStage.Playing };
            var sign=new RentalBillSigns {Vessel=lease.Vessel,UnencumberedAndAtHome=true,
                Observation=new RentalReturnBasis(vessel.Generation,RentalRateSource.NativeCurrencyMarket,1.9f,0f,0f,true,0.5,
                    RentalSailSource.ConfirmedNotInstalled,0,Array.Empty<RentalSailCondition>())};
            sign.Peers.Add(peer);
            var api=new RentalCheckout(host.WalTx,sign,new[]{lease.Terms},RentalFixtureMarket(db,true,lease.Terms.SettingsDigest,previousRevision:1));
            host.Checkpoints.FenceOptionalFeature(db,RentalWal.BasisFeature);
            long now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Assert(api.TryOffer(peer,order,now,out var offer) && api.Confirm(peer,order,offer.Token,offer.Debit,now+1,out _)!=null,
                "new trailer written to a real RNT1 lease");
            expectedBalance-=offer.Debit;
            host.SimulateCrashDispose();
        }
        void RefusesAll()
        {
            var before=M4FileSnapshot(world); string target=Path.Combine(active.Root,"rnb-old.json");
            foreach(var args in new[]{SmokeBoot(world),new[]{"--inspect-world-json",world,"--no-pause"},
                new[]{"--export-transfer",target,"--world-only","--world",world,"--no-pause"}})
                Assert(RunOldServer(prior,out report,args)!=0 && !File.Exists(target) && ChangedFiles(world,before)=="",
                    "RNT1 reader must refuse RNB1 without a financial change: "+report);
        }
        RefusesAll(); // promotion marker and post-checkpoint return WAL, before any upgraded checkpoint
        using(var host=M5OrdinaryStartup(world).Open(new NullTransport()))
        {
            Assert(host.Database.Players[payer].Currencies[1]==expectedBalance && !RentalLease.Decode(
                host.Database.Sidecars[RentalLease.Prefix+"70"]).Active && host.TryFinalizeShutdown(out _),"new reader recovery");
        }
        RefusesAll();
        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(world,out _,out _,out var cut),"completed bill checkpoint");
        string stage=M5EmptyPackStage(active.Root,"rnb-full-pack");
        using(var copy=StoppedWorldPackPreparation.CreateVerifiedStage(world,stage,Path.Combine(Path.GetDirectoryName(stage),"rnb-final"),
            StoppedWorldPackPreparation.TargetShell.Dedicated,cut.DurableFingerprint(),active.OwnerKey)) copy.ConfirmPreparation(copy.Preview);
        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(stage,out var restored,out var receipts,out _) &&
            (restored.RequiredDurableFeatures&RentalWal.BasisFeature)!=0 && restored.Players[payer].Currencies[1]==expectedBalance &&
            receipts.Any(r=>r.PlayerId==payer && r.ClientRequestGuid==order.Request),
            "complete WorldPack retains the priced settlement and its private receipt");
        Console.WriteLine("RNB1 previous RNT1 server: 1 accepted control, 6 refused opens, unchanged content; full pack verified.");
    }

    private static void TestOpenWorldRentalBill(string root)
    {
        foreach(byte release in new byte[]{2,3})
        {
            var db = new WorldDatabase { WorldId=Guid.NewGuid().ToString("N"), GameDay=7 };
            var tariff = new RentalTariff124 { Scene=20, Port=0, Berth=0, Currency=0, Price=75,
                GoldRate=0.006, HomeRate=0.22, FxDay=7, Daily=138, Deposit=550, SettingsDigest=new string('b',64),
                GameDigest=SailwindBuildProfile.Assembly107,
                EconomyDigest=release==2 ? CargoPriceGridProvider.ReleasedEoDigest : ModCatalog.EconomyOverhaul133Digest };
            Assert(tariff.Verified(out var home),"released sign tariff");
            var player = new PlayerRecord { PlayerId=Guid.NewGuid(),CrewId=Guid.NewGuid(),IsOnline=true, CurrentNetId=12,
                SupportKind=SupportAnchorKind.Shore, SupportPos=home.PlayerDockPos };
            var crew = new CrewRecord {CrewId=player.CrewId, LeaderPlayerId=player.PlayerId};
            var s = new WorldClientSession { NetId=12, SessionId=11, PlayerId=player.PlayerId, Stage=PeerJoinStage.Playing, IdentityPubKeyHex="owner" };
            crew.MemberPlayerIds.Add(player.PlayerId); player.Currencies[0]=900000; player.Reputation[0]=3600;
            db.Players.Add(player.PlayerId,player); db.Crews.Add(crew.CrewId,crew);
            db.InitializeDurableCommandWorld(DedicatedWorldProfile.RequiredFeatures);
            var baseline=db.CloneSnapshot();
            string dir=Path.Combine(root,"rental-bill-"+release);
            using var cp=new CheckpointWriter(dir); cp.AcquireWorldLock();
            cp.CreateFreshDurableCommandLayout(DedicatedWorldProfile.RequiredFeatures);
            cp.WriteCheckpoint(db,Array.Empty<OperationReceiptRecord>()); cp.FenceOptionalFeature(db,RentalWal.Feature);
            var signs=new RentalBillSigns {Release=release}; signs.Peers.Add(s);
            var rent=new RentalIntent(Guid.NewGuid(),20,false); var ret=new RentalIntent(Guid.NewGuid(),20,true);
            var rates=RentalFixtureMarket(db,release==3,tariff.SettingsDigest);
            using(var wal=new WalJournal(dir))
            {
                wal.OpenAndScan(0,out _); wal.BindDurableCommandGate(()=>true,()=>db.RequiredDurableFeatures);
                var tx=WalTransactionService.CreateStandardReplayRouter(db,wal,new ReceiptCache(),null,null);
                var c=new RentalCheckout(tx,signs,new[]{tariff},rates);
                Assert(c.TryOffer(s,rent,10,out var hire) && c.Confirm(s,rent,hire.Token,550,11,out _)?.OperationId==1,"deposit");
                var vessel=db.Vessels.Values.Single(); signs.Vessel=vessel.VesselId; vessel.HullDamage=0.2f;
                RentalReturnBasis Read(double clean=0.6d,float rate=0.22f,uint gen=1,RentalRateSource fx=RentalRateSource.NativeCurrencyMarket) =>
                    new RentalReturnBasis(gen,fx,rate,0.2f,1000f,true,clean,RentalSailSource.Measured,0.5f,
                        new[]{new RentalSailCondition(100f,10f,9f,1f)});
                signs.Observation=Read();
                Assert(!c.TryOffer(s,ret,12,out _),"no proof of both mooring and cleared Bottomry");
                signs.UnencumberedAndAtHome=true; vessel.AnchorSet=false; vessel.Moorings.Clear();
                Assert(!c.TryOffer(s,ret,12,out _),"no server mooring: a sign observation alone cannot authorize removing a hull");
                vessel.AnchorSet=true; var startingPos=vessel.RealPos; vessel.RealPos+=new UnityEngine.Vector3(26,0,0);
                Assert(!c.TryOffer(s,ret,12,out _),"outside the authenticated home berth after capture");
                vessel.RealPos=startingPos;
                signs.Observation=Read(rate:1f); Assert(!c.TryOffer(s,ret,12,out _),"wrong rate for present currency market");
                signs.Observation=Read(rate:0.22f,fx:RentalRateSource.AbsentMarketFallback);
                Assert(!c.TryOffer(s,ret,12,out _),"fallback must use spot, not smoothed");
                signs.Observation=Read(gen:2); Assert(!c.TryOffer(s,ret,12,out _),"different hull generation");
                signs.Observation=Read();
                Assert(c.TryOffer(s,ret,13,out var q) && q.Debit==2176,"native rent 138 + 2*(1153 hull + 11 sail + 130 cleaning) - deposit 550");
                Assert(c.Confirm(s,ret,q.Token,q.Debit,14,out _)==null && wal.LastOperationId==1 &&
                    player.Currencies[0]==899450 && db.Vessels.Count==1,"RNT1 alone cannot charge or retire a vessel");
                cp.FenceOptionalFeature(db,RentalWal.BasisFeature);
                Assert(c.TryOffer(s,ret,15,out q),"observed return");
                signs.Observation=Read(clean:0.8d);
                Assert(c.Confirm(s,ret,q.Token,q.Debit,16,out _)==null,"changed raw dirt, same rounded fee");
                Assert(c.TryOffer(s,ret,17,out q),"requote");
                signs.Stamp++;
                Assert(c.Confirm(s,ret,q.Token,q.Debit,18,out _)==null,"simulator handoff even if samples are identical");
                Assert(c.TryOffer(s,ret,19,out q),"new authority");
                vessel.HullDamage=0.21f;
                Assert(c.Confirm(s,ret,q.Token,q.Debit,20,out _)==null && wal.LastOperationId==1,"hull changed server-side");
                vessel.HullDamage=0.2f;
                Assert(c.TryOffer(s,ret,21,out q) && c.Confirm(s,ret,q.Token,q.Debit,22,out var view)?.OperationId==2 &&
                    !view.Active && db.Vessels.Count==0 && player.Currencies[0]==897274,"single atomic settlement");
                Assert(c.Confirm(s,ret,q.Token,q.Debit,23,out _)==null && c.TryStatus(s,ret,23,out _) && wal.LastOperationId==2,
                    "lost-reply recovery cannot charge or retire twice");
            }
            using(var wal=new WalJournal(dir))
            {
                wal.OpenAndScan(0,out var frames);
                var f=frames.Single(x=>x.OperationId==2);
                Assert(RentalWal.HasReturnBasis(f.Facts) && WalJournal.RequiredFeatureFor(f)==(RentalWal.Feature|RentalWal.BasisFeature) &&
                    f.Receipt.Length==RentalLease.Size+4,"new private WAL basis; old bounded receipt shape");
                var historical=baseline.CloneSnapshot();
                var audit=WalTransactionService.CreateStandardReplayRouter(historical,wal,new ReceiptCache(),null,null);
                Assert(audit.ReplayOne(frames.Single(r=>r.OperationId==1)),"old rental frame");
                var corrupt = new WalRecord {OperationId=f.OperationId,OpKind=f.OpKind,PlayerId=f.PlayerId,
                    ClientRequestGuid=f.ClientRequestGuid,UtcMs=f.UtcMs,Facts=(byte[])f.Facts.Clone(),Receipt=f.Receipt};
                Buffer.BlockCopy(BitConverter.GetBytes(float.NaN),0,corrupt.Facts,1+RentalLease.Size+4+5,4);
                Refused(()=>audit.ReplayOne(corrupt),"non-finite basis, even with an otherwise valid receipt");
                Assert(historical.Vessels.Count==1 && historical.Players[player.PlayerId].Currencies[0]==899450 &&
                    historical.LastOperationId==1 && (historical.RequiredDurableFeatures&RentalWal.BasisFeature)==0,
                    "bad trailer does not change receipt, money, storage layout or custody");
                var oldReceipt=(byte[])f.Receipt.Clone();
                Buffer.BlockCopy(BitConverter.GetBytes(138-550),0,oldReceipt,RentalLease.Size,4);
                var oldReturn=new WalRecord {OperationId=f.OperationId,OpKind=f.OpKind,PlayerId=f.PlayerId,ClientRequestGuid=f.ClientRequestGuid,
                    UtcMs=f.UtcMs,Receipt=oldReceipt,Facts=new byte[]{253}.Concat(oldReceipt).ToArray()};
                Assert(audit.ReplayOne(oldReturn) && historical.Vessels.Count==0 && historical.Players[player.PlayerId].Currencies[0]==899862 &&
                    (historical.RequiredDurableFeatures&RentalWal.BasisFeature)==0,"historical RNT1 return retains its exact rent-only amount");
                var tx=WalTransactionService.CreateStandardReplayRouter(baseline,wal,new ReceiptCache(),null,null);
                Assert(tx.ReplayAll(frames)==2 && tx.ReplayAll(frames)==0 && baseline.Players[player.PlayerId].Currencies[0]==897274 &&
                    baseline.Vessels.Count==0 && (baseline.RequiredDurableFeatures&RentalWal.BasisFeature)!=0,"cold replay without any loaded native sign");
            }
        }
        var absent=new RentalReturnBasis(1,RentalRateSource.AbsentMarketFallback,1f,0,0,true,0.95d,
            RentalSailSource.ConfirmedNotInstalled,0,Array.Empty<RentalSailCondition>());
        Assert(absent.TryFees(75,out int none) && none==0 && RentalReturnBasis.Decode(absent.Encode(),0).TryFees(75,out none) && none==0,
            "clean 95% threshold and genuinely uninstalled Sail Damage; no invented charge");
        var unknown=new RentalReturnBasis(1,RentalRateSource.AbsentMarketFallback,1f,0,0,true,0.95d,
            (RentalSailSource)0,0,Array.Empty<RentalSailCondition>());
        Assert(!unknown.TryFees(75,out _),"unqualified optional adapter is not proof of no sail damage");
        Refused(()=>RentalReturnBasis.Decode(absent.Encode().Concat(new byte[]{1}).ToArray(),0),"no partial/trailing WAL facts");
        Refused(()=>DurableWorldLayout.Encode(RentalWal.BasisFeature),"cannot advertise priced returns without rental storage");
    }
}
