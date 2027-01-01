using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyFurstMatePurchaseWorldConflict()
    {
        // The FurstMate static constructor uses native Unity members. Check the
        // actual entry-point wiring and run the decision against the real journal
        // in a headless assembly without simulating or replacing Unity's runtime.
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var pets = plugin.MainModule.Types.Single(t => t.Name == "FurstMateCompat");
            var receive = pets.Methods.Single(m => m.Name == "ReceiveState").Body.Instructions;
            var decision = receive.SingleOrDefault(i =>
                i.Operand is MethodReference m && m.DeclaringType.Name == "DogPurchaseJournal" && m.Name == "CanAcceptWorldToken");
            var assignment = receive.Single(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Stsfld &&
                i.Operand is FieldReference f && f.Name == "_dogPurchaseWorld");
            Assert(decision != null && decision.Offset < assignment.Offset,
                "The old server's conflicting token must pass the pending-purchase fence before replacing the status query");
            var buy = pets.Methods.Single(m => m.Name == "GuestBuyClickPrefix").Body.Instructions;
            var dedicatedGuard = buy.SingleOrDefault(i =>
                i.Operand is MethodReference m && m.DeclaringType.Name == "SessionGateway" && m.Name == "get_IsDedicatedActive");
            var adapterGuard = buy.SingleOrDefault(i =>
                i.Operand is MethodReference m && m.DeclaringType.Name == "FurstMateCompat" && m.Name == "get_SyncEnabled");
            var pendingGuard = buy.SingleOrDefault(i =>
                i.Operand is MethodReference m && m.DeclaringType.Name == "DogPurchaseJournal" && m.Name == "BlocksNativePurchase");
            var guestRole = buy.Single(i =>
                i.Operand is MethodReference m && m.DeclaringType.Name == "FurstMateCompat" && m.Name == "get_Guest");
            Assert(adapterGuard != null && dedicatedGuard != null && pendingGuard != null &&
                adapterGuard.Offset < pendingGuard.Offset && dedicatedGuard.Offset < pendingGuard.Offset &&
                pendingGuard.Offset < guestRole.Offset,
                "The confirmed unresolved purchase must block native purchase before a guest is promoted to simulator; Solo bypasses it");
        }
        WithRuntimeAssembly(asm =>
        {
            const BindingFlags field = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            Type type = asm.GetType("SailwindCoop.Sync.DogPurchaseJournal", true);
            object journal = Activator.CreateInstance(type, nonPublic: true);
            var pending = (IDictionary)type.GetField("Pending", field).GetValue(journal);
            var current = Guid.NewGuid();
            var replacement = Guid.NewGuid();
            var purchase = Guid.NewGuid();
            var chargeType = pending.GetType().GetGenericArguments()[1];
            object charge = Activator.CreateInstance(chargeType, nonPublic: true);
            chargeType.GetField("Purchase", field).SetValue(charge, purchase);
            chargeType.GetField("Currency", field).SetValue(charge, new[] { 70, 0, 0, 0 });
            var accepts = type.GetMethod("CanAcceptWorldToken", BindingFlags.Static | BindingFlags.NonPublic);
            bool Accept(Guid active, Guid incoming, bool dedicated) =>
                (bool)accepts.Invoke(null, new object[] { active, incoming, dedicated, pending.Contains(active) });
            Assert(Accept(Guid.Empty, current, true), "A fresh dedicated session accepts its first token");
            pending.Add(current, charge);
            var nativeBlock = type.GetMethod("BlocksNativePurchase", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert(nativeBlock != null, "Pending dog charge has a native buy guard independent of guest role");
            bool Blocks(Guid token) => (bool)nativeBlock.Invoke(journal, new object[] { token });
            Assert(Blocks(current) && !Blocks(replacement) && !Blocks(Guid.Empty),
                "Only a known pending purchase in this confirmed world blocks both guest and promoted leader shop actions");
            Assert(!Accept(current, replacement, true) && ReferenceEquals(pending[current], charge) && pending.Count == 1,
                "A conflicting legacy world token leaves the unresolved charge and existing status target alone");
            Assert(!Accept(current, Guid.Empty, true) && Accept(current, current, true),
                "An empty token does not erase the world; the same token allows recovery");
            Assert(Accept(Guid.Empty, replacement, true),
                "A different session with no confirmed current identity can still adopt its own valid token");
            Assert(Accept(current, replacement, false), "Legacy non-Dedicated world selection remains unchanged");
            pending.Remove(current);
            Assert(!Blocks(current), "Normal simulator buying is available when the prior purchase is settled");
            Assert(Accept(current, replacement, true), "A settled purchase no longer blocks canonical token correction");
        });
    }
}