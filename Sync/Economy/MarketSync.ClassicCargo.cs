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
        private byte[] _classicFeeLevels;
        internal byte[] ClassicFeeLevels => _classicFeeLevels;
        internal void RefreshClassicFeeLevels() { _cargoFull = _cargoScan = 0f; }

        partial void ClearClassicCargo()
        {
            _cargoView.Clear();
            _cargoSubscribers.Clear();
            _cargoUpdates.Clear();
            _cargoScan = _cargoFull = 0f;
            _classicFeeLevels = null;
        }

        partial void TickClassicCargo()
        {
            if (SessionGateway.IsDedicatedActive || !EconomyOverhaulCompat.ClassicBatchReady ||
                !GameState.playing || GameState.currentlyLoading || Time.unscaledTime < _cargoScan) return;
            _cargoScan = Time.unscaledTime + ScanSecs;
            if (!SessionGateway.IsP2PHost(_net))
            {
                // Spawn and save-id binding may trail the baseline. Only apply the provenance
                // fields; physical condition belongs to item state, finance to the loan mirror.
                if (ItemSync.Instance?.ClassicBatchHost == true)
                    foreach (var record in _cargoView.Values) EconomyOverhaulCompat.ApplyClassicCargo(record);
                return;
            }

            var ready = _net.ReadyClientIds(ModFeatures.ClassicEconomyBatch);
            if (ready.Length == 0) { _cargoSubscribers.Clear(); _cargoView.Clear(); return; }
            bool full = Time.unscaledTime >= _cargoFull || !_cargoSubscribers.SetEquals(ready);
            byte[] levels = EconomyOverhaulCompat.ReadClassicFeeLevels();
            if (levels != null && (full || !SameFeeLevels(levels, _classicFeeLevels)))
            {
                var fees = new EconomyStateMsg { ClassicFeeLevels = levels };
                foreach (uint id in ready) _net.SendToPlayer(id, fees, DeliveryMethod.ReliableOrdered);
                _classicFeeLevels = levels;
            }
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
                foreach (uint id in ready) _net.SendToPlayer(id, msg, DeliveryMethod.ReliableOrdered);
            }
            if (full)
            {
                _cargoFull = Time.unscaledTime + FullSecs;
                _cargoSubscribers.Clear();
                _cargoSubscribers.UnionWith(ready);
            }
        }

        private static bool SameFeeLevels(byte[] a, byte[] b)
        {
            if (b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        partial void ReceiveClassicCargo(EconomyStateMsg message, ref bool handled)
        {
            if (message.ClassicFeeLevels != null)
            {
                handled = true;
                if (ItemSync.Instance?.ClassicBatchHost != true ||
                    message.ClassicFeeLevels.Length != EconomyOverhaulCompat.ClassicFeeAccounts) return;
                bool first = _classicFeeLevels == null;
                if (SameFeeLevels(message.ClassicFeeLevels, _classicFeeLevels)) return;
                _classicFeeLevels = message.ClassicFeeLevels;
                if (first) Runtime.CoopBehaviour.Notice("Classic co-op trade books use the host's reputation for currency fees.");
                EconomyOverhaulCompat.RefreshTradeBook();
                return;
            }
            if (message.ClassicCargo == null) return;
            handled = true;
            if (ItemSync.Instance?.ClassicBatchHost != true) return;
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
