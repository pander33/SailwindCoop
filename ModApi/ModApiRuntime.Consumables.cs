using System;
using System.Collections.Generic;
using System.Globalization;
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
            public Guid EscrowWorld;
        }

        private static ConsumableAction _consumable;
        private static GameObject[] _consumableTemplates;
        private static uint _bindGrant;
        private static string _bindGuid;
        private static int _bindPrefab;
        private static Guid _classicSupplyWorld;
        private static float _nextEscrowQuery;
        private static bool _dedicatedSupply;
        private static readonly HashSet<Guid> SubmittedSupplyActions = new HashSet<Guid>();
        private static readonly HashSet<Guid> HostedSupplyActions = new HashSet<Guid>();
        private const ushort PersonalCharge = 1, SharedCharge = 2, QueryCharge = 3, WorldIdentity = 4;
        private const string ReceiptKey = "SailwindCoop.Consumable.Result.";
        private const string StockKey = "SailwindCoop.Consumable.Stock.";
        private const string UnknownOutcome = "Unknown outcome. Check inventory and reconnect before trying again.";

        private static bool ReservedConsumableMessage(uint mod, ushort id) =>
            (id == ModConsumable.RequestId || id == ModConsumable.ResponseId) &&
            (mod == ModConsumable.ModId || ContentMods.ContainsKey(mod));

        internal static uint ConsumableFingerprint(string guid, string version, ushort schema, ModRequirementPolicy policy, uint config) =>
            string.Equals(version, ModConsumable.ModVersion, StringComparison.Ordinal) &&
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
            if (!HasConsumableRegistration(guid) || prefabs == null || prefabs.Length != 8) return false;
            var directory = PrefabsDirectory.instance;
            for (int i = 0; i < prefabs.Length; i++)
            {
                var item = prefabs[i];
                int index = ModConsumable.FirstBox + i;
                if (item == null || item.GetComponent<ShipItem>() == null ||
                    item.GetComponent<SaveablePrefab>()?.prefabIndex != index) return false;
                var all = directory != null ? directory.directory : null;
                if (all != null && index < all.Length && all[index] != null && all[index] != item) return false;
            }
            // The product contract fingerprints stable slots and schema at registration,
            // not translated display names discovered later while loading the menu.
            if (SharedPrefabRegistry.RegisterCustomModPrefabs(guid, prefabs) == 0) return false;
            _consumableTemplates = (GameObject[])prefabs.Clone();
            return true;
        }

        internal static bool IsConsumableSessionReady(string guid)
        {
            if (guid != ModConsumable.ModGuid) return IsWorldContentReady(guid);
            if (!HasConsumableRegistration(guid) || _consumableTemplates == null ||
                !_sessionStartedEmitted || !IsInSession || !GameState.playing || GameState.currentlyLoading) return false;
            var dir = PrefabsDirectory.instance;
            if (dir == null || dir.directory == null || dir.directory.Length < ModConsumable.FirstUnit + 4)
                return false;
            for (int i = 0; i < _consumableTemplates.Length; i++)
                if (_consumableTemplates[i] == null || dir.directory[ModConsumable.FirstBox + i] != _consumableTemplates[i])
                    return false;
            var coop = CoopBehaviour.Instance;
            if (coop == null || coop.Items == null || !coop.Items.BaselineReady || coop.ClientAwaitingWorldSync) return false;
            if (CurrentTopology == SessionTopology.LegacyP2P)
                return coop.Net.Role == Role.Host || (coop.Net.Role == Role.Client && _classicSupplyWorld != Guid.Empty);
            return _dedicatedSupply;
        }

        internal static bool TryBindConsumable(string guid, uint granted, GameObject item)
        {
            if (granted == 0 || granted != _bindGrant || guid != _bindGuid || item == null || !IsConsumableSessionReady(guid)) return false;
            _bindGrant = 0;
            var coop = CoopBehaviour.Instance;
            return coop != null && coop.Items != null && coop.Items.TryBindConsumable(granted, item, _bindPrefab);
        }

        internal static bool TryRequestConsumable(string guid, string requestId, byte op, uint sourceId,
            int prefab, int amount, string offer, Action<bool, uint, int, string> callback)
        {
            if (callback == null || _consumable != null || _bindGrant != 0 || !IsConsumableSessionReady(guid) ||
                !Guid.TryParse(requestId, out Guid id) || SubmittedSupplyActions.Contains(id)) return false;
            var request = new ModConsumable.Request { Id = id, Op = op, SourceId = sourceId,
                PrefabIndex = prefab, ExpectedAmount = amount, OfferKey = offer ?? "" };
            if (!TryGetModHandle(guid, out var owner)) return false;
            int currency = -1;
            int grantPrefab;
            if (owner.ModId == ModConsumable.ModId)
            {
                if (!ModConsumable.TryValidate(request, out _, out currency)) return false;
                grantPrefab = op == 2 ? prefab + ModConsumable.FirstUnit - ModConsumable.FirstBox : prefab;
            }
            else if (!ResolveWorldContent(owner.ModId, request, out grantPrefab)) return false;
            var coop = CoopBehaviour.Instance;
            if (coop == null || coop.WorldGameplayPaused) return false;
            var classic = CurrentTopology == SessionTopology.LegacyP2P;
            bool host = classic && coop.Net.Role == Role.Host;
            if (classic && owner.ModId != ModConsumable.ModId) return false;
            var action = new ConsumableAction { Request = request, ModId = owner.ModId, GrantPrefab = grantPrefab,
                Completed = callback, Deadline = SafeRealtime() + 15f };
            var envelope = new ModPacketReliableMsg
            {
                ModId = owner.ModId, MessageId = ModConsumable.RequestId, PeerNetId = CurrentLocalNetId(),
                RoutingTarget = ModRoutingTarget.ToWorldServer, Payload = ModConsumable.Encode(request)
            };
            if (classic && op == 1)
            {
                if (!WalletSync.Ready || WalletSync.Instance == null) return false;
                bool shared = WalletSync.Instance.Shared;
                envelope.ScopeRef = shared ? SharedCharge : PersonalCharge;
                if (!host && !shared)
                {
                    if (!CoopProfile.ConsumablePayments.Reserve(_classicSupplyWorld, id, currency, ModConsumable.Price,
                        WalletSync.WalletForProfile, CoopProfile.SaveFromGame))
                    {
                        RunGuarded(HandlesById[ModConsumable.ModId],
                            () => callback(false, 0, 0, "Insufficient funds, unpaid receipt or profile unavailable."));
                        return true;
                    }
                    action.EscrowWorld = _classicSupplyWorld;
                }
            }

            _consumable = action;
            SubmittedSupplyActions.Add(id);
            try
            {
                if (host)
                {
                    var hostReply = ExecuteClassicSupply(1u, request, envelope.ScopeRef);
                    if (hostReply != null) FinishConsumable(owner.ModId, hostReply);
                    else if (ReferenceEquals(action, _consumable)) AbortConsumable();
                }
                else if (classic) coop.Net.Broadcast(envelope, DeliveryMethod.ReliableOrdered);
                else coop.Dedicated.Send(envelope, DeliveryMethod.ReliableOrdered);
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
            if (reply.Success && ((request.Op == 3) != (reply.GrantedId == 0) ||
                reply.Remaining != (request.Op == 1 ? request.ExpectedAmount : request.ExpectedAmount - 1))) return;
            _consumable = null;
            if (pending.EscrowWorld != Guid.Empty)
                CoopProfile.ConsumablePayments.Complete(pending.EscrowWorld, reply.Id, reply.Success,
                    WalletSync.WalletForProfile, CoopProfile.SaveFromGame);
            if (!TryGetHandleById(modId, out var handle)) return;
            try
            {
                var coop = CoopBehaviour.Instance;
                if (coop == null || coop.Items == null) return;
                if (reply.Success && CurrentTopology != SessionTopology.LegacyP2P)
                    coop.Items.ApplyConsumableReceipt(modId, request, reply);
                _bindGrant = reply.Success ? reply.GrantedId : 0u;
                _bindPrefab = pending.GrantPrefab;
                _bindGuid = handle.ModGuid;
                RunGuarded(handle, () => pending.Completed(reply.Success, reply.GrantedId, reply.Remaining, reply.Reason));
            }
            finally { _bindGrant = 0; _bindPrefab = 0; _bindGuid = null; }
        }

        private static void ClearConsumableSession()
        {
            _classicSupplyWorld = Guid.Empty;
            _dedicatedSupply = false;
            OnWorldContentHandshake(null, 0);
            _bindGuid = null;
            _bindGrant = 0;
            _nextEscrowQuery = 0;
            SubmittedSupplyActions.Clear();
            HostedSupplyActions.Clear();
            AbortConsumable();
        }

        private static void SendClassicConsumableWorld(NetPeer peer, ModRegistrationRecord[] registrations)
        {
            if (!HasConsumableRegistration(ModConsumable.ModGuid) || registrations == null ||
                !Array.Exists(registrations, ModConsumable.IsCompatible)) return;
            if (GameState.modData == null) GameState.modData = new Dictionary<string, string>();
            var world = DiceJournal.Associate(GameState.modData);
            peer.Send(ClassicSupplyEnvelope(WorldIdentity, world.ToByteArray()), DeliveryMethod.ReliableOrdered);
        }

        private static ModPacketReliableMsg ClassicSupplyEnvelope(ushort scope, byte[] payload) =>
            new ModPacketReliableMsg
            {
                ModId = ModConsumable.ModId, MessageId = ModConsumable.ResponseId, PeerNetId = 1u,
                RoutingTarget = ModRoutingTarget.ToSpecificPlayer, ScopeRef = scope, Payload = payload
            };

        private static void TickConsumables()
        {
            if (_consumable == null && _classicSupplyWorld == Guid.Empty)
            {
                // Initial gameplay packets are intentionally suppressed during an in-place
                // world load. Once ready, request the small world baseline if it was missed.
                if (_consumableTemplates == null || !_sessionStartedEmitted ||
                    CurrentTopology != SessionTopology.LegacyP2P || SafeRealtime() < _nextEscrowQuery) return;
                _nextEscrowQuery = SafeRealtime() + 5f;
                var client = CoopBehaviour.Instance;
                if (client == null || client.Net == null || client.Net.Role != Role.Client ||
                    client.ClientAwaitingWorldSync || !HasConsumableRegistration(ModConsumable.ModGuid)) return;
                client.Net.Broadcast(new ModPacketReliableMsg {
                    ModId = ModConsumable.ModId, MessageId = ModConsumable.RequestId, PeerNetId = CurrentLocalNetId(),
                    RoutingTarget = ModRoutingTarget.ToWorldServer, ScopeRef = WorldIdentity
                }, DeliveryMethod.ReliableOrdered);
                return;
            }
            float now = SafeRealtime();
            if (_consumable != null && now >= _consumable.Deadline) AbortConsumable();
            if (_classicSupplyWorld == Guid.Empty || now < _nextEscrowQuery || _consumable != null ||
                CurrentTopology != SessionTopology.LegacyP2P || !WalletSync.Ready || !_sessionStartedEmitted) return;
            _nextEscrowQuery = now + 5f;
            var charge = CoopProfile.ConsumablePayments.Find(_classicSupplyWorld);
            if (charge == null) return;
            var payload = new byte[32];
            Buffer.BlockCopy(_classicSupplyWorld.ToByteArray(), 0, payload, 0, 16);
            Buffer.BlockCopy(charge.Request.ToByteArray(), 0, payload, 16, 16);
            var coop = CoopBehaviour.Instance;
            if (coop == null || coop.Net == null) return;
            coop.Net.Broadcast(new ModPacketReliableMsg {
                ModId = ModConsumable.ModId, MessageId = ModConsumable.RequestId,
                PeerNetId = CurrentLocalNetId(), RoutingTarget = ModRoutingTarget.ToWorldServer,
                ScopeRef = QueryCharge, Payload = payload
            }, DeliveryMethod.ReliableOrdered);
        }

        private static void HandleConsumablePacket(ModPacketReliableMsg msg, NetPeer fromPeer)
        {
            var coop = CoopBehaviour.Instance;
            if (coop == null || msg.Payload == null) return;
            bool classic = coop.Dedicated == null || !coop.Dedicated.IsActive;
            if (msg.ModId != ModConsumable.ModId)
            {
                if (!classic && msg.PeerNetId == 1 && msg.MessageId == ModConsumable.ResponseId &&
                    msg.RoutingTarget == ModRoutingTarget.ToSpecificPlayer && msg.ScopeRef == 0 &&
                    ContentMods.TryGetValue(msg.ModId, out var package) && package.Negotiated && IsInSession &&
                    ModConsumable.TryReadWorldContent(msg.Payload, out ModConsumable.Reply result))
                    FinishConsumable(msg.ModId, result);
                return;
            }
            if (!HasConsumableRegistration(ModConsumable.ModGuid)) return;
            if (classic && coop.Net != null && coop.Net.Role == Role.Host)
            {
                if (fromPeer == null || msg.MessageId != ModConsumable.RequestId ||
                    msg.RoutingTarget != ModRoutingTarget.ToWorldServer || !IsInSession) return;
                uint sender = coop.Net.PlayerNetIdForPeer(fromPeer);
                if (sender <= 1 || !AdmitPacket(sender, msg.ModId, true, msg.Payload.Length, out ushort schema) ||
                    schema != ModConsumable.Schema || !P2PRemotePeers.TryGetValue(sender, out var remote) ||
                    !Array.Exists(remote.Mods, ModConsumable.IsCompatible)) return;

                if (msg.ScopeRef == WorldIdentity && msg.Payload.Length == 0)
                {
                    SendClassicConsumableWorld(fromPeer, remote.Mods);
                    return;
                }
                if (msg.ScopeRef == QueryCharge)
                {
                    if (msg.Payload.Length != 32 || GameState.modData == null) return;
                    byte[] data = new byte[16];
                    Buffer.BlockCopy(msg.Payload, 0, data, 0, 16);
                    if (new Guid(data) != DiceJournal.Associate(GameState.modData)) return;
                    Buffer.BlockCopy(msg.Payload, 16, data, 0, 16);
                    var id = new Guid(data);
                    if (id == Guid.Empty) return;
                    var key = ReceiptKey + id.ToString("N");
                    if (!GameState.modData.TryGetValue(key, out string result))
                    {
                        // Ordered query closes a never-delivered order in this same world.
                        // A late duplicate cannot create a box after the refund.
                        GameState.modData[key] = result = "0";
                    }
                    if (result != "0" && result != "1") return;
                    fromPeer.Send(ClassicSupplyEnvelope(QueryCharge, ModConsumable.Encode(
                        new ModConsumable.Reply { Id = id, Success = result == "1" })), DeliveryMethod.ReliableOrdered);
                    return;
                }
                if (!ModConsumable.TryRead(msg.Payload, out ModConsumable.Request order)) return;
                var reply = ExecuteClassicSupply(sender, order, msg.ScopeRef);
                if (reply != null)
                    fromPeer.Send(ClassicSupplyEnvelope(0, ModConsumable.Encode(reply)), DeliveryMethod.ReliableOrdered);
                return;
            }

            // Classic does not forward these reserved messages. The sender must be the
            // authority, never a peer broadcasting an event under the same mod id.
            if (msg.PeerNetId != 1 || msg.MessageId != ModConsumable.ResponseId ||
                msg.RoutingTarget != ModRoutingTarget.ToSpecificPlayer) return;
            if (classic && msg.ScopeRef == WorldIdentity && msg.Payload.Length == 16 &&
                coop.Net != null && coop.Net.Role == Role.Client)
            {
                _classicSupplyWorld = new Guid(msg.Payload);
                return;
            }
            if (!ModConsumable.TryRead(msg.Payload, out ModConsumable.Reply receipt)) return;
            if (classic && msg.ScopeRef == QueryCharge)
            {
                if (_classicSupplyWorld != Guid.Empty && WalletSync.Ready && _consumable == null)
                    CoopProfile.ConsumablePayments.Complete(_classicSupplyWorld, receipt.Id, receipt.Success,
                        WalletSync.WalletForProfile, CoopProfile.SaveFromGame);
                return;
            }
            if (msg.ScopeRef == 0 && IsInSession) FinishConsumable(msg.ModId, receipt);
        }

        private static string ShelfKey(int port, int prefab) =>
            StockKey + port.ToString(CultureInfo.InvariantCulture) + "." + prefab.ToString(CultureInfo.InvariantCulture);

        internal static bool TryGetClassicShelf(int port, int prefab, out long remainingMs, out Vector3 realPos)
        {
            remainingMs = 0;
            realPos = default;
            if (CurrentTopology != SessionTopology.LegacyP2P || GameState.modData == null) return false;
            var key = ShelfKey(port, prefab);
            if (!GameState.modData.TryGetValue(key, out string stamp) ||
                !long.TryParse(stamp, NumberStyles.None, CultureInfo.InvariantCulture, out long due) ||
                !GameState.modData.TryGetValue(key + ".Position", out var offer)) return false;
            var order = new ModConsumable.Request { OfferKey = offer, Op = 1 };
            if (!ModConsumable.TryGetShelfPosition(order, out realPos)) return false;
            remainingMs = Math.Min(ModConsumable.RestockMs, Math.Max(0L, due - NowMs()));
            return remainingMs > 0;
        }

        private static ModConsumable.Reply ExecuteClassicSupply(uint sender, ModConsumable.Request order, ushort charge)
        {
            var denial = new ModConsumable.Reply { Id = order.Id, Reason = "Item unavailable." };
            if (!ModConsumable.TryValidate(order, out int port, out int currency)) return denial;
            if (GameState.modData == null) GameState.modData = new Dictionary<string, string>();
            string resultKey = ReceiptKey + order.Id.ToString("N");
            if (GameState.modData.ContainsKey(resultKey) || !HostedSupplyActions.Add(order.Id)) return null;
            bool buy = order.Op == 1;
            string shelf = null;
            int[] wallet = null;
            bool paid = false;
            if (buy)
            {
                GameState.modData[resultKey] = "0";
                var balances = WalletSync.Instance;
                if (balances == null || !WalletSync.Ready || charge != (balances.Shared ? SharedCharge : PersonalCharge))
                {
                    denial.Reason = "Wallet mode changed. Try again.";
                    return denial;
                }
                shelf = ShelfKey(port, order.PrefabIndex);
                if (GameState.modData.TryGetValue(shelf, out var stamp) &&
                    long.TryParse(stamp, NumberStyles.None, CultureInfo.InvariantCulture, out long due) && due > NowMs())
                {
                    denial.Reason = "This colour is sold out.";
                    return denial;
                }
                if (sender == 1 || balances.Shared)
                {
                    wallet = PlayerGold.currency;
                    if (wallet == null || currency >= wallet.Length || wallet[currency] < ModConsumable.Price)
                    {
                        denial.Reason = "Insufficient funds.";
                        return denial;
                    }
                    wallet[currency] -= ModConsumable.Price;
                    paid = true;
                }
            }

            bool applied = false;
            try
            {
                if (!IsConsumableSessionReady(ModConsumable.ModGuid)) return denial;
                var coop = CoopBehaviour.Instance;
                if (coop == null || coop.WorldGameplayPaused || coop.Items == null) return denial;
                applied = coop.Items.TryApplyHostedConsumable(sender, order,
                    out uint granted, out int remaining, out string reason);
                if (!applied)
                {
                    denial.Reason = reason ?? denial.Reason;
                    return denial;
                }
                if (buy)
                {
                    GameState.modData[resultKey] = "1";
                    GameState.modData[shelf + ".Position"] = order.OfferKey;
                    GameState.modData[shelf] = (NowMs() + ModConsumable.RestockMs).ToString(CultureInfo.InvariantCulture);
                }
                return new ModConsumable.Reply { Id = order.Id, Success = true, GrantedId = granted, Remaining = remaining };
            }
            finally
            {
                if (!applied && paid) wallet[currency] += ModConsumable.Price;
            }
        }
    }
}
