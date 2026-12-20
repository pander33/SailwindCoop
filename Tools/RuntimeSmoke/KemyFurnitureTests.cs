using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Mono.Cecil;
using Mono.Cecil.Cil;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void RunKemyFurnitureSmoke(string candidatePath, string stablePath, string kemyPath)
    {
        Test("Kemy 1.8 published withdrawal restores native scale and shelf cells are derived", () =>
        {
            using var kemy = ReadPublishedKemy(kemyPath);
            var withdraw = FindKemyMethod(kemy, "KemyFurniture.Patches.CrateInventoryWithdrawItemScalePatch", "Postfix");
            Assert(withdraw.Parameters.Select(p => p.ParameterType.Name).SequenceEqual(new[] { "CrateInventory", "ShipItem" }),
                "published Kemy hook does not match native withdrawal");
            var restores = KemyCalls(withdraw).ToArray();
            Assert(restores.Any(m => m.FullName.Contains("ICustomFurnitureLogic")) &&
                restores.Any(m => m.Name == "get_one") && restores.Count(m => m.Name == "set_localScale") == 1 &&
                restores.Any(m => m.DeclaringType.Name == "Collider" && m.Name == "set_enabled"),
                "native Kemy scale/collider restoration was not observed");
            var visibility = FindKemyMethod(kemy, "KemyFurniture.Items.ScrollShelf.ScrollShelfLogic", "UpdateScrollVisibilities");
            Assert(visibility.Body.Instructions.Any(i => i.Operand is FieldReference f && f.FullName.Contains("CrateInventory::containedItems")) &&
                KemyCalls(visibility).Any(m => m.Name == "SetActive"), "scroll shelf no longer derives its visual fill from native contents");
        });
        Test("Kemy 1.8 AutoLeveler only has an obsolete external relay; Co-op owns one paired hook", () =>
        {
            using var kemy = ReadPublishedKemy(kemyPath);
            using var candidate = AssemblyDefinition.ReadAssembly(candidatePath);
            var native = FindKemyMethod(kemy, "KemyFurniture.Core.AutoLeveler", "ExecuteLevel");
            var broadcast = FindKemyMethod(kemy, "KemyFurniture.Core.AutoLeveler", "BroadcastCoopState");
            Assert(KemyCalls(native).Count(m => m.Name == "BroadcastCoopState") == 1 &&
                HasKemyString(broadcast, "com.sailwindcoop.mod") && HasKemyString(broadcast, "SailwindCoop.Sync.ItemSyncManager"),
                "published release has a different Co-op relay; re-audit before using the fallback");
            var plugin = candidate.MainModule.GetType("SailwindCoop.Plugin");
            Assert((string)plugin.Fields.Single(f => f.Name == "Guid").Constant == "com.sailwind.coop", "a legacy mod GUID alias would enable a duplicate relay");
            const string compat = "SailwindCoop.Sync.KemyFurnitureCompat";
            var apply = FindKemyMethod(candidate, compat, "ApplyPatches");
            var patchCalls = KemyCalls(apply).ToArray();
            var patchReads = apply.Body.Instructions.Select(i => i.Operand).OfType<MemberReference>()
                .Where(m => m.DeclaringType?.FullName == "HarmonyLib.Patches").Select(m => m.Name).ToArray();
            Assert(patchCalls.Any(m => m.Name == "GetPatchInfo") && patchReads.Any(n => n == "Prefixes" || n == "get_Prefixes") &&
                patchReads.Count(n => n == "Postfixes" || n == "get_Postfixes") >= 2 && patchCalls.Count(m => m.Name == "Patch") == 1,
                "registration must check the existing owned prefix and both postfix variants and install only missing hooks");
            const string shop = "SailwindCoop.Sync.KemyShopMeshPatch";
            const string published = "SailwindCoop.Sync.KemyShopMeshContract";
            var shopInstall = FindKemyMethod(candidate, shop, "TryInstall");
            var shopCheck = KemyCalls(shopInstall).ToArray();
            var releaseCheck = KemyCalls(FindKemyMethod(candidate, published, "IsReleasedBuild")).ToArray();
            var loadedAssembly = apply.Body.Instructions.Single(i => i.Operand is MethodReference m &&
                m.DeclaringType.FullName == "System.Type" && m.Name == "get_Assembly");
            // Release compilers can lower ReferenceEquals to IL equality.
            bool comparesLoadedAssembly = SameKemyReference(loadedAssembly);
            int directProof = shopCheck.Count(m => m.DeclaringType.FullName == published && m.Name == "IsReleasedBuild");
            // The final integration can provide the same published DLL proof
            // through its cached optional packet gate; its tests verify the cache.
            int cachedProof = shopCheck.Count(m => m.DeclaringType.FullName == "SailwindCoop.Sync.KemyFurnitureProtocol" &&
                m.Name == "get_Published180Assembly");
            bool proofSource = (directProof == 1 && cachedProof == 0 &&
                shopCheck.Any(m => m.Name == "get_ModuleVersionId") && shopCheck.Any(m => m.Name == "GetFullPath")) ||
                (directProof == 0 && cachedProof == 1);
            Assert(patchCalls.Count(m => m.DeclaringType.FullName == shop && m.Name == "TryInstall") == 1 &&
                comparesLoadedAssembly && patchCalls.Any(m => m.Name == "get_IsStatic") &&
                shopInstall.Parameters.Any(p => p.IsOut && p.ParameterType.FullName == "System.Reflection.Assembly&") &&
                proofSource &&
                releaseCheck.Any(m => m.DeclaringType.FullName == "System.Version" && m.Name == "Equals") &&
                releaseCheck.Any(m => m.Name == "ComputeHash") &&
                HasKemyString(FindKemyMethod(candidate, published, ".cctor"), kemy.MainModule.Mvid.ToString()),
                "leveling must share the exact loaded assembly and version/MVID/digest check at startup");
            var pre = KemyCalls(FindKemyMethod(candidate, compat, "PreExecuteLevel")).ToArray();
            Assert(pre.Any(m => m.Name == "get_PlayingCoop") && pre.Any(m => m.Name == "get_Suppressed") &&
                pre.Any(m => m.Name == "CanRelayKemyAutoLevel") && pre.Any(m => m.Name == "get_WorldGameplayPaused") && pre.Any(m => m.Name == "ShowToast"),
                "optional visual interaction needs a pre-mutation ready/replay gate and a recoverable notice");
            var post = FindKemyMethod(candidate, compat, "PostExecuteLevel");
            Assert(post.Parameters.Any(p => p.Name == "__runOriginal") &&
                KemyCalls(post).Any(m => m.Name == "Changed") && KemyCalls(post).Count(m => m.Name == "RelayLevelPose") == 1,
                "only a native successful changed pose may use the existing relay");
            var snapshot = candidate.MainModule.GetType(compat).NestedTypes.Single(t => t.Name == "LevelPose");
            var changedMethod = snapshot.Methods.Single(m => m.Name == "Changed");
            var changed = KemyCalls(changedMethod).ToArray();
            var capturedItem = changedMethod.Body.Instructions.Single(i => i.Operand is FieldReference f && f.Name == "_item");
            Assert(SameKemyReference(capturedItem) &&
                changed.Any(m => m.DeclaringType.Name == "Vector3" && m.Name == "Equals") &&
                changed.Any(m => m.DeclaringType.Name == "Quaternion" && m.Name == "Equals"),
                "the already-level successful result must not publish a pose; compare the exact item's position and rotation");
            var relay = KemyCalls(FindKemyMethod(candidate, compat, "RelayLevelPose")).ToArray();
            Assert(relay.Count(m => m.Name == "NotifyItemStateChanged") == 1 && relay.Any(m => m.Name == "get_Suppressed") &&
                KemyCalls(FindKemyMethod(candidate, compat, "PostUnverifiedExecuteLevel")).Count(m => m.Name == "RelayLevelPose") == 1,
                "the verified and fallback local effects must use the same normal ItemState relay");
            var guard = KemyCalls(FindKemyMethod(candidate, "SailwindCoop.Sync.ItemSync", "CanRelayKemyAutoLevel")).ToArray();
            Assert(guard.Any(m => m.Name == "IsCurrentItemEntry") && guard.Any(m => m.Name == "IsGuestOnlyPrefab") &&
                guard.All(m => m.Name != "CanReceiveSharedPrefab" && m.Name != "RefreshItems"),
                "unready furniture must not trigger prefab admission/respawn work");
        });
        Test("Kemy storage uses existing native insertion/withdrawal and host/guest membership", () =>
        {
            using var candidate = AssemblyDefinition.ReadAssembly(candidatePath);
            var items = candidate.MainModule.GetType("SailwindCoop.Sync.ItemSync");
            var helper = AllKemyTypes(items).SelectMany(t => t.Methods)
                .Where(m => m.HasBody && m.Name.Contains("TryApplyCrateMembership")).SelectMany(KemyCalls).ToArray();
            Assert(helper.Any(m => m.DeclaringType.Name == "CrateInventory" && m.Name == "InsertItem") &&
                helper.Any(m => m.DeclaringType.Name == "CrateInventory" && m.Name == "WithdrawItem") &&
                helper.Any(m => m.Name == "CrateChangeReady"),
                "receivers must run the same native custody callbacks, not a second representation");
            Assert(KemyCalls(FindKemyMethod(candidate, items.FullName, "OnItemRequest")).Any(m => m.Name == "TryApplyCrateMembership") &&
                KemyCalls(FindKemyMethod(candidate, items.FullName, "TryApplyItemState")).Any(m => m.Name == "TryApplyCrateMembership"),
                "the callback must remain in both the host request and guest state path");
            foreach (var name in new[] { "PostCrateInsert", "PostCrateWithdraw" })
            {
                var method = FindKemyMethod(candidate, "SailwindCoop.Sync.ItemPatches", name);
                Assert(method.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "ApplyingCrate") &&
                    KemyCalls(method).Any(m => m.Name == "OnLocalCrate"), "mirrored native callbacks must not echo");
            }
        });
        Test("Kemy nonempty containers survive unloaded replica and withdraw from the exact instance", () =>
        {
            // Exercise the same retry/idempotence kernel with representing
            // callbacks, not Unity. These are separate stable object IDs
            // (including two identical shelf prefabs), never prefab-only.
            var membership = new ItemMembership<object>();
            var item = new object();
            int parent = 45101;
            float scale = .42f;
            int nativeWithdrawals = 0, nativeInsertions = 0;
            var contents = new Dictionary<int, object> { [45101] = item };
            ItemApplyStatus Project(int target, bool ready) =>
                membership.Apply(item,
                    () => parent == target && contents.Count(x => x.Value == item) == (target == 0 ? 0 : 1) &&
                        (target == 0 || contents.TryGetValue(target, out var saved) && ReferenceEquals(saved, item)),
                    () => ready,
                    () =>
                    {
                        if (parent != 0)
                        {
                            contents.Remove(parent);
                            nativeWithdrawals++;
                            scale = 1f; // the published native callback, verified separately above
                        }
                        parent = target;
                        if (target != 0) { contents.Add(target, item); nativeInsertions++; scale = .42f; }
                    }, error => throw error);
            foreach (int target in new[] { 45102, 45201, 45801 }) // shelf with same prefab, chest, cabinet
            {
                int source = parent, before = nativeWithdrawals;
                Assert(Project(target, false) == ItemApplyStatus.Pending && parent == source && contents.ContainsKey(source),
                    "late container/body must not remove contents from the old instance");
                Assert(Project(target, true) == ItemApplyStatus.Applied && parent == target && !contents.ContainsKey(source) &&
                    nativeWithdrawals == before + 1, "late replica did not place the item in the exact receiver");
                membership.Clear(); // reconnect rebuilds the retry journal, not the native membership
                Assert(Project(target, true) == ItemApplyStatus.Applied && nativeWithdrawals == before + 1,
                    "an identical authoritative membership after rejoin must not run native callbacks twice");
            }
            Assert(Project(0, true) == ItemApplyStatus.Applied && scale == 1f && contents.Count == 0 &&
                nativeWithdrawals == 4 && nativeInsertions == 3, "withdraw must leave one unit-scale loose instance");
            Assert(Project(0, true) == ItemApplyStatus.Applied && nativeWithdrawals == 4, "duplicate withdraw repeated native scale transition");
        });
        Test("Kemy storage and leveled pose use the exact protocol 132 codec in both mixed-version directions", () =>
        {
            using var candidate = AssemblyDefinition.ReadAssembly(candidatePath);
            using var stable = AssemblyDefinition.ReadAssembly(stablePath);
            Assert(AssemblyBuild(stable).EndsWith("+4b3d7798451d0a20cb4b56dd6a7ef8c0f64d4033", StringComparison.Ordinal),
                "the reference must be the exact 0.14.1 Classic source, not a second build of the candidate");
            Assert(AssemblyBuild(stable) != AssemblyBuild(candidate), "both sides supplied the same artifact");
            foreach (var assembly in new[] { stable, candidate })
                Assert(Convert.ToInt32(assembly.MainModule.GetType("SailwindCoop.Net.Protocol").Fields.Single(f => f.Name == "Version").Constant) == 132,
                    "the optional adapter may not select a different Classic protocol");
            // Compare decoded IL rather than metadata tokens (which move when
            // an unrelated type is added). This proves the exercised readers
            // and writers in both directions are unchanged; it is not a live join.
            int codecCount = 0;
            foreach (var typeName in new[] { "ItemRequestMsg", "ItemStateMsg", "SpawnObjectMsg", "ItemAction" })
            {
                var before = stable.MainModule.GetType("SailwindCoop.Net." + typeName);
                var after = candidate.MainModule.GetType(before.FullName);
                Assert(before.Fields.Select(KemyWireField).SequenceEqual(after.Fields.Select(KemyWireField)), "wire fields changed: " + typeName);
                if (typeName == "ItemAction") continue;
                foreach (string method in new[] { "Serialize", "Deserialize" })
                {
                    var oldCodec = before.Methods.Single(m => m.Name == method && m.HasBody);
                    var updated = after.Methods.Single(m => m.FullName == oldCodec.FullName && m.HasBody);
                    Assert(KemyIl(oldCodec).SequenceEqual(KemyIl(updated)), typeName + " " + method + " is not compatible");
                    codecCount++;
                }
            }
            Assert(codecCount == 6, "must compare all three writers and all three readers");
        });
    }

    private static AssemblyDefinition ReadPublishedKemy(string path)
    {
        using (var file = File.OpenRead(path))
        using (var sha = SHA256.Create())
            Assert(BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "") ==
                "D7CC02551FB573BCA29115ACDDFB94457B7F33AA1A1B19FF91C49D5A39DAA53A",
                "the fixture expects the published, unmodified KemyFurniture 1.8.0 DLL");
        return AssemblyDefinition.ReadAssembly(path);
    }

    private static string AssemblyBuild(AssemblyDefinition assembly) =>
        (string)assembly.CustomAttributes.Single(a => a.AttributeType.Name == "AssemblyInformationalVersionAttribute")
            .ConstructorArguments[0].Value;

    private static MethodDefinition FindKemyMethod(AssemblyDefinition assembly, string type, string name) =>
        assembly.MainModule.GetType(type).Methods.Single(m => m.Name == name);

    private static IEnumerable<TypeDefinition> AllKemyTypes(TypeDefinition root)
    {
        yield return root;
        foreach (var nested in root.NestedTypes.SelectMany(AllKemyTypes)) yield return nested;
    }

    private static IEnumerable<MethodReference> KemyCalls(MethodDefinition method) =>
        method.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>();

    private static bool SameKemyReference(Instruction firstOperand)
    {
        // The next instruction loads the second reference, then the compiler
        // either calls ReferenceEquals or directly compares the two references.
        var compare = firstOperand.Next?.Next;
        if (compare == null) return false;
        switch (compare.OpCode.Code)
        {
            case Code.Ceq:
            case Code.Beq:
            case Code.Beq_S:
            case Code.Bne_Un:
            case Code.Bne_Un_S: return true;
            default: return compare.Operand is MethodReference m && m.Name == "ReferenceEquals" &&
                m.DeclaringType.FullName == "System.Object";
        }
    }

    private static bool HasKemyString(MethodDefinition method, string value) =>
        method.Body.Instructions.Any(i => i.Operand is string text && text == value);

    private static string KemyWireField(FieldDefinition field) =>
        field.FullName + ":" + field.HasConstant + ":" + Convert.ToString(field.Constant, CultureInfo.InvariantCulture);

    private static IEnumerable<string> KemyIl(MethodDefinition method)
    {
        var index = method.Body.Instructions.Select((i, n) => new { i, n }).ToDictionary(x => x.i, x => x.n);
        foreach (var i in method.Body.Instructions)
        {
            string operand;
            switch (i.Operand)
            {
                case Instruction target: operand = index[target].ToString(CultureInfo.InvariantCulture); break;
                case Instruction[] targets: operand = string.Join(",", targets.Select(t => index[t])); break;
                case VariableDefinition variable: operand = variable.Index + ":" + variable.VariableType.FullName; break;
                case ParameterDefinition parameter: operand = parameter.Index + ":" + parameter.ParameterType.FullName; break;
                case MemberReference member: operand = member.FullName; break;
                default: operand = Convert.ToString(i.Operand, CultureInfo.InvariantCulture); break;
            }
            yield return i.OpCode.Code + " " + operand;
        }
    }
}
