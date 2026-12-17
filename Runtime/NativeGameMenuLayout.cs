using System;

namespace SailwindCoop.Runtime
{
    internal static class NativeGameMenuLayout
    {
        internal static bool IsSingleButtonTemplate(int nativeButtons, bool hasLabel) => nativeButtons == 1 && hasLabel;

        internal static T FindSettingsQuitButton<T>(T nativeButton, Func<string, T> find, Func<T, bool> isValid)
            where T : class
        {
            // StartMenu itself owns this reference. If it is absent or not a usable
            // template, accept only the two known layout paths, not a similarly named
            // control in another panel (e.g. the separate confirmation page).
            if (isValid(nativeButton)) return nativeButton;
            var direct = find("button quit");
            if (isValid(direct)) return direct;
            var mid = find("_panel mid/button quit");
            return isValid(mid) ? mid : null;
        }
    }
}
