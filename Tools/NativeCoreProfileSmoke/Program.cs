using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mono.Cecil;
using SailwindCoop.Net;
using SailwindCoop.Runtime;

internal static class Program
{
    private static void Check(bool ok, string reason) { if (!ok) throw new InvalidDataException(reason); }

    private static int Main(string[] args)
    {
        if (args.Length == 0) { Console.Error.WriteLine("Pass one or more local Sailwind_Data paths."); return 2; }
        try
        {
            foreach (var dir in args)
            {
                string dll = Path.Combine(dir, "Managed", "Assembly-CSharp.dll");
                using (var module = ModuleDefinition.ReadModule(dll))
                {
                    foreach (var spec in new[] { NativeGameplayShape.Meals, NativeGameplayShape.Water, NativeGameplayShape.Charts,
                        NativeGameplayShape.Caulk, NativeGameplayShape.Freight, NativeGameplayShape.SoloCopy })
                        Console.WriteLine(spec + " => " + NativeGameplayShape.Digest(module, spec));
                    var v106 = SailwindBuildProfile.FindCatalog("1.0.6", "27613042", SailwindBuildProfile.Assembly106);
                    var v107 = SailwindBuildProfile.FindCatalog("1.0.7", "27660374", SailwindBuildProfile.Assembly107);
                    var exact = module.Mvid == v107.ModuleId ? v107 : module.Mvid == v106.ModuleId ? v106 : null;
                    using (var s = File.OpenRead(dll))
                        Check(NativeGameplayShape.Verify(s, module.Mvid, out var layout, out bool soloCopyCode) == SailwindBuildProfile.SharedNative &&
                            layout == NativeMooringLayout.SavedLength && soloCopyCode,
                            "Qualified methods/fields or SoloCopy IL differ.");
                    if (exact != null)
                    {
                        string Hash(string path)
                        {
                            using (var input = File.OpenRead(path))
                            using (var sha = System.Security.Cryptography.SHA256.Create())
                                return BitConverter.ToString(sha.ComputeHash(input)).Replace("-", "").ToLowerInvariant();
                        }
                        Check(Hash(dll) == exact.AssemblySha256 && Hash(Path.Combine(dir, "level24")) == exact.MissionSceneDigest &&
                            Hash(Path.Combine(dir, "globalgamemanagers.assets")) == exact.MissionMetadataDigest,
                            "Wrong " + exact.GameVersion + " binaries or scene.");
                        var registerRopes = module.GetType("MooringSet").Methods.Single(m => m.Name == "Awake").Body.Instructions;
                        int store = registerRopes.ToList().FindIndex(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Stfld &&
                            i.Operand.ToString() == "System.Int32 SaveableObject::sceneIndex");
                        Check(store >= 5 && registerRopes[store - 5].Operand.ToString() == "System.Int32 SaveableObject::sceneIndex" &&
                            registerRopes[store - 4].OpCode.Code == Mono.Cecil.Cil.Code.Ldloc_0 &&
                            registerRopes[store - 3].OpCode.Code == Mono.Cecil.Cil.Code.Add &&
                            registerRopes[store - 2].OpCode.Code == Mono.Cecil.Cil.Code.Ldc_I4_1 &&
                            registerRopes[store - 1].OpCode.Code == Mono.Cecil.Cil.Code.Add,
                            "Fleet import requires MooringSet.Awake assigning verified parent+1+slot.");
                        Check(NativeGameplayShape.MooringLayout(module) == NativeMooringLayout.SavedLength,
                            exact.GameVersion + " must restore the saved length after MoorTo.");
                        var load = module.GetType("SaveableObject").Methods.Single(m => m.Name == "Load").Body.Instructions;
                        var call = load.Single(i => i.Operand is MethodReference m && m.Name == "LoadLength");
                        var originalCall = call.Operand;
                        call.Operand = load.Single(i => i.Operand is MethodReference m && m.Name == "ForceMoorToClosest").Operand;
                        Check(NativeGameplayShape.MooringLayout(module) == NativeMooringLayout.Unsupported,
                            "Changing the length restore to a different dock operation must fail closed.");
                        Check(NativeGameplayShape.Digest(module, NativeGameplayShape.SoloCopy) != NativeGameplayShape.SoloCopyId,
                            "Changing SaveableObject.Load must also fail SoloCopy contract.");
                        call.Operand = originalCall;
                        Console.WriteLine("PASS " + exact.GameVersion + " assembly, freight/solo scene, dock registration and rope length restore. Changed layout refused.");
                    }
                    using (var s = File.OpenRead(dll))
                        Check(NativeGameplayShape.Verify(s, Guid.NewGuid(), out var mismatch, out bool badSolo) == SailwindBuildCapability.None &&
                            mismatch == NativeMooringLayout.Unsupported && !badSolo, "Disk module did not match loaded module.");
                    // Version/MVID and unrelated native code are outside the feature signatures.
                    module.Mvid = Guid.NewGuid();
                    module.GetType("PlayerEmbarkRadius").Name += "_hotfix";
                    Check(NativeGameplayShape.Digest(module, NativeGameplayShape.Meals) == NativeGameplayShape.MealsId &&
                        NativeGameplayShape.Digest(module, NativeGameplayShape.SoloCopy) == NativeGameplayShape.SoloCopyId,
                        "Unrelated hotfix denied.");
                    module.GetType("GoPointer").Fields.Add(new FieldDefinition("_hotfixDiagnosticCounter",
                        FieldAttributes.Private, module.TypeSystem.Int32));
                    Check(NativeGameplayShape.Digest(module, NativeGameplayShape.Meals) == NativeGameplayShape.MealsId,
                        "An unused, private, non-serialized diagnostic field is not a food contract.");
                    var description = module.GetType("ShipItemSoup").Methods.Single(m => m.Name == "UpdateLookText").Body.Instructions
                        .First(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Ldstr);
                    description.Operand = "localised pot description";
                    Check(NativeGameplayShape.Digest(module, NativeGameplayShape.Meals) == NativeGameplayShape.MealsId &&
                        NativeGameplayShape.Digest(module, NativeGameplayShape.Water) == NativeGameplayShape.WaterId,
                        "A cosmetic shop label cannot disable eating or pouring.");
                    var rate = module.GetType("PlayerTobacco").Methods.Single(m => m.Name == "Update").Body.Instructions
                        .First(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Ldc_R4 && (float)i.Operand == 10f);
                    rate.Operand = 11f;
                    Check(NativeGameplayShape.Digest(module, NativeGameplayShape.Meals) != NativeGameplayShape.MealsId,
                        "Changed native mushroom queue drain was silently approved.");
                    rate.Operand = 10f;
                    var hydration = module.GetType("Liquids").Methods.Single(m => m.Name == "GetLiquidHydration").Body.Instructions
                        .First(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Ldc_I4_S && Convert.ToInt32(i.Operand) == -10);
                    var original = hydration.Operand; hydration.Operand = (sbyte)-9;
                    Check(NativeGameplayShape.Digest(module, NativeGameplayShape.Meals) != NativeGameplayShape.MealsId,
                        "Changed native hydration effect was silently approved.");
                    hydration.Operand = original;
                    foreach (var target in new[] { new[] { "HullDamageButton", "OnItemClick" }, new[] { "ShipItemOakum", "OnAltActivate" } })
                    {
                        var minimum = module.GetType(target[0]).Methods.Single(m => m.Name == target[1])
                            .Body.Instructions.Single(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Ldc_R4 && (float)i.Operand == 0.01f);
                        minimum.Operand = 0.25f;
                        Check(NativeGameplayShape.Digest(module, NativeGameplayShape.Caulk) != NativeGameplayShape.CaulkId,
                            "A changed resource spend threshold cannot qualify: " + target[0]);
                        minimum.Operand = 0.01f;
                    }
                    Check(NativeGameplayShape.Digest(module, NativeGameplayShape.Caulk) == NativeGameplayShape.CaulkId,
                        "Unrelated hotfixes or UI changes cannot disable caulking.");
                    var saveContainer = module.GetType("SaveContainer");
                    saveContainer.Fields.Add(new FieldDefinition("_newSerializedField", FieldAttributes.Public, module.TypeSystem.Int32));
                    Check(NativeGameplayShape.Digest(module, NativeGameplayShape.SoloCopy) != NativeGameplayShape.SoloCopyId,
                        "Adding a serialized field to SaveContainer must fail SoloCopy qualification.");
                    saveContainer.Fields.RemoveAt(saveContainer.Fields.Count - 1);
                    var food = module.GetType("ShipItemFood");
                    food.Fields.Single(f => f.Name == "rawEnergyMult").Name = "unreviewedMultiplier";
                    Check(NativeGameplayShape.Digest(module, NativeGameplayShape.Meals) != NativeGameplayShape.MealsId, "Changed food ABI accepted.");
                    Check(NativeGameplayShape.Digest(module, NativeGameplayShape.Charts) == NativeGameplayShape.ChartsId, "Food change disabled charts.");
                }

                var scripts = MonoScriptTable.Load(dir);
                Check(scripts.IsAmbiguous(new MonoScriptKey("Assembly-CSharp.dll", "", "StartMenu")),
                    "Known stock duplicate StartMenu must be tracked as ambiguous without breaking other scripts.");
                Check(NativeGameplayAssets.Verify(dir, scripts) == NativeGameplayAssets.Domains, "Native prefab data differs.");

                // Marking ShipItemOakum ambiguous must fail ONLY NativeCaulk, leaving Meals/Water/Charts verified.
                VerifyAmbiguousScriptIsolation(dir, scripts);

                // Semantic freight and SoloCopy scene verification on level24 (zero whole-file SHA-256).
                var scene = NativeFreightScene.Analyze(dir, scripts);
                Check(scene.FreightVerified && scene.SoloCopyVerified,
                    "Semantic level24 freight/SoloCopy scene contract mismatch: freight=" + scene.FreightDigest + ", solo=" + scene.SoloCopyDigest);
                VerifyLevel24MutationFailsClosed(dir, scripts);

                string manifest;
                using (var stream = typeof(Program).Assembly.GetManifestResourceStream("SailwindCoop.Runtime.NativeGameplayAssets.v1"))
                using (var read = new StreamReader(stream)) manifest = read.ReadToEnd();
                var row = manifest.Split('\n').First(l => l.StartsWith("Water|directory|", StringComparison.Ordinal));
                using (var wrong = new StringReader(manifest.Replace(row, row.Substring(0, row.LastIndexOf('|') + 1) + new string('0', 64))))
                    Check(NativeGameplayAssets.Verify(dir, wrong, scripts) == (NativeGameplayAssets.Domains & ~SailwindBuildCapability.NativeWater),
                        "Mismatched water data must fail only water qualification.");
                var caulkRows = manifest.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .Where(l => l.StartsWith("Caulk|", StringComparison.Ordinal)).ToArray();
                Check(caulkRows.Length == 3, "Missing caulk directory, root or MonoScript evidence.");
                using (var hash = System.Security.Cryptography.SHA256.Create())
                {
                    var bytes = Encoding.UTF8.GetBytes("sailwind.native-caulk.v1\n" + NativeGameplayShape.CaulkId + "\n" +
                        string.Join("\n", caulkRows) + "\n");
                    Check(string.Equals(BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", ""),
                        NativeCaulkCatalog.ContractDigest, StringComparison.OrdinalIgnoreCase), "Wrong wire identity for the verified caulk facts.");
                }
                foreach (var cr in caulkRows)
                    using (var wrong = new StringReader(manifest.Replace(cr, cr.Substring(0, cr.LastIndexOf('|') + 1) + new string('0', 64))))
                        Check(NativeGameplayAssets.Verify(dir, wrong, scripts) == (NativeGameplayAssets.Domains & ~SailwindBuildCapability.NativeCaulk),
                            "Changed oakum directory, item or script evidence must deny only caulking: " + cr);
                Console.WriteLine("PASS native field, method, name-resolved prefab, semantic freight/SoloCopy scene, caulking, and isolation checks: " + dir);
            }
            Check(SailwindBuildProfile.AcceptsNative("1.0.57", NativeDomainContract.Meals, SailwindBuildCapability.NativeConsumptionV1) &&
                SailwindBuildProfile.AcceptsNative("v1.0.57-hotfix2", NativeDomainContract.Meals, SailwindBuildCapability.NativeConsumptionV1) &&
                !SailwindBuildProfile.AcceptsNative("1.0.57-hotfix2", NativeDomainContract.None, SailwindBuildCapability.NativeConsumptionV1) &&
                !SailwindBuildProfile.AcceptsNative("1.0.57/bad", NativeDomainContract.All, SailwindBuildCapability.NativeConsumptionV1) &&
                !SailwindBuildProfile.AcceptsNative("1.0.57", NativeDomainContract.None, SailwindBuildCapability.NativeConsumptionV1) &&
                !SailwindBuildProfile.AcceptsNative("1.1.0", NativeDomainContract.All, SailwindBuildCapability.NativeConsumptionV1) &&
                !SailwindBuildProfile.AcceptsNative("1.0.4", NativeDomainContract.Water, SailwindBuildCapability.NativeConsumptionV1),
                "Client version text must not grant an unqualified contract.");
            Console.WriteLine("PASS compatible hotfix with proof; changed family, missing proof and unsupported features refused.");
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
    }

    private static void VerifyAmbiguousScriptIsolation(string dir, MonoScriptTable scripts)
    {
        var copy = MonoScriptTable.Load(dir);
        var ambiguous = (HashSet<MonoScriptKey>)typeof(MonoScriptTable)
            .GetField("_ambiguous", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).GetValue(copy);
        var oakum = new MonoScriptKey("Assembly-CSharp.dll", "", "ShipItemOakum");
        ambiguous.Add(oakum);
        Check(!copy.TryResolve(oakum, out _), "Ambiguous script key must fail closed.");
        Check(NativeGameplayAssets.Verify(dir, copy) == (NativeGameplayAssets.Domains & ~SailwindBuildCapability.NativeCaulk),
            "Ambiguous ShipItemOakum MonoScript must deny only NativeCaulk.");
    }

    private static void VerifyLevel24MutationFailsClosed(string dir, MonoScriptTable scripts)
    {
        var originalBytes = File.ReadAllBytes(Path.Combine(dir, "level24"));
        Check(scripts.TryResolve("Assembly-CSharp.dll", "", "Port", out long portScriptId), "Missing Port MonoScript.");
        Check(scripts.TryResolve("Assembly-CSharp.dll", "", "MooringSet", out long mooringSetScriptId), "Missing MooringSet MonoScript.");
        long portStart = -1, setStart = -1;
        int portSize = 0, setSize = 0;
        using (var mem = new MemoryStream(originalBytes, false))
        {
            var index = UnitySerializedFile.OpenByClasses(mem, new HashSet<int> { UnitySerializedFile.ClassMonoBehaviour });
            int ggmFileId = index.FindExternalFileId("globalgamemanagers.assets");
            var header = new byte[28];
            foreach (var obj in index.Objects.Values)
            {
                if (!UnitySerializedFile.TryReadPrefix(mem, obj, header, 28)) continue;
                if (BitConverter.ToInt32(header, 16) != ggmFileId) continue;
                long spid = BitConverter.ToInt64(header, 20);
                if (portStart < 0 && spid == portScriptId) { portStart = obj.Start; portSize = obj.Size; }
                else if (setStart < 0 && spid == mooringSetScriptId) { setStart = obj.Start; setSize = obj.Size; }
                if (portStart > 0 && setStart > 0) break;
            }
        }
        Check(portStart > 0 && portSize >= 48 && setStart > 0 && setSize >= 48,
            "Expected Port and MooringSet MonoBehaviours in level24.");

        // 1. Mutating Port.portIndex must invalidate BOTH Freight and SoloCopy.
        var portBytes = (byte[])originalBytes.Clone();
        portBytes[(int)portStart + 32] ^= 0xFF;
        using (var mem = new MemoryStream(portBytes, false))
        {
            var mutated = NativeFreightScene.Analyze(mem, scripts);
            Check(!mutated.FreightVerified && !mutated.SoloCopyVerified,
                "Mutating a Port in level24 must invalidate both Freight and SoloCopy scene verification.");
        }

        // 2. Mutating a MooringSet's Enabled flag must invalidate ONLY SoloCopy while keeping Freight intact.
        var setBytes = (byte[])originalBytes.Clone();
        setBytes[(int)setStart + 12] ^= 0x01;
        using (var mem = new MemoryStream(setBytes, false))
        {
            var mutated = NativeFreightScene.Analyze(mem, scripts);
            Check(mutated.FreightVerified && !mutated.SoloCopyVerified,
                "Mutating a MooringSet in level24 must fail SoloCopy while leaving Freight verified.");
        }
    }
}
