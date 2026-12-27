using System;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static partial class EconomyOverhaulCompat
    {
        private static MethodInfo _officePayWages, _officeLive, _officeReadState, _officeSlot,
            _officeRegion, _officeCoin, _officeTreasuryAt, _officeHouse, _officeMidnight;
        private static FieldInfo _officeWages, _officeOwedSince, _officeTreasury, _officeSaveBlocked, _officeHouseSlots;
        [ThreadStatic] private static bool _officeWagePreview;
        internal static bool OfficeWagesReady { get => _officeWagesReady && ModApi.ModSyncOwnership.AdapterMayRun(Guid); private set => _officeWagesReady = value; }
        private static bool _officeWagesReady;
        internal static bool OfficeWagesTransactionReady => OfficeWagesReady && _normalizedOffice != null && _officeField != null &&
            _officeMidnightHook && _officeMidnight != null && _officeHouseSlots != null && _officeWageSoundHook;
        private static readonly MethodInfo CloneOffice = typeof(object).GetMethod("MemberwiseClone", BindingFlags.NonPublic | BindingFlags.Instance);

        private static void ResolveOfficeWages(Harmony harmony)
        {
            if (!SupportedAdapter) return;
            try
            {
                MethodInfo Bind(string name, Type returns, params Type[] args)
                {
                    var m = AccessTools.DeclaredMethod(T("Office"), name, args);
                    return m != null && m.IsStatic && m.ReturnType == returns
                        ? m : throw new MissingMethodException("Office", name);
                }
                FieldInfo ArrayField(string name)
                {
                    var f = Field("OfficeState", name);
                    return f != null && !f.IsStatic && f.FieldType == typeof(int[])
                        ? f : throw new MissingFieldException("OfficeState", name);
                }
                _officePayWages = Bind("PayWages", typeof(string), typeof(int));
                _officeMidnight = Bind("Midnight", typeof(void), typeof(int));
                _officeReadState = Bind("get_State", T("OfficeState"));
                _officeLive = Bind("Live", typeof(bool), typeof(int));
                _officeSlot = Bind("Slot", typeof(int), typeof(int));
                _officeRegion = Bind("Region", typeof(int), typeof(int));
                _officeCoin = Bind("Coin", typeof(int), typeof(int));
                _officeTreasuryAt = Bind("TreasuryAt", typeof(int), typeof(int[]), typeof(int), typeof(int));
                _officeHouse = Bind("HouseBoat", typeof(PurchasableBoat), typeof(int));
                _officeWages = ArrayField("wages");
                _officeOwedSince = ArrayField("owedSince");
                _officeTreasury = ArrayField("treasury");
                _officeHouseSlots = ArrayField("houses");
                _officeSaveBlocked = Field("World", "SaveBlocked");
                OfficeWagesReady = _officeWageHook && _officeSaveBlocked?.FieldType == typeof(bool) &&
                    _officeSaveBlocked.IsStatic && OfficesOn;
                if (OfficeWagesReady)
                {
                    var gold = AccessTools.DeclaredMethod(typeof(UISoundPlayer), nameof(UISoundPlayer.PlayGoldSound), Type.EmptyTypes);
                    if (gold != null && !gold.IsStatic && gold.ReturnType == typeof(void))
                    {
                        harmony.Patch(gold, prefix: Hook(nameof(GuardOfficePreviewSound)));
                        _officeWageSoundHook = true;
                    }
                }
            }
            catch (Exception e) { Fault("office wages binding", e); }
        }

        private static bool _officeWageHook, _officeMidnightHook, _officeWageSoundHook;

        private static bool GuardOfficePreviewSound() => !_officeWagePreview;

        // The metadata is only from native Content.House / Office.Coin / TreasuryAt,
        // never from a guest request. The server requires this exact routing table
        // in the currently accepted snapshot before authorizing a debit.
        private static int[] ReadOfficeWageRouting(object office, int regions)
        {
            if (!OfficeWagesTransactionReady || regions <= 0) return null;
            try
            {
                if (!(_officeHouseSlots.GetValue(office) is int[] houses) || houses.Length == 0 || houses.Length > 1024 ||
                    !(_officeTreasury.GetValue(office) is int[] treasury) || treasury.Length == 0 ||
                    treasury.Length % regions != 0) return null;
                int coins = treasury.Length / regions;
                var route = new int[2 * houses.Length];
                for (int i = 0; i < houses.Length; i++)
                {
                    route[2 * i] = route[2 * i + 1] = -1;
                    if (houses[i] <= 0 || houses[i] > ushort.MaxValue) continue;
                    object[] args = { houses[i] };
                    int region = (int)_officeRegion.Invoke(null, args);
                    if (region < 0 || region >= regions) continue;
                    int coin = (int)_officeCoin.Invoke(null, args);
                    if (coin < 0 || coin >= coins || coin >= EconomyStateMsg.MaxClassicFeeAccounts) continue;
                    int index = (int)_officeTreasuryAt.Invoke(null, new object[] { treasury, region, coin });
                    if (index != region * coins + coin) continue;
                    route[2 * i] = region;
                    route[2 * i + 1] = coin;
                }
                return route;
            }
            catch (Exception e) { Fault("read office treasury routing", e); return null; }
        }

        private static bool GuardOfficeMidnight(int __0)
        {
            try { return !IsClient && OfficeStateSync.Instance?.DeferOfficeMidnight(__0) != true; }
            catch (Exception e) { Fault("guard office midnight", e); return true; }
        }

        internal static void ResumeOfficeMidnight(int day)
        {
            try { _officeMidnight?.Invoke(null, new object[] { day }); }
            catch (Exception e) { Fault("resume office midnight", e); }
        }

        // EO 1.3.3 runs the council right after the offices. It spends the same treasury, so it waits for
        // the same receipt and keeps its place after them.
        private static bool GuardCouncilMidnight(int __0)
        {
            try { return !IsClient && OfficeStateSync.Instance?.DeferCouncilMidnight(__0) != true; }
            catch (Exception e) { Fault("guard council midnight", e); return true; }
        }

        // Money coming into a treasury pays the clerk and the council at once. During a receipt that would
        // settle the debt the server is already settling.
        private static bool GuardPayOwed(int __0)
        {
            try { return !IsClient && OfficeStateSync.Instance?.DeferPayOwed(__0) != true; }
            catch (Exception e) { Fault("guard owed wages", e); return true; }
        }

        internal static void ResumeCouncilMidnight(int day)
        {
            try { AccessTools.Method(T("Council"), "Midnight", new[] { typeof(int) })?.Invoke(null, new object[] { day }); }
            catch (Exception e) { Fault("resume council midnight", e); }
        }

        internal static void ResumePayOwed(int region)
        {
            try { AccessTools.Method(T("Office"), "PayOwed", new[] { typeof(int) })?.Invoke(null, new object[] { region }); }
            catch (Exception e) { Fault("resume owed wages", e); }
        }

        [ThreadStatic] private static bool _applyingVerifiedOfficeWages;

        private static bool ForwardOfficeWages(int __0, ref string __result)
        {
            try
            {
                // Only the verified staging/reconciliation call may enter the native
                // method on a receipt-capable Dedicated session, even on the leader.
                if (_applyingVerifiedOfficeWages) return true;
                var offices = OfficeStateSync.Instance;
                bool serverReceipts = SessionGateway.IsDedicatedPlaying &&
                    SessionGateway.HasRemoteModFeature(OfficeWagesReceipt.Feature);
                if (!IsClient && !serverReceipts)
                {
                    if (offices?.OfficeWagesPending != true) return true;
                    __result = "A clerk payment is awaiting server confirmation.";
                    return false;
                }
                if (offices == null) { __result = OfficeText; return false; }
                __result = offices.RequestPayWages(__0);
                return false;
            }
            catch (Exception e)
            {
                Fault("forward office wages", e);
                __result = OfficeText;
                return false;
            }
        }

        internal static bool NearOffice(int house, Transform sender)
        {
            if (!OfficeWagesReady || sender == null) return false;
            try
            {
                var building = _officeHouse.Invoke(null, new object[] { house }) as PurchasableBoat;
                return building != null && (building.transform.position - sender.position).sqrMagnitude <= 35f * 35f;
            }
            catch (Exception e) { Fault("validate office position", e); return false; }
        }

        internal static bool TryOfficeDebt(int house, out OfficeWagesRequest debt, out int funds)
        {
            debt = default;
            funds = 0;
            if (!OfficeWagesReady || !OfficeWorldReady || CargoPilotActive || house <= 0 || house > ushort.MaxValue) return false;
            try
            {
                if ((bool)_officeSaveBlocked.GetValue(null)) return false;
                object[] args = { house };
                if (!(bool)_officeLive.Invoke(null, args)) return false;
                var office = _officeReadState.Invoke(null, null);
                int slot = (int)_officeSlot.Invoke(null, args);
                var wages = (int[])_officeWages.GetValue(office);
                var since = (int[])_officeOwedSince.GetValue(office);
                var treasury = (int[])_officeTreasury.GetValue(office);
                if (wages == null || since == null || treasury == null || slot < 0 ||
                    slot >= wages.Length || slot >= since.Length) return false;
                int region = (int)_officeRegion.Invoke(null, args);
                int coin = (int)_officeCoin.Invoke(null, args);
                int index = (int)_officeTreasuryAt.Invoke(null, new object[] { treasury, region, coin });
                if (index < 0 || index >= treasury.Length || PlayerGold.currency == null ||
                    coin < 0 || coin >= PlayerGold.currency.Length) return false;
                debt = new OfficeWagesRequest((ushort)house, GameState.day, since[slot], wages[slot], coin);
                funds = treasury[index];
                return debt.Valid;
            }
            catch (Exception e) { Fault("read office wages", e); return false; }
        }

        internal static bool TryStageOfficeWages(OfficeWagesRequest request, out byte[] basis, out byte[] result)
        {
            basis = result = null;
            if (!OfficeWagesTransactionReady || !TryOfficeDebt(request.House, out var current, out int funds) ||
                !request.CanPay(current, funds)) return false;
            object state = _state.GetValue(null);
            object original = _officeField.GetValue(state);
            if (original == null) return false;
            object normalized = _normalizedOffice.GetValue(null);
            if (!ReferenceEquals(normalized, original)) return false;
            try
            {
                basis = ReadOffice();
                if (basis == null || basis.Length == 0 || basis.Length > OfficeStateMsg.MaxBytes) return false;
                // The pinned implementation only writes office arrays (including the
                // record journal), and this request never debits a personal wallet.
                object staged = CloneOffice?.Invoke(original, null);
                if (staged == null) return false;
                foreach (var field in _officeType.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                    if (field.GetValue(original) is Array array) field.SetValue(staged, array.Clone());
                _officeField.SetValue(state, staged);
                _normalizedOffice.SetValue(null, staged);
                _officeWagePreview = true;
                if (!PayOfficeWages(request)) return false;
                result = ReadOffice();
                return result != null && result.Length > 0 && result.Length <= OfficeStateMsg.MaxBytes;
            }
            catch (Exception e) { Fault("prepare office wages", e); return false; }
            finally
            {
                _officeWagePreview = false;
                _officeField.SetValue(state, original);
                _normalizedOffice.SetValue(null, normalized);
            }
        }

        /// <param name="settled">The server has already accepted this payment. The game day may have changed
        /// since then; the debt itself has not, because the midnights waited.</param>
        internal static bool PayOfficeWages(OfficeWagesRequest request, bool settled = false)
        {
            if (IsClient || !TryOfficeDebt(request.House, out var current, out int funds) ||
                !(settled ? request.OnDay(current.Day) : request).CanPay(current, funds)) return false;
            try
            {
                // In EO 1.2.4 PayWages spends min(treasury, debt), then silently
                // debits the personal wallet for the rest. Never enter that branch
                // for a guest request. Native bookkeeping handles debt and records.
                bool prior = _applyingVerifiedOfficeWages;
                _applyingVerifiedOfficeWages = true;
                try
                {
                    string error = (string)_officePayWages.Invoke(null, new object[] { (int)request.House });
                    return error == null;
                }
                finally { _applyingVerifiedOfficeWages = prior; }
            }
            catch (Exception e) { Fault("pay office wages", e); return false; }
        }
    }
}
