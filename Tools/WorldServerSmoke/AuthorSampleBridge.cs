using System;
using System.Collections.Generic;
using System.Linq;
using SailwindCoop.ModApi;
using SailwindCoop.Net;
using UnityEngine;

// The author samples compile unchanged against this stand-in for the source bridge. It keeps the public
// names, but every call reaches the real binding core, operation client and WorldServer wire of the test's player.
namespace SailwindCoop.ModBridge
{
    internal interface IAuthorSampleHost
    {
        bool InSession { get; }
        byte WorldStatus { get; }
        bool IsAuthorityFor(CoopModBridge.StateKey key);
        bool Bind(byte scope, ushort keyId, ModStateBinding binding);
        Func<CoopModBridge.StateKey, Tuple<byte[], bool>> OpenView(byte scope, ushort keyId);
        bool MarkChanged(CoopModBridge.StateKey key, ushort keyId);
        IModWorldOperations Operations { get; }
    }

    internal sealed partial class CoopModBridge
    {
        public const byte TopologyOffline = 0, TopologyLegacyP2P = 1, TopologyEmbeddedBubble = 2, TopologyDedicated = 3;
        public const byte ScopeGlobal = 0, ScopeVessel = 1, ScopeItem = 2, ScopePlayer = 3, ScopeScene = 4;
        public const byte WorldOptional = 0, WorldRequired = 1, WorldInactive = 2;

        public struct StateKey
        {
            public byte Scope;
            public ushort BoatIndex;
            public uint ItemId;
            public Guid PlayerId;
            public string SceneKey;

            public static StateKey Global() { return new StateKey(); }
            public static StateKey Vessel(ushort boat) { return new StateKey { Scope = ScopeVessel, BoatIndex = boat }; }
            public static StateKey Item(uint item) { return new StateKey { Scope = ScopeItem, ItemId = item }; }
            public static StateKey Player(Guid player) { return new StateKey { Scope = ScopePlayer, PlayerId = player }; }
            public static StateKey Scene(string place) { return new StateKey { Scope = ScopeScene, SceneKey = place }; }

            internal ModStateKeyRef Native()
            {
                switch (Scope)
                {
                    case ScopeVessel: return ModStateKeyRef.Vessel(BoatIndex);
                    case ScopeItem: return ModStateKeyRef.Item(ItemId);
                    case ScopePlayer: return ModStateKeyRef.Player(PlayerId);
                    case ScopeScene: return ModStateKeyRef.Scene(SceneKey);
                    default: return ModStateKeyRef.Global();
                }
            }

            internal static StateKey From(ModStateKeyRef key) => new StateKey { Scope = (byte)key.Scope, BoatIndex = key.BoatIndex,
                ItemId = key.ItemId, PlayerId = key.PlayerId, SceneKey = key.SceneKey };
        }

        // One name per simulated game process; the server sees the same mod from all of them.
        internal static readonly Dictionary<string, IAuthorSampleHost> Hosts = new Dictionary<string, IAuthorSampleHost>();

        public static bool BindStateAfterWriteClock(string mod, byte scope, ushort keyId, Func<StateKey, byte[]> capture,
            Action<StateKey, byte[], double> apply, Func<StateKey, bool> canApply, Action reset) =>
            Hosts[mod].Bind(scope, keyId, new ModStateBinding
            {
                WaitForWriteClock = true, Capture = k => capture(StateKey.From(k)), Apply = (k, b, h) => apply(StateKey.From(k), b, h),
                CanApply = canApply == null ? (Func<ModStateKeyRef, bool>)null : k => canApply(StateKey.From(k)), Reset = reset,
            });

        public static bool UnbindState(string mod, byte scope, ushort keyId) => Hosts[mod].Bind(scope, keyId, null);
        public static Func<StateKey, Tuple<byte[], bool>> OpenConfirmedBindingView(string mod, byte scope, ushort keyId) => Hosts[mod].OpenView(scope, keyId);
        public static bool MarkChanged(string mod, StateKey key, ushort keyId) => Hosts[mod].MarkChanged(key, keyId);
        public static bool IsAuthorityFor(string mod, StateKey key) => Hosts[mod].IsAuthorityFor(key);
        public static byte GetWorldStatus(string mod) => Hosts[mod].WorldStatus;

        public const byte ReceiptApplied = 0, ReceiptDuplicateCached = 1, ReceiptRejected = 2, ReceiptConflict = 3, ReceiptUnknownOrArchived = 4;
        internal static Vector3 Origin = new Vector3(100f, 0f, 0f); // The floating origin of every simulated game.
        public static Vector3 ToRealPos(Vector3 local) => local + Origin;
        public static Vector3 ToLocalPos(Vector3 real) => real - Origin;

        /// <summary>The descriptor of the source bridge: each call is replayed on the real builder.</summary>
        public sealed class WorldOperation
        {
            private readonly List<Action<ModWorldOperationBuilder>> _steps = new List<Action<ModWorldOperationBuilder>>();
            private int _created;
            private WorldOperation Add(Action<ModWorldOperationBuilder> step) { _steps.Add(step); return this; }
            internal void Describe(ModWorldOperationBuilder build) => _steps.ForEach(step => step(build));

            public WorldOperation Consume(uint item) => Add(b => b.Consume(item));
            public WorldOperation Charge(int currency, int amount) => Add(b => b.Charge(currency, amount));
            public int CreateOnBoat(int prefab, ushort boat, Vector3 pos, Quaternion rot, float amount = 1f)
            { Add(b => b.CreateOnBoat(prefab, boat, pos, rot, amount)); return _created++; }
            public int CreateOnShore(int prefab, Vector3 pos, Quaternion rot, float amount = 1f)
            { Add(b => b.CreateOnShore(prefab, pos, rot, amount)); return _created++; }
            public WorldOperation PutState(StateKey key, ushort id, byte[] value, uint expected) => Add(b => b.State(tx =>
                tx.PutCas((ModStateScope)key.Scope, id, value, expected, key.BoatIndex, key.ItemId, key.PlayerId, key.SceneKey)));
            public WorldOperation PutBoundState(StateKey key, ushort id, byte[] value, uint expected) => Add(b => b.PutBoundState(key.Native(), id, value, expected));
            public WorldOperation CreatedItemBoundState(int created, ushort id, byte[] value) => Add(b => b.CreatedItemBoundState(created, id, value));
        }

        public static bool IsWorldOperationAvailable(string mod) => Hosts[mod].Operations.IsAvailable;
        public static bool SubmitWorldOperation(string mod, Guid id, WorldOperation operation, Action<byte, uint[], string> done) =>
            Hosts[mod].Operations.Submit(id, operation.Describe, r => done((byte)r.Status, r.CreatedItemIds, r.ErrorMessage));
        public static bool RetryWorldOperation(string mod, Guid id, WorldOperation operation, Action<byte, uint[], string> done) =>
            Hosts[mod].Operations.Retry(id, operation.Describe, r => done((byte)r.Status, r.CreatedItemIds, r.ErrorMessage));
        internal static bool QueriesClosed;
        internal static int QueriesAsked;
        public static bool QueryWorldOperation(string mod, Guid id, Action<byte, uint[], string> done)
        {
            if (QueriesClosed || !Hosts[mod].Operations.QueryStatus(id, r => done((byte)r.Status, r.CreatedItemIds, r.ErrorMessage))) return false;
            QueriesAsked++;
            return true;
        }
    }
}
