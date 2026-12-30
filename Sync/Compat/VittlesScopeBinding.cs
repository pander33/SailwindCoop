using System;
using System.IO;
using System.Runtime.CompilerServices;
using SailwindCoop.ModApi;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    internal static partial class VittlesCompat
    {
        private sealed class Seen { internal int Id, Prefab; internal bool Set, Positive; internal byte[] Payload; internal float Water; internal uint ConsumeCut; }
        private static ConditionalWeakTable<ShipItem, Seen> _seen = new ConditionalWeakTable<ShipItem, Seen>();
        private static ICoopModHandle _binding;
        private static void InstallScopeBinding(string version)
        {
            _binding = CoopModApi.RegisterMod(new ModRegistrationSpec { ModGuid = GalleyScopedItem.Guid, DisplayName = "Vittles item state",
                ModVersion = version, SchemaVersion = 1, Requirement = ModRequirementPolicy.ClientOptional, Flags = ModScopeWire.ScopeAwareRegistration });
            _binding.State.Bind(ModStateScope.Item, GalleyScopedItem.Key, new ModStateBinding {
                WaitForWriteClock = true, CanApply = k => TryBoundItem(k.ItemId, out _, out _),
                Capture = k => {
                    if (!TryBoundItem(k.ItemId, out var item, out var save)) throw new InvalidOperationException("Vittles item is not loaded.");
                    var bytes = CaptureState(item, save.instanceId, strict: true);
                    GalleyPotProfile? serving = NativeSoupSlice.IsPot(save.prefabIndex) && item.GetType() == typeof(ShipItemSoup) &&
                        item is ShipItemSoup pot && GalleyPotCompat.TryDescribe(pot, out var p) && p.Mode != 0 ? (GalleyPotProfile?)p : null;
                    return GalleyScopedItem.Pack(save.prefabIndex, Water(item), ItemSync.Instance.GalleyConsumeCut(save.instanceId), bytes, serving);
                },
                Apply = (k, bytes, elapsed) => {
                    if (bytes == null || !TryBoundItem(k.ItemId, out var item, out var save)) return;
                    if (!GalleyScopedItem.MatchesPrefab(bytes, save.prefabIndex)) return; // a re-authored used ID, never apply another prefab's recipe
                    byte[] data = GalleyScopedItem.Unpack(bytes, save.prefabIndex, out float savedWater, out uint savedConsume);
                    ApplyState(item, data, bound: true);
                    uint consume = ItemSync.Instance.GalleyConsumeCut(save.instanceId);
                    if (consume > savedConsume && item is ShipItemSoup pot) GalleyPotCompat.ProjectDrinks(pot, savedWater);
                    // Record the projection before a newly granted owner is allowed to write snapshots.
                    // Animal lastDay and fedUntil are absolute; the native hen tick catches them up.
                    var obs = _seen.GetOrCreateValue(item);
                    obs.Id = save.instanceId; obs.Prefab = save.prefabIndex; obs.Set = true; obs.Positive = data != null;
                    obs.Payload = CaptureState(item, save.instanceId, strict: true); obs.Water = Water(item); obs.ConsumeCut = consume;
                },
                Reset = () => _seen = new ConditionalWeakTable<ShipItem, Seen>()
            });
        }
        private static float Water(ShipItem item) => item is ShipItemSoup pot ? pot.currentWater : 0f;
        private static bool TryBoundItem(uint id, out ShipItem item, out SaveablePrefab save)
        {
            item = null; save = null;
            if (!Ready || _binding == null || id == 0 || id >= int.MaxValue ||
                !_binding.Entities.TryGetItem(id, out var obj) || obj == null) return false;
            item = obj.GetComponent<ShipItem>(); save = obj.GetComponent<SaveablePrefab>();
            return item != null && save != null && save.instanceId == (int)id && save.prefabIndex > 0;
        }
        private static bool Same(byte[] a, byte[] b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i=0;i<a.Length;i++) if (a[i] != b[i]) return false;
            return true;
        }

        // Called only after a successful native state capture. An unreadable or unloaded object never becomes a delete.
        private static void NoticeNativeCapture(ShipItem item, int id, byte[] wireData)
        {
            if (id <= 0 || _binding?.Authority.IsInSession != true || !Ready) return;
            bool boundOnly = HasBoundOnlyState(id);
            if (wireData == null && !boundOnly && (!_seen.TryGetValue(item, out var previous) || !previous.Positive)) return;
            var key = ModStateKeyRef.Item((uint)id);
            if (!_binding.Scopes.IsAuthorityFor(key)) return;
            var save = item.GetComponent<SaveablePrefab>();
            if (save == null || save.instanceId != id || save.prefabIndex <= 0 || ItemSync.Instance == null) return;
            var seen = _seen.GetOrCreateValue(item); float water = Water(item);
            uint cut = ItemSync.Instance.GalleyConsumeCut(id);
            var complete = boundOnly ? CaptureState(item, id, strict: true) : wireData;
            if (seen.Set && seen.Id == id && seen.Prefab == save.prefabIndex && seen.Water == water && seen.ConsumeCut == cut && Same(seen.Payload, complete)) return;
            if (!_binding.State.MarkChanged(key, GalleyScopedItem.Key)) return;
            seen.Id = id; seen.Prefab = save.prefabIndex; seen.Set = true; seen.Positive = complete != null;
            seen.Payload = complete; seen.Water = water; seen.ConsumeCut = cut;
        }
        // A crash between a recipe change and its first ordinary-pot sip must never restore the pre-recipe pot.
        // Wait for this exact scope revision before submitting, retaining the player's queued frame slices.
        internal static bool ConfirmedRecipe(ShipItemSoup pot, GalleyPotProfile serving, out uint revision)
        {
            revision = 0;
            var save = pot.GetComponent<SaveablePrefab>();
            if (_binding?.Authority.IsInSession != true || save == null || save.instanceId <= 0 || ItemSync.Instance == null) return false;
            uint id = (uint)save.instanceId, cut = ItemSync.Instance.GalleyConsumeCut(save.instanceId);
            byte[] data = CaptureState(pot, save.instanceId, strict: true);
            if (_binding.State.TryGetItem(id, GalleyScopedItem.Key, out byte[] value, out revision) && revision != 0 &&
                GalleyScopedItem.VerifiedServing(value, save.prefabIndex, pot.currentWater, serving))
            {
                var payload = new byte[value.Length - 9]; Buffer.BlockCopy(value, 9, payload, 0, payload.Length);
                if (GalleyScopedItem.MatchesPrefab(payload, save.prefabIndex))
                {
                    var stored = GalleyScopedItem.Unpack(payload, save.prefabIndex, out float basis, out uint savedCut);
                    if (Same(stored, data) && basis == pot.currentWater && cut == savedCut) return true;
                }
            }
            _binding.State.MarkChanged(ModStateKeyRef.Item(id), GalleyScopedItem.Key);
            return false;
        }
        private static bool HasBoundOnlyState(int id) => _thin?.Contains(id) == true || _drying?.Contains(id) == true;
        private static bool HasConfirmedBinding(ShipItem item, int id) => _binding?.Authority.IsInSession == true &&
            _seen.TryGetValue(item, out var seen) && seen.Set && seen.Id == id;
    }

    public sealed partial class ItemSync
    {
        internal bool TryGalleyHandAuthority(uint id, out bool own)
        {
            own = false;
            if (!_byInstanceId.TryGetValue((int)id, out var e) || e.Item == null || e.HolderNetId == 0) return false;
            own = e.HolderNetId == SessionGateway.LocalNetId(); return true;
        }
        internal uint GalleyConsumeCut(int id) => _byInstanceId.TryGetValue(id, out var e) ? e.NativeConsumeRevision : 0;
    }
}
