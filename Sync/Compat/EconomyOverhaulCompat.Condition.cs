using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static partial class EconomyOverhaulCompat
    {
        internal static bool CargoConditionReady { get => _cargoConditionReady && ModApi.ModSyncOwnership.AdapterMayRun(Guid); private set => _cargoConditionReady = value; }
        private static bool _cargoConditionReady;

        private static class Physical
        {
            internal static FieldInfo Cargo, Id, Prefab, Health, Impact, Exposure, Fragile, Opened;
            internal static FieldInfo State, Wetting, Drying, Cover, Ready, Loading;
            internal static MethodInfo Track, ResetClock, Hint, Appearance;
            internal static readonly Dictionary<int, Sample> Samples = new Dictionary<int, Sample>();

            internal sealed class Sample
            {
                internal int Prefab;
                internal EoCargoCondition Row;
                internal object AppliedState;
                internal bool Follower;
            }

            internal static bool Bind()
            {
                if (_assembly.GetName().Version != new Version(1, 2, 4, 0)) return false;
                var type = T("CargoCondition");
                if (type == null) return false;
                Cargo = Field("World", "Cargo");
                Ready = Field("World", "Ready");
                Loading = Field("World", "Loading");
                Id = Field("CargoState", "id"); Prefab = Field("CargoState", "prefab");
                Health = Field("CargoState", "health"); Impact = Field("CargoState", "impact");
                Exposure = Field("CargoState", "exposure"); Fragile = Field("CargoState", "fragile");
                Opened = Field("CargoState", "opened");
                State = Field("CargoCondition", "state");
                Wetting = Field("CargoCondition", "<Wetting>k__BackingField");
                Drying = Field("CargoCondition", "<Drying>k__BackingField");
                Cover = Field("CargoCondition", "coveredFraction");
                Track = AccessTools.Method(type, "Track", new[] { typeof(ShipItem) });
                ResetClock = AccessTools.Method(type, "ResetConditionClock", Type.EmptyTypes);
                Hint = AccessTools.Method(type, "RefreshHint", Type.EmptyTypes);
                Appearance = AccessTools.Method(type, "RefreshAppearance", Type.EmptyTypes);
                return Cargo?.IsStatic == true && typeof(IDictionary).IsAssignableFrom(Cargo.FieldType) &&
                    Ready?.FieldType == typeof(bool) && Loading?.FieldType == typeof(bool) &&
                    Id?.FieldType == typeof(int) && Prefab?.FieldType == typeof(int) && Exposure?.FieldType == typeof(int) &&
                    Health?.FieldType == typeof(float) && Impact?.FieldType == typeof(float) &&
                    Fragile?.FieldType == typeof(bool) && Opened?.FieldType == typeof(bool) &&
                    Wetting?.FieldType == typeof(bool) && Drying?.FieldType == typeof(bool) &&
                    Cover?.FieldType == typeof(float) && State?.FieldType == T("CargoState") &&
                    Track?.IsStatic == true && Track.ReturnType == State.FieldType &&
                    ResetClock != null && Hint != null && Appearance != null &&
                    Field("CargoCondition", "save")?.FieldType == typeof(SaveablePrefab) &&
                    Field("CargoCondition", "item")?.FieldType == typeof(ShipItem);
            }
        }

        private static void ApplyPhysical(Harmony harmony, ref int ok, ref int total)
        {
            try
            {
                if (!Physical.Bind()) return;
                total += 2;
                bool update = Patch(harmony, "CargoCondition", "LateUpdate", prefix: nameof(BeforeConditionTick));
                bool hit = Patch(harmony, "CargoCondition", "HullHit", prefix: nameof(BeforeConditionHit));
                if (update) ok++;
                if (hit) ok++;
                CargoConditionReady = update && hit;
            }
            catch (Exception ex) { Fault("cargo condition binding", ex); }
        }

        // Physics follows the item's bubble, never the global market authority.
        private static bool ConditionSession(CoopNet net) => CargoConditionReady &&
            (SessionGateway.IsDedicatedActive
                ? CoopBehaviour.Instance?.Dedicated?.SupportsVerifiedCargoCondition == true
                : CoopNet.IsP2PHost(net) ? ClassicP2PReady :
                    SessionGateway.HasRemoteModFeature(ModFeatures.EconomyOverhaul | ModFeatures.EconomyCargoCondition124));

        private static bool BeforeConditionHit()
        {
            var net = CoopBehaviour.Instance?.Net;
            return !ConditionSession(net) || !SessionGateway.IsBubbleMember();
        }

        internal static void ClearConditions() => Physical.Samples.Clear();
        internal static void ForgetCondition(int id) => Physical.Samples.Remove(id);

        // A bootstrap can precede EO.Load and the Unity components. Keep the
        // latest accepted sample until the native record is ready, including for
        // the first leader after a restart. No instance IDs cross session teardown.
        internal static void ReceiveCondition(int id, int prefab, float[] values, ShipItem item = null)
        {
            if (!CargoConditionReady || id == 0 || !EoCargoCondition.TryRead(values, out var row) ||
                !ConditionSession(CoopBehaviour.Instance?.Net)) return;
            if (!Physical.Samples.TryGetValue(id, out var sample))
                Physical.Samples[id] = sample = new Physical.Sample();
            if (sample.Prefab != prefab || !sample.Row.Matches(values)) sample.AppliedState = null;
            sample.Prefab = prefab; sample.Row = row;
            if (item == null) return;
            try
            {
                var component = item.GetComponent(Physical.State.DeclaringType);
                if (component != null) ProjectCondition(item, component, id, prefab, sample);
            }
            catch (Exception ex) { Fault("cargo projection", ex); }
        }

        private static bool BeforeConditionTick(object __instance, ShipItem ___item, SaveablePrefab ___save)
        {
            var net = CoopBehaviour.Instance?.Net;
            if (!ConditionSession(net) || ___item == null || ___save == null) return true;
            bool follower = SessionGateway.IsBubbleMember() && ItemSync.Instance != null &&
                ItemSync.Instance.IsRemoteSimulationItem(___item);
            int id = ___save.instanceId;
            try
            {
                if (Physical.Samples.TryGetValue(id, out var sample) && sample.Prefab == ___save.prefabIndex)
                {
                    if (sample.AppliedState == null || !ReferenceEquals(Physical.State.GetValue(__instance), sample.AppliedState))
                        ProjectCondition(___item, __instance, id, ___save.prefabIndex, sample);
                    if (follower) sample.Follower = true;
                    else if (SessionGateway.IsBubbleLeader() && sample.AppliedState != null)
                    {
                        if (sample.Follower) Physical.ResetClock.Invoke(__instance, null);
                        Physical.Samples.Remove(id);
                    }
                }
            }
            catch (Exception ex) { Fault("cargo tick", ex); }
            return !follower;
        }

        private static void ProjectCondition(ShipItem item, object component, int id, int prefab, Physical.Sample sample)
        {
            if (!(bool)Physical.Ready.GetValue(null) || (bool)Physical.Loading.GetValue(null)) return;
            object native = Physical.Track.Invoke(null, new object[] { item });
            if (native == null || (int)Physical.Id.GetValue(native) != id || (int)Physical.Prefab.GetValue(native) != prefab ||
                ReferenceEquals(sample.AppliedState, native)) return;
            var row = sample.Row;
            Physical.Health.SetValue(native, row.Health);
            Physical.Impact.SetValue(native, row.Impact);
            Physical.Exposure.SetValue(native, row.Exposure);
            Physical.Fragile.SetValue(native, row.Fragile);
            Physical.Opened.SetValue(native, row.Opened);
            Physical.Wetting.SetValue(component, row.Wetting);
            Physical.Drying.SetValue(component, row.Drying);
            Physical.Cover.SetValue(component, row.Cover);
            Physical.ResetClock.Invoke(component, null);
            sample.AppliedState = native;
            Physical.Hint.Invoke(component, null);
            Physical.Appearance.Invoke(component, null);
        }

        internal static float[] CaptureCondition(CoopNet net, ShipItem item, int id, int prefab, float[] previous)
        {
            if (!ConditionSession(net) || !SessionGateway.IsBubbleLeader() || id == 0 || prefab <= 0 ||
                prefab > ushort.MaxValue) return Array.Empty<float>();
            try
            {
                if (!(Physical.Cargo.GetValue(null) is IDictionary cargo) ||
                    !(bool)Physical.Ready.GetValue(null) || (bool)Physical.Loading.GetValue(null)) return Array.Empty<float>();
                var native = cargo[id];
                // A server-approved free-world spawn does not traverse EO's
                // native trade checkout. Ask EO to register its Good when it
                // has not seen this item yet, honoring its CargoGood filter and
                // tombstones. Never invent pristine condition on the server.
                if (native == null && item.sold && item.GetComponent<Good>() != null)
                    native = Physical.Track.Invoke(null, new object[] { item });
                if (native == null || (int)Physical.Id.GetValue(native) != id ||
                    (int)Physical.Prefab.GetValue(native) != prefab) return Array.Empty<float>();
                var component = item.GetComponent(Physical.State.DeclaringType);
                if (component == null) return Array.Empty<float>();
                if (Physical.Samples.TryGetValue(id, out var pending) && pending.Prefab == prefab)
                {
                    ProjectCondition(item, component, id, prefab, pending);
                    if (pending.AppliedState == null) return Array.Empty<float>();
                }
                int exposure = (int)Physical.Exposure.GetValue(native);
                if (exposure < 0 || exposure > 2) return Array.Empty<float>();
                byte flags = (byte)(exposure | ((bool)Physical.Fragile.GetValue(native) ? 4 : 0) |
                    ((bool)Physical.Opened.GetValue(native) ? 8 : 0) | ((bool)Physical.Wetting.GetValue(component) ? 16 : 0) |
                    ((bool)Physical.Drying.GetValue(component) ? 32 : 0));
                var row = new EoCargoCondition((float)Physical.Health.GetValue(native), (float)Physical.Impact.GetValue(native),
                    flags, (float)Physical.Cover.GetValue(component));
                if (row.Valid) return row.Matches(previous) ? previous : row.Append(null);
            }
            catch (Exception ex) { Fault("cargo capture", ex); }
            return Array.Empty<float>();
        }
    }
}
