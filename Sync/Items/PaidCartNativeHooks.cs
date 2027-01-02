using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    // Guards the native local debit only. It is not a distributed Item/WAL
    // transaction; a guest's confirmed local placement still has to sync.
    internal static class PaidCartNativeHooks
    {
        private static readonly HashSet<MethodBase> StagedMethods = new HashSet<MethodBase>();
        private static readonly HashSet<MethodBase> LoggedMismatchMethods = new HashSet<MethodBase>();
        private static bool _loggedUnsupportedBuild;
        private static Attempt _current;
        private static bool VerifiedGame() => NativeSailwindBuild.Supports(SailwindBuildCapability.PaidCart);

        private sealed class Attempt
        {
            internal Attempt Parent;
            internal bool Armed, Withdraw, WasStored;
            internal CargoCarrier Carrier;
            internal ShipItem Item;
            internal GoPointer Pointer;
            internal int Coin, Expected;
            internal int[] Wallet;
            internal Action Log, Sound, Notice;
            internal readonly LocalCargoFee Fee = new LocalCargoFee();
        }

        internal static bool Install(Harmony harmony, PatchHookCatalog hooks, bool withdraw)
        {
            string name = withdraw ? "WithdrawItem" : "InsertItem";
            var args = withdraw ? new[] { typeof(GoPointer), typeof(int) } : new[] { typeof(ShipItem) };
            return hooks.Install(typeof(CargoCarrier), name, args, target =>
            {
                HarmonyMethod Hook(string member) => new HarmonyMethod(typeof(PaidCartNativeHooks), member);
                try
                {
                    harmony.Patch(target, prefix: Hook(withdraw ? nameof(BeginWithdraw) : nameof(BeginInsert)),
                        finalizer: Hook(nameof(End)), transpiler: Hook(nameof(Transpile)));
                }
                catch
                {
                    // A transpiler can match before Harmony fails to install it.
                    StagedMethods.Remove(target);
                    throw;
                }
            });
        }

        internal static bool InProgress(ShipItem item) => _current?.Armed == true && ReferenceEquals(_current.Item, item);

        private static bool BeginInsert(CargoCarrier __instance, ShipItem __0, MethodBase __originalMethod, out Attempt __state)
        {
            __state = null;
            try
            {
                if (ItemSync.Instance?.IsConnectedSession == true && !ItemSync.ApplyingCargo && !InteractionContext.Suppressed &&
                    __0 != null && !ItemOwnership.CanStoreInPersonalCart(__0))
                {
                    NotificationUi.instance?.ShowNotification("Cannot store another player's protected item in your cart.");
                    return false;
                }
                __state = Begin(__instance, __0, null, false, __originalMethod);
                return TryQuote(__state, () => __instance.GetTransportPrice(__0));
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[PaidCart] BeginInsert: " + e.Message);
                return !SessionGateway.IsDedicatedPlaying;
            }
        }

        private static bool BeginWithdraw(CargoCarrier __instance, GoPointer __0, int __1,
            MethodBase __originalMethod, out Attempt __state)
        {
            __state = null;
            try
            {
                var cargo = __instance?.cargo;
                var item = cargo != null && __1 >= 0 && __1 < cargo.Count ? cargo[__1] : null;
                __state = Begin(__instance, item, __0, true, __originalMethod);
                return TryQuote(__state, () => __instance.GetWithdrawPrice(__1));
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[PaidCart] BeginWithdraw: " + e.Message);
                return !SessionGateway.IsDedicatedPlaying;
            }
        }

        private static bool TryQuote(Attempt attempt, Func<int> read)
        {
            if (attempt?.Armed != true) return true;
            try
            {
                bool sourceReady = attempt.Carrier.cargo != null && attempt.Item.itemRigidbodyC?.GetBody() != null &&
                    (attempt.Withdraw ? attempt.WasStored && attempt.Pointer != null && attempt.Pointer.GetHeldItem() == null
                        : !attempt.WasStored && !attempt.Carrier.cargo.Contains(attempt.Item));
                if (!sourceReady)
                {
                    NotificationUi.instance?.ShowNotification("The cart or cargo is not ready. No fee was charged.");
                    return false;
                }
                attempt.Expected = read();
                if (attempt.Expected >= 0 && attempt.Wallet != null &&
                    attempt.Coin >= 0 && attempt.Coin < attempt.Wallet.Length) return true;
            }
            catch (Exception ex) { Plugin.Logger?.LogWarning("[Items] Native cart quote unavailable: " + ex.Message); }
            NotificationUi.instance?.ShowNotification("The cart fee could not be verified. No fee was charged.");
            return false;
        }

        private static Attempt Begin(CargoCarrier carrier, ShipItem item, GoPointer pointer, bool withdraw, MethodBase method)
        {
            if (ItemSync.Instance?.IsConnectedSession != true || ItemSync.ApplyingCargo || InteractionContext.Suppressed ||
                carrier == null || item == null) return null;
            var attempt = new Attempt
            {
                Parent = _current, Armed = StagedMethods.Contains(method), Withdraw = withdraw,
                Carrier = carrier, Item = item, Pointer = pointer, Coin = (int)carrier.currency,
                Wallet = PlayerGold.currency, WasStored = Stored(carrier, item)
            };
            _current = attempt;
            return attempt;
        }

        private static bool Stored(CargoCarrier carrier, ShipItem item) =>
            carrier != null && item != null && carrier.cargo?.Contains(item) == true &&
            item.itemRigidbodyC != null && item.itemRigidbodyC.GetCurrentInventorySlot() == carrier.transform &&
            ItemComponents.Read<CargoCarrier>(item, "currentCargoCarrier") == carrier;

        private static bool Placed(Attempt x)
        {
            if (x.Carrier == null || x.Item == null || x.Carrier.cargo == null || x.Item.itemRigidbodyC == null) return false;
            if (!x.Withdraw) return !x.WasStored && Stored(x.Carrier, x.Item);
            return x.WasStored && x.Pointer != null && x.Pointer.GetHeldItem() == x.Item &&
                !x.Carrier.cargo.Contains(x.Item) && x.Item.itemRigidbodyC.GetCurrentInventorySlot() == null &&
                ItemComponents.Read<CargoCarrier>(x.Item, "currentCargoCarrier") == null;
        }

        private static Exception End(Attempt __state, Exception __exception)
        {
            if (__state == null) return __exception;
            var a = __state;
            _current = a.Parent;
            try
            {
                bool placed = __exception == null && Placed(a) && (!a.Armed || a.Expected == 0 || a.Fee.WasStaged);
                bool accepted = a.Fee.Finish(placed, ReferenceEquals(a.Wallet, PlayerGold.currency), a.Wallet, a.Coin);
                if (accepted)
                {
                    if (a.Fee.WasStaged) { Feedback(a.Log); Feedback(a.Sound); Feedback(a.Notice); }
                    ItemSync.Instance?.OnLocalCargo(a.Item);
                }
                else if (a.Fee.WasStaged || (a.Armed && __exception != null))
                {
                    // The native routine can mutate transforms before failing.
                    // Do not call it successful or claim the item was restored.
                    NotificationUi.instance?.ShowNotification("Cargo placement did not finish. No cart fee was charged; check the cargo's location.");
                }
            }
            catch (Exception ex) { Plugin.Logger?.LogWarning("[Items] Complete native cart operation: " + ex.Message); }
            return __exception;
        }

        private static void Feedback(Action action)
        {
            try { action?.Invoke(); }
            catch (Exception ex) { Plugin.Logger?.LogWarning("[Items] Cart receipt notification: " + ex.Message); }
        }

        private static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            var original = instructions.ToList();
            if (!VerifiedGame())
            {
                StagedMethods.Remove(__originalMethod);
                if (!_loggedUnsupportedBuild)
                {
                    _loggedUnsupportedBuild = true;
                    var profile = NativeSailwindBuild.ObservedExactProfile;
                    if (profile != null)
                        Plugin.Logger?.LogInfo("[Items] Native cart fee guard not qualified for Sailwind " +
                            profile.GameVersion + "; native behavior preserved.");
                    else
                        Plugin.Logger?.LogWarning("[Items] Unverified game binary; native cart fee patch not applied.");
                }
                return original;
            }
            var wallet = AccessTools.Field(typeof(PlayerGold), nameof(PlayerGold.currency));
            var currency = AccessTools.Field(typeof(CargoCarrier), nameof(CargoCarrier.currency));
            var log = AccessTools.Method(typeof(DayLog), nameof(DayLog.LogTransaction), new[] { typeof(int), typeof(TransactionCategory) });
            var sound = AccessTools.Method(typeof(UISoundPlayer), nameof(UISoundPlayer.PlayGoldSound), Type.EmptyTypes);
            var notice = AccessTools.Method(typeof(MoneyNotification), nameof(MoneyNotification.PlayNotif), new[] { typeof(int), typeof(int) });
            int MatchCall(MethodInfo method)
            {
                if (method == null) return -1;
                var matches = Enumerable.Range(0, original.Count).Where(i => original[i].Calls(method)).ToArray();
                return matches.Length == 1 ? matches[0] : -1;
            }
            int[] debits = Enumerable.Range(9, Math.Max(0, original.Count - 9)).Where(i =>
                original[i].opcode == OpCodes.Stind_I4 && original[i - 1].opcode == OpCodes.Sub &&
                original[i - 3].opcode == OpCodes.Ldind_I4 && original[i - 4].opcode == OpCodes.Dup &&
                original[i - 5].opcode == OpCodes.Ldelema && Equals(original[i - 5].operand, typeof(int)) &&
                original[i - 6].LoadsField(currency) && original[i - 7].opcode == OpCodes.Ldarg_0 &&
                original[i - 8].LoadsField(wallet)).ToArray();
            int journal = MatchCall(log), goldSound = MatchCall(sound), notification = MatchCall(notice);
            if (debits.Length != 1 || journal <= debits[0] || goldSound <= journal || notification <= goldSound)
            {
                StagedMethods.Remove(__originalMethod);
                if (LoggedMismatchMethods.Add(__originalMethod))
                    Plugin.Logger?.LogWarning("[Items] Cart wallet guard IL mismatch for " + __originalMethod.Name + "; native behavior preserved.");
                return original;
            }

            var changed = original.Select(i => new CodeInstruction(i)).ToArray();
            void Replace(int index, string name)
            {
                changed[index].opcode = OpCodes.Call;
                changed[index].operand = AccessTools.DeclaredMethod(typeof(PaidCartNativeHooks), name);
            }
            Replace(debits[0], nameof(StageDebit));
            Replace(journal, nameof(StageLog));
            Replace(goldSound, nameof(StageSound));
            Replace(notification, nameof(StageNotice));
            StagedMethods.Add(__originalMethod);
            return changed;
        }

        private static void StageDebit(ref int value, int updated)
        {
            if (_current?.Armed == true) _current.Fee.Stage(value, updated, _current.Expected);
            else value = updated;
        }

        private static void StageLog(DayLog log, int amount, TransactionCategory category)
        {
            if (_current?.Armed == true) _current.Log = () => log.LogTransaction(amount, category);
            else log.LogTransaction(amount, category);
        }

        private static void StageSound(UISoundPlayer sound)
        {
            if (_current?.Armed == true) _current.Sound = () => sound.PlayGoldSound();
            else sound.PlayGoldSound();
        }

        private static void StageNotice(MoneyNotification notice, int amount, int currency)
        {
            if (_current?.Armed == true) _current.Notice = () => notice.PlayNotif(amount, currency);
            else notice.PlayNotif(amount, currency);
        }
    }
}
