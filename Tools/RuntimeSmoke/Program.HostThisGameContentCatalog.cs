using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using Mono.Cecil;

internal static partial class Program
{
    private static void RunHostThisGameContentCatalogTests()
    {
        Test("Host this game catalog: exact Herald declaration creates schema 3 starter-only policy without offers", () => WithRuntimeAssembly(asm =>
        {
            var f = new HostContentCatalogFixture(asm);
            var herald = f.Package("com.pander33.sailwind.heraldchat.content", "1.0.0", 2,
                new[] { Tuple.Create("herald-scroll", 24640, 24640, 1) }, 1099841776u, 1099705193u);
            var root = f.Parse(f.Build(herald));
            var mods = (List<object>)root["mods"];
            var mod = (Dictionary<string, object>)mods[0];
            var products = (List<object>)mod["products"];
            var product = (Dictionary<string, object>)products[0];
            Assert(Convert.ToInt32(root["schema"]) == 3 && mods.Count == 1 && products.Count == 1 &&
                (string)mod["guid"] == "com.pander33.sailwind.heraldchat.content" &&
                (string)mod["version"] == "1.0.0" && Convert.ToInt32(mod["schema"]) == 2 &&
                (string)mod["configFingerprint"] == 1099841776u.ToString("x8") &&
                (string)mod["prefabFingerprint"] == 1099705193u.ToString("x8") &&
                ((List<object>)mod["offers"]).Count == 0 && (bool)product["starterBelt"] &&
                (string)product["kind"] == "item" && (string)product["key"] == "herald-scroll" &&
                Convert.ToInt32(product["boxPrefab"]) == 24640 && Convert.ToInt32(product["unitPrefab"]) == 24640 &&
                Convert.ToInt32(product["capacity"]) == 1,
                "catalog must reproduce the registered, exact starter-only product, not invent shop policy");
            Assert(f.Build() == null, "no packages must not create a catalog");
        }));
        Test("Host this game catalog: deterministic ordering and no silent partial package", () => WithRuntimeAssembly(asm =>
        {
            var f = new HostContentCatalogFixture(asm);
            var rows = new[] { Tuple.Create("z-last", 24646, 24646, 1), Tuple.Create("a-first", 24645, 24645, 1) };
            var a = f.Package("com.example.alpha", "1.2.3", 1, rows);
            var reversedA = f.Package("com.example.alpha", "1.2.3", 1, rows.Reverse().ToArray());
            var z = f.Package("com.example.zeta", "2.0.0", 1, new[] { Tuple.Create("item", 24647, 24647, 1) });
            var first = f.Build(z, a);
            var second = f.Build(reversedA, z);
            Assert(first.SequenceEqual(second), "declaration order must not alter pinned catalog bytes");
            var mods = (List<object>)f.Parse(first)["mods"];
            var firstMod = (Dictionary<string, object>)mods[0];
            var secondMod = (Dictionary<string, object>)mods[1];
            var products = (List<object>)firstMod["products"];
            Assert(mods.Count == 2 && (string)firstMod["guid"] == "com.example.alpha" &&
                (string)((Dictionary<string, object>)products[0])["key"] == "a-first" &&
                products.Count == 2 && (string)secondMod["guid"] == "com.example.zeta",
                "all registered items are included in deterministic order");
        }));
        Test("Host this game catalog: alternate fingerprints work while invalid or conflicting products fail closed", () => WithRuntimeAssembly(asm =>
        {
            var f = new HostContentCatalogFixture(asm);
            var single = new[] { Tuple.Create("item", 24640, 24640, 1) };
            var good = f.Package("com.example.valid", "1.0.0", 1, single);
            Assert(f.Build(f.Package("com.example.other", "1.0.0", 1, single, config: 0x12345678u, prefab: 0x87654321u)).Length > 0,
                "alternate config and prefab fingerprints are accepted");
            f.Refuses(f.Package("com.example.other", "1.0.0", 1, new[] { Tuple.Create("item", 24640, 24641, 1) }));
            f.Refuses(f.Package("com.example.other", "1.0.0", 1, new[] { Tuple.Create("item", 24640, 24640, 2) }));
            f.Refuses(f.Package("com.example.other", "1.0.0", 1, new[] { Tuple.Create("item", 80, 80, 1) }));
            f.Refuses(good, f.Package("com.example.other", "1.0.0", 1, single));
            f.Refuses(good, good);
            f.Refuses(f.Package("com.example.other", "1.0.0", 1, new[] { Tuple.Create("duplicate", 24641, 24641, 1), Tuple.Create("duplicate", 24642, 24642, 1) }));
        }));
        Test("Host this game catalog: the complete outbound content flag set must equal the bound packages", () => WithRuntimeAssembly(asm =>
        {
            var builder = asm.GetType("SailwindCoop.ModApi.HostThisGameContentCatalog", true);
            var guard = builder.GetMethod("RequireAnnouncedPackages", BindingFlags.Static | BindingFlags.NonPublic);
            var row = asm.GetType("SailwindCoop.Net.ModRegistrationRecord", true);
            Assert(guard != null, "missing complete registration guard");
            object Record(uint id, uint flags)
            {
                object record = Activator.CreateInstance(row);
                row.GetField("ModId").SetValue(record, id);
                row.GetField("Flags").SetValue(record, flags);
                return record;
            }
            void Check(uint[] bound, bool allowed, params object[] outgoing)
            {
                var records = Array.CreateInstance(row, outgoing.Length);
                for (int i = 0; i < outgoing.Length; i++) records.SetValue(outgoing[i], i);
                bool accepted = true;
                try { guard.Invoke(null, new object[] { records, bound }); }
                catch (TargetInvocationException e) when (e.InnerException is System.IO.InvalidDataException) { accepted = false; }
                Assert(accepted == allowed, "unbound or missing advertised World Content package accepted, or ordinary registration rejected");
            }
            Check(new uint[0], true, Record(1, 0));
            Check(new uint[0], false, Record(2, 0x80));
            Check(new uint[] { 2 }, true, Record(1, 0), Record(2, 0x80));
            Check(new uint[] { 2 }, false, Record(2, 0x80), Record(3, 0x80));
            Check(new uint[] { 2 }, false, Record(2, 0));
            Check(new uint[] { 2 }, false, Record(2, 0x80), Record(2, 0x80));
            Check(new uint[] { 2, 2 }, false, Record(2, 0x80));
        }));
        Test("Host this game catalog: native save retains ordinary and lower mod prefabs only if exact bindings exist", () => WithRuntimeAssembly(asm =>
        {
            var guard = asm.GetType("SailwindCoop.ModApi.HostThisGameContentCatalog", true)
                .GetMethod("RequireNativePrefabBindings", BindingFlags.Static | BindingFlags.NonPublic);
            Assert(guard != null, "missing retained-native-row preflight");
            var exact = new HashSet<int> { 59, 800, 802, 808, 820, 825, 830, 832, 24560, 24567, 24640 };
            Func<int, int?> Lookup = id => exact.Contains(id) ? (int?)id : null;
            void Check(int?[] rows, Func<int, int?> lookup, bool allowed)
            {
                bool accepted = true;
                try { guard.Invoke(null, new object[] { rows, lookup }); }
                catch (TargetInvocationException e) when (e.InnerException is System.IO.InvalidDataException) { accepted = false; }
                Assert(accepted == allowed, "missing/mismatched retained native item accepted, or supported lower mod ID rejected");
            }
            Check(exact.Select(id => (int?)id).ToArray(), Lookup, true);
            Check(new int?[] { 800, 999 }, Lookup, false);
            Check(new int?[] { 830 }, id => 831, false);
            Check(new int?[] { 59, null }, Lookup, false);
            // Native LoadGame does not skip any savedPrefabs row; GetItem(0) is
            // only a lookup sentinel, not a valid retained item to omit silently.
            Check(new int?[] { -1 }, id => id, false);
            Check(new int?[] { 0 }, id => id, false);
            Check(null, Lookup, false);
            Check(new int?[0], Lookup, true);
        }));
        Test("Host this game catalog: exact scoped rebind fills fresh title slots, preserves legacy lookup and rejects every conflict before writes", () => WithRuntimeAssembly(asm =>
        {
            var registry = asm.GetType("SailwindCoop.Sync.SharedPrefabRegistry", true);
            var planner = registry.GetMethod("PlanHostThisGameRebind", BindingFlags.Static | BindingFlags.NonPublic);
            Assert(planner != null, "missing scoped prefab rebind planner");
            int[] approved = { 830, 24640 };
            var touched = new HashSet<int>();
            Func<int, bool> Exact = id => { touched.Add(id); return true; };
            Func<int, bool> Alive = id => true;
            Func<int, bool> IsContent = id => id == 24640;
            Func<int, bool?> Empty = id => null;
            Func<int, bool?> Filled = id => true;
            int[][] Plan(Func<int, bool> registered, Func<int, bool> alive, Func<int, bool?> directory, Func<int, bool?> items) =>
                (int[][])planner.Invoke(null, new object[] { approved, registered, alive, directory, items, IsContent });
            var fresh = Plan(Exact, Alive, Empty, Empty);
            Assert(fresh[0].SequenceEqual(approved) && fresh[1].SequenceEqual(new[] { 24640 }) && touched.SetEquals(approved),
                "rebind must fill only approved missing directory entries and World Content lookup entries");
            var complete = Plan(Exact, Alive, Filled, Filled);
            Assert(complete[0].Length == 0 && complete[1].Length == 0, "already bound exact entries must not be overwritten");
            var legacy = Plan(Exact, Alive, Filled, id => id == 830 ? (bool?)null : true);
            Assert(legacy[0].Length == 0 && legacy[1].Length == 0, "directory-only ordinary binding needs no lookup mutation");
            void Refuse(Func<int, bool> registered, Func<int, bool> alive, Func<int, bool?> directory, Func<int, bool?> items)
            {
                try { Plan(registered, alive, directory, items); }
                catch (TargetInvocationException e) when (e.InnerException is System.IO.InvalidDataException) { return; }
                throw new Exception("destroyed/changed registration or conflicting native binding accepted");
            }
            Refuse(id => id != 24640, Alive, Empty, Empty);
            Refuse(Exact, id => id != 24640, Empty, Empty);
            Refuse(Exact, Alive, id => id == 830 ? (bool?)null : false, Empty);
            Refuse(Exact, Alive, Empty, id => id == 830 ? (bool?)null : false);
        }));
        Test("Host this game catalog: rebind checks registered templates, preflights a scoped plan, never invokes the global registry apply", () =>
        {
            using var asm = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var registry = asm.MainModule.GetType("SailwindCoop.Sync.SharedPrefabRegistry");
            var capture = registry.Methods.SingleOrDefault(m => m.Name == "CaptureHostThisGamePrefabApproval");
            var reapply = registry.Methods.SingleOrDefault(m => m.Name == "ReapplyHostThisGamePrefabApproval");
            Assert(capture != null && reapply != null, "missing exact registry approval/rebind");
            bool Calls(MethodDefinition method, string name) => method.Body.Instructions.Any(i => i.Operand is MethodReference call && call.Name == name);
            Assert(Calls(reapply, "PlanHostThisGameRebind") && !Calls(reapply, "ApplyCustomPrefabsToDirectory"),
                "fresh title restoration may not apply unrelated registrations");
            var src = asm.MainModule.GetType("SailwindCoop.ModApi.ModApiRuntime");
            var seal = src.Methods.Single(m => m.Name == "CaptureHostThisGamePrefabApproval");
            var restore = src.Methods.Single(m => m.Name == "ReapplyHostThisGamePrefabApproval");
            Assert(Calls(seal, "RequireHostThisGameNativePrefabs") && Calls(seal, "CaptureHostThisGamePrefabApproval") &&
                Calls(restore, "ReapplyHostThisGamePrefabApproval"), "T08 adapter must use exact validated native rows and scoped registry approval");
        });
        Test("Host this game catalog: capture uses bound declaration and exact registered prerequisites, all bytes use the common parser", () =>
        {
            using var asm = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var runtime = asm.MainModule.GetType("SailwindCoop.ModApi.ModApiRuntime");
            var capture = runtime.Methods.SingleOrDefault(m => m.Name == "CaptureHostThisGameCatalog");
            Assert(capture != null && capture.HasBody, "missing runtime catalog capture");
            var builder = asm.MainModule.GetType("SailwindCoop.ModApi.HostThisGameContentCatalog");
            Assert(builder != null, "missing detached exact starter-only authoring");
            bool Calls(MethodDefinition method, string name) => method.Body.Instructions.Any(i => i.Operand is MethodReference call && call.Name == name);
            var recheck = runtime.Methods.Single(m => m.Name == "RequireHostThisGameCatalogCurrent");
            Assert(new[] { capture, recheck }.All(m => Calls(m, "RequireBoundHostContentPackage") && Calls(m, "Build") &&
                Calls(m, "RequireAnnouncedPackages")) && Calls(capture, "BuildHandshakeRecords") &&
                Calls(recheck, "BuildRegistrationRecords") &&
                Calls(runtime.Methods.Single(m => m.Name == "BuildHandshakeRecords"), "BuildRegistrationRecords"),
                "consent and final start require the complete exact outbound snapshot and live bound declarations");
            Assert(Calls(builder.Methods.Single(m => m.Name == "Build"), "Parse"), "common WorldContentCatalog parser verifies exact generated bytes");
            var bind = runtime.Methods.Single(m => m.Name == "RequireBoundHostContentPackage");
            Assert(bind.Body.Instructions.Any(i => i.Operand is FieldReference field && field.Name == "directory") &&
                bind.Body.Instructions.Any(i => i.Operand is FieldReference field && field.Name == "shipItems"),
                "startup capture must prove currently bound native prefab/item against its supplied handshake snapshot");
            var native = runtime.Methods.Single(m => m.Name == "RequireHostThisGameNativePrefabs");
            var resolve = runtime.Methods.Single(m => m.Name == "ResolveHostThisGameNativePrefab");
            Assert(Calls(native, "RequireNativePrefabBindings") &&
                native.Body.Instructions.Any(i => i.Operand is FieldReference field && field.Name == "savedPrefabs") &&
                resolve.Body.Instructions.Any(i => i.Operand is FieldReference field && field.Name == "directory") &&
                resolve.Body.Instructions.Any(i => i.Operand is FieldReference field && field.Name == "shipItems") &&
                resolve.Body.Instructions.Any(i => i.Operand is FieldReference field && field.Name == "prefabIndex") &&
                Calls(resolve, "GetComponent"), "native preflight must inspect saved rows and exact native prefab/ShipItem binding");
        });
    }

    private sealed class HostContentCatalogFixture
    {
        private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        private readonly Type _package, _product;
        private readonly MethodInfo _build, _crc, _parse;
        internal HostContentCatalogFixture(Assembly assembly)
        {
            var builder = assembly.GetType("SailwindCoop.ModApi.HostThisGameContentCatalog", true);
            _package = builder.GetNestedType("Package", Any);
            _product = builder.GetNestedType("Product", Any);
            _build = builder.GetMethod("Build", Any);
            _crc = assembly.GetType("SailwindCoop.Net.ModConsumable", true).GetMethod("WorldContentFingerprint", Any);
            _parse = assembly.GetType("SailwindCoop.WorldServer.SimpleJson", true).GetMethod("ParseObject", Any);
        }
        internal Dictionary<string, object> Parse(byte[] bytes) =>
            (Dictionary<string, object>)_parse.Invoke(null, new object[] { Encoding.UTF8.GetString(bytes) });
        private uint Crc(IEnumerable<string> rows) => (uint)_crc.Invoke(null, new object[] { rows });
        private static object New(Type type, params object[] args) => Activator.CreateInstance(type, Any, null, args, null);
        internal object Package(string guid, string version, ushort schema, Tuple<string, int, int, int>[] rows,
            uint? config = null, uint? prefab = null)
        {
            var products = Array.CreateInstance(_product, rows.Length);
            for (int i = 0; i < rows.Length; i++) products.SetValue(New(_product, rows[i].Item1, rows[i].Item2, rows[i].Item3, rows[i].Item4), i);
            return New(_package, guid, version, schema, config ?? Crc(rows.Select(r => "starter-belt:" + r.Item1)),
                prefab ?? Crc(rows.Select(r => string.Format(CultureInfo.InvariantCulture, "{0}:{1}:{2}:{3}", r.Item1, r.Item2, r.Item3, r.Item4))), products);
        }
        internal byte[] Build(params object[] packages)
        {
            var input = Array.CreateInstance(_package, packages.Length);
            for (int i = 0; i < packages.Length; i++) input.SetValue(packages[i], i);
            return (byte[])_build.Invoke(null, new object[] { input });
        }
        internal void Refuses(params object[] packages)
        {
            try { Build(packages); }
            catch (TargetInvocationException e) when (e.InnerException is System.IO.InvalidDataException) { return; }
            throw new Exception("invalid catalog declaration accepted");
        }
    }
}
