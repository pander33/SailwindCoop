using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    internal static partial class EconomyOverhaulCompat
    {
        internal static bool FinanceReady { get; private set; }
        private static FieldInfo _loanId, _principal, _interest, _lenderRegion, _financedPort, _reservation,
            _goldLoan, _worldReady, _saveBlocked;

        private static bool InstallFinanceGuards(Harmony harmony)
        {
            if (!BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(Guid, out var info) ||
                info.Metadata.Version?.ToString() != "1.2.4") return false;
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
                Patch(harmony, "Loans", "Close", prefix: nameof(BeforeLoanClose), postfix: nameof(AfterLoanClose));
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
            if (!AllowLoanDebit(__0)) return false;
            if (FinancedCargoSync.Instance?.OwnerBound == true && __0 != null)
                __state = (int)_loanId.GetValue(__0);
            return true;
        }

        private static void AfterLoanClose(object __0, int __state)
        {
            if (__state > 0 && !(bool)_creditLoan.GetValue(__0))
                FinancedCargoSync.Instance?.ConfirmClose(__state);
        }
    }
}
