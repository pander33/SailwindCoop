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

        private static bool NativeBtbEnabled=>_vc!=null&&_btbPayrollPatched&&_btbPayroll!=null&&AdapterOn&&
            BetterTradeBookCompat.Ready&&!EconomyOverhaulCompat.Present&&!InteractionContext.Suppressed&&
            CoopBehaviour.Instance?.IsDedicatedWorldContext==true&&CoopBehaviour.Instance.IsDedicatedPlaying&&
            !AuthoritativeCargoTradePatches.RequiresAuthoritativeCargo&&ExactBtbPatchStillInstalled();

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
            if(!NativeBtbEnabled||_vc.BookTaken)return null;
            _vc.ClearNativeBookGuess();
            return new BtbOuterLease(_vc.EnterServerTradeBook(true));
        }

        private sealed class BtbTrade
        {
            internal IDisposable Lease,Token;
            internal BtbTrade Previous;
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
            if(!NativeBtbEnabled||(token!=null?!_vc.IsSoleBookLease(token):_vc.BookTaken))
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
            _btbActive=__state=new BtbTrade{Lease=lease,Token=token,Previous=previous};
        }
        private static void BtbEnd(BtbTrade __state)
        {
            if(__state==null)return;
            try{__state.Lease?.Dispose();}finally{if(ReferenceEquals(_btbActive,__state))_btbActive=__state.Previous;}
        }

        // This is reached only at the native post-commit IL edge (before any
        // receipt display failure or CargoTradeCapture.Finish). DestroyItem
        // has detached a sold crate from saving, but Unity destroys it at end
        // of frame; VC's own Supercargo uses the same native ordering.
        private static void BtbCommitted(object batch,IList created,int action,int count)
        {
            var scope=_btbActive;
            if(scope==null||!NativeBtbEnabled||!_vc.IsSoleBookLease(scope.Token)||!scope.TryCommit())return;
            try
            {
                if(!_btbPayroll.Record(batch,created,action,count,
                    cargo=>{
                        var item=(cargo as Good)?.GetComponent<ShipItem>();
                        var save=item?.GetComponent<SaveablePrefab>();
                        return save==null||save.instanceId<=0?0:save.instanceId;
                    },
                    (cargo,price,currency,buy)=>VcSafe(()=>_vc.RecordNativeBookUnit(((Good)cargo).GetComponent<ShipItem>(),price,currency,buy))))
                    Plugin.Logger?.LogWarning("[Virtual Crew] Better Trade Book completed with an unrecognized unit; no guessed commission was recorded.");
            }
            catch(Exception e){Report(e);}
        }
    }
}
