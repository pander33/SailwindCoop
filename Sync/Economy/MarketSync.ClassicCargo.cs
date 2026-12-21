using System;
using System.Collections;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class MarketSync
    {
        private readonly Dictionary<int, ClassicCargoEntry> _cargoView = new Dictionary<int, ClassicCargoEntry>();
        private readonly HashSet<uint> _cargoSubscribers = new HashSet<uint>();
        private readonly List<ClassicCargoEntry> _cargoUpdates = new List<ClassicCargoEntry>();
        private float _cargoScan, _cargoFull;
        private readonly ClassicEconomyReputation _personalFeeReputation = new ClassicEconomyReputation();
        private readonly Dictionary<uint, byte[]> _sentFeeLevels = new Dictionary<uint, byte[]>();
        private byte[] _classicFeeLevels;
        internal byte[] ClassicFeeLevels => CoopNet.IsP2PClient(ClassicTransport) ? _classicFeeLevels : null;
        internal void RefreshClassicFeeLevels() { _cargoFull = _cargoScan = 0f; }

        partial void ClearClassicCargo()
        {
            _cargoView.Clear();
            _cargoSubscribers.Clear();
            _cargoUpdates.Clear();
            _cargoScan = _cargoFull = 0f;
            _classicFeeLevels = null;
            _sentFeeLevels.Clear();
            _personalFeeReputation.Clear();
        }

        partial void TickClassicCargo()
        {
            var classic = ClassicTransport;
            if (classic == null || !EconomyOverhaulCompat.ClassicBatchReady ||
                !GameState.playing || GameState.currentlyLoading || Time.unscaledTime < _cargoScan) return;
            _cargoScan = Time.unscaledTime + ScanSecs;
            if (!CoopNet.IsP2PHost(classic))
            {
                // Spawn and save-id binding may trail the baseline. Only apply the provenance
                // fields; physical condition belongs to item state, finance to the loan mirror.
                if (CoopNet.IsP2PClient(classic) && ItemSync.Instance?.ClassicBatchHost == true)
                    foreach (var record in _cargoView.Values) EconomyOverhaulCompat.ApplyClassicCargo(record);
                return;
            }

            var ready = classic.ReadyClientIds(ModFeatures.ClassicEconomyBatch);
            if (ready.Length == 0)
            { _cargoSubscribers.Clear(); _cargoView.Clear(); _sentFeeLevels.Clear(); return; }
            bool full = Time.unscaledTime >= _cargoFull || !_cargoSubscribers.SetEquals(ready);
            SendClassicFeeLevels(classic, ready, full);
            _cargoUpdates.Clear();
            if (full) _cargoView.Clear();
            if (!EconomyOverhaulCompat.ScanClassicCargo(_cargoView, _cargoUpdates)) return;
            if (_cargoUpdates.Count == 0 && !full) return;
            for (int i = 0; i < _cargoUpdates.Count || (full && i == 0); i += ClassicCargoEntry.PageSize)
            {
                int count = Math.Min(ClassicCargoEntry.PageSize, _cargoUpdates.Count - i);
                var page = new ClassicCargoEntry[count];
                _cargoUpdates.CopyTo(i, page, 0, count);
                var msg = new EconomyStateMsg { ClassicCargo = page, ClassicCargoReset = full && i == 0 };
                foreach (uint id in ready) classic.SendToPlayer(id, msg, DeliveryMethod.ReliableOrdered);
            }
            if (full)
            {
                _cargoFull = Time.unscaledTime + FullSecs;
                _cargoSubscribers.Clear();
                _cargoSubscribers.UnionWith(ready);
            }
        }

        private void SendClassicFeeLevels(CoopNet classic, uint[] ready, bool full)
        {
            if (full) _sentFeeLevels.Clear();
            var personal = EconomyOverhaulCompat.ClassicPersonalRepReady
                ? classic.ReadyClientIds(ModFeatures.ClassicEconomyBatch | ModFeatures.ClassicEconomyPersonalFees)
                : Array.Empty<uint>();
            byte[] legacy = null;
            foreach (uint id in ready)
            {
                byte[] levels = Array.IndexOf(personal, id) >= 0
                    ? ReadClassicPersonalFeeLevels(classic, id)
                    : legacy ?? (legacy = EconomyOverhaulCompat.ReadClassicFeeLevels());
                if (levels == null || (_sentFeeLevels.TryGetValue(id, out var previous) && SameFeeLevels(levels, previous))) continue;
                if (classic.SendToPlayer(id, new EconomyStateMsg { ClassicFeeLevels = levels }, DeliveryMethod.ReliableOrdered))
                    _sentFeeLevels[id] = levels;
            }
        }

        internal byte[] ClassicPersonalFeeLevels(uint actor)
        {
            var classic = ClassicHost;
            if (classic == null) throw new InvalidOperationException("The Classic personal fee route is no longer active.");
            return ReadClassicPersonalFeeLevels(classic, actor);
        }

        private byte[] ReadClassicPersonalFeeLevels(CoopNet classic, uint actor) =>
            EconomyOverhaulCompat.ClassicFeeLevelsForPoints(_personalFeeReputation.Read(GameState.modData,
                actor, classic.AuthenticatedClassicSteamId(actor), EconomyOverhaulCompat.ClassicFeeAccounts));

        internal void AwardClassicReputation(IReadOnlyList<ClassicReputationDelta> deltas)
        {
            var classic = ClassicHost;
            if (deltas == null || classic == null) return;
            try
            {
                if (GameState.modData == null) GameState.modData = new Dictionary<string, string>();
                bool changed = false;
                foreach (uint id in classic.ReadyClientIds(ModFeatures.ClassicEconomyBatch))
                    changed |= _personalFeeReputation.Add(GameState.modData, id, classic.AuthenticatedClassicSteamId(id),
                        EconomyOverhaulCompat.ClassicFeeAccounts, deltas);
                if (changed) _cargoScan = 0f;
            }
            catch (Exception error) { Plugin.Logger.ReportError("[Markets] award Classic reputation", error, ref _failures); }
        }

        private static bool SameFeeLevels(byte[] a, byte[] b)
        {
            if (b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        partial void ReceiveClassicCargo(EconomyStateMsg message, ref bool handled)
        {
            var classic = ClassicTransport;
            if (message.ClassicFeeLevels != null)
            {
                handled = true;
                if (!CoopNet.IsP2PClient(classic) || ItemSync.Instance?.ClassicBatchHost != true ||
                    message.ClassicFeeLevels.Length != EconomyOverhaulCompat.ClassicFeeAccounts) return;
                bool first = _classicFeeLevels == null;
                if (SameFeeLevels(message.ClassicFeeLevels, _classicFeeLevels)) return;
                _classicFeeLevels = message.ClassicFeeLevels;
                if (first)
                {
                    bool personal = EconomyOverhaulCompat.ClassicPersonalRepReady &&
                        (classic.HostModFeatures & ModFeatures.ClassicEconomyPersonalFees) != 0;
                    Runtime.CoopBehaviour.Notice(personal
                        ? "Trade book fees use your reputation earned on this host. LAN reputation lasts for this connection."
                        : "Classic co-op trade books use the host's reputation for currency fees.");
                }
                EconomyOverhaulCompat.RefreshTradeBook();
                return;
            }
            if (message.ClassicCargo == null) return;
            handled = true;
            if (!CoopNet.IsP2PClient(classic) || ItemSync.Instance?.ClassicBatchHost != true) return;
            if (message.ClassicCargoReset) _cargoView.Clear();
            foreach (var entry in message.ClassicCargo) _cargoView[entry.Id] = entry;
            _cargoScan = 0f;
        }
    }

    internal static partial class EconomyOverhaulCompat
    {
        internal static bool ScanClassicCargo(Dictionary<int, ClassicCargoEntry> view, List<ClassicCargoEntry> updates)
        {
            if (_creditCargo == null) _creditCargo = Field("World", "Cargo");
            if (!(_creditCargo?.GetValue(null) is IDictionary records)) return false;
            foreach (DictionaryEntry pair in records)
            {
                var state = pair.Value;
                if (state == null || !(pair.Key is int id) || id <= 0) continue;
                var entry = new ClassicCargoEntry
                {
                    Id = id, Prefab = (int)Get(state, "prefab"),
                    Pressure = (double)Get(state, "fxPressure"), FxCurrency = (int)Get(state, "fxCurrency"),
                    Paid = (int)Get(state, "paid"), PaidCurrency = (int)Get(state, "paidCurrency"),
                    PaidPort = (int)Get(state, "paidPort"), OfficePort = (int)Get(state, "officePort"),
                };
                if (view.TryGetValue(id, out var previous) && entry.Equals(previous)) continue;
                view[id] = entry;
                updates.Add(entry);
            }
            return true;
        }

        internal static void ApplyClassicCargo(ClassicCargoEntry entry)
        {
            var item = ItemSync.Instance?.FindSharedItem(entry.Id, entry.Prefab);
            if (item == null) return;
            var save = item.GetComponent<SaveablePrefab>();
            if (save == null || save.instanceId != entry.Id || save.prefabIndex != entry.Prefab) return;
            if (_creditCargo == null) _creditCargo = Field("World", "Cargo");
            var records = _creditCargo?.GetValue(null) as IDictionary;
            var state = records?[entry.Id] ?? _batchTrack.Invoke(null, new object[] { item });
            if (state == null || (int)Get(state, "prefab") != entry.Prefab) return;
            Set(state, "fxCurrency", entry.FxCurrency); Set(state, "fxPressure", entry.Pressure);
            Set(state, "paid", entry.Paid); Set(state, "paidCurrency", entry.PaidCurrency);
            Set(state, "paidPort", entry.PaidPort); Set(state, "officePort", entry.OfficePort);
        }
    }
}
