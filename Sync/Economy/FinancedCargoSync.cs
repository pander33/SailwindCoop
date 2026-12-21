using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>Option A: the host's current loan cargo, including loans made after a guest joined.</summary>
    public sealed class FinancedCargoSync
    {
        public static FinancedCargoSync Instance { get; private set; }
        private readonly CoopNet _classicNet;
        private readonly HashSet<int> _ids = new HashSet<int>();
        private readonly HashSet<int> _scanned = new HashSet<int>();
        private readonly HashSet<int> _inherited = new HashSet<int>();
        private bool _received, _enabled;
        private float _scanAt;
        private ulong _epoch, _revision;
        private float _retryAt;
        private readonly Dictionary<int, CargoLoanTerms> _mine = new Dictionary<int, CargoLoanTerms>();
        // Native creation can precede the acknowledgment or an authority change.
        // Keep unresolved local evidence separate from the server's view of collateral.
        private readonly Dictionary<int, CargoLoanTerms> _opening = new Dictionary<int, CargoLoanTerms>();
        private readonly Dictionary<int, CargoLoanTerms> _closing = new Dictionary<int, CargoLoanTerms>();
        private FinancedCargoMsg _pending;

        internal bool OwnerBound => _revision != 0 && (SessionGateway.IsDedicatedPlaying || SessionGateway.IsDedicatedCatchingUp);

        internal bool CanOpen(int count) => !OwnerBound || (EconomyOverhaulCompat.NativeLoansReady &&
            _pending == null && _opening.Count == 0 && count > 0 && count <= FinancedCargoMsg.Limit - _ids.Count);

        internal sealed class Origination
        {
            private readonly FinancedCargoSync _sync;
            private readonly HashSet<int> _before;
            private readonly ulong _epoch;

            internal Origination(FinancedCargoSync sync, HashSet<int> before)
            {
                _sync = sync;
                _before = before;
                _epoch = sync._epoch;
            }

            internal void Complete()
            {
                var sync = _sync;
                if (!ReferenceEquals(Instance, sync) || !sync.OwnerBound || sync._epoch != _epoch ||
                    !EconomyOverhaulCompat.ReadFinanced(sync._scanned)) return;

                // Only a new row observed during the native loan action can be
                // published. Late-loaded, restored, and pruned rows are never
                // promoted by the periodic sender or a leader change alone.
                foreach (int id in sync._scanned)
                    if (!_before.Contains(id) && !sync._ids.Contains(id) && !sync._opening.ContainsKey(id) &&
                        sync._opening.Count < FinancedCargoMsg.Limit && EconomyOverhaulCompat.TryLoan(id, out var terms))
                        sync._opening.Add(id, terms);
                sync.Tick(force: true);
            }
        }

        internal bool TryBeginOrigination(int count, out Origination capture)
        {
            capture = null;
            if (!OwnerBound || !SessionGateway.IsEconomyAuthority() || !CanOpen(count)) return false;
            var before = new HashSet<int>();
            if (!EconomyOverhaulCompat.ReadFinanced(before)) return false;
            capture = new Origination(this, before);
            return true;
        }

        internal bool CanSettle(int id) => OwnerBound && SessionGateway.IsEconomyAuthority() &&
            !_closing.ContainsKey(id) && _mine.TryGetValue(id, out var expected) &&
            EconomyOverhaulCompat.TryLoan(id, out var native) && native.Equals(expected);

        internal void ConfirmClose(int id)
        {
            if (!OwnerBound || !_mine.TryGetValue(id, out var terms)) return;
            _closing[id] = terms;
            _scanAt = 0;
        }

        // Do not infer settlement from a missing native object: unloading,
        // disconnection and leader changes can all produce an empty scan.
        private void PublishLoans()
        {
            if (!EconomyOverhaulCompat.NativeLoansReady) return;
            if (_pending != null && Time.unscaledTime < _retryAt) return;
            if (_pending == null)
            {
                var added = new List<CargoLoanTerms>();
                foreach (var t in _opening.Values)
                    if (!_ids.Contains(t.Id) && EconomyOverhaulCompat.TryLoan(t.Id, out var native) && native.Equals(t))
                        added.Add(t);

                var closed = new List<CargoLoanTerms>();
                foreach (var t in _closing.Values)
                    if (_mine.TryGetValue(t.Id, out var row) && row.Equals(t))
                        closed.Add(t);

                if (added.Count == 0 && closed.Count == 0) return;
                if (_ids.Count + added.Count - closed.Count > FinancedCargoMsg.Limit) return;
                _pending = new FinancedCargoMsg { Enabled = true, WorldEpoch = _epoch, Revision = _revision,
                    Owned = added.ToArray(), Closed = closed.ToArray() };
            }
            _retryAt = Time.unscaledTime + 2f;
            SessionGateway.SendMod(_pending, ModFeatures.EconomyOverhaul, DeliveryMethod.ReliableOrdered);
        }

        private void ReceiveLoanView(FinancedCargoMsg msg)
        {
            if ((!SessionGateway.IsDedicatedPlaying && !SessionGateway.IsDedicatedCatchingUp) ||
                !EconomyOverhaulCompat.FinanceReady || !msg.Enabled || msg.WorldEpoch == 0 ||
                msg.Closed.Length != 0 || msg.Revision < _revision || (_epoch != 0 && msg.WorldEpoch != _epoch) ||
                !SessionGateway.HasRemoteModFeature(ModFeatures.DedicatedFinancedCargo124)) return;

            var locked = new HashSet<int>();
            foreach (int id in msg.InstanceIds) if (id <= 0 || !locked.Add(id)) return;
            var mine = new Dictionary<int, CargoLoanTerms>();
            foreach (var t in msg.Owned)
            {
                if (!t.Valid || !locked.Contains(t.Id) || mine.ContainsKey(t.Id)) return;
                mine.Add(t.Id, t);
            }
            if (msg.Revision == _revision)
            {
                if (!_ids.SetEquals(locked) || _mine.Count != mine.Count) return;
                foreach (var pair in mine)
                    if (!_mine.TryGetValue(pair.Key, out var known) || !known.Equals(pair.Value)) return;
            }

            // Only a positive owner+terms acknowledgment confirms a local
            // open. An owner-filtered view never edits native EO data.
            foreach (var pair in mine)
                if (_opening.TryGetValue(pair.Key, out var t) && pair.Value.Equals(t))
                    _opening.Remove(pair.Key);
            if (msg.Revision > _revision)
                foreach (int id in new List<int>(_closing.Keys))
                    if (!locked.Contains(id)) _closing.Remove(id);

            _received = _enabled = true;
            _epoch = msg.WorldEpoch;
            _revision = msg.Revision;
            _ids.Clear(); _ids.UnionWith(locked);
            _mine.Clear();
            foreach (var t in msg.Owned) _mine.Add(t.Id, t);
            _pending = null; // Only the packet is obsolete; unsettled evidence survives.
        }
        internal FinancedCargoSync() : this(null) { }
        public FinancedCargoSync(CoopNet net) { _classicNet = net; Instance = this; }

        private CoopNet ClassicHost => CoopBehaviour.Instance?.HasDedicatedSceneOrTransition != true &&
            CoopNet.IsP2PHost(_classicNet) ? _classicNet : null;

        internal bool Blocks(ShipItem item)
        {
            if (!SessionGateway.CanReceiveModState() || !EconomyOverhaulCompat.Present ||
                !SessionGateway.HasRemoteModFeature(ModFeatures.EconomyOverhaul) || item == null) return false;
            if (SessionGateway.AtomicCargoCredit)
            {
                var collateral = item.GetComponent<SaveablePrefab>();
                return !_received || (collateral != null && _ids.Contains(collateral.instanceId));
            }
            if (OwnerBound)
            {
                var prefab = item.GetComponent<SaveablePrefab>();
                if (prefab == null) return false;
                int id = prefab.instanceId;
                return _ids.Contains(id) ? !CanSettle(id) :
                    _opening.ContainsKey(id) || _closing.ContainsKey(id) || EconomyOverhaulCompat.LocalFinanced(item);
            }
            if (SessionGateway.IsEconomyAuthority())
            {
                var financed = item.GetComponent<SaveablePrefab>();
                return financed != null && _inherited.Contains(financed.instanceId);
            }
            if (!_received) return EconomyOverhaulCompat.LocalFinanced(item);
            if (!_enabled || _ids.Count == 0) return false;
            var save = item.GetComponent<SaveablePrefab>();
            return save != null && _ids.Contains(save.instanceId);
        }

        public void Tick(bool force = false)
        {
            if (SessionGateway.AtomicCargoCredit || !SessionGateway.IsEconomyAuthority() || !EconomyOverhaulCompat.Present ||
                !GameState.playing || GameState.currentlyLoading) return;
            if (!force && Time.unscaledTime < _scanAt) return;
            _scanAt = Time.unscaledTime + .25f;
            if (SessionGateway.IsDedicatedPlaying)
            {
                if (OwnerBound) { PublishLoans(); return; }
                if (!EconomyOverhaulCompat.ReadFinanced(_scanned)) return;
                // A promoted peer can know about a loan before its native record is present.
                // Keep that cargo protected until EO can manage the active loan itself.
                _inherited.ExceptWith(_scanned);
                _scanned.UnionWith(_inherited);
                if (!RememberScan()) return;
                SessionGateway.SendMod(Snapshot(), ModFeatures.EconomyOverhaul, DeliveryMethod.ReliableOrdered);
                return;
            }
            var classic = ClassicHost;
            if (classic == null) return;
            var ready = classic.ReadyClientIds(ModFeatures.EconomyOverhaul);
            if (ready.Length == 0) return;
            if (!EconomyOverhaulCompat.ReadFinanced(_scanned)) return;
            if (!RememberScan()) return;
            var msg = Snapshot();
            foreach (uint id in ready) classic.SendToPlayer(id, msg, DeliveryMethod.ReliableOrdered);
        }

        public void SendBaseline(NetPeer peer)
        {
            var classic = ClassicHost;
            if (classic == null || !EconomyOverhaulCompat.Present ||
                !SessionGateway.HasPeerModFeature(ModFeatures.EconomyOverhaul) ||
                !EconomyOverhaulCompat.ReadFinanced(_scanned)) return;
            var msg = Snapshot();
            peer.Send(msg, DeliveryMethod.ReliableOrdered);
            // Keep the joining peer and existing peers on the same change-only base.
            if (!RememberScan()) return;
            uint joining = classic.PlayerNetIdForPeer(peer);
            foreach (uint id in classic.ReadyClientIds(ModFeatures.EconomyOverhaul))
                if (id != joining) classic.SendToPlayer(id, msg, DeliveryMethod.ReliableOrdered);
        }

        private bool RememberScan()
        {
            if (_received && _enabled && _ids.SetEquals(_scanned)) return false;
            _received = _enabled = true;
            _ids.Clear(); _ids.UnionWith(_scanned);
            return true;
        }

        private FinancedCargoMsg Snapshot()
        {
            var ids = new int[_scanned.Count];
            _scanned.CopyTo(ids);
            return new FinancedCargoMsg { Enabled = true, InstanceIds = ids };
        }

        public void Receive(FinancedCargoMsg msg)
        {
            if (!SessionGateway.CanReceiveModState() || msg == null || !EconomyOverhaulCompat.Present ||
                !SessionGateway.HasRemoteModFeature(ModFeatures.EconomyOverhaul)) return;
            if (SessionGateway.AtomicCargoCredit)
            {
                if (msg.Revision != 0 || !msg.Enabled) return;
                _received = _enabled = true;
                _ids.Clear(); _ids.UnionWith(msg.InstanceIds);
                return;
            }
            if (msg.Revision != 0) { ReceiveLoanView(msg); return; }
            if (OwnerBound || (!SessionGateway.IsDedicatedCatchingUp && SessionGateway.IsEconomyAuthority())) return;
            _received = true; _enabled = msg.Enabled;
            _ids.Clear(); _ids.UnionWith(msg.InstanceIds);
            EconomyOverhaulCompat.ClearSettledLoans(_ids);
        }

        public void OnEconomyAuthorityChanged(bool isAuthority)
        {
            _inherited.Clear();
            _scanned.Clear();
            _scanAt = 0f;
            _pending = null; // Rebuild deltas at the next valid baseline; do not lose local evidence.
            if (isAuthority)
            {
                if (_received && _enabled) _inherited.UnionWith(_ids);
                Tick(force: true);
            }
        }

        public void Clear()
        {
            _epoch = _revision = 0;
            _mine.Clear();
            _opening.Clear();
            _closing.Clear();
            _pending = null;
            _ids.Clear();
            _scanned.Clear();
            _inherited.Clear();
            _received = _enabled = false;
            _scanAt = 0;
        }
    }
}
