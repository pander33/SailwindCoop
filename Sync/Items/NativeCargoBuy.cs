using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    // Binds only the vanilla local trade book. This is not a server transaction:
    // fallback markets still reconcile the debit and item on their existing routes.
    internal static class NativeCargoBuy
    {
        private static bool _spawnReady;
        [ThreadStatic] private static Capture _capture;

        private sealed class Capture
        {
            internal IslandMarket Market;
            internal GameObject Prefab;
            internal Good Good;
            internal bool Ambiguous;
        }

        internal static void Install(Harmony harmony)
        {
            var hooks = new PatchHookCatalog();
            if (!Replace(typeof(IslandMarket), nameof(IslandMarket.SpawnGood), new[] { typeof(GameObject) }, nameof(RewriteSpawn)))
                _spawnReady = false;
            Replace(typeof(EconomyUI), nameof(EconomyUI.BuyGood), Type.EmptyTypes, nameof(RewriteBuy));
            PatchHealth.Report("Vanilla cargo buy", hooks);

            bool Replace(Type owner, string name, Type[] args, string transpiler) =>
                hooks.Install(owner, name, args, target => harmony.Patch(target, transpiler: new HarmonyMethod(
                    AccessTools.DeclaredMethod(typeof(NativeCargoBuy), transpiler)) { priority = Priority.Last }));
        }

        private static IEnumerable<CodeInstruction> RewriteSpawn(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var register = AccessTools.DeclaredMethod(typeof(Good), nameof(Good.RegisterAsMissionless), Type.EmptyTypes);
            int i = UniqueCall(code, register);
            // The final call consumes Good from the actual spawned GameObject.
            if (i < 1 || i + 2 != code.Count || code[i + 1].opcode != OpCodes.Ret ||
                code[i - 1].operand is not MethodInfo get || get.DeclaringType != typeof(GameObject) ||
                get.Name != nameof(GameObject.GetComponent) || get.ReturnType != typeof(Good) ||
                code[i].labels.Count != 0 || code[i].blocks.Count != 0)
            {
                _spawnReady = false;
                Plugin.Logger?.LogWarning("[Items] Native cargo spawn shape changed; original buy synchronization retained.");
                return code;
            }
            code[i] = Call(nameof(RegisterGood));
            code.Insert(i, new CodeInstruction(OpCodes.Ldarg_0));
            code.Insert(i + 1, new CodeInstruction(OpCodes.Ldarg_1));
            _spawnReady = true;
            return code;
        }

        private static IEnumerable<CodeInstruction> RewriteBuy(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            var code = instructions.ToList();
            var spawn = AccessTools.DeclaredMethod(typeof(IslandMarket), nameof(IslandMarket.SpawnGood), new[] { typeof(GameObject) });
            var purchase = AccessTools.DeclaredMethod(typeof(IslandMarket), nameof(IslandMarket.PurchaseGood), new[] { typeof(int) });
            var getPrice = AccessTools.DeclaredMethod(typeof(EconomyUI), "GetBuyPrice", new[] { typeof(int), typeof(int) });
            var wallet = AccessTools.DeclaredField(typeof(PlayerGold), nameof(PlayerGold.currency));
            var currency = AccessTools.DeclaredField(typeof(EconomyUI), "currentPlayerCurrency");
            int spawnAt = UniqueCall(code, spawn), purchaseAt = UniqueCall(code, purchase), priceAt = UniqueCall(code, getPrice);
            const int debitOffset = 9;
            int debitAt = spawnAt + debitOffset;
            if (priceAt < 0 || priceAt + 1 >= code.Count || code[priceAt + 1].opcode != OpCodes.Stloc_0 ||
                purchaseAt <= priceAt || spawnAt <= purchaseAt || debitAt >= code.Count ||
                !code[spawnAt + 1].LoadsField(wallet) || code[spawnAt + 2].opcode != OpCodes.Ldarg_0 ||
                !code[spawnAt + 3].LoadsField(currency) || code[spawnAt + 4].opcode != OpCodes.Ldelema ||
                !Equals(code[spawnAt + 4].operand, typeof(int)) || code[spawnAt + 5].opcode != OpCodes.Dup ||
                code[spawnAt + 6].opcode != OpCodes.Ldind_I4 || code[spawnAt + 7].opcode != OpCodes.Ldloc_0 ||
                code[spawnAt + 8].opcode != OpCodes.Sub || code[debitAt].opcode != OpCodes.Stind_I4 ||
                code.Skip(spawnAt).Take(debitOffset + 1).Any(i => i.labels.Count != 0 || i.blocks.Count != 0))
            {
                Plugin.Logger?.LogWarning("[Items] Native cargo debit shape changed; original buy synchronization retained.");
                return code;
            }

            // Stack is empty at the old SpawnGood return and after stind.i4.
            // Transfer the result using a local. No pending state survives BuyGood.
            var result = generator.DeclareLocal(typeof(ShipItem));
            code[spawnAt] = Call(nameof(SpawnDuringPurchase));
            code.Insert(debitAt + 1, new CodeInstruction(OpCodes.Ldloc, result));
            code.Insert(debitAt + 2, Call(nameof(PublishPurchase)));
            code.Insert(spawnAt + 1, new CodeInstruction(OpCodes.Stloc, result));
            return code;
        }

        private static CodeInstruction Call(string name) =>
            new CodeInstruction(OpCodes.Call, AccessTools.DeclaredMethod(typeof(NativeCargoBuy), name));

        private static int UniqueCall(List<CodeInstruction> code, MethodInfo method)
        {
            if (method == null) return -1;
            int found = -1;
            for (int i = 0; i < code.Count; i++)
            {
                if (!code[i].Calls(method)) continue;
                if (found >= 0) return -1;
                found = i;
            }
            return found;
        }

        internal static bool IsScopedSpawn(IslandMarket market, GameObject prefab) =>
            _capture != null && ReferenceEquals(_capture.Market, market) && ReferenceEquals(_capture.Prefab, prefab);

        private static void RegisterGood(Good good, IslandMarket market, GameObject prefab)
        {
            good.RegisterAsMissionless();
            if (!IsScopedSpawn(market, prefab)) return;
            if (!ReferenceEquals(_capture.Good, null)) _capture.Ambiguous = true; // nested invocation; never pick a neighbor
            else _capture.Good = good;
        }

        private static ShipItem SpawnDuringPurchase(IslandMarket market, GameObject prefab)
        {
            if (!_spawnReady || ItemSync.Instance?.IsConnectedSession != true ||
                InteractionContext.Suppressed || CargoTradeCapture.Active || EconomyOverhaulCompat.Present ||
                AuthoritativeCargoTradePatches.RequiresAuthoritativeCargo ||
                BetterTradeBookCompat.Present)
            {
                market.SpawnGood(prefab);
                return null;
            }

            var previous = _capture;
            var capture = _capture = new Capture { Market = market, Prefab = prefab };
            try
            {
                market.SpawnGood(prefab);
                try { return !capture.Ambiguous && capture.Good != null ? capture.Good.GetComponent<ShipItem>() : null; }
                catch (Exception ex)
                {
                    Plugin.Logger?.LogWarning("[Items] Could not resolve spawned cargo: " + ex.Message);
                    return null;
                }
            }
            finally { _capture = previous; }
        }

        private static void PublishPurchase(ShipItem item)
        {
            try
            {
                if (item == null || !item.sold) return;
                var save = item.GetComponent<SaveablePrefab>();
                if (save == null || save.instanceId <= 0 || item.GetComponent<Good>()?.GetMissionIndex() != -1) return;
                ItemOwnership.MarkPurchase(item);
                if (!MarketPatches.TryRecordWarehouseItem(item, save.instanceId, false))
                    ItemSync.Instance?.NotifyClientAuthored(item);
            }
            catch (Exception ex) { Plugin.Logger?.LogWarning("[Items] Could not sync completed cargo purchase: " + ex.Message); }
        }
    }
}
