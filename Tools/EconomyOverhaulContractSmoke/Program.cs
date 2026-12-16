using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Mono.Cecil;
using Mono.Cecil.Cil;
using SailwindCoop.Net;
using SailwindCoop.Sync;

// Read managed metadata only: no Assembly.Load of the game/mod, Unity, Harmony or player files.
const string pin = "77e199fbdc1f6c2c292d213bc62cf548fa330e27cbf841363d5a2649afcbb31f";
const string gamePin = "218c096056c1838ac54bd9fa1a059b8bdd83549fa5ed3d5060739bcb134c6ec4";
const string E = "EconomyOverhaul.", I = "System.Int32", D = "System.Double", B = "System.Boolean",
    V = "System.Void", F = "System.Single", S = "System.String", U = "UnityEngine.",
    ListOf = "System.Collections.Generic.List`1<", Map = "System.Collections.Generic.Dictionary`2<";
var game = Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>()
    .Single(a => a.Key == "GameDir").Value;
if (args.Length > 2)
{
    Console.Error.WriteLine("Usage: EconomyOverhaulContractSmoke [EconomyOverhaul.dll [Assembly-CSharp.dll]]");
    return 2;
}
var pluginPath = args.ElementAtOrDefault(0) ?? Path.Combine(game, "BepInEx", "plugins", "EconomyOverhaul", "EconomyOverhaul.dll");
var nativePath = args.ElementAtOrDefault(1) ?? Path.Combine(game, "Sailwind_Data", "Managed", "Assembly-CSharp.dll");
var failures = new List<string>();
int checks = 0;
void Check(bool ok, string description)
{
    ++checks;
    if (!ok) failures.Add(description);
}

try
{
    using var stream = File.OpenRead(pluginPath);
    string digest = Convert.ToHexStringLower(SHA256.HashData(stream));
    stream.Position = 0;
    using var eo = ModuleDefinition.ReadModule(stream);
    using var nativeStream = File.OpenRead(nativePath);
    string gameDigest = Convert.ToHexStringLower(SHA256.HashData(nativeStream));
    nativeStream.Position = 0;
    using var native = ModuleDefinition.ReadModule(nativeStream);
    Check(digest == pin, "EO release DLL SHA-256");
    Check(gameDigest == gamePin, "Sailwind DLL SHA-256 for the guarded native carrier payer");
    Check(eo.Assembly.Name.Name == "EconomyOverhaul" && eo.Assembly.Name.Version == new Version(1, 2, 4, 0), "EO assembly");
    Check(native.Assembly.Name.Name == "Assembly-CSharp", "Sailwind assembly");
    var plugin = eo.GetType(E + "Plugin")?.CustomAttributes.SingleOrDefault(a => a.AttributeType.FullName == "BepInEx.BepInPlugin");
    Check(plugin?.ConstructorArguments.Count == 3 &&
        plugin.ConstructorArguments[0].Value as string == ModCatalog.ClassicEconomyGuid &&
        plugin.ConstructorArguments[2].Value as string == ModCatalog.ClassicEconomyVersion, "BepInEx plugin GUID/version");

    MethodDefinition Method(string owner, string name, string result, params string[] parameters)
    {
        bool gameType = owner.StartsWith("game:");
        bool instance = gameType || owner == "BulkTradeUI" || owner == "FxBooth";
        var type = gameType ? native.GetType(owner[5..]) : eo.GetType(E + owner);
        var target = type?.Methods.SingleOrDefault(m => m.Name == name && m.IsStatic != instance &&
            m.ReturnType.FullName == result && m.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(parameters));
        Check(target?.HasBody == true, $"{owner}.{name}({string.Join(",", parameters)}): {result}");
        return target;
    }
    void Fields(string owner, string type, string names)
    {
        var definition = eo.GetType(E + owner);
        bool isStatic = owner == "World" || owner == "Missions";
        foreach (string name in names.Split(' '))
        {
            var field = definition?.Fields.SingleOrDefault(f => f.Name == name);
            Check(field?.IsStatic == isStatic && field.FieldType.FullName == type &&
                (owner != "OfficeState" || (field.IsPublic && !field.IsInitOnly)), $"{owner}.{name}: {type}");
        }
    }
    void EnumValue(string owner, string name, int value) =>
        Check(eo.GetType(E + owner)?.Fields.Any(f => f.Name == name && f.IsLiteral && Equals(f.Constant, value)) == true,
            $"{owner}.{name} = {value}");

    void VerifyNativeCarrierPayers()
    {
        const string wallet = "System.Int32[] PlayerGold::currency";
        const string carrierCurrency = "Currency CargoCarrier::currency";
        const string journal = "System.Void DayLog::LogTransaction(System.Int32,TransactionCategory)";
        const string sound = "System.Void UISoundPlayer::PlayGoldSound()";
        const string notice = "System.Void MoneyNotification::PlayNotif(System.Int32,System.Int32)";
        const string deposit = "System.Void CargoCarrier::InsertItem(ShipItem)";
        const string withdraw = "System.Void CargoCarrier::WithdrawItem(GoPointer,System.Int32)";
        const string enter = "System.Void ItemRigidbody::EnterInventorySlot(UnityEngine.Transform)";
        const string exit = "System.Void ItemRigidbody::ExitInventorySlot()";
        const string store = "System.Void ShipItem::InsertIntoCargoCarrier(CargoCarrier)";
        const string clear = "System.Void ShipItem::WithdrawFromCarrier()";
        const string pickUp = "System.Void GoPointer::PickUpItem(PickupableItem)";
        const string cartCargo = "System.Collections.Generic.List\u00601<ShipItem> CargoCarrier::cargo";
        const string add = "System.Void System.Collections.Generic.List\u00601<ShipItem>::Add(!0)";
        const string remove = "System.Void System.Collections.Generic.List\u00601<ShipItem>::RemoveAt(System.Int32)";
        const string transport = "System.Int32 CargoCarrier::GetTransportPrice(ShipItem)";
        const string storage = "System.Int32 CargoCarrier::GetWithdrawPrice(System.Int32)";
        const string stage = "System.Void EconomyOverhaul.CartDelivery::Stage(EconomyOverhaul.TradeBatch,System.Collections.Generic.List\u00601<Good>)";
        const string fee = "System.Int32 EconomyOverhaul.CartDelivery::Fee(CargoCarrier,ShipItem,System.Int32)";
        const string cartCoin = "System.Int32 EconomyOverhaul.TradeBatch::CartCurrency";
        const string cartCharge = "System.Int64 EconomyOverhaul.TradeBatch::get_CartCharge()";
        const string age = "System.Int32 ShipItem::daysInStorage";

        static bool Calls(Instruction i, string method) => i.Operand is MethodReference m && m.FullName == method;
        static bool Field(Instruction i, string field) => i.Operand is FieldReference f && f.FullName == field;
        static int SingleCall(Instruction[] body, string method)
        {
            var indices = Enumerable.Range(0, body.Length).Where(i => Calls(body[i], method)).ToArray();
            return indices.Length == 1 ? indices[0] : -1;
        }
        static bool Ordered(params int[] indices) =>
            indices.All(i => i >= 0) && indices.Zip(indices.Skip(1), (a, b) => a < b).All(x => x);
        static Instruction[] Instructions(MethodDefinition target) =>
            target?.HasBody == true ? target.Body.Instructions.ToArray() : Array.Empty<Instruction>();
        static int MemberWrite(Instruction[] body, string member) =>
            Array.FindIndex(body, i => i.OpCode == OpCodes.Stfld && Field(i, member));

        var insert = Instructions(Method("game:CargoCarrier", "InsertItem", V, "ShipItem"));
        var take = Instructions(Method("game:CargoCarrier", "WithdrawItem", V, "GoPointer", I));
        var transportPrice = Instructions(Method("game:CargoCarrier", "GetTransportPrice", I, "ShipItem"));
        var storagePrice = Instructions(Method("game:CargoCarrier", "GetWithdrawPrice", I, I));
        bool NativePayer(Instruction[] body, string quote, params int[] placement)
        {
            // Validate the same typed subtraction site that the native Harmony hook replaces, without loading Unity.
            var debit = Enumerable.Range(0, body.Length).Where(i => i >= 9 &&
                body[i].OpCode == OpCodes.Stind_I4 && body[i - 1].OpCode == OpCodes.Sub &&
                body[i - 3].OpCode == OpCodes.Ldind_I4 && body[i - 4].OpCode == OpCodes.Dup &&
                body[i - 5].OpCode == OpCodes.Ldelema && body[i - 5].Operand is TypeReference coin && coin.FullName == I &&
                body[i - 6].OpCode == OpCodes.Ldfld && Field(body[i - 6], carrierCurrency) && body[i - 7].OpCode == OpCodes.Ldarg_0 &&
                body[i - 8].OpCode == OpCodes.Ldsfld && Field(body[i - 8], wallet)).ToArray();
            return debit.Length == 1 && Ordered(new[]
            {
                SingleCall(body, quote), debit[0], SingleCall(body, journal), SingleCall(body, sound), SingleCall(body, notice)
            }.Concat(placement).ToArray());
        }
        Check(NativePayer(insert, transport, SingleCall(insert, enter), SingleCall(insert, store),
                MemberWrite(insert, age), SingleCall(insert, add)),
            "Vanilla cart deposit: unique selected-currency debit and feedback before physical membership");
        Check(NativePayer(take, storage, MemberWrite(take, age), SingleCall(take, clear), SingleCall(take, pickUp),
                SingleCall(take, exit), SingleCall(take, remove)),
            "Vanilla cart withdrawal: unique selected-currency debit and feedback before hand/slot/list changes");
        var pointer = Instructions(Method("game:GoPointer", "LateUpdate", V));
        int nativeInsert = SingleCall(pointer, deposit);
        bool hasEmptyHandStore = Enumerable.Range(4, Math.Max(0, pointer.Length - 4)).Any(i =>
        {
            // In the native alternate-click route, a held item goes to its own
            // action and branches beyond InsertItem. Only the empty hand reaches
            // the clicked loose cargo and the selected cart.
            if (pointer[i].OpCode != OpCodes.Brfalse_S && pointer[i].OpCode != OpCodes.Brfalse ||
                !Calls(pointer[i - 1], "System.Boolean UnityEngine.Object::op_Inequality(UnityEngine.Object,UnityEngine.Object)") ||
                pointer[i - 2].OpCode != OpCodes.Ldnull ||
                !Field(pointer[i - 3], "PickupableItem GoPointer::heldItem") ||
                !(pointer[i].Operand is Instruction target)) return false;
            int empty = Array.IndexOf(pointer, target);
            return i < empty && empty < nativeInsert &&
                pointer.Skip(i + 1).Take(empty - i - 1).Any(next =>
                    (next.OpCode == OpCodes.Br || next.OpCode == OpCodes.Br_S) &&
                    next.Operand is Instruction after && Array.IndexOf(pointer, after) > nativeInsert) &&
                pointer.Skip(empty).Take(nativeInsert - empty).Any(next =>
                    Field(next, "GoPointerButton GoPointer::pointedAtButton")) &&
                pointer.Skip(empty).Take(nativeInsert - empty).Any(next =>
                    Field(next, "System.Boolean CargoStorageUI::loadingCargoMode"));
        });
        Check(hasEmptyHandStore, "Vanilla pointer stores a selected loose cargo with an empty hand");
        var activate = Instructions(Method("game:CargoStorageUI", "ActivateButton", V, "GoPointer", I));
        Check(SingleCall(activate, withdraw) >= 0, "Vanilla storage UI withdraws with its actual active pointer");

        Check(transportPrice.Any(i => Field(i, carrierCurrency)) &&
            Ordered(SingleCall(storagePrice, transport), Array.FindIndex(storagePrice, i => Field(i, age))) &&
            storagePrice.Any(i => Field(i, "System.Single CargoCarrier::storagePriceMult")) &&
            storagePrice.Any(i => Field(i, carrierCurrency)),
            "Vanilla quote uses the carrier currency and withdrawal includes native storage age");

        var eoFee = Instructions(Method("CartDelivery", "Fee", I, "CargoCarrier", "ShipItem", I));
        var eoStage = Instructions(Method("CartDelivery", "Stage", V, E + "TradeBatch", ListOf + "Good>"));
        var eoExecute = Instructions(Method("BulkTrade", "Execute", V, "EconomyUI", E + "TradeAction", I));
        Check(SingleCall(eoFee, transport) >= 0 &&
            Ordered(SingleCall(eoStage, fee), SingleCall(eoStage, enter), SingleCall(eoStage, store),
                MemberWrite(eoStage, age), SingleCall(eoStage, add)) &&
            eoStage.Any(i => Field(i, cartCargo)) &&
            !eoStage.Any(i => Field(i, wallet) || Calls(i, deposit) || Calls(i, withdraw)),
            "EO cart staging uses vanilla transport quote but places cargo without a vanilla cart debit");
        var eoDebits = Enumerable.Range(0, eoExecute.Length).Where(i => i >= 11 &&
            eoExecute[i].OpCode == OpCodes.Stelem_I4 && eoExecute[i - 1].OpCode == OpCodes.Sub_Ovf &&
            eoExecute[i - 2].OpCode == OpCodes.Conv_Ovf_I4 && Calls(eoExecute[i - 3], cartCharge) &&
            eoExecute[i - 5].OpCode == OpCodes.Ldelem_I4 && Field(eoExecute[i - 6], cartCoin) &&
            Field(eoExecute[i - 8], wallet) && Field(eoExecute[i - 9], cartCoin) && Field(eoExecute[i - 11], wallet)).ToArray();
        Check(eoDebits.Length == 1 && Ordered(SingleCall(eoExecute, stage), eoDebits[0]) &&
            !eoExecute.Any(i => Calls(i, deposit) || Calls(i, withdraw)),
            "EO bulk checkout stages first, then performs one separate selected-currency aggregate cart debit");
    }

    VerifyNativeCarrierPayers();

    // Classic and dedicated sale/finance guards depend on Harmony argument names as well as types.
    Method("game:ShipItemCrate", "UnsealCrate", V);
    Method("game:ShipItem", "DestroyItem", V);
    Method("game:Shopkeeper", "TryToSellItem", V, "ShipItem");
    Check(Method("game:Shopkeeper", "TryToBuyItem", V, "ShipItem")?.Parameters[0].Name == "item", "Shopkeeper.item");
    Check(Method("game:KiciaAltar", "OnTriggerEnter", V, U + "Collider")?.Parameters[0].Name == "other", "KiciaAltar.other");
    Fields("World", E + "SaveState", "State");
    Fields("World", B, "Ready SaveBlocked");
    Fields("World", Map + I + "," + E + "CargoState>", "Cargo");
    Fields("CargoState", I, "id region principal interest financedPort paid paidCurrency paidPort fxCurrency");
    Fields("CargoState", D, "reservation fxPressure");
    Fields("CargoState", B, "goldLoan loan");
    Method("Loans", "Find", E + "CargoState", "ShipItem");
    Check(Method("Loans", "Use", B, "ShipItem")?.Parameters[0].Name == "item", "Loans.Use.item");
    Method("Loans", "Close", V, E + "CargoState");
    Method("Loans", "Collect", V, E + "CargoState");
    Method("Loans", "SettleLoan", I, E + "CargoState", I, I, "IslandMarket");
    Method("Loans", "SettleCrewSale", V, E + "CargoState", I, I, "IslandMarket");
    Method("Loans", "BlockReason", S, I, I);
    Method("Loans", "Debit", V, I, I, I, "TransactionCategory");
    Method("Loans", "BankruptcyRefusal", S, I);
    Method("Bottomry", "AdvanceDay", V, I);
    Method("Bottomry", "Refusal", S, "PurchasableBoat", E + "LoanBox", I);
    Method("Bottomry", "RepayRemote", B, E + "BottomryLoan");
    Method("Bottomry", "RepayAtBox", V, E + "BottomryLoan", E + "LoanBox");
    Method("Bottomry", "BoughtBack", V, "PurchasableBoat");
    Method("Rentals", "AdvanceDay", V, I);
    Method("Rentals", "Refusal", S, "PurchasableBoat");
    Method("Rentals", "ReturnRefusal", S, "PurchasableBoat");
    Fields("SaveState", E + "RentalState", "rental");
    Fields("RentalState", I, "ship region currency startDay lastDay charges deposit daily");
    Method("Rentals", "Rent", B, "PurchasableBoat");
    Method("Rentals", "Return", B, "PurchasableBoat");
    Method("Rentals", "HomeRegion", I, "PurchasableBoat");
    Method("Rentals", "Currency", I, I);
    Method("Rentals", "Value", D, "PurchasableBoat", I);
    Method("Rentals", "get_DaysDue", I);
    Method("Rentals", "BillFor", E + "Rentals/Bill", "PurchasableBoat", I, B);
    Method("Rentals", "NearBerth", B, "PurchasableBoat", F);
    Method("Rentals", "HasCleats", B, "PurchasableBoat");
    Method("Rentals", "Clean", B, "PurchasableBoat");
    Method("Rentals", "Rate", F, I);
    Method("SailDamageCompatibility", "RepairFee", I, "PurchasableBoat", F, B + "&");
    Method("Rentals", "Loaded", V);
    Method("Rentals", "Restore", V, "PurchasableBoat");
    Method("Rentals", "ResetJibs", V, "PurchasableBoat");
    Method("Pledges", "Unown", V, "PurchasableBoat");
    Method("Rules", "RentalValue", D, I, D, D);
    Method("Rules", "RentalDays", I, I, I, I);
    Method("Rentals", "Moored", B, "PurchasableBoat");
    Method("Rentals", "ForRent", B, "PurchasableBoat");
    foreach (var term in new[] { ("RentalDeposit", 0.2), ("RentalDaily", 0.05) })
    {
        var formula = Method("Rules", term.Item1, I, D);
        Check(formula?.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldc_R8 &&
            i.Operand is double factor && factor == term.Item2) == true &&
            formula.Body.Instructions.Any(i => i.Operand is MethodReference m && m.Name == "Round"),
            term.Item1 + " pinned tariff and rounding");
    }
    Method("Rules", "NextRentDay", I, I, I);
    Method("StateCodec", "Encode", S, E + "SaveState");
    Method("StateCodec", "Decode", E + "SaveState", S);
    Method("Uninstall", "Refusal", S);

    // Price calculation, trade book, cart/office selection and the currency queue.
    EnumValue("TradeAction", "Buy", 0);
    EnumValue("TradeAction", "Loan", 1);
    EnumValue("TradeAction", "Sell", 2);
    EnumValue("TradeSource", "Cargo", 0);
    var bulkExecute = Method("BulkTrade", "Execute", V, "EconomyUI", E + "TradeAction", I);
    var bulkQuote = Method("BulkTrade", "Quote", E + "TradeBatch", "EconomyUI", E + "TradeAction", I);
    Method("BulkTradeUI", "get_CartSelected", B);
    Check(bulkQuote?.Body.Instructions.Any(i => i.Operand is MethodReference m && m.Name == "get_CartSelected" &&
        m.DeclaringType.FullName == E + "BulkTradeUI") == true, "native cart choice is exactly BulkTradeUI.CartSelected");
    var bulkCalls = bulkExecute?.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>().Where(m =>
        m.DeclaringType.FullName == E + "CartDelivery").Select(m => m.Name).ToArray();
    Check(bulkCalls != null && bulkCalls.Contains("Stage") && bulkCalls.Contains("Detach"),
        "EO bulk cart bypasses both vanilla carrier checkout entrypoints");
    Method("BulkTrade", "HeldQuantity", I);
    Method("BulkTrade", "SaleGoods", "System.Collections.Generic.IEnumerable`1<Good>", "IslandMarket", I, "CargoCarrier");
    Method("BulkTradeUI", "RefreshLabels", V);
    Fields("BulkTradeUI", "EconomyUI", "ui");
    Fields("BulkTradeUI", "EconomyUIButton", "buy sell");
    Fields("BulkTradeUI", U + "TextMesh", "loanText");
    Fields("BulkTradeUI", E + "LoanAction", "loan cart");
    Fields("BulkTradeUI", B, "cartSelected");
    Fields("TradeBatch", ListOf + E + "TradeUnit>", "Units");
    Fields("TradeBatch", I, "Currency Office Good");
    Fields("TradeBatch", S, "Error");
    Fields("TradeBatch", "IslandMarket", "Market");
    Fields("TradeBatch", "CargoCarrier", "Carrier");
    Fields("TradeBatch", B, "Absent");
    Check(eo.GetType(E + "TradeBatch")?.Properties.Any(p => p.Name == "Valid" &&
        p.PropertyType.FullName == B && p.GetMethod?.HasBody == true) == true, "TradeBatch.Valid native quote preview");
    Check(eo.GetType(E + "TradeBatch")?.Properties.Any(p => p.Name == "Total" &&
        p.PropertyType.FullName == "System.Int64" && p.GetMethod?.HasBody == true) == true, "TradeBatch.Total native quote preview");
    Fields("TradeUnit", "Good", "Cargo");
    Fields("MoneyQuote", I, "Gross Total");
    Method("OfficeBook", "Active", I, "EconomyUI");
    var hired = Method("CartDelivery", "Hired", "CargoCarrier", "IslandMarket", S + "&");
    var hiredFields = hired?.Body.Instructions.Select(i => i.Operand).OfType<FieldReference>().Select(f => f.FullName).ToArray();
    Check(hiredFields != null && new[] { "IslandHorizon::islandIndex", "IslandSceneryScene::parentIslandIndex",
        "CargoTransportDude::carrierIndex", "CargoCarrier::portIndex" }.All(name => hiredFields.Any(f => f.EndsWith(name))) &&
        hired.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldc_R4 && Equals(i.Operand, 180f)),
        "EO native cart links the market horizon, scenery and merchant within 180m");
    Check(ClassicCartRoute.Matches(7, 7, null, 2, 2, 180f * 180f),
        "The verified cart can have an independent index from the market island");
    Check(ClassicCartRoute.Matches(7, null, 7, 7, 7, 100f) &&
        !ClassicCartRoute.Matches(7, null, null, 7, 7, 100f) &&
        !ClassicCartRoute.Matches(7, null, 7, 2, 2, 100f) &&
        !ClassicCartRoute.Matches(7, 8, 7, 2, 2, 100f),
        "Require true scenery affiliation or the verified native horizon fallback");
    Check(!ClassicCartRoute.Matches(7, 7, null, 2, 7, 100f) &&
        !ClassicCartRoute.Matches(7, 7, null, 2, 2, 180.1f * 180.1f) &&
        !ClassicCartRoute.Matches(7, 7, null, 2, 2, float.NaN),
        "Reject mismatched cart IDs, distant merchants, and invalid actor positions");
    Check(native.GetType("SaveablePrefab")?.Fields.Any(f => !f.IsStatic && f.Name == "parentObject" &&
        f.FieldType.FullName == I) == true, "Native saveable parent scope distinguishes loose and stored cargo");
    Method("WharfGoods", "AtPort", "System.Collections.Generic.IEnumerable`1<Good>", "IslandMarket");
    Method("CargoCondition", "Track", E + "CargoState", "ShipItem");
    Method("CargoCondition", "Factor", F, "ShipItem");
    Method("Rules", "Spread", D, D);
    Method("Rules", "PurchaseOriginAllowed", B, I, I);
    Method("game:IslandMarket", "GetGoodPriceAtSupply", I, I, F);
    Method("Reputations", "Account", I, "IslandMarket");
    Method("Reputations", "Level", I, I);
    Method("Fx", "Currency", I, "IslandMarket");
    Method("Fx", "Quote", E + "MoneyQuote", D, "IslandMarket", I, B, D, B);
    Method("Fx", "Reputation", I, I);
    Method("Reputations", "Change", V, I, I);
    Method("game:Mission", "EndMission", V);
    Method("Reputations", "LevelAt", I, I, I);
    var chronos = eo.GetType(E + "Reputations")?.Fields.SingleOrDefault(f => f.Name == "Chronos");
    Check(chronos?.IsStatic == true && chronos.FieldType.FullName == I, "EO Chronos reputation account");
    var nativeReputation = native.GetType("PlayerReputation")?.Methods.SingleOrDefault(m =>
        m.Name == "ChangeReputation" && m.IsStatic && m.ReturnType.FullName == V &&
        m.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(new[] { I, "PortRegion" }));
    Check(nativeReputation?.HasBody == true, "PlayerReputation.ChangeReputation(int, PortRegion)");
    Method("Fx", "PurchasePressure", B, "ShipItem", I + "&", D + "&");
    Method("FxRules", "Queue", D, E + "FxState", I, D, B, E + "TradeSource");
    Method("FxRules", "QueueSale", V, E + "FxState", I, D, E + "TradeSource", B, I, D);
    Method("FxBooth", "Confirm", V);
    Method("FxShops", "Trade", V, "Shopkeeper", "ShipItem", B);
    Method("Fx", "AdvanceDay", V, I);
    Method("Fx", "Ensure", E + "FxState");
    Method("Fx", "Sync", V);
    Fields("FxState", I, "day");
    Fields("FxState", D + "[]", "rates basis smooth closes cargo shops npc");
    Fields("World", Map + I + "," + E + "MarketState>", "Markets");
    Method("World", "MarketData", E + "MarketState", I);
    Fields("MarketState", F, "bonus");
    Method("Economy", "Cycle", V, "IslandMarket");
    Method("Economy", "Refresh", V, "IslandMarket");
    Method("Economy", "Award", V, I, F);
    Method("Demand", "Midnight", V, I);
    Method("Demand", "Check", V, I, I);
    Method("Demand", "get_State", E + "DemandState");
    Fields("DemandState", ListOf + E + "DemandEvent>", "events");
    Fields("DemandEvent", I, "id demand producer good startDay");
    Fields("DemandEvent", F, "amount added");

    // Office.Houses is a lazy property in this release, not a field. Do not invoke the getter.
    Fields("SaveState", E + "OfficeState", "office");
    Fields("OfficeState", I, "treasuryRegions");
    Fields("OfficeState", I + "[]", "houses treasury upgrades wages owedSince recDay recHouse recKind recCoin recAmount");
    Check(eo.GetType(E + "Office")?.Fields.Any(f => f.Name == "normalized" && f.IsStatic && !f.IsInitOnly &&
        f.FieldType.FullName == E + "OfficeState") == true, "Office normalized state cache");
    EnumValue("RecordKind", "WagesPaid", 3);
    Method("Office", "TreasuryAt", I, I + "[]", I, I);
    Method("Office", "TreasuryCoins", I, I + "[]");
    Method("Office", "Live", B, I);
    Method("Office", "Slot", I, I);
    Method("Office", "Coin", I, I);
    Method("Office", "Region", I, I);
    Method("Pledges", "HouseRegion", I, I);
    Method("game:UISoundPlayer", "PlayGoldSound", V);
    Check(eo.GetType(E + "Office")?.Properties.Any(p => p.Name == "Houses" && p.GetMethod?.IsStatic == true &&
        p.PropertyType.FullName == I + "[]" && !p.HasParameters) == true, "Office.Houses static getter");
    Method("Office", "Midnight", V, I);
    Method("Office", "ConvertRefusal", S, I);
    Method("Office", "UpgradeRefusal", S, I, E + "OfficeUpgrade");
    Method("Office", "Move", S, I, I, I, B);
    Method("Office", "PayWages", S, I);
    Method("OfficeCrew", "Refusal", S, I, E + "OfficeCrew/Candidate");
    Method("OfficeFleet", "Refusal", S, I, I);
    Method("OfficeFleet", "KindRefusal", S, I, I);
    Method("OfficeFleet", "Dismiss", V, I);
    Method("OfficeFleet", "Trade", V, E + "BoatState", I, D, B, I);
    Method("OfficeItems", "Buy", "ShipItem", I, E + "OfficeItems/Entry");
    Method("OfficeSites", "Refresh", V, I);
    Method("OfficeSites", "Clear", V);
    Method("OfficeCarts", "Restore", V);
    Method("ClerkPlacer", "Begin", V, E + "OfficeSite", "GoPointerButton");
    Method("ClerkLook", "Edit", S, E + "OfficeSite");

    Fields("Missions", Map + "Mission," + E + "MissionModifier>", "offerModifiers");
    Fields("Missions", Map + "Mission," + B + ">", "sources");
    Fields("Missions", Map + "Mission,System.ValueTuple`2<" + I + "," + I + ">>", "offered");
    Method("Missions", "Category", E + "MissionCategory", "Mission");
    Fields("SaveState", ListOf + E + "MissionState>", "missions");
    Fields("MissionState", I, "slot origin destination prefab dueDay totalPrice creditedDeliveries category modifiers offered");
    Fields("MissionState", B, "world");
    var finish = Method("WoodPlanks", "Finish", V, "ShipItem", "BoatDamage", B);
    Check(finish?.Parameters[0].Name == "plank" && finish.Parameters[1].Name == "hull", "WoodPlanks.Finish arguments");
    Check(Method("WoodPoles", "ResizeAttached", V, "ShipItem", "System.Action", S)?.Parameters[0].Name == "rod",
        "WoodPoles.ResizeAttached.rod");
    var push = Method("PoleBrace", "Push", V, U + "Transform", U + "Vector3", U + "Vector3", B);
    Check(push?.Body?.Instructions.Count(i => i.Operand is MethodReference m &&
        m.FullName == "System.Void UnityEngine.Rigidbody::AddForceAtPosition(UnityEngine.Vector3,UnityEngine.Vector3)") == 3,
        "PoleBrace.Push force call sites");

    // Bind uses adjacent ldstr section/key pairs. Match catalog entries against actual EO binding calls,
    // not just a set of strings in the DLL. Compare synthetic values only, never the user's config.
    var bind = Method("Settings", "Bind", V, "BepInEx.Configuration.ConfigFile");
    var rules = ModCatalog.ClassicEconomySettings;
    Check(rules.Select(r => (r.Section, r.Key)).Distinct().Count() == 15 && rules.Length == 15, "Classic setting count");
    var bindings = new HashSet<(string section, string key)>();
    string section = null, key = null;
    if (bind?.HasBody == true)
        foreach (var ins in bind.Body.Instructions)
        {
            if (ins.OpCode.Code == Code.Ldstr && ins.Next?.OpCode.Code == Code.Ldstr && section == null)
                (section, key) = ((string)ins.Operand, (string)ins.Next.Operand);
            if (ins.Operand is not MethodReference call || call.Name != "Bind" ||
                call.DeclaringType.FullName != "BepInEx.Configuration.ConfigFile") continue;
            if (section != null && ins.Next?.OpCode.Code == Code.Stsfld &&
                ins.Next.Operand is FieldReference field && field.DeclaringType.FullName == E + "Settings")
                bindings.Add((section, key));
            section = key = null;
        }
    var settings = new List<ModSetting>();
    foreach (var rule in rules)
    {
        bool exists = bindings.Contains((rule.Section, rule.Key));
        Check(exists && rule.Guid == ModCatalog.ClassicEconomyGuid, $"Settings.Bind [{rule.Section}] {rule.Key}");
        settings.Add(new ModSetting { Guid = rule.Guid, Section = rule.Section, Key = rule.Key, Value = "matching" });
    }
    var buildId = ModCatalog.ClassicEconomyVersion + " " + digest.ToUpperInvariant();
    var host = settings.Append(new ModSetting { Guid = ModCatalog.ClassicEconomyGuid,
        Section = ModCatalog.ClassicEconomySection, Key = ModCatalog.ClassicEconomyBuildKey, Value = buildId }).ToArray();
    string Reject(string build, bool ready, IEnumerable<ModSetting> local) =>
        ModCatalog.ClassicEconomyProblem(ModCatalog.ClassicEconomyFeatures, true, true, ready, build, host, local);
    Check(Reject(buildId, true, settings) == null, "matching Classic build + settings");
    Check(Reject(buildId, false, settings) != null, "refuse unloaded adapter");
    Check(Reject(new string('0', 64), true, settings) != null, "refuse different build");
    foreach (var setting in settings)
        Check(Reject(buildId, true, settings.Where(s => s != setting)) != null, "refuse missing " + setting.Key);

    Console.WriteLine(JsonSerializer.Serialize(new { expectedRelease = "1.2.4", digest, checks, failures,
        passed = failures.Count == 0, liveGameTested = false }));
    return failures.Count == 0 ? 0 : 1;
}
catch (Exception error)
{
    Console.Error.WriteLine($"EO metadata preflight failed: {error.Message}");
    return 2;
}
