using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Runtime;

namespace SailwindCoop.Sync
{
    internal static partial class VirtualCrewCompat
    {
        private static VirtualCrewBetterTradeBook _btbPayroll;
        private static bool _btbPayrollPatched;
        private static IDisposable _btbOuterToken;
        private static BtbTrade _btbActive;

        private static bool NativeBtbRoute=>_vc!=null&&_btbPayrollPatched&&_btbPayroll!=null&&AdapterOn&&
            BetterTradeBookCompat.Ready&&!EconomyOverhaulCompat.Present&&!InteractionContext.Suppressed&&
            CoopBehaviour.Instance?.IsDedicatedWorldContext==true&&CoopBehaviour.Instance.IsDedicatedPlaying&&
            !AuthoritativeCargoTradePatches.RequiresAuthoritativeCargo&&ExactBtbPatchStillInstalled();

        private static bool NativeBtbBookReady
        {
            get
            {
                var c=CoopBehaviour.Instance?.Dedicated;
                return GameState.playing && !GameState.currentlyLoading && VcWorld && _vcReady && _vcJournalReady && !_vcInRestore && !_vcMissingLocal &&
                    c!=null && _vcBinding!=null && _vcBinding.Matches(c,_vc.Manager,c.WorldId,c.WorldEpoch,
                        c.PlayerId,LocalInstanceSlot.CurrentSlot,c.SessionId,c.JoinTicket,_vcSettingsLoaded);
            }
        }

        private static bool ExactBtbPatchStillInstalled()
        {
            var trade=BetterTradeBookCompat.NativeTrade;
            var patches=trade==null?null:Harmony.GetPatchInfo(trade);
            return patches!=null&&patches.Transpilers.Count==1&&Equals(patches.Transpilers[0].PatchMethod,
                AccessTools.DeclaredMethod(typeof(VirtualCrewCompat),nameof(BtbTranspile)));
        }

        private static void InstallBetterTradeBookPayroll(Harmony harmony)
        {
            var trade=BetterTradeBookCompat.NativeTrade;
            var binding=VirtualCrewBetterTradeBook.Bind(trade);
            if(binding==null||Harmony.GetPatchInfo(trade)?.Transpilers.Count>0)return;
            // Do not suppress a normal native BuyGood/SellGood if BTB is not
            // actually the replacement of both of these entry points.
            foreach(var pair in new[]{new KeyValuePair<string,string>(nameof(EconomyUI.BuyGood),"BulkBuyPatch"),
                new KeyValuePair<string,string>(nameof(EconomyUI.SellGood),"BulkSellPatch")})
            {
                var old=Harmony.GetPatchInfo(AccessTools.DeclaredMethod(typeof(EconomyUI),pair.Key,Type.EmptyTypes));
                if(old==null||!old.Prefixes.Any(p=>p.PatchMethod.DeclaringType.Assembly==trade.DeclaringType.Assembly&&
                    p.PatchMethod.DeclaringType.Name==pair.Value&&p.PatchMethod.Name=="Prefix"))return;
            }
            _btbPayroll=binding;
            try
            {
                var begin=Hook(nameof(BtbBegin));begin.priority=Priority.First+1;
                harmony.Patch(trade,prefix:begin,transpiler:Hook(nameof(BtbTranspile)),finalizer:Hook(nameof(BtbEnd)));
                _btbPayrollPatched=true;
            }
            catch{_btbPayroll=null;_btbPayrollPatched=false;throw;}
        }
        private static IEnumerable<CodeInstruction> BtbTranspile(IEnumerable<CodeInstruction> instructions,MethodBase original)
            =>VirtualCrewBetterTradeBook.InsertCompletion(instructions,original);

        private sealed class BtbOuterLease:IDisposable
        {
            private IDisposable _lease;
            internal BtbOuterLease(IDisposable lease){_lease=lease;_btbOuterToken=lease;}
            public void Dispose()
            {
                if(_lease==null)return;
                try{_lease.Dispose();}finally{if(ReferenceEquals(_btbOuterToken,_lease))_btbOuterToken=null;_lease=null;}
            }
        }
        private static IDisposable BeginNativeBtbBook()
        {
            if(!NativeBtbRoute||_vc.BookTaken)return null;
            _vc.ClearNativeBookGuess();
            return new BtbOuterLease(_vc.EnterServerTradeBook(true));
        }

        private sealed class BtbTrade
        {
            internal IDisposable Lease,Token;
            internal BtbTrade Previous;
            internal bool NestedCapture;
            internal VirtualCrewLocalBinding Captain;
            private bool _committed;
            internal bool TryCommit()
            {if(_committed)return false;_committed=true;return true;}
        }
        private static void BtbBegin(out BtbTrade __state)
        {
            __state=null;
            var previous=_btbActive;
            var token=previous!=null?previous.Token:_btbOuterToken;
            // Each Execute has its own completion latch. Even an unqualified
            // nested Execute must not accidentally settle its parent's active cut.
            if(!NativeBtbRoute||(token!=null?!_vc.IsSoleBookLease(token):_vc.BookTaken))
            {
                if(previous!=null)_btbActive=__state=new BtbTrade{Previous=previous};
                return;
            }
            IDisposable lease=null;
            if(token==null)
            {
                _vc.ClearNativeBookGuess();
                token=lease=_vc.EnterServerTradeBook(true);
            }
            _btbActive=__state=new BtbTrade{Lease=lease,Token=token,Previous=previous,
                NestedCapture=CargoTradeCapture.Active,Captain=NativeBtbBookReady?_vcBinding:null};
        }
        private static void BtbEnd(BtbTrade __state)
        {
            if(__state==null)return;
            try{__state.Lease?.Dispose();}finally{if(ReferenceEquals(_btbActive,__state))_btbActive=__state.Previous;}
        }

        // A successful BTB Execute proves the local prices only. No bookkeeping or wallet
        // change until the exact canonical item transaction has a WorldServer WAL receipt.
        private static void BtbCommitted(object batch,IList created,int action,int count)
        {
            var scope=_btbActive;
            if(scope==null||scope.NestedCapture||!NativeBtbRoute||!_vc.IsSoleBookLease(scope.Token)||!scope.TryCommit())return;
            if(scope.Captain==null||!ReferenceEquals(scope.Captain,_vcBinding)||!NativeBtbBookReady)
            {
                Plugin.Logger?.LogWarning("[Virtual Crew] Native trade completed while this captain's crew book was loading; no guessed commission was recorded.");
                return;
            }
            try
            {
                var units=new List<VirtualCrewBookCut.Unit>();
                bool recognized=_btbPayroll.Record(batch,created,action,count,
                    cargo=>{
                        var save=(cargo as Good)?.GetComponent<SaveablePrefab>();
                        return save==null||save.instanceId<=0?0:save.instanceId;
                    },
                    (cargo,price,currency,buy)=>{
                        var item=((Good)cargo).GetComponent<ShipItem>();
                        var save=item.GetComponent<SaveablePrefab>();
                        units.Add(new VirtualCrewBookCut.Unit{Item=item,Prefab=save.prefabIndex,Price=price,Currency=currency});
                    });
                if(recognized && units.Count==count)
                {
                    var captain=scope.Captain;
                    var cut=_vc.Recorder.Capture(_vc.Manager,units.ToArray(),action==0,
                        ()=>ReferenceEquals(captain,_vcBinding)&&NativeBtbBookReady&&!_vc.BookTaken);
                    CargoTradeCapture.StageNativeBook(cut);
                }
                else Plugin.Logger?.LogWarning("[Virtual Crew] Better Trade Book completed with an unrecognized unit; no guessed commission was recorded.");
            }
            catch(Exception e){Report(e);}
        }
    }
}
