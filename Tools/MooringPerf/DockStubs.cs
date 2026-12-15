// The stub models the managed result array only, not Unity scene enumeration cost.
global using Object = UnityEngine.Object;

namespace UnityEngine
{
    internal sealed class SpringJoint { }
    internal sealed class GameObject { internal bool activeInHierarchy = true; }
    internal static class Object
    {
        internal static long Queries;
        internal static GPButtonDockMooring[] Docks = Array.Empty<GPButtonDockMooring>();
        internal static T[] FindObjectsOfType<T>()
        {
            Queries++;
            return (T[])Docks.Clone();
        }
    }
}

internal sealed class GPButtonDockMooring
{
    internal readonly UnityEngine.GameObject gameObject = new();
    internal UnityEngine.SpringJoint spring;
    internal int Index;
}
