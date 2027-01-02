using System;
using System.Collections.Generic;
using System.Reflection;
using SailwindCoop.Net;

// Only the surrounding shell is simulated. The real patch callbacks, admission, registry,
// grant confirmation and template validation are compiled into this smoke executable.
namespace HarmonyLib
{
    internal static class Priority { public const int First = 800, Last = 0; }
    internal static class AccessTools { public static MethodInfo Method(Type type, string name) => throw new NotSupportedException(); }
    internal class HarmonyMethod { public HarmonyMethod(Type type, string name) { } public int priority; }
    internal class Patch { public MethodInfo PatchMethod { get; set; } }
    internal class Harmony
    {
        internal static Harmony GetPatchInfo(MethodInfo method) => null;
        internal Patch[] Prefixes = Array.Empty<Patch>(), Postfixes = Array.Empty<Patch>(),
            Transpilers = Array.Empty<Patch>(), Finalizers = Array.Empty<Patch>(), ILManipulators = Array.Empty<Patch>();
        public void Patch(MethodInfo method, HarmonyMethod prefix, HarmonyMethod postfix = null, HarmonyMethod finalizer = null) => throw new NotSupportedException();
        public Harmony CreateProcessor(MethodInfo method) => throw new NotSupportedException();
        public void Patch() => throw new NotSupportedException();
    }
}

namespace UnityEngine.SceneManagement
{
    internal struct Scene { }
    internal enum LoadSceneMode { Single, Additive }
    internal static class SceneManager { internal static Action<Scene, LoadSceneMode> sceneLoaded; }
}

namespace SailwindCoop.WorldServer
{
    internal static class VanillaItemCatalog { internal static readonly Dictionary<int, object> Items = new(); }
}

namespace SailwindCoop
{
    internal static class Plugin { internal static Log Logger => null; }
    internal class Log { public void LogWarning(string message) { } public void LogInfo(string message) { } }
}

namespace SailwindCoop.Runtime
{
    internal class CoopBehaviour : UnityEngine.NativeObject
    {
        internal static readonly CoopBehaviour Instance = new();
        internal bool RestoringHostThisGamePrefabs;
    }
}

namespace SailwindCoop.Sync
{
    internal static class ClientPrefabScanner { internal static string ResolvePatchOwner(HarmonyLib.Patch patch) => throw new NotSupportedException(); }
    internal static class KemyNavigationCompat { internal static bool Ready() => false; }
    internal static class PlayerHomeCompat { internal static bool DeedsReady => false; }
    internal static class RadRefinementsCompat { internal static bool KnifeCutReady; }
}

namespace SailwindCoop.Net
{
    internal static partial class KemyNavigationWire
    {
        internal const string Guid = "fixture.nav";
        internal const uint ModId = 2, Flag = 0x2000;
        internal static ModRegistrationRecord ProvenRegistration() => throw new NotSupportedException();
        internal static bool Matches(ModRegistrationRecord row) => false;
        internal static bool AllowsImport(NegotiatedModApiEntry[] rows) => false;
    }
    internal static partial class ModConsumable
    {
        internal const string ModGuid = "fixture.flares";
        internal const uint ModId = 3, Schema = 2, PrefabFingerprint = 100, NegotiatedFlag = 0x40;
        internal const uint WorldContentRegistrationFlag = 0x80, WorldContentNegotiatedFlag = 0x80;
        internal static bool IsCompatible(ModRegistrationRecord row) => false;
    }
    // The smoke record uses raw requirement values; the linked RadKnifeWood contract
    // compares its optional requirement and hashes the actual adapter GUID.
    internal static class ModRequirementPolicy { internal const uint ClientOptional = 0; }
    internal static class ModIdHasher
    {
        internal static uint ComputeModId(string guid)
        {
            uint crc = Crc32.Compute(System.Text.Encoding.UTF8.GetBytes(guid.Trim().ToLowerInvariant()));
            return crc == 0 ? 1u : crc;
        }
    }
    internal static class HelloExtMsg { internal const int MaxClientModApis = 64, MaxCapabilities = 128; }
    internal static class ModScopeWire { internal const uint SelfSyncedRegistration = 4, ScopeAwareRegistration = 8; }
    internal static class ModWorldOperationWire { internal const uint RegistrationFlag = 16; }
    internal class ModCapabilityEntry { public string Guid, Version; public ulong FeatureFlags; }
    internal class ModRegistrationRecord
    {
        public string ModGuid, ModVersion, DisplayName;
        public uint ModId, SchemaVersion, Requirement, Flags, ConfigFingerprint, PrefabFingerprint;
        public bool SynchronizesItself { get; set; }
    }
    internal class NegotiatedModApiEntry { public uint ModId, SchemaVersion, NegotiatedFlags, Requirement; }
    internal class CrewRosterStateMsg { public Guid LocalPlayerId = Guid.Empty, CrewId = Guid.Empty; public CrewFixtureMember[] Members = Array.Empty<CrewFixtureMember>(); }
    internal class CrewFixtureMember { public Guid PlayerId = Guid.Empty; }
}

namespace SailwindCoop.ModApi
{
    internal interface ICoopModHandle { uint ModId { get; } string ModGuid { get; } }
    internal sealed class ModHandle : ICoopModHandle
    {
        public uint ModId { get; }
        public string ModGuid { get; }
        public ModHandle(uint id = 1, string guid = "fixture.tools") { ModId = id; ModGuid = guid; }
        public uint SchemaVersion => 1;
        public readonly ModRegistrationRecord Spec = new() { ModVersion = "1.0", Requirement = 2, ConfigFingerprint = 456 };
    }

    internal static partial class ModApiRuntime
    {
        private const uint RetiredFixtureRegistration = 32;
        private static readonly object Sync = new();
        internal static bool IsInSession, _sessionActiveFlag;
        internal static Action OnRebindHook;
        internal static readonly ModHandle Owner = new();
        private static readonly List<ModHandle> OrderedHandles = new() { Owner };
        private static readonly Dictionary<uint,ModHandle> HandlesById = new() { [Owner.ModId] = Owner };
        private static readonly Dictionary<string,ModHandle> HandlesByGuid = new() { [Owner.ModGuid] = Owner };
        private static readonly Dictionary<uint,ContentPackage> ContentMods = new();
        private sealed class ContentPackage
        {
            public bool TemplatesRegistered;
            public uint Fingerprint = 789;
            public Dictionary<int,ContentSlot> Slots = new();
        }
        private sealed class ContentSlot
        {
            public UnityEngine.GameObject Template;
            public string TemplateName;
            public Type ItemType;
            public bool IsBox => true;
            public int Capacity => 8;
        }
        internal static void ResetFixture()
        {
            Owner.Spec.PrefabFingerprint = 0;
            OrderedHandles.RemoveAll(h => !ReferenceEquals(h, Owner));
            HandlesById.Remove(RadKnifeWood.Mod);
            HandlesByGuid.Remove(RadKnifeWood.Adapter);
            SailwindCoop.Sync.RadRefinementsCompat.KnifeCutReady = false;
            IsInSession = _sessionActiveFlag = Runtime.CoopBehaviour.Instance.RestoringHostThisGamePrefabs = false;
            Runtime.CoopBehaviour.Instance.Destroyed = false;
            ContentMods.Clear();
            FailedLegacyBindings.Clear();
            OnRebindHook = null;
        }
        internal static void FixturePackage(UnityEngine.GameObject template, bool registered = true)
        {
            var package = new ContentPackage { TemplatesRegistered = registered };
            package.Slots.Add(template.Save.prefabIndex, new ContentSlot {
                Template = template, TemplateName = template.name, ItemType = template.Item.GetType()
            });
            ContentMods[Owner.ModId] = package;
            Owner.Spec.PrefabFingerprint = package.Fingerprint;
        }
        internal static uint DepartureFingerprint() => BuildRegistrationRecords(false)[0].PrefabFingerprint;
        internal static ModRegistrationRecord[] FixtureDepartureRecords() => BuildRegistrationRecords(false);
        internal static ModHandle FixtureRadKnife()
        {
            var handle = new ModHandle(RadKnifeWood.Mod, RadKnifeWood.Adapter);
            handle.Spec.Flags = RadKnifeWood.Flag;
            handle.Spec.ModVersion = "1.10.0";
            handle.Spec.PrefabFingerprint = RadKnifeWood.Fingerprint;
            handle.Spec.Requirement = ModRequirementPolicy.ClientOptional;
            OrderedHandles.Add(handle);
            HandlesById.Add(handle.ModId, handle);
            HandlesByGuid.Add(handle.ModGuid, handle);
            return handle;
        }
        private static bool HasConsumableRegistration(string guid) => false;
        private static bool VerifiedConsumableStock() => false;
        private static void RebindConsumableTemplatesLocked(PrefabsDirectory directory) => OnRebindHook?.Invoke();
        private static void RebindWorldContentPackagesLocked(PrefabsDirectory directory) { }
    }
}
