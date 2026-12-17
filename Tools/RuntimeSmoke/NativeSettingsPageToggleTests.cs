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
        private void EnableSettingsMenu<T>(bool instant) { throw new InvalidOperationException("open generic is not native"); }
    }

    private sealed class UnsupportedSettingsMenu
    {
        private void EnableSettingsMenu(int unknown) { }
        private static void EnableSettingsMenu(bool unknown) { }
        private bool DisableSettingsMenu() => false;
    }

    private sealed class ThrowingSettingsMenu
    {
        internal readonly Exception Cause = new InvalidOperationException("native settings setup failed");
        private void EnableSettingsMenu(bool instant) { throw Cause; }
    }

    private static void VerifyNativeSettingsPageToggle()
    {
        var old = new LegacySettingsMenu();
        var modern = new ModernSettingsMenu();
        void Swap(object menu, bool visible)
        {
            var toggle = NativeSettingsPageToggle.Resolve(menu.GetType(), visible);
            Assert(toggle.Available && toggle.TryInvoke(menu, visible, out _),
                "exact native toggle is cached and succeeds");
        }
        Swap(old, true); Swap(modern, true);
        Assert(old.Visible && modern.Visible, "both menu revisions enter the native settings page");
        Swap(old, false); Swap(modern, false);
        Assert(!old.Visible && !modern.Visible, "both menu revisions can return to the custom pause page");
        var unsupported = NativeSettingsPageToggle.Resolve(typeof(UnsupportedSettingsMenu), true);
        Assert(!unsupported.Available && !unsupported.TryInvoke(new UnsupportedSettingsMenu(), true, out Exception missing) &&
            missing is MissingMethodException &&
            !NativeSettingsPageToggle.Resolve(typeof(UnsupportedSettingsMenu), false).Available,
            "a missing or incompatible static/return/argument signature must not silently be invoked");
        var broken = new ThrowingSettingsMenu();
        var faulty = NativeSettingsPageToggle.Resolve(broken.GetType(), true);
        Assert(faulty.Available && !faulty.TryInvoke(broken, true, out Exception cause) && ReferenceEquals(cause, broken.Cause),
            "a native failure is reported as the original inner error and does not escape to Harmony");

        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var type = plugin.MainModule.Types.Single(t => t.Name == "GameMenuUI");
        bool Calls(string method, string target) => type.Methods.Single(m => m.Name == method).Body.Instructions.Any(
            i => i.Operand is MethodReference call && call.Name == target);
        Assert(Calls("HandleMenuButtonClick", "SwapNativeSettingsPage") &&
            Calls("OpenVanillaSettingsFromPauseMenu", "SwapNativeSettingsPage") &&
            Calls("Destroy", "TrySetVanillaSettings") && Calls("TrySetVanillaSettings", "TryInvoke") &&
            !Calls("TrySetVanillaSettings", "Invoke") &&
            Calls("BindMenu", "Resolve"), "all four settings transitions use the available native ABI for this bound menu");

        var swap = type.Methods.Single(m => m.Name == "SwapNativeSettingsPage").Body.Instructions.ToList();
        int invoke = swap.FindIndex(i => i.Operand is MethodReference call && call.Name == "TrySetVanillaSettings");
        int closeSource = swap.FindIndex(i => i.Operand is MethodReference call && call.Name == "Invoke");
        int restore = swap.FindIndex(i => i.Operand is MethodReference call && call.Name == "RestorePauseAfterSettingsFault");
        Assert(invoke >= 0 && invoke < closeSource && closeSource < restore &&
            swap.Skip(invoke + 1).Take(closeSource - invoke - 1).Any(i =>
                i.Operand is Instruction target && swap.IndexOf(target) > closeSource),
            "only a confirmed native swap closes the previous page; a fault reaches the pause fallback");
        Assert(Calls("RestorePauseAfterSettingsFault", "OpenPausePage") &&
            Calls("RestorePauseAfterSettingsFault", "KeepPauseMenuCursor") &&
            !Calls("RestorePauseAfterSettingsFault", "Invoke") &&
            !Calls("KeepPauseMenuCursor", "set_timeScale") &&
            Calls("KeepPauseMenuCursor", "SyncTransforms") &&
            Calls("ReportNativeSettingsFault", "RootCause"),
            "fallback routes to a visible pause page and cursor without leaving pause or changing time");
    }

    private static void VerifyStartupTextForAccepted103()
    {
        const string fault = "TypeLoadException: source reason\nstack";
        foreach (string game in new[] { "1.0.2", "1.0.3" })
        {
            string message = StartupText.DescribeRange(StartupText.MinSupportedGame, "1.0.3", game, fault);
            Assert(message.Contains("(" + game + ")") && message.Contains("source reason") &&
                !message.Contains("stack") && !message.Contains("Update"), game + " must keep the actual startup fault");
        }
        foreach (string game in new[] { "1.0.4", "1.1" })
        {
            string message = StartupText.DescribeRange(StartupText.MinSupportedGame, "1.0.3", game, fault);
            Assert(message.Contains("built for Sailwind 1.0.3") && message.Contains(game) &&
                message.Contains("Update Sailwind Co-op") && !message.Contains("source reason"),
                game + " must warn about a newer game after the supported bound is eventually raised");
        }
    }

    private static void VerifyNativeSettingsMenuMetadata(string gamePath, bool? expectedInstant = null)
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
            if (expectedInstant.HasValue)
                Assert(nativeBool == expectedInstant.Value, "wrong StartMenu settings snapshot for " + toggle);
            if (!nativeBool) return;
            var entry = start.Methods.Single(m => m.Name == nativeEntry && m.Parameters.Count == 0);
            Assert(entry.Body.Instructions.Any(i => i.Operand is MethodReference call &&
                call.Name == toggle && call.Parameters.Count == 1 &&
                i.Previous != null && i.Previous.OpCode == OpCodes.Ldc_I4_1),
                "installed native world menu no longer requests an instant settings swap");
        }
    }
}
