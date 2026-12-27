using System;
using System.Linq;
using SailwindCoop.Runtime;
using Mono.Cecil;

internal static partial class Program
{
    private static void TestAdminEnvironmentReceiptFence()
    {
        var book = new AdminEnvironmentReceiptBook();
        Guid player = Guid.NewGuid(), originalRun = Guid.NewGuid(), newRun = Guid.NewGuid(), op = Guid.NewGuid();
        var scope = new AdminEnvironmentReceiptBook.Scope("world-A", player);
        var sameWorldActor = new AdminEnvironmentReceiptBook.Scope("world-A", player);
        var otherWorld = new AdminEnvironmentReceiptBook.Scope("world-B", player);
        var otherPlayer = new AdminEnvironmentReceiptBook.Scope("world-A", Guid.NewGuid());
        Assert(!book.CanSubmit(default) && !book.CanSubmit(new AdminEnvironmentReceiptBook.Scope("world-A", Guid.Empty)) &&
            !book.RecordSent(scope, Guid.Empty, op, "env.calendar") && book.CanSubmit(scope),
            "only a valid authenticated world/actor and complete sent identity may enter the receipt book");
        Assert(book.RecordSent(scope, originalRun, op, "env.calendar") && !book.CanSubmit(sameWorldActor) &&
            !book.RecordSent(scope, newRun, Guid.NewGuid(), "env.calendar"),
            "reported or lost Apply blocks a fresh operation even on a new run");
        var receipt = book.Get(sameWorldActor);
        Assert(receipt != null && receipt.RunId == originalRun && receipt.OperationId == op && receipt.ActionId == "env.calendar" &&
            book.Get(otherWorld) == null && book.Get(otherPlayer) == null && book.CanSubmit(otherWorld) && book.CanSubmit(otherPlayer),
            "reconnect must retain original operation/run without leaking or blocking unrelated worlds or identities");
        Assert(!book.RecordOutcome(sameWorldActor,newRun,op,"env.calendar","Applied") &&
            !book.RecordOutcome(sameWorldActor,originalRun,Guid.NewGuid(),"env.calendar","Applied") &&
            !book.RecordOutcome(sameWorldActor,originalRun,op,"env.storm","Applied") &&
            book.RecordOutcome(sameWorldActor,originalRun,op,"env.calendar","Unknown") &&
            receipt.Outcome == "Unknown" && !book.CanSubmit(scope),
            "a mismatched receipt cannot resolve or replace the submitted operation");
        Assert(!book.Dismiss(scope, receipt, inspected: false) && !book.Dismiss(otherWorld, receipt, inspected: true) &&
            !book.Dismiss(scope, null, inspected: true) && !book.CanSubmit(scope),
            "timeout, back, close, stale scope or unconfirmed dismissal must never remove the effect fence");
        Assert(book.RecordOutcome(sameWorldActor,originalRun,op,"env.calendar","Partial") &&
            !book.CanSubmit(scope) && book.Dismiss(sameWorldActor,receipt,inspected: true) &&
            book.CanSubmit(scope), "only deliberate acknowledgement after inspecting the actual world unlocks a new mutation");
        Assert(book.RecordSent(scope,newRun,Guid.NewGuid(),"env.pause") &&
            !book.Dismiss(scope,receipt,inspected: true),
            "an older review button cannot dismiss a successor's operation");

        var limited = new AdminEnvironmentReceiptBook();
        var first = new AdminEnvironmentReceiptBook.Scope("world-0", player);
        for (int i = 0; i < AdminEnvironmentReceiptBook.MaxScopes; i++)
            Assert(limited.RecordSent(new AdminEnvironmentReceiptBook.Scope("world-" + i, player),
                originalRun, Guid.NewGuid(), "diag.recipe"), "receipt capacity fixture");
        Assert(!limited.CanSubmit(otherWorld) && limited.Get(first) != null &&
            !limited.RecordSent(otherWorld,newRun,Guid.NewGuid(),"diag.recipe"),
            "capacity exhaustion must fail closed instead of silently evicting an unresolved operation");

        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var menu = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.GameMenuUI");
            MethodDefinition Find(string name) => menu.Methods.Single(m => m.Name == name);
            bool Calls(MethodDefinition method, string type, string name) => method.Body.Instructions.Any(i =>
                i.Operand is MethodReference r && r.DeclaringType.Name == type && r.Name == name);
            Assert(Calls(Find("PrepareAdminEnvironment"), "AdminEnvironmentReceiptBook", "CanSubmit") &&
                Calls(Find("ApplyAdminEnvironment"), "AdminEnvironmentReceiptBook", "RecordSent"),
                "environment mutation must be fenced before a new operation and remember a sent Apply");
            Assert(Calls(Find("CheckAdminEnvironmentReceipt"), "GameMenuUI", "CurrentAdminEnvironmentReceipt") &&
                Calls(Find("EnvironmentBlockingRows"), "GameMenuUI", "CurrentAdminEnvironmentReceipt") &&
                !Calls(Find("ResetAdminEnvironment"), "AdminEnvironmentReceiptBook", "Dismiss"),
                "receipt status must follow the exact submitted world/actor operation even after leaving the page");
            Assert(Find("CheckAdminEnvironmentReceipt").Body.Instructions.Any(i =>
                i.Operand is FieldReference f && f.DeclaringType.Name == "Receipt" && f.Name == "RunId") &&
                Calls(Find("PollAdminEnvironment"), "AdminEnvironmentReceiptBook", "RecordOutcome") &&
                Calls(Find("DismissAdminEnvironmentReceipt"), "AdminEnvironmentReceiptBook", "Dismiss"),
                "receipt lookup must preserve the original run; only explicit review dismissal removes the fence");
        }
    }
}
