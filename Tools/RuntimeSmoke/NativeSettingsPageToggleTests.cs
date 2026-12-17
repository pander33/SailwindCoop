using System;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using SailwindCoop.Runtime;

internal static partial class Program
{
    private sealed class LegacySettingsMenu
    {
        internal bool Visible;
        private void EnableSettingsMenu() { Visible = true; }
        private void DisableSettingsMenu() { Visible = false; }
    }

    private sealed class ModernSettingsMenu
    {
        internal bool Visible;
        private void EnableSettingsMenu(bool instant)
        {
            if (!instant) throw new InvalidOperationException("world settings page must not animate");
            Visible = true;
        }
        private void DisableSettingsMenu(bool instant)
        {
            if (!instant) throw new InvalidOperationException("world settings page must not animate");
            Visible = false;
        }
        private void EnableSettingsMenu() { throw new InvalidOperationException("exact modern signature should win"); }
    }

    private sealed class UnsupportedSettingsMenu
    {
        private void EnableSettingsMenu(int unknown) { }
    }

    private static void VerifyNativeSettingsPageToggle()
    {
        var old = new LegacySettingsMenu();
        var modern = new ModernSettingsMenu();
        void Swap(object menu, bool visible) => NativeSettingsPageToggle.InvokeInstant(menu,
            NativeSettingsPageToggle.Resolve(menu.GetType(), visible), visible);
        Swap(old, true); Swap(modern, true);
        Assert(old.Visible && modern.Visible, "both menu revisions enter the native settings page");
        Swap(old, false); Swap(modern, false);
        Assert(!old.Visible && !modern.Visible, "both menu revisions can return to the custom pause page");
        Assert(NativeSettingsPageToggle.Resolve(typeof(UnsupportedSettingsMenu), true) == null,
            "an unknown overload must not silently be invoked");

        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var type = plugin.MainModule.Types.Single(t => t.Name == "GameMenuUI");
        bool Calls(string method, string target) => type.Methods.Single(m => m.Name == method).Body.Instructions.Any(
            i => i.Operand is MethodReference call && call.Name == target);
        Assert(Calls("HandleMenuButtonClick", "SetNativeSettingsPage") &&
            Calls("OpenVanillaSettingsFromPauseMenu", "SetNativeSettingsPage") &&
            Calls("Destroy", "SetNativeSettingsPage") && Calls("SetNativeSettingsPage", "InvokeInstant") &&
            !Calls("SetNativeSettingsPage", "Invoke"), "the actual swaps must use exact native settings toggles");
    }

    private static void VerifyNativeSettingsMenuMetadata(string gamePath)
    {
        using var game = AssemblyDefinition.ReadAssembly(gamePath);
        var start = game.MainModule.Types.Single(t => t.Name == "StartMenu");
        CheckToggle("EnableSettingsMenu", "GameToSettings");
        CheckToggle("DisableSettingsMenu", "SettingsToGame");

        void CheckToggle(string toggle, string nativeEntry)
        {
            var methods = start.Methods.Where(m => m.Name == toggle && !m.IsStatic && !m.HasGenericParameters &&
                m.ReturnType.MetadataType == MetadataType.Void).ToArray();
            bool nativeBool = methods.Any(m => m.Parameters.Count == 1 &&
                m.Parameters[0].ParameterType.MetadataType == MetadataType.Boolean);
            Assert(nativeBool || methods.Any(m => m.Parameters.Count == 0),
                "StartMenu." + toggle + " has neither the legacy nor the exact instant signature");
            if (!nativeBool) return;
            var entry = start.Methods.Single(m => m.Name == nativeEntry && m.Parameters.Count == 0);
            Assert(entry.Body.Instructions.Any(i => i.Operand is MethodReference call &&
                call.Name == toggle && call.Parameters.Count == 1 &&
                i.Previous != null && i.Previous.OpCode == OpCodes.Ldc_I4_1),
                "installed native world menu no longer requests an instant settings swap");
        }
    }
}
