using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Adapts DogEggz.EconomyOverhaul through reflection. Missing plugin members disable the affected integration.
    /// <para>The host owns loans, rentals, bankruptcy, financed cargo and trade-office administration. Guests
    /// mirror office state through <see cref="OfficeStateSync"/> and skip the daily fees and fleet trades.</para>
    /// <para>Trade-book purchases create items outside the regular market hooks. Register guest purchases with
    /// the host before adding them to the cart, and consume sold goods on the host. Route plank repairs and
    /// pole forces to the host, and publish size changes for attached planks and poles.</para>
    /// <para>Offer-specific mission modifiers and crate counts travel with guest requests and the shared journal
    /// through <see cref="MissionSync"/>.</para>
    /// </summary>
    internal static partial class EconomyOverhaulCompat
    {
        internal const string Guid = "DogEggz.EconomyOverhaul";
        private const string HostOnlyText = "In co-op, loans and ship rentals are the host's.";
        private static string FinancedText => SessionGateway.AtomicCargoCredit ?
            "Financed cargo must be settled at its original warehouse." :
            "In co-op, financed cargo can only be used by the host.";
        private const string OfficeText = "In co-op, trade offices are the host's.";
        private const string UninstallText = "In co-op, only the host can prepare to uninstall.";

        // Cache successful discovery only: Awake can observe an incomplete Chainloader.
        private static bool _tradeSalesOn;
        private static Assembly _assembly;
        private static bool _verified133;
        private static bool SupportedAdapter => _verified133 || _assembly?.GetName().Version == new Version(1, 2, 4, 0);
        private static MethodInfo _boughtBack;
        private static CoopLog.Repeat _faults;

        // Installed. The vanilla trade contracts stay off even when the mod synchronizes itself.
        internal static bool Present => Resolve();
        private static bool AdapterOn => ModApi.ModSyncOwnership.AdapterMayRun(Guid);
        internal static bool TradeSalesOn => Resolve() && _tradeSalesOn && AdapterOn;

        private static bool Resolve()
        {
            if (_assembly != null) return true;
            try
            {
                if (BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(Guid, out BepInEx.PluginInfo info) && info?.Instance != null)
                {
                    _assembly = info.Instance.GetType().Assembly;
                    _tradeSalesOn = (info.Metadata.Version != null && info.Metadata.Version >= new Version(1, 2, 0)) ||
                                    _assembly.GetName().Version >= new Version(1, 2, 0, 0);
                }
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[EconomyOverhaul] lookup failed: " + e.Message); }
            return _assembly != null;
        }

        private static Type T(string name) => _assembly?.GetType("EconomyOverhaul." + name);

        // EO filters every mission list, Postal Expansion's included, by the region picked on this board.
        internal static PostalRegionChoice BoardRegionChoice() =>
            Resolve() ? PostalRegionChoice.Create(T("Board"), "Region", "Changed") : null;

        /// <summary>True when this peer is NOT the global economy authority (markets, loans, offices, uninstall).</summary>
        private static bool IsClient => CargoPilotActive || AdapterOn &&
            (SessionGateway.IsGameplayConnected() && !SessionGateway.IsEconomyAuthority());

        private static bool IsBubbleFollower => AdapterOn && SessionGateway.IsGameplayConnected() && SessionGateway.IsBubbleMember();

        private static void Notify(string text)
        {
            try { if (NotificationUi.instance) NotificationUi.instance.ShowNotification(text); } catch { }
        }

        private static void Fault(string where, Exception e) =>
            Plugin.Logger?.ReportError("[EconomyOverhaul] " + where, e.Message, ref _faults);

        // Patches. Installed from CoopBehaviour.Start: the loader may start this plugin before EO,
        // so its assembly is looked up once every plugin has loaded.

        internal static void Apply(Harmony harmony)
        {
            if (!Resolve()) return;
            if (_assembly.GetName().Version == new Version(1, 3, 3, 0))
            {
                try
                {
                    var info = BepInEx.Bootstrap.Chainloader.PluginInfos[Guid];
                    _verified133 = ModCatalog.IsEconomyOverhaul133(info.Metadata.Version?.ToString()) &&
                        info.Instance.GetType().Assembly == _assembly && Sha256File(info.Location) == ModCatalog.EconomyOverhaul133Digest;
                }
                catch (Exception error) { Fault("verify 1.3.3", error); }
                if (!_verified133) Plugin.Logger.LogWarning("[EconomyOverhaul] Unrecognized 1.3.3 binary; release-specific adapters disabled.");
            }
            int ok = 0, total = 0;
            void Prefix(string type, string method, string handler) { total++; if (Patch(harmony, type, method, prefix: handler)) ok++; }

            // Finance on the host only.
            Prefix("Bottomry", "AdvanceDay", nameof(SkipOnClient));
            Prefix("Rentals", "AdvanceDay", nameof(GuardNativeRentalChange));
            Prefix("Loans", "Debit", nameof(SkipOnClient));
            Prefix("Loans", "BlockReason", nameof(RefuseText));
            Prefix("Loans", "BankruptcyRefusal", nameof(RefuseText));
            Prefix("Bottomry", "Refusal", nameof(GuardRentalPledge));
            Prefix("Rentals", "Refusal", nameof(GuardRentalRefusal));
            Prefix("Rentals", "ReturnRefusal", nameof(GuardRentalRefusal));
            Prefix("Bottomry", "RepayRemote", nameof(RefuseBool));
            Prefix("Bottomry", "RepayAtBox", nameof(RefuseVoid));
            Prefix("Loans", "Use", nameof(RefuseFinancedUse));
            Prefix("Uninstall", "Refusal", nameof(RefuseUninstall));
            bool financeHooksReady = ok == total;

            // Trade offices (1.2.0): the host's, as finance is. Without them (1.1.5) not counted.
            if (T("Office") != null)
            {
                // Also runs OfficeFleet.Midnight. On a client it would charge the host's treasury
                // copy and let the clerk quit there alone, taking the free carts with him.
                total++;
                _officeMidnightHook = Patch(harmony, "Office", "Midnight", prefix: nameof(GuardOfficeMidnight));
                if (_officeMidnightHook) ok++;
                Prefix("Office", "ConvertRefusal", nameof(RefuseOffice));
                Prefix("Office", "UpgradeRefusal", nameof(RefuseOffice));
                // A withdrawal on a client would pay the host's treasury into the guest's wallet.
                Prefix("Office", "Move", nameof(RefuseOffice));
                total++;
                _officeWageHook = Patch(harmony, "Office", "PayWages", prefix: nameof(ForwardOfficeWages));
                if (_officeWageHook) ok++;
                Prefix("OfficeCrew", "Refusal", nameof(RefuseOffice));
                Prefix("OfficeFleet", "Refusal", nameof(RefuseOffice));
                total++;
                var kindArgs = _verified133 ? new[] { T("FleetSeat"), typeof(int), T("TraderState") }
                    : new[] { typeof(int), typeof(int) };
                if (Patch(harmony, "OfficeFleet", "KindRefusal", prefix: nameof(RefuseOffice), parameters: kindArgs)) ok++;
                if (_verified133)
                {
                    Prefix("Office", "DevelopRefusal", nameof(RefuseOffice));
                    Prefix("Office", "PayOwed", nameof(GuardPayOwed));
                    Prefix("ClerkLook", "EditKeeper", nameof(RefuseOffice));
                    Prefix("FleetTraders", "Hire", nameof(RefuseOffice));
                    Prefix("FleetTraders", "Sign", nameof(RefuseOffice));
                    foreach (string action in new[] { "ChangeSign", "MoveSign", "Give" })
                        Prefix("OfficeFleet", action, nameof(RefuseOffice));
                    foreach (string action in new[] { "Move", "Fire", "Swap", "Give" })
                        Prefix("Council", action, nameof(RefuseOffice));
                    Prefix("Council", "Midnight", nameof(GuardCouncilMidnight));
                }
                Prefix("OfficeFleet", "Dismiss", nameof(RefuseOfficeVoid));
                // The client's copy changes only through the host's mirror (OfficeStateSync). Its own
                // visible traders still sail; with no trade recorded their arrival settles nothing
                // into the treasury.
                Prefix("OfficeFleet", "Trade", nameof(SkipOnClient));
                Prefix("ClerkPlacer", "Begin", nameof(RefuseOfficeVoid));
                Prefix("ClerkLook", "Edit", nameof(RefuseOffice));
                total++; if (Patch(harmony, "OfficeItems", "Buy", prefix: nameof(AllowOutsideCargoPilot), postfix: nameof(OfficeItemBought))) ok++;
            }
            if (T("WoodPoles") != null && AccessTools.Method(T("WoodPoles"), "ResizeAttached") != null)
            {
                total++; if (Patch(harmony, "WoodPoles", "ResizeAttached", postfix: nameof(RodResized))) ok++;
            }
            try
            {
                var bottomry = T("Bottomry");
                _boughtBack = bottomry != null ? AccessTools.Method(bottomry, "BoughtBack", new[] { typeof(PurchasableBoat) }) : null;
                if (_boughtBack == null) Plugin.Logger.LogWarning("[EconomyOverhaul] not found: Bottomry.BoughtBack");
            }
            catch (Exception e) { Fault("find buyback", e); }
            int beforeGuards = ok;
            total += 3;
            try
            {
                var guard = Hook(nameof(RefuseFinancedUnseal)); guard.priority = Priority.First;
                harmony.Patch(AccessTools.Method(typeof(ShipItemCrate), "UnsealCrate"), prefix: guard);
                ok++;
                guard = Hook(nameof(RefuseFinancedSale)); guard.priority = Priority.First;
                harmony.Patch(AccessTools.Method(typeof(Shopkeeper), "TryToBuyItem"), prefix: guard);
                ok++;
                guard = Hook(nameof(RefuseFinancedSacrifice)); guard.priority = Priority.First;
                harmony.Patch(AccessTools.Method(typeof(KiciaAltar), "OnTriggerEnter"), prefix: guard);
                ok++;
            }
            catch (Exception e) { Fault("finance action guards", e); }
            bool financeGuardsReady = ok - beforeGuards == 3;
            _tradeQuote = AccessTools.Method(T("BulkTrade"), "Quote");
            _tradeUnits = Field("TradeBatch", "Units");
            _tradeCargo = Field("TradeUnit", "Cargo");

            // The trade book's own goods.
            bool tradeHookReady = Patch(harmony, "BulkTrade", "Execute", prefix: nameof(TradeBegin), finalizer: nameof(TradeEnd));
            total++; if (tradeHookReady) ok++;
            total++;
            try
            {
                harmony.Patch(AccessTools.Method(typeof(ShipItem), nameof(ShipItem.DestroyItem)),
                    prefix: Hook(nameof(BeforeTradeDestroy)), postfix: Hook(nameof(AfterTradeDestroy)));
                ok++;
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[EconomyOverhaul] ShipItem.DestroyItem: " + e.Message); }

            // Planks and poles.
            total++; if (Patch(harmony, "WoodPlanks", "Finish", prefix: nameof(PlankBefore), postfix: nameof(PlankAfter), finalizer: nameof(PlankFinally))) ok++;
            total++; if (Patch(harmony, "PoleBrace", "Push", transpiler: nameof(PoleForces))) ok++;

            // One set of markets (MarketSync).
            int beforeMarkets = total - ok;
            InstallCargoPilotBook(harmony, tradeHookReady && financeGuardsReady && financeHooksReady);
            ApplyMarkets(harmony, ref ok, ref total);
            total++;
            if (ShopPatches.PatchPurchaseDebit(harmony, T("FxShops"), "Trade",
                new[] { typeof(Shopkeeper), typeof(ShipItem), typeof(bool) })) ok++;

            var cargo = Field("World", "Cargo");
            var loan = Field("CargoState", "loan");
            bool tradeReady = _marketsOn && _tradeSalesOn && total - ok == beforeMarkets &&
                financeHooksReady && financeGuardsReady && tradeHookReady &&
                _tradeQuote != null && _tradeUnits != null && _tradeCargo != null &&
                cargo != null && cargo.IsStatic && typeof(IDictionary).IsAssignableFrom(cargo.FieldType) &&
                loan != null && !loan.IsStatic && loan.FieldType == typeof(bool);

            _financeReady = tradeReady && InstallFinanceGuards(harmony);
            ApplyManagedCarrierTradeGuard(harmony, ref ok, ref total);
            ApplyPhysical(harmony, ref ok, ref total);
            ApplyTraderVisuals(harmony, ref ok, ref total);
            ApplyTraderFleet(harmony, ref ok, ref total);
            _offers = Field("Missions", "offerModifiers");
            _sources = Field("Missions", "sources");
            _offeredCounts = Field("Missions", "offered");   // 1.2.0
            _category = AccessTools.Method(T("Missions"), "Category");
            _state = Field("World", "State");
            ResolveOfficeWages(harmony);
            GuardNativeRentals(harmony);
            _modifierType = T("MissionModifier");
            _missionStateType = T("MissionState");
            ResolveMissionHooks(T("Missions"), T("AcceptMissionPatch"));

            Plugin.Logger.LogInfo("[EconomyOverhaul] found: " + ok + "/" + total + " patches; missions " +
                                  (_offers != null && _state != null ? "on" : "off"));
            PatchHealth.Report("Economy Overhaul", ok, total);
        }

        private static FieldInfo Field(string type, string name)
        {
            var t = T(type);
            return t != null ? AccessTools.Field(t, name) : null;
        }

        private static bool Patch(Harmony harmony, string type, string method, string prefix = null, string postfix = null,
                                  string finalizer = null, string transpiler = null, Type[] parameters = null)
        {
            try
            {
                var t = T(type);
                var target = t != null ? AccessTools.Method(t, method, parameters) : null;
                if (target == null) { Plugin.Logger.LogWarning("[EconomyOverhaul] not found: " + type + "." + method); return false; }
                harmony.Patch(target, prefix: Hook(prefix), postfix: Hook(postfix), transpiler: Hook(transpiler),
                              finalizer: Hook(finalizer), ilmanipulator: null);
                return true;
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[EconomyOverhaul] " + type + "." + method + ": " + e.Message); return false; }
        }

        private static HarmonyMethod Hook(string name) => name == null ? null
            : new HarmonyMethod(typeof(EconomyOverhaulCompat).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic));

        // Finance

        // A guest purchase bypasses EO's local purchase-button finalizer on the host.
        internal static void CompleteRemoteBuyback(PurchasableBoat boat)
        {
            if (CargoPilotActive) return;
            try { _boughtBack?.Invoke(null, new object[] { boat }); }
            catch (Exception e) { Fault("complete remote buyback", e); }
        }

        private static bool SkipOnClient() => !IsClient;

        private static bool RefuseText(ref string __result)
        {
            if (!IsClient) return true;
            __result = HostOnlyText;
            return false;
        }

        private static bool RefuseOffice(ref string __result)
        {
            if (!IsClient && OfficeStateSync.Instance?.OfficeWagesPending != true) return true;
            __result = OfficeText;
            return false;
        }

        private static bool RefuseOfficeVoid()
        {
            if (!IsClient && OfficeStateSync.Instance?.OfficeWagesPending != true) return true;
            Notify(OfficeText);
            return false;
        }

        private static bool RefuseUninstall(ref string __result)
        {
            if (!IsClient) return true;
            __result = UninstallText;
            return false;
        }

        // Trade office items and attached rods (1.2.0)

        // Bought with the client's own wallet and put down at the office (Object.Instantiate): the
        // host authors the shared twin. The host's own purchase is found by its item scan.
        private static void OfficeItemBought(ShipItem __result)
        {
            if (!IsBubbleFollower || __result == null) return;
            try { ItemSync.Instance?.NotifyClientAuthored(__result); }
            catch (Exception e) { Fault("office item", e); }
        }

        // Its size lives in health and it may move along its surface; a resting item is not
        // streamed, so either side sends the new state (the host broadcasts it).
        private static void RodResized(ShipItem rod)
        {
            if (rod == null || !AdapterOn) return;
            try { ItemSync.Instance?.NotifyItemStateChanged(rod, "attached rod resize"); }
            catch (Exception e) { Fault("attached rod resize", e); }
        }

        private static bool RefuseBool(ref bool __result)
        {
            if (!IsClient) return true;
            Notify(HostOnlyText);
            __result = false;
            return false;
        }

        private static bool RefuseVoid()
        {
            if (!IsClient) return true;
            Notify(HostOnlyText);
            return false;
        }

        private static MethodInfo _find;
        private static FieldInfo _creditCargo, _creditLoan;
        internal static bool LocalFinanced(ShipItem item)
        {
            if (!Present || item == null) return false;
            try
            {
                if (_find == null) _find = AccessTools.Method(T("Loans"), "Find", new[] { typeof(ShipItem) });
                return _find?.Invoke(null, new object[] { item }) != null;
            }
            catch (Exception e) { Fault("financed cargo", e); return false; }
        }

        internal static bool ReadFinanced(HashSet<int> ids)
        {
            ids.Clear();
            if (!Present) return false;
            try
            {
                if (_creditCargo == null) _creditCargo = Field("World", "Cargo");
                if (_creditLoan == null) _creditLoan = Field("CargoState", "loan");
                var cargo = _creditCargo?.GetValue(null) as IDictionary;
                if (cargo == null || _creditLoan == null) return false;
                foreach (DictionaryEntry entry in cargo)
                    if (entry.Value != null && (bool)_creditLoan.GetValue(entry.Value)) ids.Add((int)entry.Key);
                return true;
            }
            catch (Exception e) { Fault("read financed cargo", e); return false; }
        }

        internal static void OnGuestWorldLoaded()
        {
            if (!SessionGateway.IsDedicatedPlaying || !Present || !AdapterOn ||
                SessionGateway.HasRemoteModFeature(ModFeatures.EconomyOverhaul)) return;
            // Vanilla preserves modData in the save. The guest can load old EO records even
            // though its host has no active loans or mission modifiers to send.
            ClearSettledLoans(null);
            MirrorRecords(Array.Empty<MissionEntry>());
        }

        internal static void ClearSettledLoans(HashSet<int> financed)
        {
            if (!IsClient || !Present || !AdapterOn) return;
            try
            {
                if (_creditCargo == null) _creditCargo = Field("World", "Cargo");
                if (_creditLoan == null) _creditLoan = Field("CargoState", "loan");
                if (!(_creditCargo?.GetValue(null) is IDictionary cargo) || _creditLoan == null) return;
                // The host may have repaid a loan since this guest loaded the save. Leaving the
                // old local marker makes EO withhold the principal again when the guest sells it.
                // Do not call Loans.Close: its reputation bookkeeping belongs to the host too.
                foreach (DictionaryEntry entry in cargo)
                    if (entry.Value != null && (financed == null || !financed.Contains((int)entry.Key)) &&
                        (bool)_creditLoan.GetValue(entry.Value))
                        _creditLoan.SetValue(entry.Value, false);
            }
            catch (Exception e) { Fault("clear settled cargo loans", e); }
        }

        private static bool RefuseFinancedUnseal(ShipItemCrate __instance)
        {
            try
            {
                if (!(FinancedCargoSync.Instance?.Blocks(__instance) ?? false)) return true;
                var session = CoopBehaviour.Instance?.Dedicated;
                if (session?.SupportsCreditPayoff == true && !InteractionContext.Suppressed)
                {
                    if (DedicatedCargoTradeModule.PayoffModifier)
                        session.CargoTrade.SelectPayoff(__instance);
                    else Notify("At the original warehouse, Shift + Unseal requests a repayment quote. The crate stays sealed.");
                    return false;
                }
                Notify(FinancedText);
                return false;
            }
            catch (Exception e) { Fault("financed unseal", e); return !SessionGateway.AtomicCargoCredit; }
        }

        private static bool RefuseFinancedSacrifice(Collider other)
        {
            try
            {
                var item = other != null ? other.GetComponent<ShipItem>() : null;
                if (!(FinancedCargoSync.Instance?.Blocks(item) ?? false)) return true;
                // EO replaces destruction inside the original trigger with Loans.Sacrifice.
                // Stop the whole trigger before its effects; Loans.Use is not called on this path.
                Notify(FinancedText);
                return false;
            }
            catch (Exception e) { Fault("financed sacrifice", e); return true; }
        }

        // HarmonyX still runs EO's prefix after false. EO ignores __runOriginal, but accepts null.
        private static void RefuseFinancedSale(ref ShipItem item)
        {
            try
            {
                if (!(FinancedCargoSync.Instance?.Blocks(item) ?? false)) return;
                Notify(FinancedText);
                item = null;
            }
            catch (Exception e) { Fault("financed sale", e); }
        }

        private static bool RefuseFinancedUse(ShipItem item, ref bool __result)
        {
            try
            {
                if (!(FinancedCargoSync.Instance?.Blocks(item) ?? false)) return true;
            }
            catch (Exception e) { Fault("financed cargo", e); return true; }
            Notify(FinancedText);
            __result = false;
            return false;
        }

        // Trade book goods

        private const int TradeLoan = 1; // EconomyOverhaul.TradeAction: Buy, Loan, Sell
        private const int TradeSell = 2;
        private static MethodInfo _tradeQuote;
        private static FieldInfo _tradeUnits, _tradeCargo;
        private static bool _inTrade;
        private static bool _tradeSelling;
        private static bool _tradeSyncItems;
        private static readonly List<TradeDestroyedItem> TradeDestroyed = new List<TradeDestroyedItem>();
        private static HashSet<int> _tradeIds;
        private static int[] _tradeWallet;

        private struct TradeDestroyedItem
        {
            internal ShipItem Item;
            internal int Id, Prefab;
        }

        private static bool TradeBegin(object[] __args)
        {
            try
            {
                if (AuthoritativeCargoTradePatches.RequiresAuthoritativeCargo)
                {
                    var coop = CoopBehaviour.Instance;
                    if (coop?.Dedicated?.SupportsCargoPriceGrid == true && __args?.Length == 3 && __args[0] is EconomyUI ui &&
                        __args[1] is Enum action && __args[2] is int count &&
                        (count == 1 || (coop.Dedicated.SupportsNativeCargoQuotes && count > 0 && count <= CargoTxWire.NativeLimit)))
                    {
                        int pilotAction = Convert.ToInt32(action);
                        bool borrow = pilotAction == TradeLoan && count == 1 && SessionGateway.AtomicCargoCredit;
                        if (pilotAction == 0 || pilotAction == TradeSell || borrow)
                        {
                            coop.Dedicated.CargoTrade.Select(ui, buy: pilotAction != TradeSell, economyOverhaul: true, borrow: borrow, quantity: count);
                            return false;
                        }
                    }
                    Notify("Economy Overhaul bulk trades, carts and loans are not supported by this server's cargo market.");
                    return false;
                }
                if (!AllowLiveMarketTrade(__args?.Length > 0 ? __args[0] as EconomyUI : null)) return false;
            }
            catch (Exception e)
            {
                Fault("trade begin guard", e);
                return !SessionGateway.IsDedicatedPlaying;
            }
            bool ecoFollower = IsClient;
            bool bubbleFollower = IsBubbleFollower;
            if (!ecoFollower && !bubbleFollower && !SessionGateway.IsDedicatedPlaying) return true;
            try
            {
                int action = __args != null && __args.Length > 1 ? Convert.ToInt32(__args[1]) : -1;
                if (action == TradeLoan && __args?.Length == 3 && __args[2] is int loanCount &&
                    FinancedCargoSync.Instance?.CanOpen(loanCount) == false)
                {
                    Notify("Cargo finance is unavailable or the world has reached its loan limit.");
                    return false;
                }
                if (ecoFollower && action == TradeLoan)
                {
                    Notify(HostOnlyText);
                    return false;
                }
                if (action == TradeSell && __args.Length == 3 && _tradeQuote != null && _tradeUnits != null && _tradeCargo != null)
                {
                    try
                    {
                        var batch = _tradeQuote.Invoke(null, __args);
                        if (batch != null && _tradeUnits.GetValue(batch) is IEnumerable units)
                            foreach (var unit in units)
                            {
                                if (unit == null) continue;
                                var cargo = _tradeCargo.GetValue(unit) as Good;
                                if (!ItemOwnership.Allowed(cargo))
                                {
                                    Notify("This cargo belongs to another player.");
                                    return false;
                                }
                                if (cargo == null || !(FinancedCargoSync.Instance?.Blocks(cargo.GetComponent<ShipItem>()) ?? false)) continue;
                                Notify(FinancedText);
                                return false;
                            }
                    }
                    catch (Exception e)
                    {
                        Fault("trade finance check", e);
                        if (FinancedCargoSync.Instance?.OwnerBound == true) return false;
                    }
                }
                // A sale removes cargo. Track purchases on the leader too so new goods get an owner.
                _tradeIds = null;
                _tradeSyncItems = bubbleFollower;
                if ((bubbleFollower || SessionGateway.IsDedicatedPlaying) && action != TradeSell)
                {
                    _tradeIds = new HashSet<int>();
                    foreach (var item in ShipItemRegistry.Active())
                    {
                        var save = item != null ? item.GetComponent<SaveablePrefab>() : null;
                        if (save != null && save.instanceId > 0) _tradeIds.Add(save.instanceId);
                    }
                }
                _tradeSelling = (bubbleFollower || SessionGateway.IsDedicatedPlaying) && action == TradeSell;
                _tradeWallet = SessionGateway.IsDedicatedPlaying && (action == 0 || action == TradeSell)
                    ? (int[])PlayerGold.currency?.Clone() : null;
                TradeDestroyed.Clear();
                MarketSync.Instance?.BeginTrade();
                _inTrade = true;
                return true;
            }
            catch (Exception e)
            {
                Fault("trade start", e);
                _inTrade = false;
                _tradeSelling = false;
                _tradeSyncItems = false;
                _tradeIds = null;
                TradeDestroyed.Clear();
                Notify("Could not sync that trade with the host.");
                return false;
            }
        }

        private static Exception TradeEnd(Exception __exception)
        {
            // A host loan is published before its newly created items enter the ordinary item stream.
            try { if (!IsClient) FinancedCargoSync.Instance?.Tick(force: true); }
            catch (Exception e) { Fault("publish financed cargo", e); }
            if (!_inTrade) return __exception;
            bool syncItems = _tradeSyncItems;
            var before = _tradeWallet;
            _tradeWallet = null;
            _inTrade = false;
            _tradeSelling = false;
            _tradeSyncItems = false;
            try { MarketSync.Instance?.EndTrade(); }
            catch (Exception e) { Fault("trade book market", e); }
            if (!syncItems && _tradeIds == null && before == null) { TradeDestroyed.Clear(); return __exception; }
            try
            {
                var sync = ItemSync.Instance;
                if (sync != null && TradeDestroyed.Count > 0)
                {
                    WalletSync.PublishCargoSales(before, TradeDestroyed.ConvertAll(s => s.Item).ToArray(),
                        TradeDestroyed.ConvertAll(s => s.Id).ToArray(),
                        TradeDestroyed.ConvertAll(s => s.Prefab).ToArray(), saveTradeSale: false);
                }
                if (sync == null || _tradeIds == null) return __exception;
                var purchases = new List<ShipItem>();
                foreach (var item in ShipItemRegistry.Active())
                {
                    if (item == null || !item.sold || item.GetComponent<Good>() == null) continue;
                    var save = item.GetComponent<SaveablePrefab>();
                    if (save == null || save.instanceId <= 0 || _tradeIds.Contains(save.instanceId)) continue;
                    ItemOwnership.MarkPurchase(item);
                    purchases.Add(item);
                }
                if (syncItems || before != null) WalletSync.PublishCargoPurchases(before, purchases.ToArray());
                if (syncItems)
                    foreach (var item in purchases)
                        if (InCart(item)) sync.QueueCargoAfterAuthor(item);
            }
            catch (Exception e) { Fault("trade end", e); }
            finally { _tradeIds = null; TradeDestroyed.Clear(); }
            return __exception;
        }

        private static bool InCart(ShipItem item)
        {
            if (CargoCarrier.carriers == null) return false;
            foreach (var carrier in CargoCarrier.carriers)
                if (carrier != null && carrier.cargo != null && carrier.cargo.Contains(item)) return true;
            return false;
        }

        // Runs for every DestroyItem; only a client inside a trade book action does anything.
        private static void BeforeTradeDestroy(ShipItem __instance, out TradeDestroyedItem __state)
        {
            __state = default(TradeDestroyedItem);
            if (!_inTrade || !_tradeSelling || __instance == null) return;
            try
            {
                var save = __instance.GetComponent<SaveablePrefab>();
                if (save != null) __state = new TradeDestroyedItem { Item = __instance, Id = save.instanceId, Prefab = save.prefabIndex };
            }
            catch (Exception e) { Fault("trade sale", e); }
        }

        private static void AfterTradeDestroy(ShipItem __instance, bool __runOriginal, TradeDestroyedItem __state)
        {
            if (!__runOriginal) return;
            if (!ReferenceEquals(_activePlank, null) && ReferenceEquals(__instance, _activePlank))
                _activePlankDestroyed = true;
            if (ReferenceEquals(__state.Item, null)) return;
            try { TradeDestroyed.Add(__state); }
            catch (Exception e) { Fault("trade sale", e); }
        }

        // Planks

        private static ShipItem _activePlank;
        private static bool _activePlankDestroyed;

        private struct PlankState
        {
            internal bool Active;
            internal ShipItem Plank;
            internal float Damage, Oakum;
            internal int Id, Prefab;
        }

        private static void PlankBefore(ShipItem plank, BoatDamage hull, out PlankState __state)
        {
            __state = default(PlankState);
            if (!IsBubbleFollower || hull == null) return;
            try
            {
                var save = plank != null ? plank.GetComponent<SaveablePrefab>() : null;
                __state = new PlankState { Active = true, Plank = plank, Damage = hull.hullDamage, Oakum = hull.oakum,
                                           Id = save != null ? save.instanceId : 0, Prefab = save != null ? save.prefabIndex : 0 };
                _activePlank = plank;
                _activePlankDestroyed = false;
            }
            catch (Exception e) { Fault("plank start", e); }
        }

        private static void PlankAfter(BoatDamage hull, PlankState __state)
        {
            if (!__state.Active) return;
            try
            {
                if (hull == null) return;
                // Oakum first: the host clamps oakum to what the remaining damage holds after each step,
                // and only this order gives the mod's own result.
                float oakum = __state.Oakum - hull.oakum, repaired = __state.Damage - hull.hullDamage;
                bool destroyed = _activePlankDestroyed && ReferenceEquals(_activePlank, __state.Plank);
                bool consumed = oakum > 0f || repaired > 0f || destroyed || (!ReferenceEquals(__state.Plank, null) && __state.Plank == null);
                if (consumed)
                    ItemSync.Instance?.NotifySold(__state.Plank, __state.Id, __state.Prefab);
                var damage = BoatDamageSync.Instance;
                if (damage == null) return;
                if (oakum > 0f) damage.NotifyLocalDamageAction(DamageAction.RemoveOakum, oakum, hull);
                if (repaired > 0f) damage.NotifyLocalDamageAction(DamageAction.RepairHull, repaired, hull);
            }
            catch (Exception e) { Fault("plank repair", e); }
            finally
            {
                if (ReferenceEquals(_activePlank, __state.Plank))
                {
                    _activePlank = null;
                    _activePlankDestroyed = false;
                }
            }
        }

        private static Exception PlankFinally(Exception __exception, PlankState __state)
        {
            if (__state.Active && ReferenceEquals(_activePlank, __state.Plank))
            {
                _activePlank = null;
                _activePlankDestroyed = false;
            }
            return __exception;
        }

        // Poles

        private static IEnumerable<CodeInstruction> PoleForces(IEnumerable<CodeInstruction> instructions)
        {
            var force = AccessTools.Method(typeof(Rigidbody), nameof(Rigidbody.AddForceAtPosition), new[] { typeof(Vector3), typeof(Vector3) });
            var replacement = AccessTools.Method(typeof(EconomyOverhaulCompat), nameof(PoleForce));
            int calls = 0;
            foreach (var instruction in instructions)
            {
                if (instruction.Calls(force))
                {
                    var call = new CodeInstruction(OpCodes.Call, replacement);
                    call.labels.AddRange(instruction.labels);
                    call.blocks.AddRange(instruction.blocks);
                    yield return call;
                    calls++;
                    continue;
                }
                yield return instruction;
            }
            if (calls == 0) throw new InvalidOperationException("no AddForceAtPosition in PoleBrace.Push");
        }

        // Every physics step while a pole pushes: no allocation.
        private static void PoleForce(Rigidbody body, Vector3 force, Vector3 point)
        {
            body.AddForceAtPosition(force, point);
            if (!IsBubbleFollower) return;
            try { InteractionSync.Instance?.CaptureBodyPush(body, force, point); }
            catch (Exception e) { Fault("pole push", e); }
        }

        // Missions

        private static FieldInfo _offers, _sources, _state, _offeredCounts;
        private static MethodInfo _category;
        private static Type _modifierType, _missionStateType;

        /// <summary>Client: the modifiers and the world-tab flag EO rolled for this offer.</summary>
        internal static bool ReadOffer(Mission mission, out int modifiers, out bool world, out int offered)
        {
            modifiers = 0; world = false; offered = 0;
            if (mission == null || _offers == null) return false;
            try
            {
                if (_offers.GetValue(null) is IDictionary offers && offers.Contains(mission)) modifiers = Convert.ToInt32(offers[mission]);
                if (_sources?.GetValue(null) is IDictionary sources && sources.Contains(mission)) world = (bool)sources[mission];
                else world = mission.distance >= 140f;
                // 1.2.0: (count, total) as offered; EO records the count only when fewer were chosen.
                if (_offeredCounts?.GetValue(null) is IDictionary counts && counts.Contains(mission))
                {
                    var whole = counts[mission];
                    int count = whole != null ? Convert.ToInt32(whole.GetType().GetField("Item1").GetValue(whole)) : 0;
                    if (count != mission.goodCount) offered = count;
                }
                return true;
            }
            catch (Exception e) { Fault("read offer", e); return false; }
        }

        /// <summary>Host: give the mission built from a client's accept the client's offer data, so
        /// EO's own accept records it. Without the offered count EO would take a mission cut with the
        /// board's arrows as whole: full reputation factor and full port capacity award.</summary>
        internal static void WriteOffer(Mission mission, int modifiers, bool world, int offered)
        {
            if (mission == null || _offers == null || _modifierType == null) return;
            try
            {
                if (_offers.GetValue(null) is IDictionary offers) offers[mission] = Enum.ToObject(_modifierType, modifiers);
                if (_sources?.GetValue(null) is IDictionary sources) sources[mission] = world;
                if (offered > mission.goodCount && mission.goodCount > 0 && _offeredCounts?.GetValue(null) is IDictionary counts)
                {
                    // The total as offered only feeds the board's arrows of an open offer; scaled back.
                    var tuple = _offeredCounts.FieldType.GetGenericArguments()[1];
                    int total = (int)Math.Round(mission.totalPrice * (double)offered / mission.goodCount);
                    counts[mission] = Activator.CreateInstance(tuple, offered, total);
                }
            }
            catch (Exception e) { Fault("write offer", e); }
        }
    }
}
