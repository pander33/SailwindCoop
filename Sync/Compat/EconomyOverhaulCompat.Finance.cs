using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    internal static partial class EconomyOverhaulCompat
    {
        internal static bool FinanceReady { get => _financeReady && ModApi.ModSyncOwnership.AdapterMayRun(Guid); private set => _financeReady = value; }
        private static bool _financeReady;
        internal static bool AtomicCreditReady => FinanceReady && !_verified133;
        private static FieldInfo _loanId, _principal, _interest, _lenderRegion, _financedPort, _reservation,
            _goldLoan, _worldReady, _saveBlocked;

        private static bool InstallFinanceGuards(Harmony harmony)
        {
            if (!SupportedAdapter || !BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(Guid, out var info) ||
                !ModCatalog.SupportsEconomyAdapter(info.Metadata.Version?.ToString())) return false;
            bool Bind(out FieldInfo field, string name, Type expected, bool world = false)
            {
                field = Field(world ? "World" : "CargoState", name);
                return field != null && field.IsStatic == world && field.FieldType == expected;
            }
            _creditCargo = Field("World", "Cargo");
            _creditLoan = Field("CargoState", "loan");
            return Bind(out _loanId, "id", typeof(int)) && Bind(out _principal, "principal", typeof(int)) &&
                Bind(out _interest, "interest", typeof(int)) && Bind(out _lenderRegion, "region", typeof(int)) &&
                Bind(out _financedPort, "financedPort", typeof(int)) && Bind(out _reservation, "reservation", typeof(double)) &&
                Bind(out _goldLoan, "goldLoan", typeof(bool)) &&
                Bind(out _worldReady, "Ready", typeof(bool), true) && Bind(out _saveBlocked, "SaveBlocked", typeof(bool), true) &&
                Patch(harmony, "Loans", "Collect", prefix: nameof(AllowLoanDebit)) &&
                Patch(harmony, "Loans", "SettleLoan", prefix: nameof(AllowLoanDebit)) &&
                Patch(harmony, "Loans", "SettleCrewSale", prefix: nameof(AllowLoanDebit)) &&
                Patch(harmony, "Loans", "Close", prefix: nameof(BeforeLoanClose), postfix: nameof(AfterLoanClose)) &&
                NativeLoanOrigination.Install(harmony);
        }

        // Separate declaring type gives this patch its own Harmony __state,
        // unrelated to the native trade/cargo reconciliation hooks.
        private static class NativeLoanOrigination
        {
            internal static bool Install(Harmony harmony)
            {
                try
                {
                    var method = AccessTools.Method(T("BulkTrade"), "Execute");
                    var args = method?.GetParameters();
                    if (args == null || args.Length != 3 || args[0].ParameterType != typeof(EconomyUI) ||
                        !args[1].ParameterType.IsEnum || args[2].ParameterType != typeof(int) ||
                        Convert.ToInt32(Enum.Parse(args[1].ParameterType, "Loan")) != TradeLoan)
                        return false;
                    harmony.Patch(method,
                        prefix: new HarmonyMethod(typeof(NativeLoanOrigination), nameof(Before)) { priority = Priority.Last },
                        postfix: new HarmonyMethod(typeof(NativeLoanOrigination), nameof(After)) { priority = Priority.First });
                    return true;
                }
                catch (Exception e) { Fault("install native cargo origination", e); return false; }
            }

            private static bool Before(object __1, int __2, bool __runOriginal, out FinancedCargoSync.Origination __state)
            {
                __state = null;
                try
                {
                    var sync = FinancedCargoSync.Instance;
                    if (!__runOriginal || sync?.OwnerBound != true || Convert.ToInt32(__1) != TradeLoan) return true;
                    if (sync.TryBeginOrigination(__2, out __state)) return true;
                    Notify("Cargo finance is unavailable.");
                    return false;
                }
                catch (Exception e)
                {
                    Fault("native loan origination before", e);
                    return !SessionGateway.IsDedicatedPlaying;
                }
            }

            private static void After(bool __runOriginal, FinancedCargoSync.Origination __state)
            {
                try { if (__runOriginal) __state?.Complete(); }
                catch (Exception e) { Fault("native loan origination after", e); }
            }
        }

        internal static bool NativeLoansReady
        {
            get
            {
                try { return FinanceReady && (bool)_worldReady.GetValue(null) && !(bool)_saveBlocked.GetValue(null); }
                catch (Exception e) { Fault("loan readiness", e); return false; }
            }
        }

        internal static bool TryLoan(int id, out CargoLoanTerms terms)
        {
            terms = default;
            try
            {
                if (!NativeLoansReady || !(_creditCargo.GetValue(null) is IDictionary rows)) return false;
                object row = rows[id];
                if (row == null || !(bool)_creditLoan.GetValue(row) || (int)_loanId.GetValue(row) != id) return false;
                terms = new CargoLoanTerms { Id = id, Principal = (int)_principal.GetValue(row),
                    Interest = (int)_interest.GetValue(row), Region = (int)_lenderRegion.GetValue(row),
                    Port = (int)_financedPort.GetValue(row), Gold = (bool)_goldLoan.GetValue(row),
                    Reservation = (double)_reservation.GetValue(row) };
                return terms.Valid;
            }
            catch (Exception e) { Fault("read native loan", e); return false; }
        }

        // Match the exact live EO row, not just another copy with the same item
        // id. A second call after Close (loan=false) cannot debit again.
        private static bool AllowLoanDebit(object __0)
        {
            // Dedicated canonical loans are never written or settled in the
            // client's private EO save table, including an old local marker.
            if (SessionGateway.AtomicCargoCredit) return false;
            var sync = FinancedCargoSync.Instance;
            if (sync?.OwnerBound != true || __0 == null) return true;
            try
            {
                int id = (int)_loanId.GetValue(__0);
                return NativeLoansReady && _creditCargo.GetValue(null) is IDictionary rows &&
                    ReferenceEquals(rows[id], __0) && sync.CanSettle(id);
            }
            catch (Exception e) { Fault("validate native loan", e); return false; }
        }

        private static bool BeforeLoanClose(object __0, out int __state)
        {
            __state = 0;
            try
            {
                if (!AllowLoanDebit(__0)) return false;
                if (FinancedCargoSync.Instance?.OwnerBound == true && __0 != null)
                    __state = (int)_loanId.GetValue(__0);
                return true;
            }
            catch (Exception e)
            {
                Fault("before loan close", e);
                return !SessionGateway.IsDedicatedPlaying;
            }
        }

        private static void AfterLoanClose(object __0, int __state)
        {
            try
            {
                if (__state > 0 && __0 != null && !(bool)_creditLoan.GetValue(__0))
                    FinancedCargoSync.Instance?.ConfirmClose(__state);
            }
            catch (Exception e) { Fault("after loan close", e); }
        }
    }
}
