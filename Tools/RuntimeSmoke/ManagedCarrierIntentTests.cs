using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Mono.Cecil;
using SailwindCoop.Runtime;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void VerifyManagedCarrierIntent(string temp)
    {
        Guid world = Guid.NewGuid(), player = Guid.NewGuid(), other = Guid.NewGuid(), request = Guid.NewGuid();
        var intent = CarrierIntent.Open(temp, 3, world, player, 7);
        Assert(intent.Pending == null && intent.Record(new CarrierIntent.Selection
        { Request = request, Quote = Guid.NewGuid(), Item = 71, Revision = 14, Port = 9, Withdraw = true, Fee = 22, Currency = 2 }),
            "persist exact approved carrier operation before the first send");
        var recovered = CarrierIntent.Open(temp, 3, world, player, 7);
        Assert(recovered.Pending?.Request == request && recovered.Pending.Item == 71 && recovered.Pending.Revision == 14 &&
            recovered.Pending.Port == 9 && recovered.Pending.Withdraw && recovered.Pending.Fee == 22 && recovered.Pending.Currency == 2,
            "reconnect retains exact item, direction, location, revision and confirmed amount");
        Assert(!recovered.Record(recovered.Pending) && !recovered.Resolve(Guid.NewGuid()) &&
            CarrierIntent.Open(temp, 3, world, other, 7).Pending == null &&
            CarrierIntent.Open(temp, 4, world, player, 7).Pending == null,
            "duplicate approval and receipts for a different request, actor or game slot cannot settle this intent");
        bool wrongEpoch = false;
        try { CarrierIntent.Open(temp, 3, world, player, 8); }
        catch (AggregateException ex) { wrongEpoch = ex.InnerExceptions.Count >= 1 && ex.InnerExceptions[0] is InvalidDataException; }
        Assert(wrongEpoch, "historical intent from a different world generation cannot be reused");
        Assert(recovered.Resolve(request) && CarrierIntent.Open(temp, 3, world, player, 7).Pending == null,
            "settled request does not replay; resolution is durable");
    }

    private sealed class ManagedCarrierFixture
    {
        internal int Charges;
        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Charge() => Charges++;
    }

    private static bool ExistingCarrierGuard() => true;
    private static bool ManagedCarrierGuard() => false;

    private static void VerifyManagedCarrierGuardRegistration()
    {
        var old = new PatchHookCatalog();
        var managed = new PatchHookCatalog();
        var target = typeof(ManagedCarrierFixture).GetMethod(nameof(ManagedCarrierFixture.Charge));
        var existing = typeof(Program).GetMethod(nameof(ExistingCarrierGuard), BindingFlags.Static | BindingFlags.NonPublic);
        var guard = typeof(Program).GetMethod(nameof(ManagedCarrierGuard), BindingFlags.Static | BindingFlags.NonPublic);
        var harmony = new Harmony("sailwindcoop.smoke.managedcarrier");
        try
        {
            bool Install(PatchHookCatalog hooks, MethodInfo prefix) => hooks.Install(typeof(ManagedCarrierFixture),
                nameof(ManagedCarrierFixture.Charge), Type.EmptyTypes,
                method => harmony.Patch(method, prefix: new HarmonyMethod(prefix) { priority = Priority.First }));
            var cart = new ManagedCarrierFixture();
            Assert(Install(old, existing) && Install(old, guard), "fixture catalogs must detect known signatures");
            cart.Charge();
            Assert(cart.Charges == 1 && !Harmony.GetPatchInfo(target).Prefixes.Any(x => x.PatchMethod == guard),
                "caching the ordinary hook cannot prove the managed debit guard was installed");

            Assert(Install(managed, guard) && Harmony.GetPatchInfo(target).Prefixes.Any(x =>
                x.owner == harmony.Id && x.PatchMethod == guard && x.priority == Priority.First),
                "independent binding must really install the first-priority managed guard");
            cart.Charge();
            Assert(cart.Charges == 1, "an independently verified managed prefix skips the native debit");
        }
        finally { harmony.UnpatchSelf(); }

        using var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(Path.GetDirectoryName(typeof(BepInEx.BepInDependency).Assembly.Location));
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath(),
            new ReaderParameters { AssemblyResolver = resolver });
        var item = plugin.MainModule.GetType("SailwindCoop.Sync.ItemPatches");
        var eo = plugin.MainModule.GetType("SailwindCoop.Sync.EconomyOverhaulCompat");
        var entry = plugin.MainModule.GetType("SailwindCoop.Plugin");
        Assert(entry.CustomAttributes.Any(a => a.AttributeType.FullName == "BepInEx.BepInDependency" &&
            a.ConstructorArguments.Count == 2 && a.ConstructorArguments[0].Value as string == "DogEggz.EconomyOverhaul" &&
            a.ConstructorArguments[1].Type.Name == "DependencyFlags" &&
            Convert.ToInt32(a.ConstructorArguments[1].Value) == (int)BepInEx.BepInDependency.DependencyFlags.SoftDependency),
            "BepInEx must load EO ahead of Coop when installed, without requiring it");
        Assert(!eo.Fields.Any(x => x.Name == "_resolved"),
            "an early unsuccessful EO lookup must not poison later detection");
        var installer = item.Methods.Single(x => x.Name == "InstallAuthoritativeCarrier");
        bool Calls(MethodDefinition m, string name) =>
            m.Body.Instructions.Any(x => (x.Operand as MethodReference)?.Name == name);
        bool Literal(MethodDefinition m, string name) =>
            m.Body.Instructions.Any(x => x.Operand is string text && text == name);
        Assert(installer.Parameters.Count == 1 && installer.Body.Instructions.Any(x =>
                x.OpCode.Name == "newobj" && (x.Operand as MethodReference)?.DeclaringType.Name == "PatchHookCatalog") &&
            Literal(installer, "InsertItem") && Literal(installer, "WithdrawItem") && Literal(installer, "PickUpItem"),
            "built installer does not share the ordinary catalog's cached first registration");
        var installed = item.Methods.Single(x => x.Name == "HasAuthoritativeCarrierPrefix");
        Assert(Calls(installed, "GetPatchInfo") &&
            item.Methods.Concat(item.NestedTypes.SelectMany(x => x.Methods))
                .Where(x => x.HasBody).Any(x => Calls(x, "HasAuthoritativeCarrierPrefix")) &&
            Calls(eo.Methods.Single(x => x.Name == "ApplyManagedCarrierTradeGuard"), "HasAuthoritativeCarrierPrefix"),
            "all advertised modes verify the actual Harmony registration, not just signatures");
        var ready = item.Methods.Single(x => x.Name == "get_AuthoritativeCargoCarrierReady");
        Assert(Calls(ready, "get_Present") && Calls(ready, "get_ManagedCarrierTradeGuardReady") &&
            !Calls(installer, "get_Present"),
            "handshake readiness observes EO's final guard, not the state captured during Awake");
        var bulk = eo.Methods.Single(x => x.Name == "GuardManagedCarrierTrade");
        Assert(Calls(bulk, "get_SupportsAuthoritativeCargoCarrierFees") && Calls(bulk, "UsesManagedCarrier") &&
            !Calls(bulk, "Stage") && !Calls(bulk, "Detach"),
            "EO guard observes only the managed mode and never performs a native trade");
    }
}
