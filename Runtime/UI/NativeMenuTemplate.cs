using System;

namespace SailwindCoop.Runtime
{
    internal static class NativeMenuTemplate
    {
        internal static T ResolveSettingsQuit<T>(T nativeQuit, Func<string, T> find, Predicate<T> isUsable) where T : class
        {
            if (isUsable(nativeQuit)) return nativeQuit;

            // 1.0.3 moved Quit Game into the central settings panel. Only fall back to
            // these exact paths; the title and quit confirmation have their own Quit buttons.
            T candidate = find("_panel mid/button quit");
            if (isUsable(candidate)) return candidate;
            candidate = find("button quit");
            return isUsable(candidate) ? candidate : null;
        }
    }
}
