using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static partial class EconomyOverhaulCompat
    {
        private static string _councilPriceOutput;
        private static readonly HashSet<int> CouncilPriceSamples = new HashSet<int>();

        // An explicitly requested OFFLINE reference collector, not a feature bit or a trade handler.
        // Observe the actual returned native preview: never invoke Quote, Execute or any EO state initializer here.
        private static void InstallCouncilPriceObservation(Harmony harmony)
        {
            if (!_verified133 || _tradeQuote == null) return;
            try
            {
                string[] args = Environment.GetCommandLineArgs();
                int at = Array.IndexOf(args, ReferenceExportOption);
                if (at < 0 || at + 1 >= args.Length || NativeSailwindBuild.ObservedExactProfile?.AssemblySha256 != SailwindBuildProfile.Assembly107 ||
                    !TryEconomyOverhaulFingerprint(out string assembly, out _) || assembly != ModCatalog.EconomyOverhaul133Digest) return;
                _councilPriceOutput = ResolveReferenceOutput(args[at + 1]);
                harmony.Patch(_tradeQuote, postfix: new HarmonyMethod(typeof(EconomyOverhaulCompat), nameof(ObserveCouncilPriceResult)));
            }
            catch (Exception ex) { _councilPriceOutput = null; Fault("council price observer", ex); }
        }

        private static T SampleField<T>(object instance, string name)
        {
            var field = instance == null ? null : AccessTools.Field(instance.GetType(), name);
            if (field == null || !(field.GetValue(instance) is T value)) throw new InvalidDataException("Missing native price field " + name);
            return value;
        }

        private static void ObserveCouncilPriceResult(object __result)
        {
            if (_councilPriceOutput == null || CouncilPriceSamples.Count >= 256 || __result == null ||
                CoopBehaviour.Instance?.CanUseSoloWorldFiles != true || !GameState.playing || GameState.currentlyLoading) return;
            try
            {
                if (!(AccessTools.PropertyGetter(__result.GetType(), "Valid")?.Invoke(__result, null) is bool valid) || !valid) return;
                var market = SampleField<IslandMarket>(__result,"Market");
                int port=market.GetPortIndex(), good=SampleField<int>(__result,"Good"), count=SampleField<int>(__result,"Count");
                int action = Convert.ToInt32(SampleField<Enum>(__result,"Action"));
                if (port < 0 || port > 63 || good <= 0 || good > 255 || count < 1 || count > 20 || (action != 0 && action != 2)) return;
                int key = ((port * 256 + good) * 21 + count) * 3 + action;
                if (CouncilPriceSamples.Contains(key)) return;
                int currency=SampleField<int>(__result,"Currency");
                if (currency < 0 || currency > 2 || SampleField<int>(__result,"Office") != 0 || SampleField<bool>(__result,"Absent") ||
                    AccessTools.Field(__result.GetType(),"Carrier").GetValue(__result) != null ||
                    market.currentSupply == null || good >= market.currentSupply.Length) return;
                var units=SampleField<IList>(__result,"Units");
                if (units.Count != count) return;
                // The successful native quote read World.State.fx; access the existing field directly.
                // Fx.Ensure and CargoCondition.Track would be writers and are never called for evidence.
                object world = _state.GetValue(null);
                if (world == null) return;
                object fx = AccessTools.Field(world.GetType(),"fx")?.GetValue(world);
                if (fx == null || !(SampleField<double[]>(fx,"smooth").Clone() is double[] smooth) || smooth.Length != 4 ||
                    !Usable(smooth) || SampleField<int>(fx,"day") != GameState.day) return;
                bool buy=action==0;
                double bonus=SampleField<double>(__result,"Bonus"), step=SampleField<double>(__result,"Step");
                int region=SampleField<int>(__result,"Region");
                var rows=new List<Dictionary<string,object>>(count);
                for (int i=0;i<count;i++)
                {
                    if (!EoObservedCouncilPrice133.TryPreviewSupply(market.currentSupply[good],step,buy,i,out float sample)) return;
                    var u=units[i];
                    int marketRaw=SampleField<int>(u,"Market"), raw=SampleField<int>(u,"Raw");
                    var q=SampleField<object>(u,"Quote");
                    int nativeGross=SampleField<int>(q,"Gross"), nativeTotal=SampleField<int>(q,"Total");
                    double nativeFee=SampleField<double>(q,"Fee");
                    // For a buy there is no previous purchase, loan, or cargo condition to guess.
                    // A sale reports only the returned numbers; never pretend the seller's item was pristine.
                    bool matched=buy && EoObservedCouncilPrice133.TryUnit(marketRaw,true,bonus,smooth[currency],1d,nativeFee,
                        false,false,0d,0f,out var checkedRaw,out var checkedGross,out var checkedTotal) &&
                        raw==checkedRaw && nativeGross==checkedGross && nativeTotal==checkedTotal;
                    rows.Add(new Dictionary<string,object> { ["QuoteSupply"]=sample, ["MarketRaw"]=marketRaw, ["CouncilRaw"]=raw,
                        ["Gross"]=nativeGross, ["Total"]=nativeTotal, ["Fee"]=nativeFee, ["Payout"]=SampleField<int>(u,"Payout"),
                        ["IndependentBuyMatched"]=matched });
                }
                if (!TryEconomyOverhaulFingerprint(out string release, out string settings) || release!=ModCatalog.EconomyOverhaul133Digest) return;
                var record=new Dictionary<string,object> { ["Format"]="Eo133CouncilQuoteAuditV1", ["Port"]=port, ["Good"]=good,
                    ["Count"]=count, ["Action"]=buy?"Buy":"Sell", ["Currency"]=currency, ["Region"]=region, ["Day"]=GameState.day,
                    ["AssemblySha256"]=release, ["GameAssemblySha256"]=SailwindBuildProfile.Assembly107, ["SettingsSha256"]=settings,
                    ["InitialSupply"]=market.currentSupply[good], ["Step"]=step, ["Bonus"]=bonus, ["Smooth"]=smooth, ["Units"]=rows };
                // No player names, physical item IDs, user text, savings or arbitrary EO object dumps.
                string path=Path.Combine(_councilPriceOutput,"eo133-"+port+"-"+good+"-"+action+"-"+count+".json");
                CouncilPriceSamples.Add(key);
                if (File.Exists(path)) return;
                var rawBytes=new UTF8Encoding(false).GetBytes(SimpleJson.SerializeObject(record,false));
                using (var stream=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                    stream.Write(rawBytes,0,rawBytes.Length);
            }
            catch(Exception ex) { _councilPriceOutput=null; Fault("council price observation stopped",ex); }
        }
    }
}