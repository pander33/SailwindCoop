// Only Tick, Clear, Add and Snapshot are exercised. Game and patch APIs are deliberately inert.
using System.Reflection;
namespace UnityEngine
{
    public class Object
    {
        public static T[] FindObjectsOfType<T>() => Array.Empty<T>();
    }
    public sealed class Material { }
    public sealed class Renderer { public Material sharedMaterial; }
    public sealed class Light { public bool enabled; }
    public sealed class GameObject
    {
        public static long ActiveQueries;
        public bool Active = true;
        public bool activeInHierarchy { get { ActiveQueries++; return Active; } }
    }
    public struct Vector3
    {
        public static Vector3 operator -(Vector3 a, Vector3 b) => default;
        public float sqrMagnitude => 0;
    }
    public static class Time { public static float unscaledTime => 0; }
}
public class ShipItem
{
    public readonly UnityEngine.GameObject gameObject = new();
    public string name => "stub";
}
public sealed class ShipItemLight : ShipItem
{
    public float health, amount;
    public void OnLoad() { }
    public T[] GetComponentsInChildren<T>(bool includeInactive) => Array.Empty<T>();
}
public sealed class LightHalo
{
    public UnityEngine.Light light, copyColorLight;
    public T GetComponent<T>() where T : class => null;
    public T GetComponentInParent<T>() where T : class => null;
    public bool HaloActive() => false;
    public void ToggleHalo(bool enabled) { }
}
public sealed class ShipItemStove : ShipItem
{
    public float GetHeat() => 0;
    public ShipItemStove transform => this;
    public UnityEngine.Vector3 position => default;
}
public class PickupableItem { }
namespace HarmonyLib
{
    public sealed class Harmony
    {
        public void Patch(MethodInfo method, HarmonyMethod prefix = null, HarmonyMethod postfix = null) { }
    }
    public sealed class HarmonyMethod
    {
        public HarmonyMethod(MethodInfo method) { }
        public HarmonyMethod(Type type, string name) { }
    }
    public static class AccessTools
    {
        public delegate ref V FieldRef<T, V>(T instance);
        public static FieldRef<T, V> FieldRefAccess<T, V>(FieldInfo field) => null;
        public static FieldRef<T, V> FieldRefAccess<T, V>(string name) => null;
    }
}
namespace LiteNetLib { public class NetPeer { } }
namespace SailwindCoop.Net
{
    public class CoopNet { public CoopNet Clock => this; public long ServerTick => 1; }
    public class LightRequestMsg { }
    public class LightStateMsg { }
}
namespace SailwindCoop.Runtime
{
    public class PatchHookCatalog
    {
        public void Install(Type type, string name, Type[] args, Action<MethodInfo> install) { }
    }
    public static class PatchGuard { public static void Run(Action a, Action<Exception> fail) => a(); }
    public static class PatchHealth { public static void Report(string name, params object[] data) { } }
}
namespace SailwindCoop
{
    public class Plugin
    {
        public static Plugin Logger { get; } = new();
        public void LogInfo(string message) { }
        public void LogWarning(string message) { }
    }
}
namespace SailwindCoop.Sync
{
    public static class SessionGateway { public static bool IsConnected() => true; }
    public static class ItemComponents { public static bool HasActiveStoveFire(ShipItemStove stove) => false; }
    public static class ItemOperationCapture { public static bool Absorb() => false; }
    public static class InteractionContext { public static bool Suppressed => false; }
    public class ItemSync
    {
        public static ItemSync Instance => null;
        public void NotifyItemStateChanged(ShipItem light, string reason) { }
    }
}
