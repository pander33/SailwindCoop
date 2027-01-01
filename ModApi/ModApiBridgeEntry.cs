using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.ModApi
{
    /// <summary>
    /// Reflection-friendly primitive entry point for zero-dependency Tools/ModApiSdk/CoopModBridge.cs.
    /// Exposes only BCL and UnityEngine types in method signatures so third-party mods can bind via
    /// Delegate.CreateDelegate without referencing SailwindCoop.dll.
    /// </summary>
    public static partial class CoopModApiBridgeEntry
    {
        private static readonly object BridgeLeaseSync = new object();
        private static readonly Dictionary<uint, ModBubbleLinkLease> BridgeLeases = new Dictionary<uint, ModBubbleLinkLease>();
        private static uint _nextBridgeLeaseId = 1u;

        private static readonly object BridgeInterpSync = new object();
        private static readonly Dictionary<uint, IModNetInterpolator> BridgeInterps = new Dictionary<uint, IModNetInterpolator>();
        private static uint _nextBridgeInterpId = 1u;

        // Keep legacy entry names/signatures unique: old copied bridges use GetMethod(name).
        private sealed class BridgeSubscription : IDisposable
        {
            private Action _detach;

            internal void Add<T>(T callback, Action<T> add, Action<T> remove) where T : class
            {
                if (callback == null) return;
                add(callback);
                _detach += () => remove(callback);
            }

            public void Dispose() => System.Threading.Interlocked.Exchange(ref _detach, null)?.Invoke();
        }

        public static IDisposable SubscribeBridgeCallbacks(
            string modGuid,
            Action<byte, uint, Guid, bool, bool> onSessionStarted,
            Action<string> onSessionEnded,
            Action<ushort, Guid, byte, double, double> onVesselAcquired,
            Action<ushort, Guid, string> onVesselReleased,
            Action<ushort, Guid> onVesselPrewarmed,
            Action<float> onNetworkTick,
            Action<uint, uint, uint, bool, bool, string> onBubbleAuthorityChanged,
            Action<uint> onPeerJoinedSession,
            Action<uint> onPeerLeftSession,
            Action<uint> onPeerJoinedBubble,
            Action<uint> onPeerLeftBubble,
            Action<uint, int, GameObject> onItemRegistered,
            Action<uint> onItemDespawned,
            Action<float> onNetworkLateTick,
            Action<byte, ushort, ushort, Guid, uint, Guid, string, uint, bool, bool, bool, byte[]> onStateChanged)
        {
            if (!CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle)) return null;
            var subscription = new BridgeSubscription();
            // Store the exact adapted delegates so disposal removes only this subscription.
            if (onSessionStarted != null) subscription.Add<Action<ModSessionStartedContext>>(
                ctx => onSessionStarted((byte)ctx.Topology, ctx.LocalNetId, ctx.LocalPlayerId, ctx.IsBubbleLeader, ctx.IsWorldAuthority),
                cb => handle.SessionStarted += cb, cb => handle.SessionStarted -= cb);
            if (onSessionEnded != null) subscription.Add<Action<ModSessionEndedContext>>(
                ctx => onSessionEnded(ctx.Reason), cb => handle.SessionEnded += cb, cb => handle.SessionEnded -= cb);
            if (onVesselAcquired != null) subscription.Add<Action<VesselSimAcquiredContext>>(
                ctx => onVesselAcquired(ctx.BoatIndex, ctx.VesselId, (byte)ctx.Reason, ctx.ElapsedGameHours, ctx.ElapsedRealSeconds),
                cb => handle.VesselSimulationAcquired += cb, cb => handle.VesselSimulationAcquired -= cb);
            if (onVesselReleased != null) subscription.Add<Action<VesselSimReleasedContext>>(
                ctx => onVesselReleased(ctx.BoatIndex, ctx.VesselId, ctx.Reason),
                cb => handle.VesselSimulationReleased += cb, cb => handle.VesselSimulationReleased -= cb);
            if (onVesselPrewarmed != null) subscription.Add<Action<VesselPrewarmContext>>(
                ctx => onVesselPrewarmed(ctx.BoatIndex, ctx.VesselId),
                cb => handle.VesselPrewarmed += cb, cb => handle.VesselPrewarmed -= cb);
            subscription.Add(onNetworkTick, cb => handle.NetworkTick += cb, cb => handle.NetworkTick -= cb);
            if (onBubbleAuthorityChanged != null) subscription.Add<Action<ModBubbleAuthorityChangedContext>>(
                ctx => onBubbleAuthorityChanged(ctx.BubbleId, ctx.BubbleEpoch, ctx.LeaderNetId, ctx.IsBubbleLeader, ctx.WasBubbleLeader, ctx.Reason),
                cb => handle.BubbleAuthorityChanged += cb, cb => handle.BubbleAuthorityChanged -= cb);
            subscription.Add(onPeerJoinedSession, cb => handle.PeerJoinedSession += cb, cb => handle.PeerJoinedSession -= cb);
            subscription.Add(onPeerLeftSession, cb => handle.PeerLeftSession += cb, cb => handle.PeerLeftSession -= cb);
            subscription.Add(onPeerJoinedBubble, cb => handle.PeerJoinedBubble += cb, cb => handle.PeerJoinedBubble -= cb);
            subscription.Add(onPeerLeftBubble, cb => handle.PeerLeftBubble += cb, cb => handle.PeerLeftBubble -= cb);
            subscription.Add(onItemRegistered, cb => handle.ItemRegistered += cb, cb => handle.ItemRegistered -= cb);
            subscription.Add(onItemDespawned, cb => handle.ItemDespawned += cb, cb => handle.ItemDespawned -= cb);
            subscription.Add(onNetworkLateTick, cb => handle.NetworkLateTick += cb, cb => handle.NetworkLateTick -= cb);
            if (onStateChanged != null) subscription.Add<Action<ModStateChangeEvent>>(
                ev => onStateChanged((byte)ev.Scope, ev.KeyId, ev.BoatIndex, ev.VesselId, ev.ItemId, ev.PlayerId,
                    ev.SceneKey, ev.Revision, ev.Deleted, ev.FromServerPlugin, ev.IsBaseline, ev.Value),
                cb => handle.State.StateChanged += cb, cb => handle.State.StateChanged -= cb);
            return subscription;
        }

        public const int BridgeApiVersion = 1;

        public static int GetApiVersion() => BridgeApiVersion;

        public static bool IsInSession() => CoopModApi.IsInSession;

        public static byte GetTopology() => (byte)CoopModApi.Topology;

        public static uint RegisterMod(
            string modGuid,
            string displayName,
            string modVersion,
            ushort schemaVersion,
            byte requirementPolicy,
            uint configFingerprint)
        {
            ModRequirementPolicy req = requirementPolicy <= (byte)ModRequirementPolicy.WorldCritical
                ? (ModRequirementPolicy)requirementPolicy
                : ModRequirementPolicy.SessionSymmetric;

            ICoopModHandle handle = CoopModApi.RegisterMod(new ModRegistrationSpec
            {
                ModGuid = modGuid,
                DisplayName = displayName,
                ModVersion = modVersion,
                SchemaVersion = schemaVersion,
                Requirement = req,
                ConfigFingerprint = configFingerprint,
                PrefabFingerprint = ModApiRuntime.ConsumableFingerprint(modGuid, modVersion, schemaVersion, req, configFingerprint),
            });
            return handle.ModId;
        }

        // Additive extension to API 3. Older clients need not expose these optional methods.
        public static bool RegisterConsumablePrefabs(string modGuid, GameObject[] prefabs)
            => ModApiRuntime.RegisterConsumablePrefabs(modGuid, prefabs);

        public static bool IsConsumableNetworkGame(string modGuid)
        {
            // Session readiness is deliberately narrower than "must not run solo".
            // Keep the latter true during reconnect, paused scenes and hosted world copies.
            return Runtime.CoopBehaviour.Instance == null || IsInSession() || !ModApiRuntime.IsSoloWorld;
        }

        public static bool IsConsumableSessionReady(string modGuid)
            => ModApiRuntime.IsConsumableSessionReady(modGuid);

        public static bool TryBindConsumable(string modGuid, uint grantedId, GameObject item)
            => ModApiRuntime.TryBindConsumable(modGuid, grantedId, item);

        public static bool TryRequestConsumable(string modGuid, string requestId, byte op, uint sourceId,
            int prefabIndex, int expectedAmount, string offerKey, Action<bool, uint, int, string> completed)
            => ModApiRuntime.TryRequestConsumable(modGuid, requestId, op, sourceId, prefabIndex,
                expectedAmount, offerKey, completed);

        public static bool SetLifecycleCallbacks(
            string modGuid,
            Action<byte, uint, Guid, bool, bool> onSessionStarted,
            Action<string> onSessionEnded,
            Action<ushort, Guid, byte, double, double> onVesselAcquired,
            Action<ushort, Guid, string> onVesselReleased,
            Action<ushort, Guid> onVesselPrewarmed,
            Action<float> onNetworkTick)
        {
            if (!CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
                return false;

            if (onSessionStarted != null)
                handle.SessionStarted += ctx => onSessionStarted((byte)ctx.Topology, ctx.LocalNetId, ctx.LocalPlayerId, ctx.IsBubbleLeader, ctx.IsWorldAuthority);
            if (onSessionEnded != null)
                handle.SessionEnded += ctx => onSessionEnded(ctx.Reason);
            if (onVesselAcquired != null)
                handle.VesselSimulationAcquired += ctx => onVesselAcquired(ctx.BoatIndex, ctx.VesselId, (byte)ctx.Reason, ctx.ElapsedGameHours, ctx.ElapsedRealSeconds);
            if (onVesselReleased != null)
                handle.VesselSimulationReleased += ctx => onVesselReleased(ctx.BoatIndex, ctx.VesselId, ctx.Reason);
            if (onVesselPrewarmed != null)
                handle.VesselPrewarmed += ctx => onVesselPrewarmed(ctx.BoatIndex, ctx.VesselId);
            if (onNetworkTick != null)
                handle.NetworkTick += onNetworkTick;
            return true;
        }

        public static bool RegisterPacketHandler(
            string modGuid,
            ushort messageId,
            bool reliable,
            Action<uint, ushort, bool, byte[]> handler)
        {
            if (!CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle) || handler == null)
                return false;

            if (reliable)
            {
                handle.Net.RegisterReliableHandler(messageId, (ctx, reader) =>
                {
                    byte[] raw = reader.ReadRemainingBytes();
                    handler(ctx.SenderNetId, ctx.MessageId, true, raw);
                });
            }
            else
            {
                handle.Net.RegisterUnreliableHandler(messageId, (ctx, reader) =>
                {
                    byte[] raw = reader.ReadRemainingBytes();
                    handler(ctx.SenderNetId, ctx.MessageId, false, raw);
                });
            }
            return true;
        }

        public static void SendPacket(
            string modGuid,
            byte routingTarget,
            ushort messageId,
            uint targetNetId,
            ushort scopeRef,
            bool reliable,
            byte[] rawPayload)
        {
            if (!CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
                return;

            byte[] data = rawPayload ?? Array.Empty<byte>();
            Action<ModPayloadWriter> write = w => w.WriteRawBytes(data, 0, data.Length);
            switch ((ModRoutingTarget)routingTarget)
            {
                case ModRoutingTarget.ToWorldServer:
                    handle.Net.SendToWorldServer(messageId, write);
                    break;
                case ModRoutingTarget.ToBubbleLeader:
                    handle.Net.SendToBubbleLeader(messageId, write, reliable);
                    break;
                case ModRoutingTarget.ToBubbleMembers:
                    handle.Net.BroadcastToBubbleMembers(messageId, write, reliable, includeSelf: false);
                    break;
                case ModRoutingTarget.ToAllSessionPeers:
                    handle.Net.BroadcastToSessionPeers(messageId, write, reliable, includeSelf: false);
                    break;
                case ModRoutingTarget.ToBoatSimulators:
                    handle.Net.BroadcastToBoatSimulators(scopeRef, messageId, write, reliable);
                    break;
                case ModRoutingTarget.ToSpecificPlayer:
                    handle.Net.SendToPlayer(targetNetId, messageId, write, reliable);
                    break;
                case ModRoutingTarget.ToNearbyPeers:
                    handle.Net.BroadcastNearbyUnreliable(messageId, scopeRef > 0 ? scopeRef : 70f, write);
                    break;
            }
        }

        public static bool TryGetState(
            string modGuid,
            byte scope,
            ushort keyId,
            ushort boatIndex,
            uint itemId,
            Guid playerId,
            string sceneKey,
            out byte[] value,
            out uint revision)
        {
            value = null;
            revision = 0u;
            if (!CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
                return false;

            switch ((ModStateScope)scope)
            {
                case ModStateScope.Global: return handle.State.TryGetGlobal(keyId, out value, out revision);
                case ModStateScope.Vessel: return handle.State.TryGetVessel(boatIndex, keyId, out value, out revision);
                case ModStateScope.Item: return handle.State.TryGetItem(itemId, keyId, out value, out revision);
                case ModStateScope.Player: return handle.State.TryGetPlayer(playerId, keyId, out value, out revision);
                case ModStateScope.Scene: return handle.State.TryGetScene(sceneKey, keyId, out value, out revision);
                default: return false;
            }
        }

        public static bool SetState(
            string modGuid,
            byte scope,
            ushort keyId,
            ushort boatIndex,
            uint itemId,
            Guid playerId,
            string sceneKey,
            byte[] value,
            byte visibility)
        {
            if (!ModApiRuntime.IsInSession && !ModApiRuntime.IsSoloWorld) return false;
            if (!CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
                return false;

            ModVisibility vis = visibility <= (byte)ModVisibility.BubbleOnly
                ? (ModVisibility)visibility
                : ModVisibility.Public;

            switch ((ModStateScope)scope)
            {
                case ModStateScope.Vessel:
                    handle.State.SetVesselState(boatIndex, keyId, value, vis);
                    return true;
                case ModStateScope.Item:
                    handle.State.SetItemState(itemId, keyId, value, vis);
                    return true;
                case ModStateScope.Player:
                    handle.State.SetPlayerState(playerId, keyId, value, vis);
                    return true;
                case ModStateScope.Global:
                {
                    ModVisibility scopedVis = vis == ModVisibility.OwnerOnly ? ModVisibility.Public : vis;
                    handle.State.SubmitTransaction(tx =>
                    {
                        if (value == null) tx.Delete(ModStateScope.Global, keyId);
                        else tx.PutGlobal(keyId, value, scopedVis);
                    });
                    return true;
                }
                case ModStateScope.Scene:
                {
                    ModVisibility scopedVis = vis == ModVisibility.OwnerOnly ? ModVisibility.Public : vis;
                    handle.State.SubmitTransaction(tx =>
                    {
                        if (value == null) tx.Delete(ModStateScope.Scene, keyId, sceneKey: sceneKey);
                        else tx.PutScene(sceneKey, keyId, value, scopedVis);
                    });
                    return true;
                }
                default:
                    return false;
            }
        }

        public static Guid SubmitSingleCas(
            string modGuid,
            byte scope,
            ushort keyId,
            ushort boatIndex,
            uint itemId,
            Guid playerId,
            string sceneKey,
            byte[] value,
            uint expectedRevision,
            Action<Guid, ulong, byte, uint[], string> onReceipt)
        {
            if (!CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
                return Guid.Empty;

            return handle.State.SubmitTransaction(
                tx =>
                {
                    if (value == null)
                        tx.Delete((ModStateScope)scope, keyId, boatIndex, itemId, playerId, sceneKey, expectedRevision);
                    else
                        tx.PutCas((ModStateScope)scope, keyId, value, expectedRevision, boatIndex, itemId, playerId, sceneKey);
                },
                res => onReceipt?.Invoke(res.ClientRequestGuid, res.OperationId, (byte)res.Status, res.Revisions, res.ErrorMessage));
        }

        public static bool SimulatesBoat(string modGuid, ushort boatIndex)
        {
            if (!CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
                return ModApiRuntime.IsSoloWorld;
            return handle.Authority.SimulatesBoat(boatIndex);
        }

        public static bool CanControlItem(string modGuid, uint itemId)
        {
            if (!CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
                return ModApiRuntime.IsSoloWorld;
            return handle.Authority.CanControlItem(itemId);
        }

        public static bool TryGetBoatIndex(string modGuid, Transform boatOrChild, out ushort boatIndex)
        {
            if (!CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
            {
                boatIndex = ushort.MaxValue;
                return false;
            }
            return handle.Entities.TryGetBoatIndex(boatOrChild, out boatIndex);
        }

        public static bool TryGetBoatBody(string modGuid, ushort boatIndex, out Transform boatBody)
        {
            if (!CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
            {
                boatBody = null;
                return false;
            }
            return handle.Entities.TryGetBoatBody(boatIndex, out boatBody);
        }

        public static bool TryGetItemId(string modGuid, Component itemOrSaveable, out uint itemId)
        {
            if (!CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
            {
                itemId = 0u;
                return false;
            }
            return handle.Entities.TryGetItemId(itemOrSaveable, out itemId);
        }

        public static bool TryGetItem(string modGuid, uint itemId, out GameObject itemObject)
        {
            if (!CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
            {
                itemObject = null;
                return false;
            }
            return handle.Entities.TryGetItem(itemId, out itemObject);
        }

        public static bool TrySetItemPoseSafe(string modGuid, uint itemId, Vector3 worldPos, Quaternion worldRot, bool kinematic)
        {
            return CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle) &&
                   handle.Entities.TrySetItemPoseSafe(itemId, worldPos, worldRot, kinematic);
        }

        public static Transform GetLocalPlayerRenderBody(string modGuid)
        {
            return CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle)
                ? handle.Entities.GetLocalPlayerRenderBody()
                : null;
        }

        public static Vector3 ToRealPos(Vector3 localPos) => Sync.CoordSpace.LocalToReal(localPos);

        public static Vector3 ToLocalPos(Vector3 realPos) => Sync.CoordSpace.RealToLocal(realPos);

        public static bool RegisterStateChangedCallback(
            string modGuid,
            Action<byte, ushort, ushort, Guid, uint, Guid, string, uint, bool, bool, bool, byte[]> onStateChanged)
        {
            if (onStateChanged == null || !CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
                return false;

            handle.State.StateChanged += ev => onStateChanged(
                (byte)ev.Scope,
                ev.KeyId,
                ev.BoatIndex,
                ev.VesselId,
                ev.ItemId,
                ev.PlayerId,
                ev.SceneKey,
                ev.Revision,
                ev.Deleted,
                ev.FromServerPlugin,
                ev.IsBaseline,
                ev.Value);
            return true;
        }

        public static void ToBoatLocal(
            string modGuid,
            ushort boatIndex,
            Vector3 worldPos,
            Quaternion worldRot,
            out Vector3 localPos,
            out Quaternion localRot)
        {
            if (CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
            {
                BoatLocalPose pose = handle.Coords.ToBoatLocal(boatIndex, worldPos, worldRot);
                localPos = pose.LocalPosition;
                localRot = pose.LocalRotation;
                return;
            }
            localPos = worldPos;
            localRot = worldRot;
        }

        public static bool TryToBoatWorld(
            string modGuid,
            ushort boatIndex,
            Vector3 localPos,
            Quaternion localRot,
            out Vector3 worldPos,
            out Quaternion worldRot)
        {
            if (CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
            {
                return handle.Coords.TryToBoatWorld(new BoatLocalPose(boatIndex, localPos, localRot), out worldPos, out worldRot);
            }
            worldPos = localPos;
            worldRot = localRot;
            return false;
        }

        public static uint AcquireVesselLink(
            string modGuid,
            ushort boatIndexA,
            ushort boatIndexB,
            string reason,
            float ttlSeconds = 15f)
        {
            if (!CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
                return 0u;

            ModBubbleLinkLease lease = handle.Bubbles.AcquireVesselLink(boatIndexA, boatIndexB, reason, ttlSeconds);
            if (lease == null)
                return 0u;

            lock (BridgeLeaseSync)
            {
                uint id = _nextBridgeLeaseId++;
                if (id == 0u) id = _nextBridgeLeaseId++;
                BridgeLeases[id] = lease;
                return id;
            }
        }

        public static void ReleaseVesselLink(uint leaseTokenId)
        {
            if (leaseTokenId == 0u) return;
            ModBubbleLinkLease lease = null;
            lock (BridgeLeaseSync)
            {
                if (BridgeLeases.TryGetValue(leaseTokenId, out lease))
                    BridgeLeases.Remove(leaseTokenId);
            }
            try { lease?.Dispose(); } catch { }
        }

        internal static void ClearBridgeLeases()
        {
            ModBubbleLinkLease[] snapshot;
            lock (BridgeLeaseSync)
            {
                if (BridgeLeases.Count == 0) return;
                snapshot = new ModBubbleLinkLease[BridgeLeases.Count];
                BridgeLeases.Values.CopyTo(snapshot, 0);
                BridgeLeases.Clear();
            }
            for (int i = 0; i < snapshot.Length; i++)
            {
                try { snapshot[i]?.Dispose(); } catch { }
            }
        }

        public static uint SendMediaStream(string modGuid, uint targetNetId, byte mediaKind, byte[] data)
        {
            if (!CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
                return 0u;
            if (!Enum.IsDefined(typeof(ModMediaKind), mediaKind))
                return 0u;
            return handle.Streams.SendMediaStream(targetNetId, (ModMediaKind)mediaKind, data);
        }

        public static bool RegisterStreamHandler(
            string modGuid,
            byte mediaKind,
            Action<uint, uint, byte, byte[]> handler)
        {
            if (handler == null || !CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
                return false;
            if (!Enum.IsDefined(typeof(ModMediaKind), mediaKind))
                return false;

            handle.Streams.RegisterStreamHandler((ModMediaKind)mediaKind, ctx =>
                handler(ctx.SenderNetId, ctx.StreamId, (byte)ctx.MediaKind, ctx.Data));
            return true;
        }

        public static void RunGuarded(string modGuid, Action body)
        {
            if (body == null) return;
            if (CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
                CoopModApi.RunGuarded(handle, body);
            else
                body();
        }

        // ---- BridgeApiVersion 2 entry points --------------------------------

        public static bool IsPeerCompatible(string modGuid, uint peerNetId)
        {
            if (peerNetId == 0u || !CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
                return false;
            return handle.IsPeerCompatible(peerNetId);
        }

        /// <summary>Reads the current sampled WorldServer tick without granting authority.</summary>
        public static bool TryGetNetworkTimeMs(out long tickMs)
            => CoopModApi.TryGetNetworkTimeMs(out tickMs);

        public static bool TryGetNetworkRunTimeMs(out Guid run, out long tickMs)
            => CoopModApi.TryGetNetworkRunTimeMs(out run, out tickMs);

        public static uint GetLocalNetId(string modGuid)
        {
            if (!CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
                return 0u;
            return handle.Authority.LocalNetId;
        }

        public static bool IsWorldAuthority(string modGuid)
        {
            if (!CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
                return ModApiRuntime.IsSoloWorld;
            return handle.Authority.IsWorldAuthority;
        }

        public static bool TryGetPlayerRealPos(string modGuid, uint netId, out Vector3 realPos, out bool isAvatarPlaced)
        {
            realPos = Vector3.zero;
            isAvatarPlaced = false;
            if (netId == 0u || !CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
                return false;
            if (!handle.Entities.TryGetPlayer(netId, out ModPlayerInfo info) || info == null)
                return false;
            isAvatarPlaced = info.IsAvatarPlaced;
            if (!info.HasRealPosition)
                return false;
            realPos = info.RealPosition;
            return true;
        }

        public static bool TryGetPlayerName(string modGuid, uint netId, out string playerName)
        {
            playerName = "";
            if (netId == 0u || !CoopModApi.TryGetModHandle(modGuid, out _))
                return false;
            return ModApiRuntime.TryResolveExactPlayerName(netId, out playerName);
        }

        private static IModEntityDiscovery Discovery(string modGuid)
            => CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle)
                ? handle.Entities as IModEntityDiscovery : null;

        public static uint[] GetBubblePeerNetIds(string modGuid)
            => Discovery(modGuid)?.GetBubblePeerNetIds() ?? Array.Empty<uint>();

        public static ushort[] GetVesselBoatIndices(string modGuid, int prefabIndex)
            => Discovery(modGuid)?.GetVesselBoatIndices(prefabIndex) ?? Array.Empty<ushort>();

        public static IDisposable WatchVesselBodies(string modGuid, Action<ushort, Guid, int, bool, Transform> onAttached,
            Action<ushort, Guid> onDetached, int prefabIndex)
            => CoopModApi.TryGetModHandle(modGuid, out var handle) && handle is IModVesselBodyEvents events
                ? events.WatchVesselBodies(onAttached, onDetached, prefabIndex) : null;

        public static bool TryGetVesselInfo(string modGuid, ushort boatIndex, out Guid vesselId, out int prefabIndex, out bool isClone)
        {
            vesselId = Guid.Empty;
            prefabIndex = 0;
            isClone = false;
            return Discovery(modGuid)?.TryGetVesselInfo(boatIndex, out vesselId, out prefabIndex, out isClone) == true;
        }

        public static bool TryGetVesselBoatIndex(string modGuid, Guid vesselId, out ushort boatIndex)
        {
            boatIndex = ushort.MaxValue;
            return Discovery(modGuid)?.TryGetVesselBoatIndex(vesselId, out boatIndex) == true;
        }

        public static uint[] GetTrackedItemIds(string modGuid, int prefabIndex)
            => Discovery(modGuid)?.GetTrackedItemIds(prefabIndex) ?? Array.Empty<uint>();

        public static bool TryGetPlayerId(string modGuid, uint netId, out Guid playerId)
        {
            playerId = Guid.Empty;
            return Discovery(modGuid)?.TryGetPlayerId(netId, out playerId) == true;
        }

        public static uint[] GetSessionPeerNetIds(string modGuid)
        {
            if (!CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
                return Array.Empty<uint>();
            return handle.Entities.GetSessionPeerNetIds();
        }

        public static void SetInputCapture(string modGuid, byte captureFlags)
        {
            if (!CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
                return;
            handle.Input.SetInputCapture((ModInputCaptureFlags)captureFlags);
        }

        public static uint GetExternalUiBlocks(string modGuid)
        {
            if (!CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
                return (uint)ModApiRuntime.GetExternalUiBlocksForMod(0u);
            return (uint)handle.Input.GetExternalUiBlocks();
        }

        public static void ShowToast(string modGuid, string text, float lifetimeSeconds)
        {
            if (string.IsNullOrEmpty(text)) return;
            if (CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
                handle.Input.ShowToast(text, lifetimeSeconds);
            else
                ModApiRuntime.ShowToastInternal(text, lifetimeSeconds);
        }

        public static Camera PickRenderCamera(string modGuid)
        {
            if (CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
                return handle.Entities.PickRenderCamera();
            return Camera.main;
        }

        public static Transform GetLocalBoat(string modGuid)
        {
            if (CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
                return handle.Entities.GetLocalBoat();
            return null;
        }

        // ---- BridgeApiVersion 3 entry points --------------------------------

        public static bool RegisterKeybind(
            string modGuid,
            string keybindId,
            string label,
            KeyCode defaultKey,
            bool allowNone,
            Func<KeyCode> getKey,
            Action<KeyCode> setKey)
        {
            if (!CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
                return false;
            return handle.Input.RegisterKeybind(keybindId, label, defaultKey, allowNone, getKey, setKey);
        }

        public static bool UnregisterKeybind(string modGuid, string keybindId)
        {
            if (!CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
                return false;
            return handle.Input.UnregisterKeybind(keybindId);
        }

        public static void NotifyKeybindChanged(string modGuid)
        {
            if (CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
                handle.Input.NotifyKeybindChanged();
        }

        // ---- BridgeApiVersion 4 entry points --------------------------------

        public static bool RegisterCustomPrefabs(string modGuid, GameObject[] prefabs)
        {
            if (prefabs == null || !CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
                return false;
            return ModApiRuntime.TryRegisterLegacyPrefabs(handle, prefabs);
        }

        public static bool IsBubbleLeader(string modGuid)
        {
            if (!CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
                return ModApiRuntime.IsSoloWorld;
            return handle.Authority.IsBubbleLeader;
        }

        public static uint GetBubbleId(string modGuid)
        {
            if (!CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
                return 0u;
            return handle.Authority.BubbleId;
        }

        public static uint GetBubbleEpoch(string modGuid)
        {
            if (!CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
                return 0u;
            return handle.Authority.BubbleEpoch;
        }

        public static Guid GetLocalPlayerId(string modGuid)
        {
            if (!CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
                return Guid.Empty;
            return handle.Authority.LocalPlayerId;
        }

        public static bool GetGameCalendar(out int gameDay, out float timeOfDay, out bool isWorldPaused)
        {
            gameDay = 0;
            timeOfDay = 0f;
            isWorldPaused = false;
            try
            {
                gameDay = GameState.day;
                timeOfDay = Sun.sun != null ? Sun.sun.localTime : 0f;
                var coop = Runtime.CoopBehaviour.Instance;
                isWorldPaused = coop != null && coop.WorldGameplayPaused;
                return true;
            }
            catch
            {
                var coop = Runtime.CoopBehaviour.Instance;
                isWorldPaused = coop != null && coop.WorldGameplayPaused;
                return false;
            }
        }

        public static void AbortStream(string modGuid, uint streamId)
        {
            if (streamId != 0u && CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
                handle.Streams.AbortStream(streamId);
        }

        public static bool TryGetVesselId(string modGuid, ushort boatIndex, out Guid vesselId)
        {
            vesselId = Guid.Empty;
            return CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle) &&
                   handle.Entities.TryGetVesselId(boatIndex, out vesselId);
        }

        public static ushort GetItemSupportBoat(string modGuid, uint itemId)
        {
            if (!CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
                return ushort.MaxValue;
            return handle.Entities.GetItemSupportBoat(itemId);
        }

        public static Vector3 GetAuthoritativeBoatVelocity(string modGuid, ushort boatIndex)
        {
            if (!CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
                return Vector3.zero;
            return handle.Entities.GetAuthoritativeBoatVelocity(boatIndex);
        }

        public static void SendRpc(
            string modGuid,
            byte routingTarget,
            ushort messageId,
            byte[] requestPayload,
            Action<byte[]> onResponse,
            long timeoutMs)
        {
            if (!CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
            {
                onResponse?.Invoke(null);
                return;
            }
            byte[] data = requestPayload ?? Array.Empty<byte>();
            Action<ModPayloadWriter> write = w => w.WriteRawBytes(data, 0, data.Length);
            Action<ModPayloadReader> wrapped = onResponse == null
                ? (Action<ModPayloadReader>)null
                : reader => onResponse(reader != null ? reader.ReadRemainingBytes() : null);

            if ((ModRoutingTarget)routingTarget == ModRoutingTarget.ToBubbleLeader)
                handle.Net.SendRpcToBubbleLeader(messageId, write, wrapped, timeoutMs);
            else
                handle.Net.SendRpcToServer(messageId, write, wrapped, timeoutMs);
        }

        public static bool RegisterRpcHandler(
            string modGuid,
            ushort messageId,
            Func<uint, ushort, byte[], byte[]> handler)
        {
            if (!CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
                return false;
            if (handler == null)
            {
                handle.Net.RegisterRpcHandler(messageId, null);
                return true;
            }
            handle.Net.RegisterRpcHandler(messageId, (ctx, reader) =>
            {
                byte[] req = reader.ReadRemainingBytes();
                return handler(ctx.SenderNetId, ctx.MessageId, req) ?? Array.Empty<byte>();
            });
            return true;
        }

        private static bool ValidateMultiCasBridgeArgs(
            byte[] scopes,
            ushort[] keyIds,
            byte[][] values,
            out string error)
        {
            error = "";
            if (scopes == null || keyIds == null || scopes.Length == 0 || scopes.Length != keyIds.Length)
            {
                error = "Invalid transaction scopes or keyIds.";
                return false;
            }
            if (scopes.Length > ModStateWriteMsg.MaxOpsPerWrite)
            {
                error = "Transaction exceeds maximum of " + ModStateWriteMsg.MaxOpsPerWrite + " operations.";
                return false;
            }
            for (int i = 0; i < scopes.Length; i++)
            {
                if (!Enum.IsDefined(typeof(ModStateScope), scopes[i]))
                {
                    error = "Invalid ModStateScope byte at index " + i + ".";
                    return false;
                }
                byte[] val = values != null && i < values.Length ? values[i] : null;
                if (val != null && val.Length > ModStateWriteOp.MaxValueBytes)
                {
                    error = "Value exceeds " + ModStateWriteOp.MaxValueBytes + " bytes at index " + i + ".";
                    return false;
                }
            }
            return true;
        }

        private static void PopulateMultiCasBuilder(
            ModStateTransactionBuilder tx,
            byte[] scopes,
            ushort[] keyIds,
            ushort[] boatIndices,
            uint[] itemIds,
            Guid[] playerIds,
            string[] sceneKeys,
            byte[][] values,
            uint[] expectedRevisions,
            bool[] checkCas)
        {
            int n = scopes.Length;
            for (int i = 0; i < n; i++)
            {
                var scope = (ModStateScope)scopes[i];
                ushort keyId = keyIds[i];
                ushort boat = boatIndices != null && i < boatIndices.Length ? boatIndices[i] : (ushort)0;
                uint item = itemIds != null && i < itemIds.Length ? itemIds[i] : 0u;
                Guid pid = playerIds != null && i < playerIds.Length ? playerIds[i] : Guid.Empty;
                string scene = sceneKeys != null && i < sceneKeys.Length ? (sceneKeys[i] ?? "") : "";
                byte[] val = values != null && i < values.Length ? values[i] : null;
                bool doCas = checkCas != null && i < checkCas.Length && checkCas[i];
                uint expRev = expectedRevisions != null && i < expectedRevisions.Length ? expectedRevisions[i] : 0u;

                if (val == null)
                {
                    tx.Delete(scope, keyId, boat, item, pid, scene, doCas ? (uint?)expRev : null);
                }
                else if (doCas)
                {
                    tx.PutCas(scope, keyId, val, expRev, boat, item, pid, scene);
                }
                else
                {
                    switch (scope)
                    {
                        case ModStateScope.Global: tx.PutGlobal(keyId, val); break;
                        case ModStateScope.Vessel: tx.PutVessel(boat, keyId, val); break;
                        case ModStateScope.Item: tx.PutItem(item, keyId, val); break;
                        case ModStateScope.Player: tx.PutPlayer(pid, keyId, val); break;
                        case ModStateScope.Scene: tx.PutScene(scene, keyId, val); break;
                        default:
                            throw new ArgumentException("Unknown ModStateScope byte: " + scopes[i]);
                    }
                }
            }
        }

        private static void SafeInvokeBridgeReceipt(
            Action<Guid, ulong, byte, uint[], string> onReceipt,
            Guid reqGuid,
            byte status,
            string error)
        {
            if (onReceipt == null) return;
            try { onReceipt(reqGuid, 0UL, status, Array.Empty<uint>(), error ?? ""); }
            catch { }
        }

        public static Guid SubmitMultiCas(
            string modGuid,
            byte[] scopes,
            ushort[] keyIds,
            ushort[] boatIndices,
            uint[] itemIds,
            Guid[] playerIds,
            string[] sceneKeys,
            byte[][] values,
            uint[] expectedRevisions,
            bool[] checkCas,
            Action<Guid, ulong, byte, uint[], string> onReceipt)
        {
            if (!CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
            {
                SafeInvokeBridgeReceipt(onReceipt, Guid.Empty, (byte)OperationReceiptStatus.Rejected, "Mod is not registered.");
                return Guid.Empty;
            }
            if (!ValidateMultiCasBridgeArgs(scopes, keyIds, values, out string argErr))
            {
                SafeInvokeBridgeReceipt(onReceipt, Guid.Empty, (byte)OperationReceiptStatus.Rejected, argErr);
                return Guid.Empty;
            }

            return handle.State.SubmitTransaction(
                tx => PopulateMultiCasBuilder(tx, scopes, keyIds, boatIndices, itemIds, playerIds, sceneKeys, values, expectedRevisions, checkCas),
                res => onReceipt?.Invoke(res.ClientRequestGuid, res.OperationId, (byte)res.Status, res.Revisions, res.ErrorMessage));
        }

        public static Guid SubmitMultiCasWithKey(
            string modGuid,
            Guid clientRequestGuid,
            byte[] scopes,
            ushort[] keyIds,
            ushort[] boatIndices,
            uint[] itemIds,
            Guid[] playerIds,
            string[] sceneKeys,
            byte[][] values,
            uint[] expectedRevisions,
            bool[] checkCas,
            Action<Guid, ulong, byte, uint[], string> onReceipt)
        {
            if (clientRequestGuid == Guid.Empty)
            {
                SafeInvokeBridgeReceipt(onReceipt, Guid.Empty, (byte)OperationReceiptStatus.Rejected, "EmptyClientRequestGuid");
                return Guid.Empty;
            }
            if (!CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
            {
                SafeInvokeBridgeReceipt(onReceipt, clientRequestGuid, (byte)OperationReceiptStatus.Rejected, "Mod is not registered.");
                return Guid.Empty;
            }
            if (!ValidateMultiCasBridgeArgs(scopes, keyIds, values, out string argErr))
            {
                SafeInvokeBridgeReceipt(onReceipt, clientRequestGuid, (byte)OperationReceiptStatus.Rejected, argErr);
                return Guid.Empty;
            }

            return handle.State.SubmitTransactionWithKey(
                clientRequestGuid,
                tx => PopulateMultiCasBuilder(tx, scopes, keyIds, boatIndices, itemIds, playerIds, sceneKeys, values, expectedRevisions, checkCas),
                res => onReceipt?.Invoke(res.ClientRequestGuid, res.OperationId, (byte)res.Status, res.Revisions, res.ErrorMessage));
        }

        public static bool QueryTransactionStatus(
            string modGuid,
            Guid clientRequestGuid,
            Action<Guid, ulong, byte, uint[], string> onStatus)
        {
            if (clientRequestGuid == Guid.Empty || onStatus == null ||
                !CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
                return false;
            return handle.State.QueryTransactionStatus(
                clientRequestGuid,
                res => onStatus(res.ClientRequestGuid, res.OperationId, (byte)res.Status, res.Revisions, res.ErrorMessage));
        }

        public static bool IsTransactionUncertain(string modGuid, Guid clientRequestGuid)
            => clientRequestGuid != Guid.Empty &&
               CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle) &&
               handle.State.IsTransactionUncertain(clientRequestGuid);

        public static bool AcknowledgeUncertainTransaction(string modGuid, Guid clientRequestGuid)
            => clientRequestGuid != Guid.Empty &&
               CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle) &&
               handle.State.AcknowledgeUncertainTransaction(clientRequestGuid);

        public static bool SetExtendedLifecycleCallbacks(
            string modGuid,
            Action<uint, uint, uint, bool, bool, string> onBubbleAuthorityChanged,
            Action<uint> onPeerJoinedSession,
            Action<uint> onPeerLeftSession,
            Action<uint> onPeerJoinedBubble,
            Action<uint> onPeerLeftBubble,
            Action<uint, int, GameObject> onItemRegistered,
            Action<uint> onItemDespawned)
        {
            if (!CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
                return false;

            if (onBubbleAuthorityChanged != null)
                handle.BubbleAuthorityChanged += ctx => onBubbleAuthorityChanged(
                    ctx.BubbleId, ctx.BubbleEpoch, ctx.LeaderNetId, ctx.IsBubbleLeader, ctx.WasBubbleLeader, ctx.Reason);
            if (onPeerJoinedSession != null)
                handle.PeerJoinedSession += onPeerJoinedSession;
            if (onPeerLeftSession != null)
                handle.PeerLeftSession += onPeerLeftSession;
            if (onPeerJoinedBubble != null)
                handle.PeerJoinedBubble += onPeerJoinedBubble;
            if (onPeerLeftBubble != null)
                handle.PeerLeftBubble += onPeerLeftBubble;
            if (onItemRegistered != null)
                handle.ItemRegistered += onItemRegistered;
            if (onItemDespawned != null)
                handle.ItemDespawned += onItemDespawned;
            return true;
        }

        public static uint CreateInterpolator(byte space, float bufferSeconds)
        {
            var interpSpace = space <= (byte)ModTransformSpace.BoatLocal
                ? (ModTransformSpace)space
                : ModTransformSpace.RealWorld;
            var interp = new ModNetInterpolator(interpSpace, bufferSeconds);
            lock (BridgeInterpSync)
            {
                if (BridgeInterps.Count >= 4096) return 0u;
                uint id = _nextBridgeInterpId++;
                if (id == 0u) id = _nextBridgeInterpId++;
                BridgeInterps[id] = interp;
                return id;
            }
        }

        public static void PushInterpolatorSnapshot(uint handleId, long remoteTickMs, Vector3 pos, Quaternion rot, Vector3 velocity)
        {
            if (handleId == 0u) return;
            IModNetInterpolator interp;
            lock (BridgeInterpSync)
            {
                if (!BridgeInterps.TryGetValue(handleId, out interp)) return;
            }
            interp.PushSnapshot(remoteTickMs, pos, rot, velocity);
        }

        public static bool SampleInterpolator(uint handleId, out Vector3 worldPos, out Quaternion worldRot)
        {
            worldPos = Vector3.zero;
            worldRot = Quaternion.identity;
            if (handleId == 0u) return false;
            IModNetInterpolator interp;
            lock (BridgeInterpSync)
            {
                if (!BridgeInterps.TryGetValue(handleId, out interp)) return false;
            }
            return interp.Sample(out worldPos, out worldRot);
        }

        public static void BindInterpolatorBoat(uint handleId, ushort boatIndex)
        {
            if (handleId == 0u) return;
            IModNetInterpolator interp;
            lock (BridgeInterpSync)
            {
                if (!BridgeInterps.TryGetValue(handleId, out interp)) return;
            }
            interp.BindBoat(boatIndex);
        }

        public static void DisposeInterpolator(uint handleId)
        {
            if (handleId == 0u) return;
            lock (BridgeInterpSync)
                BridgeInterps.Remove(handleId);
        }

        internal static void ClearBridgeInterpolators()
        {
            lock (BridgeInterpSync)
                BridgeInterps.Clear();
        }

        public static uint ComputeConfigFingerprint(string[] keyValues)
            => CoopModApi.ComputeConfigFingerprint(keyValues);

        public static bool RegisterNetworkLateTick(string modGuid, Action<float> onLateTick)
        {
            if (onLateTick == null || !CoopModApi.TryGetModHandle(modGuid, out ICoopModHandle handle))
                return false;
            handle.NetworkLateTick += onLateTick;
            return true;
        }
    }
}
