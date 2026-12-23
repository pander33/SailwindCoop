using System;
using System.IO;
using System.Linq;
using Mono.Cecil;
using SailwindCoop.Net;
using SailwindCoop.Runtime;

internal static class Program
{
    private static void Check(bool ok,string reason) { if (!ok) throw new InvalidDataException(reason); }
    private static int Main(string[] args)
    {
        if(args.Length == 0) { Console.Error.WriteLine("Pass one or more local Sailwind_Data paths."); return 2; }
        try
        {
            foreach(var dir in args)
            {
                string dll = Path.Combine(dir,"Managed","Assembly-CSharp.dll");
                using(var module = ModuleDefinition.ReadModule(dll))
                {
                    foreach (var spec in new[] { NativeGameplayShape.Meals,NativeGameplayShape.Water,NativeGameplayShape.Charts,NativeGameplayShape.Caulk,NativeGameplayShape.Freight })
                        Console.WriteLine(spec+" => "+NativeGameplayShape.Digest(module,spec));
                    var latest = SailwindBuildProfile.FindCatalog("1.0.6", "27613042", SailwindBuildProfile.Assembly106);
                    bool is106 = module.Mvid == latest.ModuleId;
                    string label = is106 ? "1.0.6" : "1.0.x";
                    using (var s = File.OpenRead(dll))
                        Check(NativeGameplayShape.Verify(s,module.Mvid,label,out var layout) == SailwindBuildProfile.SharedNative &&
                            layout != NativeMooringLayout.Unsupported, "Qualified methods/fields differ.");
                    if (is106)
                    {
                        string Hash(string path)
                        {
                            using (var input = File.OpenRead(path))
                            using (var sha = System.Security.Cryptography.SHA256.Create())
                                return BitConverter.ToString(sha.ComputeHash(input)).Replace("-", "").ToLowerInvariant();
                        }
                        Check(Hash(dll) == latest.AssemblySha256 && Hash(Path.Combine(dir,"level24")) == latest.MissionSceneDigest &&
                            Hash(Path.Combine(dir,"globalgamemanagers.assets")) == latest.MissionMetadataDigest, "Wrong 1.0.6 binaries or scene.");
                        var registerRopes = module.GetType("MooringSet").Methods.Single(m => m.Name == "Awake").Body.Instructions;
                        int store = registerRopes.ToList().FindIndex(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Stfld &&
                            i.Operand.ToString() == "System.Int32 SaveableObject::sceneIndex");
                        Check(store >= 5 && registerRopes[store - 5].Operand.ToString() == "System.Int32 SaveableObject::sceneIndex" &&
                            registerRopes[store - 4].OpCode.Code == Mono.Cecil.Cil.Code.Ldloc_0 &&
                            registerRopes[store - 3].OpCode.Code == Mono.Cecil.Cil.Code.Add &&
                            registerRopes[store - 2].OpCode.Code == Mono.Cecil.Cil.Code.Ldc_I4_1 &&
                            registerRopes[store - 1].OpCode.Code == Mono.Cecil.Cil.Code.Add,
                            "Fleet import requires MooringSet.Awake assigning verified parent+1+slot.");
                        Check(NativeGameplayShape.MooringLayout(module,label) == NativeMooringLayout.SavedLength,
                            "1.0.6 must restore the saved length after MoorTo.");
                        var load = module.GetType("SaveableObject").Methods.Single(m => m.Name == "Load").Body.Instructions;
                        var call = load.Single(i => i.Operand is MethodReference m && m.Name == "LoadLength");
                        var originalCall = call.Operand;
                        call.Operand = load.Single(i => i.Operand is MethodReference m && m.Name == "ForceMoorToClosest").Operand;
                        Check(NativeGameplayShape.MooringLayout(module,label) == NativeMooringLayout.Unsupported,
                            "Changing the length restore to a different dock operation must fail closed.");
                        call.Operand = originalCall;
                        Console.WriteLine("PASS 1.0.6 assembly, freight scene, dock registration and rope length restore. Changed layout refused.");
                    }
                    using (var s = File.OpenRead(dll))
                        Check(NativeGameplayShape.Verify(s,Guid.NewGuid(),label,out var mismatch) == SailwindBuildCapability.None && mismatch == NativeMooringLayout.Unsupported, "Disk module did not match loaded module.");
                    // Version/MVID and unrelated native code are outside the feature signatures.
                    module.Mvid = Guid.NewGuid();
                    module.GetType("PlayerEmbarkRadius").Name += "_hotfix";
                    Check(NativeGameplayShape.Digest(module, NativeGameplayShape.Meals) == NativeGameplayShape.MealsId, "Unrelated hotfix denied.");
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
                    foreach (var target in new[]{new[]{"HullDamageButton","OnItemClick"},new[]{"ShipItemOakum","OnAltActivate"}})
                    {
                        var minimum=module.GetType(target[0]).Methods.Single(m => m.Name==target[1])
                            .Body.Instructions.Single(i => i.OpCode.Code==Mono.Cecil.Cil.Code.Ldc_R4 && (float)i.Operand==0.01f);
                        minimum.Operand=0.25f;
                        Check(NativeGameplayShape.Digest(module, NativeGameplayShape.Caulk) != NativeGameplayShape.CaulkId,
                            "A changed resource spend threshold cannot qualify: "+target[0]);
                        minimum.Operand=0.01f;
                    }
                    Check(NativeGameplayShape.Digest(module, NativeGameplayShape.Caulk) == NativeGameplayShape.CaulkId,
                        "Unrelated hotfixes or UI changes cannot disable caulking.");
                    var food = module.GetType("ShipItemFood");
                    food.Fields.Single(f => f.Name == "rawEnergyMult").Name = "unreviewedMultiplier";
                    Check(NativeGameplayShape.Digest(module, NativeGameplayShape.Meals) != NativeGameplayShape.MealsId, "Changed food ABI accepted.");
                    Check(NativeGameplayShape.Digest(module, NativeGameplayShape.Charts) == NativeGameplayShape.ChartsId, "Food change disabled charts.");
                }
                Check(NativeGameplayAssets.Verify(dir) == NativeGameplayAssets.Domains, "Native prefab data differs.");
                string manifest;
                using(var stream=typeof(Program).Assembly.GetManifestResourceStream("SailwindCoop.Runtime.NativeGameplayAssets.v1"))
                using(var read=new StreamReader(stream)) manifest=read.ReadToEnd();
                var row=manifest.Split('\n').First(l=>l.StartsWith("Water|directory|", StringComparison.Ordinal));
                using (var wrong=new StringReader(manifest.Replace(row, row.Substring(0,row.LastIndexOf('|')+1)+new string('0',64))))
                    Check(NativeGameplayAssets.Verify(dir,wrong) == (NativeGameplayAssets.Domains & ~SailwindBuildCapability.NativeWater),
                        "Mismatched water data must fail only water qualification.");
                var caulkRows=manifest.Split(new[]{'\r','\n'},StringSplitOptions.RemoveEmptyEntries)
                    .Where(l=>l.StartsWith("Caulk|",StringComparison.Ordinal)).ToArray();
                Check(caulkRows.Length==3,"Missing caulk directory, root or MonoScript evidence.");
                using(var hash=System.Security.Cryptography.SHA256.Create())
                {
                    var bytes=System.Text.Encoding.UTF8.GetBytes("sailwind.native-caulk.v1\n" + NativeGameplayShape.CaulkId + "\n" +
                        string.Join("\n",caulkRows) + "\n");
                    Check(string.Equals(BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-",""),
                        NativeCaulkCatalog.ContractDigest,StringComparison.OrdinalIgnoreCase),"Wrong wire identity for the verified caulk facts.");
                }
                foreach (var cr in caulkRows)
                    using (var wrong=new StringReader(manifest.Replace(cr,cr.Substring(0,cr.LastIndexOf('|')+1)+new string('0',64))))
                        Check(NativeGameplayAssets.Verify(dir,wrong) == (NativeGameplayAssets.Domains & ~SailwindBuildCapability.NativeCaulk),
                            "Changed oakum directory, item or script evidence must deny only caulking: "+cr);
                Console.WriteLine("PASS native field, method & prefab evidence, caulking, changed ABI/data isolation, and matched loaded/disk module: "+dir);
            }
            Check(SailwindBuildProfile.AcceptsNative("1.0.57",NativeDomainContract.Meals,SailwindBuildCapability.NativeConsumptionV1) &&
                SailwindBuildProfile.AcceptsNative("v1.0.57-hotfix2",NativeDomainContract.Meals,SailwindBuildCapability.NativeConsumptionV1) &&
                !SailwindBuildProfile.AcceptsNative("1.0.57-hotfix2",NativeDomainContract.None,SailwindBuildCapability.NativeConsumptionV1) &&
                !SailwindBuildProfile.AcceptsNative("1.0.57/bad",NativeDomainContract.All,SailwindBuildCapability.NativeConsumptionV1) &&
                !SailwindBuildProfile.AcceptsNative("1.0.57",NativeDomainContract.None,SailwindBuildCapability.NativeConsumptionV1) &&
                !SailwindBuildProfile.AcceptsNative("1.1.0",NativeDomainContract.All,SailwindBuildCapability.NativeConsumptionV1) &&
                !SailwindBuildProfile.AcceptsNative("1.0.4",NativeDomainContract.Water,SailwindBuildCapability.NativeConsumptionV1),
                "Client version text must not grant an unqualified contract.");
            Console.WriteLine("PASS compatible hotfix with proof; changed family, missing proof and unsupported features refused.");
            return 0;
        }
        catch(Exception e) { Console.Error.WriteLine(e); return 1; }
    }
}
