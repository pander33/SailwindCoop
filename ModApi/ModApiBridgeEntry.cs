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

        public const int BridgeApiVersion = 3;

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
            var coop = Runtime.CoopBehaviour.Instance;
            return coop == null || coop.Net == null || (IsInSession() || coop.IsDedicatedWorldContext || coop.PendingJoinLeavesHostCopy ||
                coop.ClientAwaitingWorldSync || coop.IsBubbleHosting || coop.HasPendingWorldJoin ||
                coop.Reconnect?.Active == true || coop.Net.State != LinkState.Idle || coop.Net.Role != Role.None);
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
    }
}
