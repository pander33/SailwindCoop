using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static partial class Program
{
    private static void VerifyDedicatedCaulkNativeEntries()
    {
        using var native = AssemblyDefinition.ReadAssembly(GameAssemblyPath());
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        MethodDefinition Get(AssemblyDefinition asm, string type, string name) =>
            asm.MainModule.Types.Single(t => t.Name == type).Methods.Single(m => m.Name == name);
        int At(MethodDefinition m, string call) =>
            m.Body.Instructions.ToList().FindIndex(i => i.Operand is MethodReference c && c.Name == call);
        bool Calls(MethodDefinition m, string call) => At(m, call) >= 0;
        foreach (var m in new[] { Get(native, "HullDamageButton", "OnItemClick"), Get(native, "ShipItemOakum", "OnAltActivate") })
        {
            var code = m.Body.Instructions.ToList();
            int hull = code.FindIndex(i => i.Operand is FieldReference f && f.Name == "hullDamage");
            int capacity = code.FindIndex(i => i.Operand is FieldReference f && f.Name == "waterUnitsCapacity");
            int debit = code.FindIndex(i => i.OpCode == OpCodes.Stfld && i.Operand is FieldReference f && f.Name == "amount");
            int fill = code.FindIndex(i => i.OpCode == OpCodes.Stfld && i.Operand is FieldReference f && f.Name == "oakum");
            Assert(hull >= 0 && capacity > hull && debit > capacity && fill > debit &&
                code.Skip(capacity).Take(debit - capacity).Any(i => i.OpCode == OpCodes.Mul),
                "the installed client's native input subtracts this stack and fills hullDamage times waterUnitsCapacity");
        }
        foreach (string input in new[] { "PreHullOakum", "PreOakumAlt" })
        {
            var prefix = Get(plugin, "BoatDamagePatches", input);
            Assert(prefix.ReturnType.Name == "Boolean" && Calls(prefix, "PreCaulk"),
                "both real controls can skip the native debit");
        }
        var vanillaOakum = Get(native, "ShipItemOakum", "OnAltActivate");
        var vanillaRetail = Get(native, "ShipItem", "OnAltActivate");
        Assert(vanillaOakum.Body.Instructions.Any(i => i.OpCode == OpCodes.Call &&
                i.Operand is MethodReference c && c.DeclaringType.Name == "ShipItem" && c.Name == "OnAltActivate") &&
            Calls(vanillaRetail, "TryToSellItem"),
            "the installed game's unsold oakum Alt input enters the same native shop as other items");
        var oakumAlt = Get(plugin, "BoatDamagePatches", "PreOakumAlt");
        var hullInput = Get(plugin, "BoatDamagePatches", "PreHullOakum");
        Assert(At(oakumAlt, "get_IsDedicatedPlaying") >= 0 &&
            At(oakumAlt, "get_IsDedicatedPlaying") < At(oakumAlt, "CurrentBoatDamage") &&
            At(oakumAlt, "get_Suppressed") >= 0 && At(oakumAlt, "get_Suppressed") < At(oakumAlt, "PreCaulk") &&
            oakumAlt.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "sold") &&
            oakumAlt.Body.Instructions.Any(i => i.Operand is float state && float.IsNaN(state)) &&
            !Calls(hullInput, "get_IsDedicatedPlaying") &&
            hullInput.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "sold"),
            "only actual local Dedicated Alt input can reach the unsold item shop, with no hull delta");
        var guard = Get(plugin, "BoatDamagePatches", "PreCaulk");
        Assert(Calls(guard, "get_IsDedicatedActive") && Calls(guard, "TakeDedicatedCaulkInput") &&
            Calls(Get(plugin, "BoatDamageSync", "TakeDedicatedCaulkInput"), "TryGetCaulkHeldKey") &&
            Calls(Get(plugin, "BoatDamageSync", "TakeDedicatedCaulkInput"), "SendDedicatedCaulk") &&
            Get(plugin, "BoatDamageSync", "TakeDedicatedCaulkInput").ReturnType.Name == "Void" &&
            Calls(Get(plugin, "ItemSync", "IsCaulkHeldBy"), "LocalHand"),
            "classic runs native while both Dedicated roles request without spending");
        var refusal = Get(plugin, "BoatDamageSync", "ExplainCaulkRefusal");
        Assert(Calls(Get(plugin, "BoatDamageSync", "TakeDedicatedCaulkInput"), "ExplainCaulkRefusal") &&
            Calls(refusal, "ShowNotification") && Calls(refusal, "LogWarning"),
            "a hull that cannot take more oakum says so and logs why, instead of spending nothing silently");
        var authority = Get(plugin, "ItemSync", "ApplyDedicatedCaulk");
        Assert(At(authority, "DedicatedCaulkHull") < At(authority, "TrySpend") &&
            At(authority, "TryBegin") < At(authority, "TrySpend") &&
            At(authority, "TrySpend") < At(authority, "OperationState") &&
            !authority.Body.Instructions.Any(i => i.OpCode == OpCodes.Stfld && i.Operand is FieldReference f &&
                (f.DeclaringType.Name == "BoatDamage" || f.DeclaringType.Name == "ShipItem")),
            "the live simulator proposes the pair without exposing a half-committed mutation to a handover snapshot");
        var projection = Get(plugin, "ItemSync", "ProjectDedicatedCaulk");
        Assert(Calls(projection, "DedicatedCaulkHull") && Calls(projection, "IsCurrentItemEntry") &&
            projection.Body.Instructions.Any(i => i.OpCode == OpCodes.Stfld && i.Operand is FieldReference f && f.Name == "oakum"),
            "only the authenticated commit echo projects the paired native state");
        Assert(Calls(Get(plugin, "ItemSync", "CanReceiveDedicatedCaulk"), "IsServerPushInDedicated") &&
            Calls(Get(plugin, "ItemSync", "ApplyOperationResult"), "CurrentCaulkScope") &&
            Calls(Get(plugin, "BoatDamageSync", "DedicatedCaulkHull"), "IsHandoverAwaitingSnapshot") &&
            Calls(Get(plugin, "BoatDamageSync", "DedicatedCaulkHull"), "TryGetActiveScopedLease"),
            "a stale or deferred result cannot write after a vessel-authority change");
    }
}
