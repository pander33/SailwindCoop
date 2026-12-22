using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.ModApi
{
    /// <summary>One authoritative change to shared items, the local player's wallet and mod state.</summary>
    public interface IModWorldOperations
    {
        /// <summary>True on the game thread after entering a WorldServer world that supports this mod's operations.
        /// Not available in Solo: the native save path cannot commit all of these effects together.</summary>
        bool IsAvailable { get; }

        /// <summary>
        /// Builds and queues one operation. Use a new request ID for each player-authorized operation and keep it
        /// with its world and player profile until a definitive receipt is recovered, including across restarts.
        /// False means nothing was queued. Timeout, disconnect, Pending and UnknownOrArchived never authorize a
        /// second submission: query the original ID instead. Call from the game thread.
        /// </summary>
        bool Submit(Guid requestId, Action<ModWorldOperationBuilder> build, Action<ModWorldOperationResult> onResult);

        /// <summary>
        /// Offers the same operation again under its original ID, after <see cref="QueryStatus"/> answered that no
        /// receipt is known or the first message was lost. Describe exactly the saved terms: the server applies an ID
        /// at most once and answers a repeat with the original receipt, but other terms under a used ID come back with
        /// <see cref="ModWorldOperationResult.IsKeyConflict"/>. After a restart of the game always query first: bound
        /// state carries the time of the offer, so a repeat from a new process is a key conflict once the first offer has
        /// been applied. False means nothing was queued. The rounding of a shore position after the floating origin moved
        /// is not a change of terms.
        /// </summary>
        bool Retry(Guid requestId, Action<ModWorldOperationBuilder> build, Action<ModWorldOperationResult> onResult);

        /// <summary>
        /// Reads an earlier receipt in the same world and player profile, including after reconnecting.
        /// UnknownOrArchived does not prove that the operation was never applied. Call from the game thread.
        /// </summary>
        bool QueryStatus(Guid requestId, Action<ModWorldOperationResult> onResult);
    }

    public readonly struct ModWorldOperationResult
    {
        private readonly uint[] _created;
        public Guid RequestId { get; }
        public OperationReceiptStatus Status { get; }
        /// <summary>Server-allocated IDs in the order of the Create calls. A detached copy.</summary>
        public uint[] CreatedItemIds => _created?.Length > 0 ? (uint[])_created.Clone() : Array.Empty<uint>();
        public string ErrorMessage { get; }
        /// <summary>The ID already has a receipt for other terms, so this operation was not applied and never will be
        /// under this ID. It says nothing about the first operation: read that one with QueryStatus.</summary>
        public bool IsKeyConflict { get; }

        internal ModWorldOperationResult(Guid id, OperationReceiptStatus status, uint[] created, string error, bool keyConflict = false)
        {
            IsKeyConflict = keyConflict;
            RequestId = id;
            Status = status;
            _created = created?.Length > 0 ? (uint[])created.Clone() : Array.Empty<uint>();
            ErrorMessage = error ?? "";
        }
    }

    /// <summary>Describes effects; it does not change the game or run outside the Submit callback.</summary>
    public sealed class ModWorldOperationBuilder
    {
        private readonly List<ModWorldOperationWire.Item> _consumed = new List<ModWorldOperationWire.Item>();
        private readonly List<ModWorldOperationWire.Item> _updated = new List<ModWorldOperationWire.Item>();
        private readonly List<ModWorldOperationWire.Spawn> _created = new List<ModWorldOperationWire.Spawn>();
        private readonly List<ModWorldOperationWire.State> _states = new List<ModWorldOperationWire.State>();
        private readonly HashSet<int> _boundStateIndices = new HashSet<int>();
        private readonly HashSet<uint> _sources = new HashSet<uint>();
        private bool _sealed;
        private int _chargeRegion = -1, _chargeAmount;
        internal double? StampedHours { get; private set; } // The one time written into every bound state of this operation.

        internal ModWorldOperationBuilder() { }

        public ModWorldOperationBuilder Consume(uint itemId)
            => AddSource(_consumed, itemId, null, null);

        public ModWorldOperationBuilder Update(uint itemId, float? amount = null, float? health = null)
        {
            if (!amount.HasValue && !health.HasValue) throw new ArgumentException("Supply an amount or health.");
            return AddSource(_updated, itemId, amount, health);
        }

        private ModWorldOperationBuilder AddSource(List<ModWorldOperationWire.Item> items,
            uint itemId, float? amount, float? health)
        {
            Open();
            CheckRoom(items.Count);
            if (itemId == 0 || !_sources.Add(itemId))
                throw new ArgumentException("An existing item ID must be used at most once.", nameof(itemId));
            items.Add(new ModWorldOperationWire.Item { Id = itemId, Amount = amount, Health = health });
            return this;
        }

        public int CreateOnBoat(int prefabIndex, ushort boatIndex, Vector3 boatLocalPos, Quaternion boatLocalRot, float amount = 1f)
            => AddSpawn(prefabIndex, boatIndex, boatLocalPos, boatLocalRot, amount);

        /// <summary>The position is in the caller's current Unity world coordinates, not server coordinates.</summary>
        public int CreateOnShore(int prefabIndex, Vector3 localPos, Quaternion localRot, float amount = 1f)
            => AddSpawn(prefabIndex, null, localPos, localRot, amount);

        private int AddSpawn(int prefabIndex, ushort? boat, Vector3 pos, Quaternion rot, float amount)
        {
            Open();
            CheckRoom(_created.Count);
            _created.Add(new ModWorldOperationWire.Spawn { PrefabIndex = prefabIndex, BoatIndex = boat, Pos = pos, Rot = rot, Amount = amount });
            return _created.Count - 1;
        }

        public ModWorldOperationBuilder Charge(int currencyRegion, int amount)
        {
            Open();
            if (_chargeRegion >= 0) throw new InvalidOperationException("An operation has one wallet charge.");
            if (currencyRegion < 0 || currencyRegion >= 4) throw new ArgumentOutOfRangeException(nameof(currencyRegion));
            if (amount <= 0) throw new ArgumentOutOfRangeException(nameof(amount));
            _chargeRegion = currencyRegion;
            _chargeAmount = amount;
            return this;
        }

        public ModWorldOperationBuilder State(Action<ModStateTransactionBuilder> build)
        {
            Open();
            if (build == null) throw new ArgumentNullException(nameof(build));
            var tx = new ModStateTransactionBuilder();
            build(tx);
            Open();
            if (tx.Ops.Count > ModWorldOperationWire.Limit - _states.Count)
                throw new InvalidOperationException("Too many state writes in one operation.");
            foreach (var write in tx.Ops)
                _states.Add(new ModWorldOperationWire.State { Write = write });
            return this;
        }

        /// <summary>
        /// Writes a CAS-checked value wrapped in the <see cref="ModStateBinding"/> timestamp envelope
        /// (<c>[byte 1][double worldHours][data]</c>) using the confirmed shared world clock at submit time.
        /// Safe to target a <c>(scope, keyId)</c> registered with <c>Bind</c>. Creates new keys with
        /// <see cref="ModWritePolicy.TransactionalCasOnly"/> (so any player can participate in a CAS race on
        /// an unowned key; existing keys retain their original write policy).
        /// </summary>
        public ModWorldOperationBuilder PutBoundState(ModStateKeyRef key, ushort keyId, byte[] data, uint expectedRevision,
            ModVisibility visibility = ModVisibility.Public)
        {
            Open();
            CheckRoom(_states.Count);
            if (!IsValidBoundKey(key))
                throw new ArgumentException("Supply an exact state key.", nameof(key));
            if (data == null || data.Length > ModStateBindingCore.MaxDataBytes)
                throw new ArgumentException("Supply a bounded state value (at most " + ModStateBindingCore.MaxDataBytes + " bytes).", nameof(data));
            if (!Enum.IsDefined(typeof(ModVisibility), visibility))
                throw new ArgumentOutOfRangeException(nameof(visibility));
            var tx = new ModStateTransactionBuilder();
            tx.PutCas(key.Scope, keyId, (byte[])data.Clone(), expectedRevision, key.BoatIndex, key.ItemId, key.PlayerId, key.SceneKey, visibility);
            _boundStateIndices.Add(_states.Count);
            _states.Add(new ModWorldOperationWire.State { Write = tx.Ops[0] });
            return this;
        }

        private static bool IsValidBoundKey(ModStateKeyRef key)
        {
            switch (key.Scope)
            {
                case ModStateScope.Global: return true;
                case ModStateScope.Vessel: return key.BoatIndex != ushort.MaxValue;
                case ModStateScope.Item: return key.ItemId != 0u;
                case ModStateScope.Player: return key.PlayerId != Guid.Empty;
                case ModStateScope.Scene: return !string.IsNullOrEmpty(key.SceneKey);
                default: return false;
            }
        }

        public ModWorldOperationBuilder CreatedItemState(int createdIndex, ushort keyId, byte[] value)
        {
            Open();
            CheckRoom(_states.Count);
            if ((uint)createdIndex >= (uint)_created.Count) throw new ArgumentOutOfRangeException(nameof(createdIndex));
            if (value == null || value.Length > ModStateWriteOp.MaxValueBytes)
                throw new ArgumentException("Supply a bounded state value.", nameof(value));
            _states.Add(new ModWorldOperationWire.State
            {
                CreatedIndex = (byte)createdIndex,
                Write = new ModStateWriteOp
                {
                    Scope = ModStateScope.Item, KeyId = keyId, WritePolicy = ModWritePolicy.ScopeAuthorityOnly,
                    Visibility = ModVisibility.Public, OpFlags = ModStateOpFlags.Persistent, Value = (byte[])value.Clone(),
                },
            });
            return this;
        }

        /// <summary>
        /// Initializes a newly created item's <see cref="ModStateBinding"/> state using the confirmed shared world clock
        /// at submit time (<c>[byte 1][double worldHours][data]</c>).
        /// </summary>
        public ModWorldOperationBuilder CreatedItemBoundState(int createdIndex, ushort keyId, byte[] data)
        {
            Open();
            CheckRoom(_states.Count);
            if ((uint)createdIndex >= (uint)_created.Count) throw new ArgumentOutOfRangeException(nameof(createdIndex));
            if (data == null || data.Length > ModStateBindingCore.MaxDataBytes)
                throw new ArgumentException("Supply a bounded state value (at most " + ModStateBindingCore.MaxDataBytes + " bytes).", nameof(data));
            _boundStateIndices.Add(_states.Count);
            _states.Add(new ModWorldOperationWire.State
            {
                CreatedIndex = (byte)createdIndex,
                Write = new ModStateWriteOp
                {
                    Scope = ModStateScope.Item, KeyId = keyId, WritePolicy = ModWritePolicy.ScopeAuthorityOnly,
                    Visibility = ModVisibility.Public, OpFlags = ModStateOpFlags.Persistent, Value = (byte[])data.Clone(),
                },
            });
            return this;
        }

        private void Open()
        {
            if (_sealed) throw new InvalidOperationException("The operation builder is closed.");
        }

        private static void CheckRoom(int count)
        {
            if (count >= ModWorldOperationWire.Limit) throw new InvalidOperationException("Too many effects of one kind in an operation.");
        }

        internal void Close() => _sealed = true;

        internal ModWorldOperationWire.Request Seal(Guid id, uint bubbleEpoch, Func<uint, uint?> revision,
            Func<Vector3, Vector3> localToReal, Func<double?> readSharedGameHours = null)
        {
            Open();
            Close();
            foreach (var item in _consumed) ReadRevision(item, revision);
            foreach (var item in _updated) ReadRevision(item, revision);
            foreach (var item in _created)
                if (!item.BoatIndex.HasValue) item.Pos = localToReal(item.Pos);
            if (_boundStateIndices.Count > 0)
            {
                double? hours = readSharedGameHours?.Invoke();
                if (!hours.HasValue || double.IsNaN(hours.Value) || double.IsInfinity(hours.Value) || hours.Value < 0.0)
                    throw new InvalidOperationException("Shared world clock is not ready for bound state.");
                StampedHours = hours;
                foreach (int idx in _boundStateIndices)
                    _states[idx].Write.Value = ModStateBindingCore.EncodeEnvelope(hours.Value, _states[idx].Write.Value);
            }
            return new ModWorldOperationWire.Request
            {
                Id = id, BubbleEpoch = bubbleEpoch, ChargeRegion = _chargeRegion, ChargeAmount = _chargeAmount,
                Consumed = _consumed.ToArray(), Updated = _updated.ToArray(), Created = _created.ToArray(), States = _states.ToArray(),
            };
        }

        private static void ReadRevision(ModWorldOperationWire.Item item, Func<uint, uint?> revision)
        {
            uint observed = revision(item.Id) ?? 0;
            if (observed == 0) throw new InvalidOperationException("No current WorldServer revision for a requested item.");
            item.Revision = observed;
        }
    }
}
