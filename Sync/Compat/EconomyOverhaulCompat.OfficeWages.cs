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
            _officeRegion, _officeCoin, _officeTreasuryAt, _officeHouse;
        private static FieldInfo _officeWages, _officeOwedSince, _officeTreasury, _officeSaveBlocked;
        internal static bool OfficeWagesReady { get; private set; }

        private static void ResolveOfficeWages()
        {
            if (_assembly?.GetName().Version != new Version(1, 2, 4, 0)) return;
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
                _officeSaveBlocked = Field("World", "SaveBlocked");
                OfficeWagesReady = _officeWageHook && _officeSaveBlocked?.FieldType == typeof(bool) &&
                    _officeSaveBlocked.IsStatic && OfficesOn;
            }
            catch (Exception e) { Fault("office wages binding", e); }
        }

        private static bool _officeWageHook;

        private static bool ForwardOfficeWages(int __0, ref string __result)
        {
            if (!IsClient) return true;
            var offices = OfficeStateSync.Instance;
            if (offices == null) { __result = OfficeText; return false; }
            __result = offices.RequestPayWages(__0);
            return false;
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

        internal static bool PayOfficeWages(OfficeWagesRequest request)
        {
            if (IsClient || !TryOfficeDebt(request.House, out var current, out int funds) ||
                !request.CanPay(current, funds)) return false;
            try
            {
                // In EO 1.2.4 PayWages spends min(treasury, debt), then silently
                // debits the personal wallet for the rest. Never enter that branch
                // for a guest request. Native bookkeeping handles debt and records.
                string error = (string)_officePayWages.Invoke(null, new object[] { (int)request.House });
                return error == null;
            }
            catch (Exception e) { Fault("pay office wages", e); return false; }
        }
    }
}
