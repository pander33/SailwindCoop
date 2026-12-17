using System;
using System.Reflection;

namespace SailwindCoop.Runtime
{
    // Private StartMenu page toggles changed from () to (bool instant) in
    // Steam build 27456040. These swap a page inside an already-open menu;
    // GameToSettings/SettingsToGame still own pause, input and cursor state.
    internal readonly struct NativeSettingsPageToggle
    {
        private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public |
            BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private static readonly object[] InstantArguments = { true };

        private readonly MethodInfo _method;
        private readonly object[] _arguments;

        private NativeSettingsPageToggle(MethodInfo method, bool instant)
        {
            _method = method;
            _arguments = instant ? InstantArguments : null;
        }

        internal bool Available => _method != null;

        internal static NativeSettingsPageToggle Resolve(Type menu, bool visible)
        {
            if (menu == null) return default;
            string name = Name(visible);
            MethodInfo legacy = null;
            foreach (MethodInfo method in menu.GetMethods(Flags))
            {
                if (method.Name != name || method.ContainsGenericParameters || method.ReturnType != typeof(void))
                    continue;
                ParameterInfo[] parameters = method.GetParameters();
                if (parameters.Length == 1 && parameters[0].ParameterType == typeof(bool))
                    return new NativeSettingsPageToggle(method, instant: true);
                if (parameters.Length == 0) legacy = method;
            }
            return new NativeSettingsPageToggle(legacy, instant: false);
        }

        internal bool TryInvoke(object menu, bool visible, out Exception error)
        {
            if (!Available)
            {
                error = new MissingMethodException("StartMenu", Name(visible));
                return false;
            }
            try
            {
                _method.Invoke(menu, _arguments);
                error = null;
                return true;
            }
            catch (Exception failure)
            {
                error = RootCause(failure);
                return false;
            }
        }

        internal static Exception RootCause(Exception error)
        {
            while (error is TargetInvocationException invocation && invocation.InnerException != null)
                error = invocation.InnerException;
            return error;
        }

        private static string Name(bool visible) => visible ? "EnableSettingsMenu" : "DisableSettingsMenu";
    }
}
