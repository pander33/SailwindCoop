using System;
using System.Collections.Generic;
using SailwindCoop.Net;

namespace SailwindCoop.ModApi
{
    public sealed class ModStateTransactionBuilder
    {
        internal readonly List<ModStateWriteOp> Ops = new List<ModStateWriteOp>(4);

        public ModStateTransactionBuilder PutGlobal(
            ushort keyId,
            byte[] value,
            ModWritePolicy policy = ModWritePolicy.AnyAuthenticatedPeer,
            uint? expectedRevision = null)
        {
            return AddOp(ModStateScope.Global, keyId, Guid.Empty, 0u, "", value, ModVisibility.Public, policy, delete: false, expectedRevision);
        }

        public ModStateTransactionBuilder PutGlobal(
            ushort keyId,
            byte[] value,
            ModVisibility vis,
            ModWritePolicy policy = ModWritePolicy.AnyAuthenticatedPeer,
            uint? expectedRevision = null)
        {
            return AddOp(ModStateScope.Global, keyId, Guid.Empty, 0u, "", value, vis, policy, delete: false, expectedRevision);
        }

        public ModStateTransactionBuilder PutVessel(
            ushort boatIndex,
            ushort keyId,
            byte[] value,
            ModVisibility vis = ModVisibility.Public,
            uint? expectedRevision = null)
        {
            return AddOp(ModStateScope.Vessel, keyId, Guid.Empty, boatIndex, "", value, vis, ModWritePolicy.BubbleLeaderOnly, delete: false, expectedRevision);
        }

        public ModStateTransactionBuilder PutItem(
            uint itemId,
            ushort keyId,
            byte[] value,
            ModVisibility vis = ModVisibility.Public,
            uint? expectedRevision = null)
        {
            return AddOp(ModStateScope.Item, keyId, Guid.Empty, itemId, "", value, vis, ModWritePolicy.BubbleLeaderOnly, delete: false, expectedRevision);
        }

        public ModStateTransactionBuilder PutPlayer(
            Guid playerId,
            ushort keyId,
            byte[] value,
            ModVisibility vis = ModVisibility.Public,
            uint? expectedRevision = null)
        {
            return AddOp(ModStateScope.Player, keyId, playerId, 0u, "", value, vis, ModWritePolicy.EntityOwnerOnly, delete: false, expectedRevision);
        }

        public ModStateTransactionBuilder PutScene(
            string sceneKey,
            ushort keyId,
            byte[] value,
            uint? expectedRevision = null)
        {
            return AddOp(ModStateScope.Scene, keyId, Guid.Empty, 0u, sceneKey, value, ModVisibility.Public, ModWritePolicy.AnyAuthenticatedPeer, delete: false, expectedRevision);
        }

        public ModStateTransactionBuilder PutScene(
            string sceneKey,
            ushort keyId,
            byte[] value,
            ModVisibility vis,
            uint? expectedRevision = null)
        {
            return AddOp(ModStateScope.Scene, keyId, Guid.Empty, 0u, sceneKey, value, vis, ModWritePolicy.AnyAuthenticatedPeer, delete: false, expectedRevision);
        }

        public ModStateTransactionBuilder PutCas(
            ModStateScope scope,
            ushort keyId,
            byte[] value,
            uint expectedRevision,
            ushort boatIndex = 0,
            uint itemId = 0,
            Guid playerId = default,
            string sceneKey = "",
            ModVisibility vis = ModVisibility.Public)
        {
            uint entUInt = scope == ModStateScope.Vessel ? boatIndex : (scope == ModStateScope.Item ? itemId : 0u);
            return AddOp(scope, keyId, playerId, entUInt, sceneKey, value, vis, ModWritePolicy.TransactionalCasOnly, delete: false, expectedRevision);
        }

        public ModStateTransactionBuilder Delete(
            ModStateScope scope,
            ushort keyId,
            ushort boatIndex = 0,
            uint itemId = 0,
            Guid playerId = default,
            string sceneKey = "",
            uint? expectedRevision = null)
        {
            uint entUInt = scope == ModStateScope.Vessel ? boatIndex : (scope == ModStateScope.Item ? itemId : 0u);
            return AddOp(scope, keyId, playerId, entUInt, sceneKey, Array.Empty<byte>(), ModVisibility.Public, ModWritePolicy.AnyAuthenticatedPeer, delete: true, expectedRevision);
        }

        internal void PutBound(ModStateKeyRef key, ushort keyId, byte[] value, uint expectedRevision) =>
            AddOp(key.Scope, keyId, key.PlayerId, key.Scope == ModStateScope.Vessel ? key.BoatIndex : key.ItemId, key.SceneKey, value,
                ModVisibility.Public, ModWritePolicy.ScopeAuthorityOnly, delete: value == null, expectedRevision);

        private ModStateTransactionBuilder AddOp(
            ModStateScope scope,
            ushort keyId,
            Guid entityGuid,
            uint entityUInt,
            string sceneKey,
            byte[] value,
            ModVisibility vis,
            ModWritePolicy policy,
            bool delete,
            uint? expectedRevision)
        {
            if (Ops.Count >= ModStateWriteMsg.MaxOpsPerWrite)
                throw new InvalidOperationException("ModStateTransaction cannot exceed " + ModStateWriteMsg.MaxOpsPerWrite + " ops.");
            byte[] val = value ?? Array.Empty<byte>();
            if (val.Length > ModStateWriteOp.MaxValueBytes)
                throw new ArgumentException("Value exceeds " + ModStateWriteOp.MaxValueBytes + " bytes.", nameof(value));

            ModStateOpFlags flags = ModStateOpFlags.Persistent;
            if (delete) flags |= ModStateOpFlags.Delete;
            if (expectedRevision.HasValue) flags |= ModStateOpFlags.CheckExpectedRevision;

            Ops.Add(new ModStateWriteOp
            {
                Scope = scope,
                OpFlags = flags,
                Visibility = vis,
                WritePolicy = policy,
                KeyId = keyId,
                EntityGuid = entityGuid,
                EntityUInt = entityUInt,
                EntitySceneKey = scope == ModStateScope.Scene ? ModIdHasher.SanitizeSceneKey(sceneKey) : "",
                ExpectedRevision = expectedRevision ?? 0u,
                Value = delete ? Array.Empty<byte>() : (byte[])val.Clone(),
            });
            return this;
        }
    }
}
