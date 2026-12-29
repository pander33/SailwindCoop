using System;
using HarmonyLib;
using SailwindCoop.Runtime;

namespace SailwindCoop.Sync
{
    internal static class PrintedReceiptPatches
    {
        internal static void Install(Harmony harmony)
        {
            HarmonyMethod Hook(string name) => new HarmonyMethod(typeof(PrintedReceiptPatches), name);
            harmony.Patch(AccessTools.DeclaredMethod(typeof(TradeReceiptsUI), nameof(TradeReceiptsUI.ReceiveReceipt), new[]{typeof(TradeReceipt)}),
                prefix:Hook(nameof(BeforePrint)), postfix:Hook(nameof(AfterPrint)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(TradeReceiptsUI), nameof(TradeReceiptsUI.ShowReceipt), new[]{typeof(int)}),
                prefix:Hook(nameof(BeforeShow)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(TradeReceiptsUI), nameof(TradeReceiptsUI.OnEnable), Type.EmptyTypes),
                prefix:Hook(nameof(BeforeList)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(EconomyUIReceiptScribe), "Awake", Type.EmptyTypes),
                postfix:Hook(nameof(AfterScribeAwake)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(EconomyUIReceiptScribe), nameof(EconomyUIReceiptScribe.DiscardOldReceipt), Type.EmptyTypes),
                postfix:Hook(nameof(AfterDiscard)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(EconomyUIReceiptScribe), nameof(EconomyUIReceiptScribe.AddTransaction), new[]{typeof(int),typeof(int),typeof(int),typeof(int)}),
                postfix:Hook(nameof(AfterDiscard)));
        }

        private sealed class PrintContext
        {
            internal DedicatedClientSession Session;
            internal long Ticket;
        }
        private static void BeforePrint(TradeReceiptsUI __instance, out PrintContext __state)
        {
            __state = null;
            try
            {
                var session = CoopBehaviour.Instance?.Dedicated;
                if (session == null) return;
                long ticket = session.NativeReceiptTicket(__instance);
                if (ticket > 0) __state = new PrintContext { Session=session, Ticket=ticket };
            }
            catch (Exception e) { DedicatedClientSession.WarnReceipt(e); }
        }
        private static void AfterPrint(TradeReceiptsUI __instance, TradeReceipt __0, PrintContext __state, bool __runOriginal)
        {
            try { if (__state != null && __runOriginal && ReferenceEquals(__instance.GetData()?[0], __0)) __state.Session.OnNativeReceiptPrinted(__instance, __0, __state.Ticket); }
            catch (Exception e) { DedicatedClientSession.WarnReceipt(e); }
        }
        // Legacy/mod receipts may name a good that no longer exists in this installation. The
        // native renderer indexes its currency array and dereferences the catalog entry unconditionally.
        internal static bool CanShow(TradeReceipt row, int currencies, Func<int,bool> knowsGood)
        {
            if (row?.goods == null || row.tradeAmounts == null || row.tradeTotals == null || row.tradeCurrencies == null ||
                row.tradeAmounts.Length < row.goods.Length || row.tradeCurrencies.Length < row.goods.Length ||
                row.tradeTotals.Length < row.goods.Length) return false;
            for (int i=0; i<row.goods.Length; i++)
            {
                int good=row.goods[i];
                if (good == 0) continue;
                if (good < 0 || row.tradeCurrencies[i]<0 || row.tradeCurrencies[i]>=currencies ||
                    row.tradeAmounts[i] == 0 || row.tradeAmounts[i] == int.MinValue) return false;
                try { if (!knowsGood(good)) return false; }
                catch (IndexOutOfRangeException) { return false; } // A removed mod may leave a stale lookup index.
                catch (ArgumentOutOfRangeException) { return false; }
            }
            return true;
        }

        private static bool BeforeShow(TradeReceiptsUI __instance, int __0)
        {
            try
            {
                if ((CoopBehaviour.Instance?.Dedicated?.NativeReceiptTicket(__instance) ?? 0L) <= 0) return true;
                var rows = __instance.GetData();
                if (rows != null && __0 >= 0 && __0 < rows.Length && CanShow(rows[__0], PlayerGold.currency?.Length ?? 0,
                    good => PrefabsDirectory.instance != null && PrefabsDirectory.instance.GetGood(good) != null)) return true;
            }
            catch (Exception e) { DedicatedClientSession.WarnReceipt(e); }
            try { AuthoritativeCargoTradePatches.Notify("This receipt refers to unavailable trade data."); }
            catch (Exception e) { DedicatedClientSession.WarnReceipt(e); }
            return false; // Neither the missing item nor an unrelated valid receipt is modified.
        }

        private static void BeforeList(TradeReceiptsUI __instance)
        {
            try { CoopBehaviour.Instance?.Dedicated?.OnReceiptListOpened(__instance); }
            catch (Exception e) { DedicatedClientSession.WarnReceipt(e); }
        }
        private static void AfterScribeAwake(EconomyUIReceiptScribe __instance)
        {
            try { CoopBehaviour.Instance?.Dedicated?.OnReceiptScribeAwake(__instance); }
            catch (Exception e) { DedicatedClientSession.WarnReceipt(e); }
        }
        private static void AfterDiscard(EconomyUIReceiptScribe __instance)
        {
            try { CoopBehaviour.Instance?.Dedicated?.OnNativeDraftChanged(__instance); }
            catch (Exception e) { DedicatedClientSession.WarnReceipt(e); }
        }
    }
}
