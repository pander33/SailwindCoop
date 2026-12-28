using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.ModApi
{
    internal static partial class ModApiRuntime
    {
        // A single outstanding action per local player. The game has one hand, and a
        // reply is also the only permission to bind a provisional visual to its new id.
        private sealed class ConsumableAction
        {
            public ModConsumable.Request Request;
            public uint ModId;
            public int GrantPrefab;
            public Action<bool, uint, int, string> Completed;
            public float Deadline;
        }

        private static ConsumableAction _consumable;
        private static GameObject[] _consumableTemplates;
        private static uint _bindGrant;
        private static string _bindGuid;
        private static int _bindPrefab;
        private static bool _dedicatedSupply;
        private static readonly HashSet<Guid> SubmittedSupplyActions = new HashSet<Guid>();
        private const string UnknownOutcome = "Unknown outcome. Check inventory and reconnect before trying again.";

        private static bool ReservedConsumableMessage(uint mod, ushort id) =>
            (id == ModConsumable.RequestId || id == ModConsumable.ResponseId) &&
            (mod == ModConsumable.ModId || ContentMods.ContainsKey(mod));

        internal static uint ConsumableFingerprint(string guid, string version, ushort schema, ModRequirementPolicy policy, uint config) =>
            schema == ModConsumable.Schema && config == ModConsumable.ConfigFingerprint &&
            policy == ModRequirementPolicy.WorldCritical && string.Equals(guid, ModConsumable.ModGuid, StringComparison.Ordinal)
                ? ModConsumable.PrefabFingerprint : 0u;

        private static bool HasConsumableRegistration(string guid) =>
            guid == ModConsumable.ModGuid && TryGetHandleById(ModConsumable.ModId, out var h) &&
            h.ModGuid == guid && h.Spec.PrefabFingerprint == ModConsumable.PrefabFingerprint &&
            ConsumableFingerprint(guid, h.Spec.ModVersion, h.SchemaVersion, h.Spec.Requirement, h.Spec.ConfigFingerprint) != 0;

        internal static bool RegisterConsumablePrefabs(string guid, GameObject[] prefabs)
        {
            if (guid != ModConsumable.ModGuid) return RegisterWorldContentTemplates(guid, prefabs);
            lock (Sync)
            {
                bool inSession = IsInSession || _sessionActiveFlag;
                if (inSession || RestoringHostPrefabs)
                {
                    if (prefabs == null || _consumableTemplates == null || prefabs.Length != _consumableTemplates.Length)
                        return false;
                    if (inSession)
                    {
                        if (!VerifiedConsumableStock()) return false;
                    }
                    else if (!HasConsumableRegistration(guid) || !NativeContentBindings.FlaresTemplates(prefabs))
                        return false;
                    var activeDir = inSession ? null : SharedPrefabRegistry.ActiveDirectory;
                    for (int i = 0; i < prefabs.Length; i++)
                    {
                        var go = prefabs[i];
                        if (ReferenceEquals(go, null) || go == null || go != _consumableTemplates[i])
                            return false;
                        if (activeDir != null)
                        {
                            int id = ModConsumable.FirstBox + i;
                            var item = go.GetComponent<ShipItem>();
                            if ((activeDir.directory != null && id < activeDir.directory.Length &&
                                 activeDir.directory[id] != null && activeDir.directory[id] != go) ||
                                (activeDir.shipItems != null && id < activeDir.shipItems.Length &&
                                 activeDir.shipItems[id] != null && activeDir.shipItems[id] != item))
                                return false;
                        }
                    }
                    return true;
                }
                // Drop old proof first. A failed scene rebind must never authorize the previous catalog.
                _consumableTemplates = null;
                SharedPrefabRegistry.DiscardPendingLegacy(guid);
                if (prefabs == null || prefabs.Length != 8 || !HasConsumableRegistration(guid) ||
                    Array.Exists(prefabs, item => ReferenceEquals(item, null))) return false;
                if (!NativeContentBindings.FlaresTemplates(prefabs) ||
                    !StockOwnedByVendor(prefabs)) return false;
                var dir = SharedPrefabRegistry.ActiveDirectory;
                if (dir != null && ReferenceEquals(dir, PrefabsDirectory.instance) &&
                    (dir.directory == null || dir.shipItems == null)) return false;
                if (SharedPrefabRegistry.RegisterCustomModPrefabs(guid, prefabs, worldContent: false, directoryOverride: dir) == 0)
                    return false;
                // When PrefabsDirectory.Start has already completed and marked the directory ready,
                // verify live bindings immediately; during Awake, Start prefix, or early Start postfix,
                // OnPrefabsDirectoryReady writes and verifies once Start completes.
                if (SharedPrefabRegistry.IsReady(dir) && !NativeContentBindings.Flares(dir, prefabs))
                {
                    SharedPrefabRegistry.DiscardPendingLegacy(guid);
                    return false;
                }
                _consumableTemplates = (GameObject[])prefabs.Clone();
                return true;
            }
        }

        private static void RebindConsumableTemplatesLocked(PrefabsDirectory directory)
        {
            if (_consumableTemplates == null) return;
            if (!HasConsumableRegistration(ModConsumable.ModGuid) ||
                !NativeContentBindings.FlaresTemplates(_consumableTemplates) ||
                !StockOwnedByVendor(_consumableTemplates) ||
                SharedPrefabRegistry.RegisterCustomModPrefabs(ModConsumable.ModGuid, _consumableTemplates,
                    worldContent: false, directoryOverride: directory) == 0 ||
                !NativeContentBindings.Flares(directory, _consumableTemplates))
            {
                SharedPrefabRegistry.DiscardPendingLegacy(ModConsumable.ModGuid);
                _consumableTemplates = null;
                Plugin.Logger?.LogWarning("[ModApi] Failed to bind Signal Flares templates into PrefabsDirectory (destroyed template or slot conflict); admission disabled.");
            }
        }

        private static bool VendorReleaseMatches(string registered, Version metadata, Version assembly) =>
            !string.IsNullOrWhiteSpace(registered) && metadata != null && assembly != null;

        private static bool StockOwnedByVendor(GameObject[] templates)
        {
            // Fixed schema2: the vendor owns eight concrete objects. Another ShipItem in the
            // correct ID (or with the same translated label) is not evidence of matching stock.
            try
            {
                if (!TryGetHandleById(ModConsumable.ModId, out var handle) ||
                    !BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(ModConsumable.ModGuid, out var plugin) ||
                    plugin?.Instance == null) return false;
                var assembly = plugin.Instance.GetType().Assembly;
                if (!VendorReleaseMatches(handle.Spec.ModVersion, plugin.Metadata.Version, assembly.GetName().Version)) return false;
                var type = assembly.GetType("SailwindSignalFlares.FlareSupply");
                var find = assembly.GetType("SailwindSignalFlares.FlareCatalog")?.GetMethod("Find",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                if (type == null || find == null) return false;
                for (int i = 0; i < templates.Length; ++i)
                    if (templates[i].GetComponent<ShipItem>().GetType() != type ||
                        (find.Invoke(null, new object[] { ModConsumable.FirstBox + i }) as GameObject) != templates[i]) return false;
                return true;
            }
            catch (Exception) { return false; }
        }

        // The vendor can replace its loaded catalog on scene changes. Re-check at handshake/import,
        // not every frame or from a stale registration bit.
        private static bool VerifiedConsumableStock() => LiveConsumableTemplates(_consumableTemplates) && StockOwnedByVendor(_consumableTemplates);

        private static bool LiveConsumableTemplates(GameObject[] templates) =>
            templates != null && SharedPrefabRegistry.IsReady(PrefabsDirectory.instance) &&
            NativeContentBindings.Flares(PrefabsDirectory.instance, templates);

        internal static bool IsConsumableSessionReady(string guid)
        {
            lock (Sync)
            {
                if (guid != ModConsumable.ModGuid) return IsWorldContentReady(guid);
                if (!HasConsumableRegistration(guid) || _consumableTemplates == null ||
                    !_sessionStartedEmitted || !IsInSession || !GameState.playing || GameState.currentlyLoading) return false;
                if (!LiveConsumableTemplates(_consumableTemplates)) return false;
                var coop = CoopBehaviour.Instance;
                if (coop == null || coop.Items == null || !coop.Items.BaselineReady || coop.ClientAwaitingWorldSync) return false;
                return _dedicatedSupply;
            }
        }

        internal static bool TryBindConsumable(string guid, uint granted, GameObject item)
        {
            if (granted == 0 || granted != _bindGrant || guid != _bindGuid || item == null || !IsConsumableSessionReady(guid)) return false;
            _bindGrant = 0;
            var coop = CoopBehaviour.Instance;
            return coop != null && coop.Items != null && coop.Items.TryBindConsumable(granted, item, _bindPrefab);
        }

        internal static bool CanRecoverHeraldScroll(out int prefab)
        {
            prefab = 0;
            if (!IsWorldContentReady(ModConsumable.HeraldContentGuid)) return false;
            foreach (var pair in ContentSlots)
            {
                var slot = pair.Value;
                if (slot.Owner.CanRecoverHerald && slot.IsBox && slot.Unit == pair.Key && slot.Capacity == 1 &&
                    WorldContentSlotPolicy.IsHeraldGroundScrollProduct(slot.Owner.Handle.ModGuid, slot.ProductKey))
                {
                    prefab = pair.Key;
                    return true;
                }
            }
            return false;
        }

        internal static bool TryRecoverHeraldScroll(Action<string> notify)
        {
            if (!CanRecoverHeraldScroll(out int prefab)) return false;
            var request = new ModConsumable.Request { Id = Guid.NewGuid(), Op = ModConsumable.RecoverHeraldScroll,
                PrefabIndex = prefab, ExpectedAmount = 1 };
            return SendConsumableRequest(ContentSlots[prefab].Owner.Handle.ModId, request, prefab,
                (success, id, slot, reason) =>
                {
                    if (!success) notify(reason);
                    else CoopBehaviour.Instance?.Items?.QueueHeraldBeltGrant(id, prefab, slot, notify);
                });
        }

        internal static bool TryRequestConsumable(string guid, string requestId, byte op, uint sourceId,
            int prefab, int amount, string offer, Action<bool, uint, int, string> callback)
        {
            if (callback == null || !IsConsumableSessionReady(guid) ||
                !Guid.TryParse(requestId, out Guid id) || SubmittedSupplyActions.Contains(id)) return false;
            var request = new ModConsumable.Request { Id = id, Op = op, SourceId = sourceId,
                PrefabIndex = prefab, ExpectedAmount = amount, OfferKey = offer ?? "" };
            if (!TryGetModHandle(guid, out var owner)) return false;
            int grantPrefab;
            if (owner.ModId == ModConsumable.ModId)
            {
                if (!ModConsumable.TryValidate(request, out _, out _)) return false;
                grantPrefab = op == 2 ? prefab + ModConsumable.FirstUnit - ModConsumable.FirstBox : prefab;
            }
            else if (!ResolveWorldContent(owner.ModId, request, out grantPrefab)) return false;
            return SendConsumableRequest(owner.ModId, request, grantPrefab, callback);
        }

        private static bool SendConsumableRequest(uint modId, ModConsumable.Request request, int grantPrefab,
            Action<bool, uint, int, string> callback)
        {
            var coop = CoopBehaviour.Instance;
            if (coop == null || coop.WorldGameplayPaused || _consumable != null || _bindGrant != 0) return false;
            var action = new ConsumableAction { Request = request, ModId = modId, GrantPrefab = grantPrefab,
                Completed = callback, Deadline = SafeRealtime() + 15f };
            var envelope = new ModPacketReliableMsg
            {
                ModId = modId, MessageId = ModConsumable.RequestId, PeerNetId = CurrentLocalNetId(),
                RoutingTarget = ModRoutingTarget.ToWorldServer, Payload = ModConsumable.Encode(request)
            };

            _consumable = action;
            SubmittedSupplyActions.Add(request.Id);
            try
            {
                coop.Dedicated.Send(envelope, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex)
            {
                Plugin.Logger?.LogWarning("[ModApi] Consumable outcome unknown: " + ex.Message);
                if (ReferenceEquals(action, _consumable)) AbortConsumable();
            }
            return true;
        }

        private static void AbortConsumable()
        {
            var action = _consumable;
            _consumable = null;
            if (action != null && TryGetHandleById(action.ModId, out var handle))
                RunGuarded(handle, () => action.Completed(false, 0, 0, UnknownOutcome));
        }

        private static void FinishConsumable(uint modId, ModConsumable.Reply reply)
        {
            var pending = _consumable;
            if (pending == null || pending.ModId != modId || reply == null || pending.Request.Id != reply.Id) return;
            var request = pending.Request;
            if (request.Op == ModConsumable.RecoverHeraldScroll)
            {
                if (reply.Success && (reply.GrantedId == 0 || reply.Remaining >= 5)) return;
                _consumable = null;
                // A belt grant is projected by ItemSync, never handed to a mod for hand binding.
                pending.Completed(reply.Success, reply.GrantedId, reply.Remaining, reply.Reason);
                return;
            }
            if (reply.Success && ((request.Op == 3) != (reply.GrantedId == 0) ||
                reply.Remaining != (request.Op == 1 ? request.ExpectedAmount : request.ExpectedAmount - 1))) return;
            _consumable = null;
            if (!TryGetHandleById(modId, out var handle)) return;
            try
            {
                var coop = CoopBehaviour.Instance;
                if (coop == null || coop.Items == null) return;
                if (reply.Success)
                    coop.Items.ApplyConsumableReceipt(modId, request, reply);
                _bindGrant = reply.Success ? reply.GrantedId : 0u;
                _bindPrefab = pending.GrantPrefab;
                _bindGuid = handle.ModGuid;
                RunGuarded(handle, () => pending.Completed(reply.Success, reply.GrantedId, reply.Remaining, reply.Reason));
            }
            finally { _bindGrant = 0; _bindPrefab = 0; _bindGuid = null; }
        }

        private static void TickConsumables()
        {
            if (_consumable != null && SafeRealtime() >= _consumable.Deadline) AbortConsumable();
        }

        // Only a receipt of the server for this player counts, never a packet of another player with the same mod id.
        private static bool IsServerReceipt(ModPacketReliableMsg msg) =>
            msg.Payload != null && msg.PeerNetId == 1 && msg.MessageId == ModConsumable.ResponseId &&
            msg.RoutingTarget == ModRoutingTarget.ToSpecificPlayer && msg.ScopeRef == 0;

        private static void HandleConsumablePacket(ModPacketReliableMsg msg)
        {
            if (!IsInSession || !IsServerReceipt(msg)) return;
            ModConsumable.Reply reply;
            if (msg.ModId == ModConsumable.ModId)
            {
                if (!HasConsumableRegistration(ModConsumable.ModGuid) || !ModConsumable.TryRead(msg.Payload, out reply)) return;
            }
            else if (!ContentMods.TryGetValue(msg.ModId, out var package) || !package.Negotiated ||
                !ModConsumable.TryReadWorldContent(msg.Payload, out reply)) return;
            FinishConsumable(msg.ModId, reply);
        }

        private static void ClearConsumableSession()
        {
            _dedicatedSupply = false;
            OnWorldContentHandshake(null, 0);
            _bindGuid = null;
            _bindGrant = 0;
            SubmittedSupplyActions.Clear();
            AbortConsumable();
        }
    }
}
