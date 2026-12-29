using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using Wire=SailwindCoop.Net.VirtualCrewPayrollWire;

namespace SailwindCoop.WorldServer
{
    // One world-owned row per captain. Salary day and the resolved wallet postimage are in one WAL append.
    // The roster revision belongs only to roster writes, so a payday never races the captain's pending hire.
    internal sealed class VirtualCrewPayrollWal : IWalRecordHandler
    {
        private const string Prefix="vc_pay1_";
        private readonly WalTransactionService tx;
        internal VirtualCrewPayrollWal(WalTransactionService tx){this.tx=tx;}
        public WalOpKind OpKind=>WalOpKind.VirtualCrewPayrollV1;
        internal static bool IsReserved(string key)=>key!=null&&key.StartsWith(Prefix,StringComparison.OrdinalIgnoreCase);
        private static string Key(Guid actor)=>Prefix+actor.ToString("N");
        internal Wire.Data Get(Guid actor)
        {
            if(!tx.Database.Sidecars.TryGetValue(Key(actor),out var bytes))return new Wire.Data{Kind=Wire.Action.Current};
            var p=Wire.Decode(bytes);if(p.Kind!=Wire.Action.Current||p.Revision==0||p.Roster.Length==0||p.PaidDay<0)throw Wire.Bad();return p;
        }
        internal Wire.Data Update(Guid actor,Guid request,Wire.Data offer,int day,long now,Action<WorldDatabase,DurableWorldFeatures> fence,EconomyEngine economy)
        {
            lock(tx.SyncRoot)
            {
                tx.EnsureCommittedCutLocked();
                var current=Get(actor);
                if(offer.Kind==Wire.Action.Query)return current;
                if(request==Guid.Empty||actor==Guid.Empty||offer.Kind!=Wire.Action.Replace||!tx.Database.Players.ContainsKey(actor)||day<0)throw Wire.Bad();
                int beforeCount=current.Roster.Length==0?0:Wire.UnpackRoster(current.Roster,null,out _);
                Wire.UnpackRoster(offer.Roster,null,out _);
                bool same=current.Roster.SequenceEqual(offer.Roster);
                if(same)return current;
                if(beforeCount>0&&current.PaidDay<day){current.Kind=Wire.Action.RetryPayday;return current;}
                if(current.Revision!=offer.Revision || current.Revision==uint.MaxValue ||
                    tx.Receipts.TryGet(actor,request,now,out _) ||
                    !CheckpointWriter.HasSidecarRoom(tx.Database,(current.Revision==0?1:0)+(tx.Database.Sidecars.ContainsKey(DurableWorldLayout.FeatureSidecar)?0:1)))
                {current.Kind=Wire.Action.Conflict;return current;}
                if(!tx.Database.IsDurableCommandWorld||fence==null)throw Wire.Bad();
                uint revision=current.Revision;
                int priorDay=current.PaidDay;
                if(beforeCount==0){current.PaidDay=Math.Max(current.PaidDay,day);current.UnpaidDays=0;}
                var old=current.Roster.Length>0?Wire.DecodeImage(current.Roster):new Wire.Image();
                var proposed=Wire.DecodeImage(offer.Roster);
                var originals=old.Goods.ToDictionary(x=>x.Id);
                var balance=economy.ResolveActiveWallet(tx.Database.Players[actor],out var crew);
                if(balance==null||balance.Length!=4)throw Wire.Bad();
                int[] costs=new int[4];proposed.Shares=(int[])old.Shares.Clone();
                foreach(var sale in proposed.Goods)
                {
                    originals.TryGetValue(sale.Id,out var prior);
                    if(prior!=null&&prior.Purchase==sale.Purchase&&!prior.SamePurchase(sale)){var bad=Get(actor);bad.Kind=Wire.Action.Conflict;return bad;}
                    if(prior!=null&&prior.SamePurchase(sale)&&prior.Sold)
                    {
                        if(!sale.Sold||prior.Currency!=sale.Currency){current.Kind=Wire.Action.Conflict;return current;}
                        sale.Paid=prior.Paid;originals.Remove(sale.Id);continue;
                    }
                    originals.Remove(sale.Id);
                    if(!sale.Sold||sale.Paid==0)continue;
                    int c=sale.Currency;sale.Paid=Math.Min(sale.Paid,Math.Max(0,balance[c]-costs[c]));
                    costs[c]=checked(costs[c]+sale.Paid);proposed.Shares[c]=(int)Math.Min(int.MaxValue,(long)proposed.Shares[c]+sale.Paid);
                }
                // The native mod retains sold goods to present its own payroll and to avoid a second commission.
                // Keep those native records if a late capture omitted them; this is not an operation history.
                foreach(var oldGood in originals.Values)if(oldGood.Sold)proposed.Goods.Add(oldGood);
                byte[] roster;
                try { roster=Wire.EncodeImage(proposed); } catch(InvalidDataException) { var conflict=Get(actor);conflict.Kind=Wire.Action.Conflict;return conflict; }
                if(costs.Any(c=>c>0))current.LastShareDay=Math.Max(current.LastShareDay,day);
                current.Revision++;current.Roster=roster;current.LastRosterRequest=request;
                Commit(actor,request,revision,priorDay,current,balance,crew?.CrewId??Guid.Empty,-1,0,0,now,fence,costs);
                return current;
            }
        }
        // Native 0.4.3 compares starting-price value, not today's exchange rate; coin 3 is never a salary currency.
        private static readonly int[] Rates={10,80,20};
        private static readonly float[] Prices={.22f,1.9f,.5f};
        internal bool PayOneDay(Guid actor,int throughDay,long now,EconomyEngine economy,Action<WorldDatabase,DurableWorldFeatures> fence)
        {
            lock(tx.SyncRoot)
            {
                tx.EnsureCommittedCutLocked();
                if(!tx.Database.Players.TryGetValue(actor,out var p))return false;
                var row=Get(actor);if(row.PaidDay<0||row.PaidDay>=throughDay||row.Roster.Length==0)return false;
                int count=Wire.UnpackRoster(row.Roster,null,out _);if(count==0)return false;
                int[] wallet=economy.ResolveActiveWallet(p,out var crew);if(wallet==null||wallet.Length!=4)throw Wire.Bad();
                int c=0;for(int i=1;i<3;i++)if(Math.Max(0,wallet[i])/Prices[i]>Math.Max(0,wallet[c])/Prices[c])c=i;
                int owe=count*Rates[c],paid=Math.Min(Math.Max(0,wallet[c]),owe),oldDay=row.PaidDay;
                row.PaidDay=checked(oldDay+1);row.UnpaidDays=paid<owe?(int)Math.Min(int.MaxValue,(long)row.UnpaidDays+1):0;row.Salaries[c]=(int)Math.Min(int.MaxValue,(long)row.Salaries[c]+paid);
                Commit(actor,Guid.NewGuid(),row.Revision,oldDay,row,wallet,crew?.CrewId??Guid.Empty,c,wallet[c],wallet[c]-paid,now,fence);
                return true;
            }
        }
        private void Commit(Guid actor,Guid req,uint beforeRev,int beforeDay,Wire.Data post,int[] wallet,Guid crew,int coin,int before,int after,long now,Action<WorldDatabase,DurableWorldFeatures> fence,int[] shares=null)
        {
            byte[] data=Wire.Encode(post);
            byte[] facts=Wire.Write(w=>{w.Write((byte)1);w.Write(beforeRev);w.Write(beforeDay);w.Write(crew.ToByteArray());w.Write((sbyte)coin);w.Write(before);w.Write(after);
                // Only roster changes carry the body. A payday carries the counters, never a repeated roster.
                if(coin<0){for(int i=0;i<4;i++){w.Write(wallet[i]);w.Write(checked(wallet[i]-shares[i]));}w.Write(data.Length);w.Write(data);}else{w.Write(post.PaidDay);w.Write(post.UnpaidDays);foreach(int i in post.Salaries)w.Write(i);}});
            if((tx.Database.RequiredDurableFeatures&DurableWorldFeatures.VirtualCrewPayrollV1)==0)fence(tx.Database,DurableWorldFeatures.VirtualCrewPayrollV1);
            tx.CommitExternalTransaction(OpKind,actor,req,now,facts,BitConverter.GetBytes(post.Revision),operation=>
            {
                tx.Database.Sidecars[Key(actor)]=data;if(coin>=0)wallet[coin]=after;else for(int i=0;i<4;i++)wallet[i]-=shares[i];
            });
        }
        public void ApplyReplay(WalRecord rec)
        {
            if(rec.PlayerId==Guid.Empty||rec.ClientRequestGuid==Guid.Empty||rec.Receipt?.Length!=4||
                !tx.Database.IsDurableCommandWorld)throw Wire.Bad();
            var prior=Get(rec.PlayerId);int[] wallet=null,remaining=null;int idx=-1,after=0;
            byte[] result=Wire.Read(rec.Facts,r=>
            {
                if(r.ReadByte()!=1||r.ReadUInt32()!=prior.Revision||r.ReadInt32()!=prior.PaidDay)throw Wire.Bad();
                var crew=new Guid(Wire.Exact(r,16));idx=r.ReadSByte();int before=r.ReadInt32();after=r.ReadInt32();Wire.Data next;
                if(idx==-1){if(before!=0||after!=0||!tx.Database.Players.TryGetValue(rec.PlayerId,out var owner))throw Wire.Bad();
                    wallet=crew==Guid.Empty?owner.Currencies:tx.Database.Crews.TryGetValue(crew,out var shared)?shared.Treasury:null;
                    if(wallet==null||wallet.Length!=4)throw Wire.Bad();remaining=new int[4];
                    for(int i=0;i<4;i++){int source=r.ReadInt32();remaining[i]=r.ReadInt32();if(source!=wallet[i]||remaining[i]>source||remaining[i]<Math.Min(0,source))throw Wire.Bad();}
                    next=Wire.Decode(Wire.Exact(r,r.ReadInt32()));
                    if(next.Kind!=Wire.Action.Current||next.LastRosterRequest!=rec.ClientRequestGuid||next.Revision!=checked(prior.Revision+1)||next.Roster.Length==0||next.PaidDay<prior.PaidDay||next.PaidDay<0||
                        next.LastShareDay<prior.LastShareDay||remaining.SequenceEqual(wallet)&&next.LastShareDay!=prior.LastShareDay||!next.Salaries.SequenceEqual(prior.Salaries))throw Wire.Bad();}
                else
                {
                    if(idx<0||idx>=3||after>before||after<Math.Min(0,before)||prior.Roster.Length==0||!tx.Database.Players.TryGetValue(rec.PlayerId,out var p))throw Wire.Bad();
                    wallet=crew==Guid.Empty?p.Currencies:tx.Database.Crews.TryGetValue(crew,out var shared)?shared.Treasury:null;
                    if(wallet==null||wallet.Length!=4||wallet[idx]!=before)throw Wire.Bad();
                    next=prior;int day=r.ReadInt32(),unpaid=r.ReadInt32();if(day!=checked(next.PaidDay+1)||unpaid<0)throw Wire.Bad();
                    next.PaidDay=day;next.UnpaidDays=unpaid;
                    for(int i=0;i<4;i++){int total=r.ReadInt32();if(total!=(int)Math.Min(int.MaxValue,(long)next.Salaries[i]+(i==idx?before-after:0)))throw Wire.Bad();next.Salaries[i]=total;}
                }
                if(BitConverter.ToUInt32(rec.Receipt,0)!=next.Revision)throw Wire.Bad();return Wire.Encode(next);
            });
            tx.Database.Sidecars[DurableWorldLayout.FeatureSidecar]=DurableWorldLayout.Encode(tx.Database.RequiredDurableFeatures|DurableWorldFeatures.VirtualCrewPayrollV1);
            tx.Database.Sidecars[Key(rec.PlayerId)]=result;if(idx>=0)wallet[idx]=after;else Array.Copy(remaining,wallet,4);
            tx.Receipts.Add(new OperationReceiptRecord {OperationId=rec.OperationId,PlayerId=rec.PlayerId,ClientRequestGuid=rec.ClientRequestGuid,
                OpKind=rec.OpKind,Status=(byte)OperationReceiptStatus.Applied,DomainRevision=tx.Database.DomainRevision+1,UtcMs=rec.UtcMs,ResultPayload=rec.Receipt});
        }
    }
}
