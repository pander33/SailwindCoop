using System;
using System.Collections.Generic;
using System.Linq;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// The order that gives every shared button of a ship its network index. GPButtonTrapdoor.Awake moves the
    /// door to the end of the hull, and a door that is a shipyard option wakes only when it is first fitted.
    /// Hierarchy order would therefore depend on what each player saw fitted, so hatches go last, by name.
    /// </summary>
    internal static class SharedButtonOrder
    {
        internal static T[] Of<T>(List<T> hierarchy, Func<T, bool> isHatch, Func<T, string> name)
            => hierarchy.Where(b => !isHatch(b))
                .Concat(hierarchy.Where(isHatch).OrderBy(name, StringComparer.Ordinal)).ToArray();
    }
}
