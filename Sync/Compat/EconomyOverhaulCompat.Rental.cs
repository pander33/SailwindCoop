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
        private static Type _rentalType;
        private static FieldInfo _rentalState, _rentalReady, _rentalLoading, _rentalSaveBlocked;
        private static FieldInfo[] _rentalFields;
        private static MethodInfo _rentalRefusal, _rentalReturnRefusal, _rentalRegion, _rentalCurrency, _rentalValue,
            _rentalDeposit, _rentalDaily, _rentalDays, _rentalBill, _rentalTotal, _rentalNearBerth, _rentalHasCleats, _rentalClean, _rentalRate, _rentalSailDamage,
            _rentalLoaded, _rentalRestore, _rentalResetJibs, _rentalUnown, _rentalEncode, _rentalDecode;
        internal static bool ClassicRentalReady { get => _classicRentalReady && ModApi.ModSyncOwnership.AdapterMayRun(Guid); private set => _classicRentalReady = value; }
        private static bool _classicRentalReady;

        private static void ResolveClassicRental(Harmony harmony)
        {
            if (_assembly?.GetName().Version != new Version(1, 2, 4, 0) || _state == null ||
                !TryCarrierFeeIdentity(out _, out _, out _)) return;
            try
            {
                MethodInfo Bind(string owner, string name, Type returns, params Type[] args)
                {
                    var m = AccessTools.DeclaredMethod(T(owner), name, args);
                    return m != null && m.IsStatic && m.ReturnType == returns
                        ? m : throw new MissingMethodException(owner, name);
                }
                FieldInfo BindField(string owner, string name, Type fieldType, bool isStatic)
                {
                    var f = Field(owner, name);
                    return f != null && f.FieldType == fieldType && f.IsStatic == isStatic && !f.IsInitOnly
                        ? f : throw new MissingFieldException(owner, name);
                }
                var boat = typeof(PurchasableBoat);
                var number = typeof(int);
                _rentalType = T("RentalState") ?? throw new MissingMemberException("RentalState");
                _rentalState = BindField("SaveState", "rental", _rentalType, false);
                _rentalReady = BindField("World", "Ready", typeof(bool), true);
                _rentalLoading = BindField("World", "Loading", typeof(bool), true);
                _rentalSaveBlocked = BindField("World", "SaveBlocked", typeof(bool), true);
                var fields = "ship region currency startDay lastDay charges deposit daily".Split(' ');
                _rentalFields = new FieldInfo[fields.Length];
                for (int i = 0; i < fields.Length; i++) _rentalFields[i] = BindField("RentalState", fields[i], number, false);
                _rentalRefusal = Bind("Rentals", "Refusal", typeof(string), boat);
                _rentalReturnRefusal = Bind("Rentals", "ReturnRefusal", typeof(string), boat);
                _rentalRegion = Bind("Rentals", "HomeRegion", number, boat);
                _rentalCurrency = Bind("Rentals", "Currency", number, number);
                _rentalValue = Bind("Rentals", "Value", typeof(double), boat, number);
                _rentalDeposit = Bind("Rules", "RentalDeposit", number, typeof(double));
                _rentalDaily = Bind("Rules", "RentalDaily", number, typeof(double));
                _rentalDays = Bind("Rentals", "get_DaysDue", number);
                var bill = T("Rentals")?.GetNestedType("Bill", BindingFlags.Public | BindingFlags.NonPublic);
                _rentalBill = Bind("Rentals", "BillFor", bill, boat, number, typeof(bool));
                _rentalTotal = bill?.GetProperty("Total", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetGetMethod(true);
                if (_rentalTotal?.ReturnType != number || _rentalTotal.GetParameters().Length != 0)
                    throw new MissingMethodException("Rentals.Bill.Total");
                _rentalNearBerth = Bind("Rentals", "NearBerth", typeof(bool), boat, typeof(float));
                _rentalHasCleats = Bind("Rentals", "HasCleats", typeof(bool), boat);
                _rentalClean = Bind("Rentals", "Clean", typeof(bool), boat);
                _rentalRate = Bind("Rentals", "Rate", typeof(float), number);
                _rentalSailDamage = Bind("SailDamageCompatibility", "RepairFee", number, boat, typeof(float), typeof(bool).MakeByRefType());
                _rentalLoaded = Bind("Rentals", "Loaded", typeof(void));
                _rentalRestore = Bind("Rentals", "Restore", typeof(void), boat);
                _rentalResetJibs = Bind("Rentals", "ResetJibs", typeof(void), boat);
                _rentalUnown = Bind("Pledges", "Unown", typeof(void), boat);
                _rentalEncode = Bind("StateCodec", "Encode", typeof(string), _state.FieldType);
                _rentalDecode = Bind("StateCodec", "Decode", _state.FieldType, typeof(string));
                ClassicRentalReady =
                    Patch(harmony, "Rentals", "Rent", prefix: nameof(GuardNativeRent)) &&
                    Patch(harmony, "Rentals", "Return", prefix: nameof(GuardNativeReturn)) &&
                    Patch(harmony, "Rentals", "ForcedEnd", prefix: nameof(GuardNativeRentalEnding)) &&
                    Patch(harmony, "Rentals", "Bankruptcy", prefix: nameof(GuardNativeRentalEnding)) &&
                    Patch(harmony, "Rentals", "Sank", prefix: nameof(GuardNativeRentalEnding)) &&
                    Patch(harmony, "Rentals", "SinkAndCharge", prefix: nameof(GuardNativeRentalEnding)) &&
                    Patch(harmony, "Rentals", "TakenByLender", prefix: nameof(GuardNativeRentalEnding)) &&
                    Patch(harmony, "Rentals", "EndForUninstall", prefix: nameof(GuardNativeRentalEnding));
            }
            catch (Exception e) { Fault("bind Classic rental", e); }
        }

        private static bool GuardNativeRent(PurchasableBoat __0) => GuardNativeRentalAction(__0, ClassicRentalAction.Rent);
        private static bool GuardNativeReturn(PurchasableBoat __0) => GuardNativeRentalAction(__0, ClassicRentalAction.Return);

        private static bool GuardNativeRentalAction(PurchasableBoat boat, ClassicRentalAction action)
        {
            if (!AdapterOn) return true;
            try
            {
                if (SessionGateway.IsDedicatedActive)
                {
                    Notify("Native Economy Overhaul rentals are not available on Dedicated worlds.");
                    return false;
                }
                if (ShipyardSync.RentalRecoveryBlocked)
                {
                    Notify("Rental saved. Reload the world before using the rental sign.");
                    return false;
                }
                var shipyard = ShipyardSync.Instance;
                if (shipyard?.UsesClassicRental == true)
                {
                    shipyard.RequestClassicRental(boat, action);
                    return false;
                }
                return !IsClient;
            }
            catch (Exception e) { Fault("guard native rental action", e); return false; }
        }

        private static bool GuardRentalRefusal(ref string __result)
        {
            if (!AdapterOn) return true;
            try
            {
                if (ShipyardSync.RentalRecoveryBlocked)
                {
                    __result = "Rental saved. Reload the world before using the rental sign.";
                    return false;
                }
                if (!SessionGateway.IsDedicatedActive && (!IsClient || ShipyardSync.Instance?.UsesClassicRental == true))
                    return true;
                __result = SessionGateway.IsDedicatedActive ? "Native rentals are not available on Dedicated worlds." : HostOnlyText;
                return false;
            }
            catch (Exception e) { Fault("guard rental refusal", e); __result = HostOnlyText; return false; }
        }

        private static bool GuardRentalPledge(PurchasableBoat __0, ref string __result)
        {
            if (!AdapterOn) return true;
            try
            {
                if (ShipyardSync.Instance?.TracksClassicRental == true && __0 != null &&
                    TryNativeRental(out var rental) && __0.GetComponent<SaveableObject>()?.sceneIndex == rental.Ship)
                {
                    __result = "This shared rental cannot be pledged.";
                    return false;
                }
                return RefuseText(ref __result);
            }
            catch (Exception e) { Fault("guard rental pledge", e); __result = HostOnlyText; return false; }
        }

        private static bool GuardNativeRentalEnding()
        {
            if (!AdapterOn) return true;
            try
            {
                return !IsClient && !SessionGateway.IsDedicatedActive && !ShipyardSync.RentalRecoveryBlocked &&
                    ShipyardSync.Instance?.TracksClassicRental != true;
            }
            catch (Exception e) { Fault("guard native rental ending", e); return false; }
        }

        private static bool GuardNativeRentalDay()
        {
            if (!AdapterOn) return true;
            try
            {
                return !IsClient && !SessionGateway.IsDedicatedActive && !ShipyardSync.RentalRecoveryBlocked &&
                    ShipyardSync.Instance?.TracksClassicRental != true;
            }
            catch (Exception e) { Fault("guard native rental day", e); return false; }
        }

        internal static bool TryNativeRental(out ClassicRentalTerms terms)
        {
            terms = default;
            if (!ClassicRentalReady) return false;
            try
            {
                var state = _state.GetValue(null);
                if (state == null || !(bool)_rentalReady.GetValue(null) || (bool)_rentalLoading.GetValue(null) ||
                    (bool)_rentalSaveBlocked.GetValue(null)) return false;
                terms = ReadRental(state);
                return terms.Equals(default) || terms.Valid;
            }
            catch (Exception e) { Fault("read native rental", e); return false; }
        }

        private static ClassicRentalTerms ReadRental(object state)
        {
            object rental = _rentalState.GetValue(state);
            if (rental == null) return default;
            int V(int i) => (int)_rentalFields[i].GetValue(rental);
            return new ClassicRentalTerms(V(0), V(1), V(2), V(3), V(4), V(5), V(6), V(7));
        }

        private static void WriteRental(object state, ClassicRentalTerms terms)
        {
            object rental = null;
            if (terms.Valid)
            {
                rental = Activator.CreateInstance(_rentalType);
                int[] values = { terms.Ship, terms.Region, terms.Coin, terms.Start, terms.Last, terms.Charges, terms.Deposit, terms.Daily };
                for (int i = 0; i < values.Length; i++) _rentalFields[i].SetValue(rental, values[i]);
            }
            _rentalState.SetValue(state, rental);
        }

        internal static bool TryRewriteRentalSave(string native, ClassicRentalTerms prior, ClassicRentalTerms next, out string updated)
        {
            updated = null;
            if (string.IsNullOrEmpty(native) || !TryNativeRental(out var current) || !prior.Equals(current)) return false;
            try
            {
                // Only decode the native serialization freshly emitted by this
                // local world's save code, never a peer-provided blob or type.
                var copy = _rentalDecode.Invoke(null, new object[] { native });
                if (copy == null || !ReadRental(copy).Equals(prior)) return false;
                WriteRental(copy, next);
                updated = (string)_rentalEncode.Invoke(null, new[] { copy });
                return !string.IsNullOrEmpty(updated);
            }
            catch (Exception e) { Fault("stage native rental save", e); return false; }
        }

        internal static bool TryNativeRentalQuote(PurchasableBoat boat, int scene, ClassicRentalAction action,
            out ClassicRentalTerms prior, out ClassicRentalTerms next, out int debit)
        {
            next = default; debit = 0;
            if (!TryNativeRental(out prior) || boat == null) return false;
            try
            {
                var damage = boat.GetComponent<BoatDamage>();
                if ((damage != null && (damage.hullDamage != 0f || damage.waterLevel != 0f)) ||
                    !(bool)_rentalClean.Invoke(null, new object[] { boat })) return false;
                if (action == ClassicRentalAction.Rent)
                {
                    if (prior.Valid || _rentalRefusal.Invoke(null, new object[] { boat }) != null) return false;
                    int region = (int)_rentalRegion.Invoke(null, new object[] { boat });
                    int coin = (int)_rentalCurrency.Invoke(null, new object[] { region });
                    double value = (double)_rentalValue.Invoke(null, new object[] { boat, coin });
                    if (!SailsReady(boat, coin)) return false;
                    int deposit = (int)_rentalDeposit.Invoke(null, new object[] { value });
                    int daily = (int)_rentalDaily.Invoke(null, new object[] { value });
                    next = new ClassicRentalTerms(scene, region, coin, GameState.day, GameState.day, 0, deposit, daily);
                    debit = deposit;
                    return next.Valid;
                }
                if (action != ClassicRentalAction.Return || !prior.Valid || prior.Ship != scene || !SailsReady(boat, prior.Coin) ||
                    _rentalReturnRefusal.Invoke(null, new object[] { boat }) != null ||
                    (!(bool)_rentalHasCleats.Invoke(null, new object[] { boat }) &&
                     !(bool)_rentalNearBerth.Invoke(null, new object[] { boat, 1f }))) return false;
                var bill = _rentalBill.Invoke(null, new object[] { boat, (int)_rentalDays.Invoke(null, null), false });
                debit = (int)_rentalTotal.Invoke(bill, null);
                return Math.Abs((long)debit) <= 100000000;
            }
            catch (Exception e) { Fault("quote native rental", e); return false; }
        }

        private static bool SailsReady(PurchasableBoat boat, int coin)
        {
            if (coin < 0 || coin >= 4) return false;
            object[] args = { boat, (float)_rentalRate.Invoke(null, new object[] { coin }), false };
            return (int)_rentalSailDamage.Invoke(null, args) == 0 && !(bool)args[2];
        }

        internal static bool ApplyClassicRentalSnapshot(ClassicRentalTerms next)
        {
            if (!ClassicRentalReady || (!next.Valid && !next.Equals(default))) return false;
            try
            {
                var state = _state.GetValue(null);
                if (state == null || !(bool)_rentalReady.GetValue(null) || (bool)_rentalLoading.GetValue(null) ||
                    (bool)_rentalSaveBlocked.GetValue(null)) return false;
                WriteRental(state, next);
                return ReadRental(state).Equals(next);
            }
            catch (Exception e) { Fault("apply canonical rental data", e); return false; }
        }

        internal static bool TryProjectSavedRentalScene(PurchasableBoat boat, ClassicRentalAction action)
        {
            if (!boat) return false;
            try
            {
                if (action == ClassicRentalAction.Rent)
                {
                    _rentalLoaded.Invoke(null, null);
                    _rentalResetJibs.Invoke(null, new object[] { boat });
                }
                else if (action == ClassicRentalAction.Return) _rentalUnown.Invoke(null, new object[] { boat });
                if (action != ClassicRentalAction.Installment)
                    _rentalRestore.Invoke(null, new object[] { boat });
                return true;
            }
            catch (Exception e) { Fault("project saved rental scene", e); return false; }
        }
    }
}