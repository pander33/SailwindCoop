using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using SailwindCoop.Runtime;

internal static partial class Program
{
    private static void RunNativeTitleMenuTests()
    {
        Test("Settings Quit Game template resolves the native root and only exact known paths", VerifySettingsQuitTemplate);
        Test("title click opens the native Co-op page and keeps F8 independent", VerifyNativeTitleEntryWiring);
    }

    private sealed class QuitTemplate
    {
        internal bool InSettings = true;
        internal int NativeButtons = 1;
        internal bool HasLabel = true;
    }

    private static void VerifySettingsQuitTemplate()
    {
        const string nested = "_panel mid/button quit";
        const string direct = "button quit";
        var current = new QuitTemplate();
        var legacy = new QuitTemplate();
        var elsewhere = new QuitTemplate { InSettings = false };
        var malformed = new QuitTemplate { NativeButtons = 0 };
        var wholePanel = new QuitTemplate { NativeButtons = 3 };
        var noLabel = new QuitTemplate { HasLabel = false };
        var hierarchy = new Dictionary<string, QuitTemplate>
        {
            { nested, current }, { direct, legacy }, { "_panel right/button quit", new QuitTemplate() }
        };
        QuitTemplate Find(string path) => hierarchy.TryGetValue(path, out QuitTemplate button) ? button : null;
        bool IsUsable(QuitTemplate button) => button != null && button.InSettings && button.NativeButtons == 1 && button.HasLabel;

        var serialized = new QuitTemplate();
        Assert(ReferenceEquals(NativeMenuTemplate.ResolveSettingsQuit(serialized,
                path => throw new InvalidOperationException("valid serialized root must not query names"), IsUsable), serialized),
            "the valid native reference survives a settings hierarchy change");
        Assert(ReferenceEquals(NativeMenuTemplate.ResolveSettingsQuit(elsewhere, Find, IsUsable), current),
            "a confirmation-page reference cannot replace today's nested Quit Game button");
        Assert(ReferenceEquals(NativeMenuTemplate.ResolveSettingsQuit(null, Find, IsUsable), current) &&
            ReferenceEquals(NativeMenuTemplate.ResolveSettingsQuit(wholePanel, Find, IsUsable), current),
            "1.0.3 with no usable field finds the exact nested control, never copies a whole settings panel");
        hierarchy[nested] = malformed;
        Assert(ReferenceEquals(NativeMenuTemplate.ResolveSettingsQuit(noLabel, Find, IsUsable), legacy),
            "a malformed modern control can fall back to the working legacy direct control");
        hierarchy.Remove(direct);
        Assert(NativeMenuTemplate.ResolveSettingsQuit(null, Find, IsUsable) == null,
            "unsupported layout keeps F8 instead of scanning for arbitrary alternative Quit buttons");
    }

    private static void VerifyNativeTitleEntryWiring()
    {
        using var native = AssemblyDefinition.ReadAssembly(GameAssemblyPath());
        var startMenu = native.MainModule.Types.Single(t => t.Name == "StartMenu");
        Assert(startMenu.Fields.Any(f => f.Name == "quitButtonInSettings" && !f.IsStatic &&
                   f.FieldType.FullName == "UnityEngine.GameObject"),
            "stock StartMenu serialized Quit Game root is not the expected object");

        var pointerUpdate = native.MainModule.Types.Single(t => t.Name == "MouseButtonPointer")
            .Methods.Single(m => m.Name == "LateUpdate");
        Assert(pointerUpdate.Body.Instructions.Any(i => i.OpCode == OpCodes.Callvirt &&
            i.Operand is MethodReference click && click.Name == "OnActivate" && click.DeclaringType.Name == "GoPointerButton" &&
            click.Parameters.Count == 0), "stock title pointer must dispatch clicks to the virtual button action");

        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var coopButton = plugin.MainModule.Types.Single(t => t.Name == "CoopMenuButton");
        var activate = coopButton.Methods.Single(m => m.Name == "OnActivate");
        Assert(coopButton.BaseType.Name == "GoPointerButton" && activate.IsVirtual && !activate.IsNewSlot,
            "the Co-op control must receive the native title pointer's click");
        var menu = plugin.MainModule.Types.Single(t => t.Name == "GameMenuUI");
        var wire = menu.Methods.Single(m => m.Name == "Build").Body.Instructions.ToList();
        bool Calls(MethodDefinition method, string target) =>
            method.Body.Instructions.Any(i => i.Operand is MethodReference call && call.Name == target);
        bool Literal(MethodDefinition method, string text) =>
            method.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldstr && (string)i.Operand == text);
        int resolve = wire.FindIndex(i => i.Operand is MethodReference call && call.Name == "ResolveSettingsQuitTemplate");
        int copy = wire.FindIndex(i => i.Operand is MethodReference call && call.Name == "Copy");
        int reject = wire.FindIndex(i => i.OpCode == OpCodes.Ret && i.Previous?.OpCode == OpCodes.Ldc_I4_0);
        Assert(resolve >= 0 && copy > reject && reject > resolve &&
            wire.Take(reject).Skip(resolve + 1).Any(i => i.OpCode.FlowControl == FlowControl.Cond_Branch &&
                i.Operand is Instruction target && wire.IndexOf(target) > reject && wire.IndexOf(target) < copy) &&
            Calls(menu.Methods.Single(m => m.Name == "BindMenu"), "Build") &&
            Calls(menu.Methods.Single(m => m.Name == "ResolveSettingsQuitTemplate"), "ResolveSettingsQuit"),
            "the production bind validates the template before cloning title controls");
        Assert(wire.Take(copy).Any(i => i.OpCode == OpCodes.Ldftn &&
                i.Operand is MethodReference callback && callback.Name == "OpenTitle") &&
            wire.Any(i => i.OpCode == OpCodes.Ldstr && (string)i.Operand == "Co-op") &&
            Calls(menu.Methods.Single(m => m.Name == "Build"), "PlaceTitleEntry"),
            "the actual title entry is labeled Co-op and activates OpenTitle");
        var clone = menu.Methods.Single(m => m.Name == "Copy").Body.Instructions.ToList();
        int swap = clone.FindIndex(i => i.Operand is MethodReference call && call.Name == "Swap");
        int reparent = clone.FindIndex(i => i.Operand is MethodReference call && call.Name == "SetParent");
        Assert(swap >= 0 && reparent > swap && Calls(menu.Methods.Single(m => m.Name == "Swap"), "DestroyImmediate"),
            "clones replace the stock action under the inactive kit before exposing the new control");
        var openTitle = menu.Methods.Single(m => m.Name == "OpenTitle");
        Assert(Literal(openTitle, "DisableStartMenu") && Calls(openTitle, "ShowPage"),
            "clicking the title entry opens its page rather than toggling F8");
        var coop = plugin.MainModule.Types.Single(t => t.Name == "CoopBehaviour");
        var update = coop.Methods.Single(m => m.Name == "Update").Body.Instructions.ToList();
        int f8 = update.FindIndex(i => i.Operand is MethodReference call && call.Name == "Toggle" &&
            call.DeclaringType.Name == "CoopMenuUI");
        int tick = update.FindIndex(i => i.Operand is MethodReference call && call.Name == "Tick" &&
            call.DeclaringType.Name == "GameMenuUI");
        Assert(f8 >= 0 && tick > f8, "window hotkey must not depend on the title Co-op menu binding");
    }
}
