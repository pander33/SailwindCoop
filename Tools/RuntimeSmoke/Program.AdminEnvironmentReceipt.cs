using System;
using System.Linq;
using SailwindCoop.Runtime;
using SailwindCoop.Net;
using Mono.Cecil;

internal static partial class Program
{
    private static void TestAdminEnvironmentReceiptFence()
    {
        var book = new AdminEnvironmentReceiptBook();
        Guid player = Guid.NewGuid(), originalRun = Guid.NewGuid(), newRun = Guid.NewGuid(), op = Guid.NewGuid();
        string world = Guid.NewGuid().ToString("N");
        byte[] key = Enumerable.Repeat((byte)1, 32).ToArray();
        byte[] otherKey = Enumerable.Repeat((byte)2, 32).ToArray();
        var scope = new AdminEnvironmentReceiptBook.Scope(AdminReceiptScope.Create(world, 1, player, key));
        var sameWorldActor = new AdminEnvironmentReceiptBook.Scope(AdminReceiptScope.Create(Guid.Parse(world).ToString("D"), 1, player, key));
        var otherWorld = new AdminEnvironmentReceiptBook.Scope(AdminReceiptScope.Create(Guid.NewGuid().ToString("N"), 1, player, key));
        var otherPlayer = new AdminEnvironmentReceiptBook.Scope(AdminReceiptScope.Create(world, 1, Guid.NewGuid(), key));
        var otherEpoch = new AdminEnvironmentReceiptBook.Scope(AdminReceiptScope.Create(world, 2, player, key));
        var otherServer = new AdminEnvironmentReceiptBook.Scope(AdminReceiptScope.Create(world, 1, player, otherKey));
        Assert(!book.CanSubmit(default) &&
            !book.CanSubmit(new AdminEnvironmentReceiptBook.Scope(AdminReceiptScope.Create(world, 0, player, key))) &&
            !book.CanSubmit(new AdminEnvironmentReceiptBook.Scope(AdminReceiptScope.Create(world, 1, Guid.Empty, key))) &&
            !book.CanSubmit(new AdminEnvironmentReceiptBook.Scope(AdminReceiptScope.Create(world, 1, player, new byte[32]))) &&
            !book.RecordSent(scope, Guid.Empty, op, "env.calendar") && book.CanSubmit(scope),
            "only a valid authenticated world generation, server and actor may enter the receipt book");        Assert(book.RecordSent(scope, originalRun, op, "env.calendar") && !book.CanSubmit(sameWorldActor) &&
            !book.RecordSent(scope, newRun, Guid.NewGuid(), "env.calendar"),
            "reported or lost Apply blocks a fresh operation even on a new run");
        var receipt = book.Get(sameWorldActor);
        Assert(receipt != null && receipt.RunId == originalRun && receipt.OperationId == op && receipt.ActionId == "env.calendar" &&
            book.Get(otherWorld) == null && book.Get(otherPlayer) == null && book.CanSubmit(otherWorld) && book.CanSubmit(otherPlayer) &&
            book.Get(otherEpoch) == null && book.Get(otherServer) == null && book.CanSubmit(otherEpoch) && book.CanSubmit(otherServer),
            "reconnect must retain original operation/run without leaking or blocking unrelated worlds or identities");
        Assert(!book.RecordOutcome(sameWorldActor,newRun,op,"env.calendar","Applied") &&
            !book.RecordOutcome(sameWorldActor,originalRun,Guid.NewGuid(),"env.calendar","Applied") &&
            !book.RecordOutcome(sameWorldActor,originalRun,op,"env.storm","Applied") &&
            book.RecordOutcome(sameWorldActor,originalRun,op,"env.calendar","Unknown") &&
            receipt.Outcome == "Unknown" && !book.CanSubmit(scope),
            "a mismatched receipt cannot resolve or replace the submitted operation");
        Assert(!book.Dismiss(scope, receipt, inspected: false) && !book.Dismiss(otherWorld, receipt, inspected: true) &&
            !book.Dismiss(scope, null, inspected: true) && !book.Dismiss(otherEpoch, receipt, inspected: true) &&
            !book.Dismiss(otherServer, receipt, inspected: true) && !book.CanSubmit(scope),
            "timeout, back, close, stale scope or unconfirmed dismissal must never remove the effect fence");
        Assert(book.RecordOutcome(sameWorldActor,originalRun,op,"env.calendar","Partial") &&
            !book.CanSubmit(scope) && book.Dismiss(sameWorldActor,receipt,inspected: true) &&
            book.CanSubmit(scope), "only deliberate acknowledgement after inspecting the actual world unlocks a new mutation");
        Assert(book.RecordSent(scope,newRun,Guid.NewGuid(),"env.pause") &&
            !book.Dismiss(scope,receipt,inspected: true),
            "an older review button cannot dismiss a successor's operation");

        Assert(!new AdminEnvironmentReceiptBook().RecordSent(scope,originalRun,op,"env.storm.verified"),
            "native weather receipt cannot accept a missing original bubble/epoch/leader");
        var native=new AdminEnvironmentReceiptBook();
        var originalWeather=new AdminWeatherScope(1,2,3);
        var changedBubble=new AdminWeatherScope(4,2,3);
        var changedEpoch=new AdminWeatherScope(1,5,3);
        var changedLeader=new AdminWeatherScope(1,2,6);
        Guid preview=Guid.NewGuid();
        Assert(native.RecordSent(scope,originalRun,op,AdminWeatherScope.VerifiedStorm,originalWeather,preview,10),
            "sent native operation retains original scope and monotonic submission cut");
        var weatherReceipt=native.Get(scope);
        var observed=new AdminWeatherObservation(originalWeather,100,100);
        Assert(native.CanDismiss(scope,weatherReceipt,observed,originalWeather,20,20.5,originalRun),
            "fresh matching post-submission native sample can be acknowledged by operator");
        Assert(!native.CanDismiss(scope,weatherReceipt,default,originalWeather,20,20.5,originalRun) &&
            !native.CanDismiss(scope,weatherReceipt,observed,changedBubble,20,20.5,originalRun) &&
            !native.CanDismiss(scope,weatherReceipt,observed,changedEpoch,20,20.5,originalRun) &&
            !native.CanDismiss(scope,weatherReceipt,observed,changedLeader,20,20.5,originalRun),
            "failed query or changed bubble, epoch or leader cannot unlock original receipt");
        Assert(!native.CanDismiss(scope,weatherReceipt,observed,originalWeather,20,20.5,newRun),
            "reused bubble/epoch/leader in a different workbench run is not original scope");
        observed=new AdminWeatherObservation(changedBubble,100,100);
        Assert(!native.CanDismiss(scope,weatherReceipt,observed,originalWeather,20,20.5,originalRun),
            "a report from a different bubble is not original scope evidence");
        observed=new AdminWeatherObservation(originalWeather,100,-1);
        Assert(!native.CanDismiss(scope,weatherReceipt,observed,originalWeather,20,20.5,originalRun),
            "fresh wind is not a native storm report");
        observed=new AdminWeatherObservation(originalWeather,100,100);
        Assert(!native.CanDismiss(scope,weatherReceipt,observed,originalWeather,20,35.1,originalRun) &&
            !native.CanDismiss(scope,weatherReceipt,observed,originalWeather,10,10.1,originalRun) &&
            !native.CanDismiss(scope,weatherReceipt,observed,originalWeather,double.NaN,20.5,originalRun) &&
            !native.Dismiss(scope,weatherReceipt,true),
            "elapsed age, a sample preceding the command and unobserved manual dismissal stay fenced");
        AdminWorkbenchReply Result(AdminWorkbenchCode code,Guid p,Guid run)=>
            new AdminWorkbenchReply(code){ActionId=AdminWeatherScope.VerifiedStorm,RunId=run,OperationId=op,PreviewId=p};
        Assert(native.RecordOutcome(scope,originalRun,op,AdminWeatherScope.VerifiedStorm,"Pending",Result(AdminWorkbenchCode.Pending,preview,originalRun)) &&
            !native.CanDismiss(scope,weatherReceipt,default,changedBubble,20,20.5,originalRun),
            "Pending typed response is not a definitive status");
        Assert(native.RecordOutcome(scope,originalRun,op,AdminWeatherScope.VerifiedStorm,"Denied",Result(AdminWorkbenchCode.Denied,Guid.Empty,originalRun)) &&
            native.RecordOutcome(scope,originalRun,op,AdminWeatherScope.VerifiedStorm,"Applied",Result(AdminWorkbenchCode.Applied,preview,newRun)) &&
            !native.CanDismiss(scope,weatherReceipt,default,changedBubble,20,20.5,originalRun),
            "uncorrelated denial and different run do not prove original effect");
        Assert(native.RecordOutcome(scope,originalRun,op,AdminWeatherScope.VerifiedStorm,"Applied",Result(AdminWorkbenchCode.Applied,preview,originalRun)) &&
            native.CanDismiss(scope,weatherReceipt,default,changedBubble,20,20.5,originalRun) &&
            native.Dismiss(scope,weatherReceipt,true),
            "definitive exact original result can be acknowledged without a matching report");
        // Wind needs its own fresh sample and not an unrelated current storm count.
        Assert(native.RecordSent(scope,originalRun,op,AdminWeatherScope.WindSeed,originalWeather,preview,10),"native wind receipt fixture");
        weatherReceipt=native.Get(scope); observed=new AdminWeatherObservation(originalWeather,-1,100);
        Assert(!native.CanDismiss(scope,weatherReceipt,observed,originalWeather,20,20.5,originalRun),
            "fresh storm cannot unlock missing wind observation");
        observed=new AdminWeatherObservation(originalWeather,100,100);
        Assert(native.Dismiss(scope,weatherReceipt,true,observed,originalWeather,20,20.5,originalRun),
            "explicit acknowledgement of matching fresh wind report");
        var limited = new AdminEnvironmentReceiptBook();
        var first = new AdminEnvironmentReceiptBook.Scope(AdminReceiptScope.Create(world, 1, player, key));
        for (int i = 0; i < AdminEnvironmentReceiptBook.MaxScopes; i++)
            Assert(limited.RecordSent(new AdminEnvironmentReceiptBook.Scope(AdminReceiptScope.Create(world, (ulong)i + 1, player, key)),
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
            Assert(Calls(Find("AdminEnvironmentScope"), "DedicatedClientSession", "get_AdminReceiptScopeKey") &&
                Calls(Find("SendAdminEnvironment"), "AdminWorkbenchWire", "NewOperationId"), "use authenticated scope and run-bound operation ID");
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
            Assert(Calls(Find("WeatherCanPrepare"),"GameMenuUI","WeatherScopeMatches") &&
                Calls(Find("WeatherCanPrepare"),"AdminWeatherScope","Fresh") &&
                Calls(Find("PrepareAdminWeather"),"GameMenuUI","WeatherCanPrepare") &&
                Calls(Find("ApplyAdminEnvironment"),"GameMenuUI","WeatherScopeMatches") &&
                Calls(Find("ReviewNativeWeatherRows"),"AdminEnvironmentReceiptBook","CanDismiss"),
                "weather click, preview, scope and receipt render share actual authority fences");
        }
    }
}
