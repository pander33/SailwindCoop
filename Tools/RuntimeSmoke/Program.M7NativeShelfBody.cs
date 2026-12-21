using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Security.Cryptography;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static partial class Program
{
    private static void VerifyM7NativeShelfMetadata()
    {
        const BindingFlags Hidden = BindingFlags.NonPublic;
        using var native = AssemblyDefinition.ReadAssembly(GameAssemblyPath());
        var nativeSpawner = native.MainModule.GetType("ShopItemSpawner");
        var nativeItem = native.MainModule.GetType("ShipItem");
        Assert(nativeSpawner.Fields.Single(f => f.Name == "item").FieldType.Name == "ShipItem" &&
            nativeSpawner.Fields.Single(f => f.Name == "itemPrefab").FieldType.Name == "GameObject" &&
            nativeItem.Fields.Single(f => f.Name == "shopArea").FieldType.Name == "ShopArea" &&
            native.MainModule.GetType("ShipItemCompass").BaseType.Name == "ShipItem",
            "the existing exact live member interfaces actually exist in the 1.0.5 native assembly");

        string hash;
        using (var source = File.OpenRead(GameAssemblyPath()))
        using (var sha = SHA256.Create())
            hash = BitConverter.ToString(sha.ComputeHash(source)).Replace("-", "").ToLowerInvariant();

        WithRuntimeAssembly(plug =>
        {
            var profile = plug.GetType("SailwindCoop.Net.SailwindBuildProfile", true);
            var find = profile.GetMethod("FindClient", Hidden | BindingFlags.Static);
            var loaded = find.Invoke(null, new object[] { "1.0.5", hash });
            var contract = plug.GetType("SailwindCoop.Runtime.M7NativeShelfBodyContract", true);
            var supported = contract.GetMethod("MatchesAuditedProfile", Hidden | BindingFlags.Static);
            Assert(loaded != null && (Guid)profile.GetField("ModuleId", Hidden | BindingFlags.Instance).GetValue(loaded) == native.MainModule.Mvid &&
                (bool)supported.Invoke(null, new[] { loaded }) && !(bool)supported.Invoke(null, new object[] { null }),
                "the standalone test recognizes actual audited module/hash metadata, never a label alone");
            var oldHash = profile.GetField("Assembly104", Hidden | BindingFlags.Static).GetRawConstantValue();
            Assert(!(bool)supported.Invoke(null, new[] { find.Invoke(null, new[] { "1.0.4", oldHash }) }) &&
                find.Invoke(null, new object[] { "1.0.5", oldHash }) == null,
                "older otherwise valid and mislabeled native profiles do not certify this survey");

            var sites = plug.GetType("SailwindCoop.WorldServer.VanillaShelfSites", true);
            var get = sites.GetMethod("TryGet", Hidden | BindingFlags.Static);
            var vector = get.GetParameters()[2].ParameterType.GetElementType();
            object[] source = { (ushort)355, -1, Activator.CreateInstance(vector) };
            Assert((bool)get.Invoke(null, source) && (int)source[1] == 80, "real compiled Neverdin anchor/prefab");
            object exact = source[2];
            float Field(string axis) => (float)vector.GetField(axis).GetValue(exact);
            var moved = Activator.CreateInstance(vector, Field("x") + .2f, Field("y"), Field("z"));
            var invalid = Activator.CreateInstance(vector, float.NaN, Field("y"), Field("z"));
            var validate = contract.GetMethod("MatchesSurveyedBody", Hidden | BindingFlags.Static);
            bool Matches(ushort site, int prefab, int spawnPrefab, int scene, string name, int region, int currency, object item, object spawner) =>
                (bool)validate.Invoke(null, new[] { (object)site, prefab, spawnPrefab, scene, name, region, currency, item, spawner });
            const string neverdin = "island 3 A Neverdin";
            Assert(Matches(355, 80, 80, 3, neverdin, 24, 0, exact, exact) &&
                !Matches(0, 80, 80, 3, neverdin, 24, 0, exact, exact) &&
                !Matches(355, 82, 80, 3, neverdin, 24, 0, exact, exact) &&
                !Matches(355, 80, 82, 3, neverdin, 24, 0, exact, exact) &&
                !Matches(355, 80, 80, 15, neverdin, 24, 0, exact, exact) &&
                !Matches(355, 80, 80, 3, null, 24, 0, exact, exact) &&
                !Matches(355, 80, 80, 3, neverdin, 3, 0, exact, exact) &&
                !Matches(355, 80, 80, 3, neverdin, 24, 2, exact, exact) &&
                !Matches(355, 80, 80, 3, neverdin, 24, 0, moved, moved) &&
                !Matches(355, 80, 80, 3, neverdin, 24, 0, exact, moved) &&
                !Matches(355, 80, 80, 3, neverdin, 24, 0, invalid, exact),
                "only exact audited metadata; stale position, source prefab, region and scene all fail");
        });
    }

    private static void VerifyM7NativeShelfObservationFence()
    {
        const BindingFlags Hidden = BindingFlags.NonPublic;
        WithRuntimeAssembly(plug =>
        {
            var joinType = plug.GetType("SailwindCoop.Net.ScopedJoinKey", true);
            var scopeType = plug.GetType("SailwindCoop.Runtime.M7NativeShelfBodyContract+Scope", true);
            var joinCtor = joinType.GetConstructors(Hidden | BindingFlags.Instance).Single();
            var scopeCtor = scopeType.GetConstructors(Hidden | BindingFlags.Instance).Single();
            var same = scopeType.GetMethod("StillCurrent", Hidden | BindingFlags.Instance);
            Guid run = Guid.NewGuid();
            object Join(Guid id, uint sub = 10) => joinCtor.Invoke(new object[] { id, 11u, sub, 1UL, 100L, 3UL, 1u });
            object Make(object join, long ticket = 20, uint actor = 2, uint bubble = 3, uint epoch = 4) =>
                scopeCtor.Invoke(new[] { join, (object)ticket, actor, bubble, epoch });
            var snapshot = Make(Join(run));
            bool Still(object current) => (bool)same.Invoke(snapshot, new[] { current });
            Assert(Still(Make(Join(run))) && !Still(Make(Join(Guid.NewGuid()))) && !Still(Make(Join(run, 12))) &&
                !Still(Make(Join(run), ticket: 21)) && !Still(Make(Join(run), actor: 3)) &&
                !Still(Make(Join(run), bubble: 5)) && !Still(Make(Join(run), epoch: 5)) &&
                !Still(Activator.CreateInstance(scopeType)),
                "a scope change, reconnect, or discarded join invalidates a local observation");

            var profile = plug.GetType("SailwindCoop.Runtime.NativeSailwindBuild", true);
            Assert(profile.GetProperty("ObservedExactProfile", Hidden | BindingFlags.Static).GetValue(null) == null,
                "reading genuine survey metadata cannot initialize or impersonate the live-module producer");
            var client = plug.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
            var disconnected = FormatterServices.GetUninitializedObject(client);
            Assert(client.GetMethod("InspectM7NativeShelfBody", Hidden | BindingFlags.Instance)
                    .Invoke(disconnected, new object[] { null, null }).ToString() == "NoPublishedScope",
                "a standalone managed fixture has no Unity body or current admission and cannot observe one");
        });

        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var clientType = plugin.MainModule.Types.Single(x => x.Name == "DedicatedClientSession");
        MethodDefinition Find(string name) => clientType.Methods.Single(x => x.Name == name);
        bool Calls(MethodDefinition m, string name) =>
            m.Body.Instructions.Any(i => i.Operand is MethodReference r && r.Name == name);
        var guard = Find("InspectM7NativeShelfBody");
        var publishedScope = Find("CurrentM7NativeShelfScope");
        var probe = Find("InspectM7CurrentNativeShelfBody");
        var legacy = Find("TryReadNativeShelfTerms");
        var body = Find("TryReadNativeShelfBody");
        var currentOwner = publishedScope.Body.Instructions.Single(i => i.Operand is MethodReference r && r.Name == "get_Dedicated");
        // Release Roslyn may lower ReferenceEquals(this, current) to a direct
        // object comparison. Accept either form, not a Unity equality operator.
        bool comparesCurrentOwner = Calls(publishedScope, "ReferenceEquals") ||
            currentOwner.Next?.OpCode.Code == Code.Ldarg_0 &&
            (currentOwner.Next?.Next?.OpCode.Code == Code.Bne_Un_S || currentOwner.Next?.Next?.OpCode.Code == Code.Bne_Un);
        Assert(Calls(legacy, "get_NativeShelfCheckoutLive") && Calls(legacy, "TryReadNativeShelfBody") &&
            Calls(legacy, "GetLocalPrice") && Calls(legacy, "ValidTerms") &&
            Calls(guard, "CurrentM7NativeShelfScope") && Calls(guard, "InspectM7CurrentNativeShelfBody") &&
            Calls(publishedScope, "get_HasPublishedWorldSession") && Calls(publishedScope, "get_Dedicated") &&
            comparesCurrentOwner && probe.Body.Instructions.Count(i => i.Operand is MethodReference r && r.Name == "get_Ready") == 2 &&
            (probe.ImplAttributes & Mono.Cecil.MethodImplAttributes.NoInlining) != 0 &&
            Calls(probe, "TryReadNativeShelfBody") && Calls(probe, "MatchesSurveyedBody") &&
            Calls(probe, "HasExactNativeShelfMembers") && Calls(probe, "StillCurrent") &&
            !Calls(probe, "GetLocalPrice") && !Calls(body, "GetLocalPrice"),
            "old quote retains its guard and native price; only the physical read is shared");
        var methods = plugin.MainModule.Types.SelectMany(t => t.Methods).Where(x => x.HasBody).ToArray();
        Assert(!methods.Any(x => Calls(x, guard.Name)) &&
            methods.Where(x => Calls(x, probe.Name)).SequenceEqual(new[] { guard }) &&
            !probe.Body.Instructions.Concat(body.Body.Instructions).Any(i =>
                i.OpCode.Code == Code.Stfld || i.OpCode.Code == Code.Stsfld ||
                i.Operand is MethodReference call && new[] { "SendMarketEnvelope", "TryToSellItem", "SellItem",
                    "WriteNew", "WriteCheckpoint", "Instantiate", "Destroy" }.Contains(call.Name)),
            "no plugin ingress or native mutation follows an observational result");
    }
}
