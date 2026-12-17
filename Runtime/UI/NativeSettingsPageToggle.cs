using System;
using System.Reflection;

namespace SailwindCoop.Runtime
{
    // Private StartMenu page toggles changed from () to (bool instant) in
    // Steam build 27456040. These swap a page inside an already-open menu;
    // GameToSettings/SettingsToGame still own pause, input and cursor state.
    internal static class NativeSettingsPageToggle
    {
        private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public |
            BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private static readonly Type[] InstantSignature = { typeof(bool) };
        private static readonly object[] InstantArguments = { true };

        internal static MethodInfo Resolve(Type menu, bool visible)
        {
            string name = Name(visible);
            var modern = menu.GetMethod(name, Flags, null, InstantSignature, null);
            if (modern != null && !modern.ContainsGenericParameters && modern.ReturnType == typeof(void)) return modern;
            var legacy = menu.GetMethod(name, Flags, null, Type.EmptyTypes, null);
            return legacy != null && !legacy.ContainsGenericParameters && legacy.ReturnType == typeof(void) ? legacy : null;
        }

        internal static void InvokeInstant(object menu, MethodInfo knownToggle, bool visible)
        {
            if (knownToggle == null) throw new MissingMethodException("StartMenu", Name(visible));
            knownToggle.Invoke(menu, knownToggle.GetParameters().Length == 0 ? null : InstantArguments);
        }

        private static string Name(bool visible) => visible ? "EnableSettingsMenu" : "DisableSettingsMenu";
    }
}
