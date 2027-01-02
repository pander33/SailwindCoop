using System;
using System.Linq;
using System.Reflection;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyMissionPriceReportScope()
    {
        WithRuntimeAssembly(asm =>
        {
            var type = asm.GetType("SailwindCoop.Sync.MissionPriceReportScope`1", true).MakeGenericType(typeof(string));
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            var enter = type.GetMethod("Enter", flags);
            string[] a = { "self", null, null }, b = { "self", "old-one", "old-two" };
            string[] originalA = a, originalB = b;
            int queries = 0;
            Func<int, string> canonical = i => { queries++; return i == 0 ? "approved-self" : i == 1 ? "approved-one" : null; };
            float[] canonicalStock = { 10f, 20f }; float[] pendingLiveStock = { 9f, 18f };
            var origin = type.GetMethod("TryOriginSupply", flags);
            bool Origin(string[] rows, out float supply) { object[] args = { rows, 0, 0f }; bool ok = (bool)origin.Invoke(null, args); supply = (float)args[2]; return ok; }
            IDisposable Open(Func<string[]> get, Action<string[]> set, bool enabled) =>
                (IDisposable)enter.Invoke(null, new object[] { get, set, 0, canonical, enabled, canonicalStock });
            using (Open(() => a, x => a = x, true))
            using (Open(() => b, x => b = x, true))
            {
                Assert(a[0] == "approved-self" && b[0] == a[0] && a[1] == "approved-one" && b[1] == a[1] && a[2] == null && b[2] == null,
                    "same canonical markets give same approved destinations, missing source does not become approved");
                Assert(!ReferenceEquals(a, originalA) && !ReferenceEquals(b, originalB) && originalA[1] == null && originalB[1] == "old-one",
                    "player book aliases retain exact private discovery");
                Assert(Origin(a, out float scoped) && scoped == 10f && pendingLiveStock[0] == 9f && !Origin(originalA, out _), "scoped origin price reads acknowledged stock only; live pending purchase is untouched");
                var outer = a; int outerQueries = queries;
                try
                {
                    using (Open(() => a, x => a = x, true)) throw new InvalidOperationException("native board fault");
                }
                catch (InvalidOperationException) { }
                Assert(ReferenceEquals(a, outer) && queries == outerQueries, "nested native calls reuse the outer projection without regenerating it");
            }
            Assert(ReferenceEquals(a, originalA) && ReferenceEquals(b, originalB), "outer scope restores exact native references");
            Assert(!Origin(a, out _), "ordinary native market prices are not overridden outside board scope");
            try { using (Open(() => a, x => a = x, true)) throw new InvalidOperationException("outer fault"); }
            catch (InvalidOperationException) { }
            Assert(ReferenceEquals(a, originalA), "outer exception preserves private native reference");
            using (Open(() => a, x => a = x, false)) Assert(ReferenceEquals(a, originalA), "Solo or EO leaves native reports alone");
        });
    }

    private static void VerifyMissionPriceOriginAndReadiness()
    {
        WithRuntimeAssembly(asm =>
        {
            var type = asm.GetType("SailwindCoop.Sync.MissionPriceReportScope`1", true).MakeGenericType(typeof(string));
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            var lookup = type.GetMethod("TryOriginSupply", flags);
            Assert(lookup != null, "native generator's origin price must not use a pending local purchase");
            var readiness = asm.GetType("SailwindCoop.Sync.MissionPriceReadiness`1", true).MakeGenericType(typeof(string));
            var state = Activator.CreateInstance(readiness, nonPublic: true);
            var refresh = readiness.GetMethod("TryRefresh", BindingFlags.Instance | BindingFlags.NonPublic);
            var source = new System.Collections.Generic.Dictionary<int, string> { [0] = "origin", [1] = "destination" };
            object world = new object(); int attempts = 0;
            bool Run(bool ok) => (bool)refresh.Invoke(state, new object[] { 0, world, source, (Func<bool>)(() => { attempts++; return ok; }) });
            Assert(!Run(false) && attempts == 1 && Run(true) && attempts == 2, "failed quiet redraw must retry the same readiness");
            Assert(!Run(true) && attempts == 2, "unchanged ready board must not regenerate");
            source[1] = "destination-replaced";
            Assert(Run(true) && attempts == 3, "in-place market replacement must refresh even at the same port index");
        });
    }

    private static void VerifyDeferredPostalBoardReadiness()
    {
        WithRuntimeAssembly(asm =>
        {
            var type = asm.GetType("SailwindCoop.Sync.DeferredMissionBoards`1", true).MakeGenericType(typeof(string));
            var queue = Activator.CreateInstance(type, nonPublic: true);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var add = type.GetMethod("TryEnqueue", flags); var pump = type.GetMethod("Pump", flags); var clear = type.GetMethod("Clear", flags);
            var sent = new System.Collections.Generic.List<string>(); bool ready = false;
            void Tick(float now, bool force = false) => pump.Invoke(queue, new object[] { now, force, (Func<string, bool>)(_ => ready), (Action<string, bool>)((x, complete) => sent.Add(x + (complete ? ":complete" : ":pending"))) });
            Assert((bool)add.Invoke(queue, new object[] { "guest-port-A", 1f }), "defer remote guest request while simulator's own board is closed");
            Tick(2f); Assert(sent.Count == 0, "not-ready simulator cannot finalize an empty board");
            ready = true; Tick(3f); Assert(sent.SequenceEqual(new[] { "guest-port-A:complete" }), "ready simulator answers the same pending request without UI action");
            ready = false; add.Invoke(queue, new object[] { "old-route", 4f }); clear.Invoke(queue, null);
            ready = true; Tick(5f); Assert(sent.Count == 1, "old route is discarded");
            ready = false; add.Invoke(queue, new object[] { "partially-available", 6f }); Tick(20f);
            Assert(sent.Count == 2 && sent[1] == "partially-available:pending", "expiry never presents a nonempty partial board as complete");
            add.Invoke(queue, new object[] { "partially-available-retry", 21f });
            ready = true; Tick(22f);
            Assert(sent.Count == 3 && sent[2] == "partially-available-retry:complete", "same-view retry receives a full board when delayed destination appears");
            add.Invoke(queue, new object[] { "first-request", 30f }); add.Invoke(queue, new object[] { "next-request", 30f });
            ready = true; Tick(31f);
            Assert(sent.Skip(3).SequenceEqual(new[] { "first-request:complete", "next-request:complete" }), "same local request numbers are answered in server FIFO order");
        });
    }

    private static void VerifyMissionRawPriceParity()
    {
        WithRuntimeAssembly(asm =>
        {
            var method = asm.GetType("SailwindCoop.Sync.MissionPriceNumbers", true)
                .GetMethod("TryBuild", BindingFlags.Static | BindingFlags.NonPublic);
            float[] canonical = { 10f, 20f, -5f };
            Func<int, float, bool> available = (i, supply) => supply >= 15f;
            // Deliberately nonlinear to distinguish sell at supply+1 from sell at supply.
            Func<int, float, int> raw = (i, supply) => (int)(10000f - supply * supply + i * 120f);
            Func<float, float> spread = price => price * 0.0000001f;
            Func<float, int> round = price => (int)Math.Round(price, MidpointRounding.ToEven);
            object[] args = { canonical, available, raw, spread, round, null, null };
            Assert((bool)method.Invoke(null, args), "qualified canonical supply generates raw price report");
            var buy = (int[])args[5]; var sell = (int[])args[6];
            Assert(buy[0] == 0 && buy[2] == 0 && buy[1] == round(raw(1, 20f) * (1f + spread(raw(1, 20f)))), "buy respects canonical availability and native spread");
            for (int i = 0; i < canonical.Length; i++)
            {
                float p = raw(i, canonical[i] + 1f);
                Assert(sell[i] == round(p * (1f - spread(p))), "sell matches native post-sale supply and spread");
            }
            Assert(canonical.SequenceEqual(new[] { 10f, 20f, -5f }), "canonical source stock is read-only");
            args[0] = new[] { float.NaN }; args[5] = args[6] = null;
            Assert(!(bool)method.Invoke(null, args) && args[5] == null && args[6] == null, "invalid stock cannot qualify a report");
        });
        using (var vanilla = AssemblyDefinition.ReadAssembly(GameAssemblyPath()))
        {
            var market = vanilla.MainModule.GetType("IslandMarket");
            var sell = market.Methods.Single(m => m.Name == "GetSellPrice");
            var buy = market.Methods.Single(m => m.Name == "GetBuyPrice");
            bool Calls(MethodDefinition m, string name) => m.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == name);
            Assert(Calls(sell, "GetGoodPriceAtSupply") && Calls(sell, "GetSpread") && Calls(sell, "RoundToInt") &&
                sell.Body.Instructions.Any(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Add) &&
                Calls(buy, "GetGoodPrice") && Calls(buy, "GetSpread") && Calls(buy, "RoundToInt"),
                "native 1.0.7 raw arithmetic has not moved; no currency conversion in report");
        }
    }

    private static void VerifyMissionPriceReportWiring()
    {
        using (var asm = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var market = asm.MainModule.Types.Single(t => t.Name == "MarketPatches");
            var postal = asm.MainModule.Types.Single(t => t.Name == "PostalExpansionCompat");
            bool Calls(MethodDefinition m, string name) => m.HasBody && m.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == name);
            Assert(market.Methods.Any(m => Calls(m, "BeginMissionPriceReports")) && postal.Methods.Any(m => Calls(m, "BeginMissionPriceReports")),
                "native generator and Postal outer entry both open scoped canonical reports");
            Assert(market.Methods.Any(m => Calls(m, "Dispose")) && postal.Methods.Any(m => Calls(m, "Dispose")),
                "both exact hook paths restore report arrays");
            var sync = asm.MainModule.Types.Single(t => t.Name == "MarketSync");
            MethodDefinition Find(string name) => sync.Methods.Single(m => m.Name == name);
            Assert(Calls(Find("Tick"), "CheckMissionPriceReadiness") && Calls(Find("Clear"), "ClearMissionPriceReports") &&
                Calls(Find("OnEconomyAuthorityChanged"), "ClearMissionPriceReports") && Calls(Find("CheckMissionPriceReadiness"), "TryRefresh") && WithNested(sync).SelectMany(t => t.Methods).Any(m => Calls(m, "RefreshOpenPortBoard")) &&
                Calls(Find("TryMissionPriceSource"), "IsLiveStock") && Find("TryMissionPriceSource").Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "_hostPorts"),
                "open boards react to newly qualified canonical markets, scene/role/session changes while preserving existing office redraw");
            Assert(Calls(Find("Tick"), "TickDeferredBoards") && postal.Methods.Any(m => m.Name == "OnBoardRequest" && Calls(m, "QueueDeferredBoard")) &&
                postal.Methods.Any(m => m.Name == "BoardReady" && Calls(m, "ShouldDeferMissionBoard")) &&
                postal.Methods.Any(m => m.Name == "SendDeferredBoard" && Calls(m, "DeferredRouteCurrent") && Calls(m, "SendEmptyBoard") && Calls(m, "SendBoard")) &&
                postal.Methods.Any(m => m.Name == "TickDeferredBoards" && Calls(m, "RetryPendingBoard")) &&
                postal.Methods.Any(m => m.Name == "RetryPendingBoard" && Calls(m, "PendingBoardRouteCurrent")) &&
                postal.Methods.Any(m => m.Name == "OnBoard" && Calls(m, "PendingBoardRouteCurrent") && Calls(m, "get_MissionPricesConfigured")),
                "deferred remote boards pump independently of leader UI, check route, and never send stale or partial native offers as complete");
            Assert(market.Methods.Any(m => m.Name == "MissionOriginPrice" && Calls(m, "TryOriginSupply") && Calls(m, "GetGoodPriceAtSupply")),
                "only scoped origin pricing reads the acknowledged stock through native raw calculation");
        }
    }
}
