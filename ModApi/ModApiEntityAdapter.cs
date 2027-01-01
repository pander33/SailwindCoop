using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.ModApi
{
    internal sealed class ModNetInterpolator : IModNetInterpolator
    {
        private readonly NetTransform _inner;
        private ModTransformSpace _space;
        private ushort _boatIndex;
        private Transform _sampleBody;

        public ModNetInterpolator(ModTransformSpace space, float bufferSeconds)
        {
            _space = space;
            _inner = new NetTransform
            {
                InterpDelayMs = Mathf.Clamp(bufferSeconds * 1000f, 10f, 1000f),
                SmoothUnderruns = true,
            };
            ConfigureSpaceDelegates();
        }

        public void BindBoat(ushort boatIndex)
        {
            var space = boatIndex != 0 && boatIndex != BoatLocator.NoBoat ? ModTransformSpace.BoatLocal : ModTransformSpace.RealWorld;
            if (_space != space || (space == ModTransformSpace.BoatLocal && _boatIndex != 0 && _boatIndex != boatIndex))
                _inner.Clear();
            _boatIndex = boatIndex;
            _sampleBody = null;
            _space = space;
            ConfigureSpaceDelegates();
        }

        public void PushSnapshot(long remoteTickMs, Vector3 pos, Quaternion rot, Vector3 velocity = default)
        {
            _inner.Push(remoteTickMs, pos, rot, velocity);
        }

        public bool Sample(out Vector3 worldPos, out Quaternion worldRot)
        {
            // A boat-local snapshot has no world-space interpretation without its frame.
            if (_space == ModTransformSpace.BoatLocal)
            {
                _sampleBody = _boatIndex == 0 ? null : ModCoordService.ResolveBoatBody(_boatIndex);
                if (_sampleBody == null)
                {
                    worldPos = default;
                    worldRot = Quaternion.identity;
                    return false;
                }
            }
            double nowMs = ModApiRuntime.CurrentInterpClockMs();
            return _inner.Sample(nowMs, out worldPos, out worldRot, out _);
        }

        public void Reset()
        {
            _inner.Clear();
        }

        private void ConfigureSpaceDelegates()
        {
            if (_space == ModTransformSpace.BoatLocal && _boatIndex != 0 && _boatIndex != BoatLocator.NoBoat)
            {
                _inner.ToWorldPos = BoatLocalToWorldPos;
                _inner.ToWorldRot = BoatLocalToWorldRot;
            }
            else
            {
                _inner.ToWorldPos = CoordSpace.RealToLocal;
                _inner.ToWorldRot = q => q;
            }
        }

        private Vector3 BoatLocalToWorldPos(Vector3 localPos) => _sampleBody.TransformPoint(localPos);

        private Quaternion BoatLocalToWorldRot(Quaternion localRot) => _sampleBody.rotation * localRot;
    }

    internal sealed class ModCoordService : IModCoordService
    {
        public bool IsShiftingThisFrame => CoordSpace.ShiftingThisFrame;

        public Vector3 ToReal(Vector3 localPos) => CoordSpace.LocalToReal(localPos);

        public Vector3 ToLocal(Vector3 realPos) => CoordSpace.RealToLocal(realPos);

        public BoatLocalPose ToBoatLocal(ushort boatIndex, Vector3 worldPos, Quaternion worldRot)
        {
            Transform body = ResolveBoatBody(boatIndex);
            if (body == null)
                return new BoatLocalPose(BoatLocator.NoBoat, worldPos, worldRot);

            return new BoatLocalPose(
                boatIndex,
                body.InverseTransformPoint(worldPos),
                Quaternion.Inverse(body.rotation) * worldRot);
        }

        public bool TryToBoatWorld(BoatLocalPose pose, out Vector3 worldPos, out Quaternion worldRot)
        {
            Transform body = ResolveBoatBody(pose.BoatIndex);
            if (body == null)
            {
                worldPos = pose.LocalPosition;
                worldRot = pose.LocalRotation;
                return false;
            }
            worldPos = body.TransformPoint(pose.LocalPosition);
            worldRot = body.rotation * pose.LocalRotation;
            return true;
        }

        public IModNetInterpolator CreateInterpolator(ModTransformSpace space, float bufferSeconds = 0.10f)
            => new ModNetInterpolator(space, bufferSeconds);

        internal static Transform ResolveBoatBody(ushort boatIndex)
        {
            if (boatIndex == 0 || boatIndex == BoatLocator.NoBoat) return null;
            if (ModApiRuntime.TryGetVesselInfo(boatIndex, out _, out int prefab, out bool clone))
                return ModApiRuntime.ResolveManifestBody(boatIndex, prefab, clone, BoatLocator.FindByIndex(boatIndex));
            CoopBehaviour coop = CoopBehaviour.Instance;
            BoatSync boats = coop != null ? coop.Boats : null;
            if (boats != null)
            {
                Transform body = boats.TryGetBoatBodyTransform(boatIndex);
                if (body != null) return body;
            }
            var hull = BoatLocator.FindByIndex(boatIndex);
            if (hull == null) return null;
            var rb = BoatSync.FindBody(hull);
            return rb != null ? rb.transform : hull;
        }
    }

    internal sealed class ModEntityService : IModEntityService, IModEntityDiscovery
    {
        public uint[] GetBubblePeerNetIds() => ModApiRuntime.GetBubblePeerNetIds();

        public ushort[] GetVesselBoatIndices(int prefabIndex = 0) => ModApiRuntime.GetVesselBoatIndices(prefabIndex);

        public bool TryGetVesselInfo(ushort boatIndex, out Guid vesselId, out int prefabIndex, out bool isClone)
            => ModApiRuntime.TryGetVesselInfo(boatIndex, out vesselId, out prefabIndex, out isClone);

        public bool TryGetVesselBoatIndex(Guid vesselId, out ushort boatIndex)
            => ModApiRuntime.TryGetVesselBoatIndex(vesselId, out boatIndex);

        public bool TryGetPlayerId(uint netId, out Guid playerId)
            => ModApiRuntime.TryGetSessionPlayerId(netId, out playerId);

        public uint[] GetTrackedItemIds(int prefabIndex = 0)
        {
            if (prefabIndex < 0 || !ModApiRuntime.IsInSession) return Array.Empty<uint>();
            CoopBehaviour coop = CoopBehaviour.Instance;
            return coop != null && coop.Items != null
                ? coop.Items.GetTrackedItemIds(prefabIndex) : Array.Empty<uint>();
        }

        public bool TryGetBoatIndex(Transform boatOrChild, out ushort boatIndex)
        {
            boatIndex = BoatLocator.NoBoat;
            if (boatOrChild == null) return false;

            for (Transform t = boatOrChild; t != null; t = t.parent)
            {
                ushort direct = BoatLocator.IndexOf(t);
                if (direct != BoatLocator.NoBoat)
                {
                    boatIndex = direct;
                    return true;
                }
            }

            BoatEmbarkCollider embark = boatOrChild.GetComponentInChildren<BoatEmbarkCollider>(true);
            if (embark != null && embark.transform.parent != null)
            {
                ushort idx = BoatLocator.IndexOf(embark.transform.parent);
                if (idx != BoatLocator.NoBoat)
                {
                    boatIndex = idx;
                    return true;
                }
            }
            return false;
        }

        public bool TryGetVesselId(ushort boatIndex, out Guid vesselId)
            => ModApiRuntime.TryResolveVesselId(boatIndex, out vesselId);

        public bool TryGetBoatBody(ushort boatIndex, out Transform boatBody)
        {
            boatBody = ModCoordService.ResolveBoatBody(boatIndex);
            return boatBody != null;
        }

        public Vector3 GetAuthoritativeBoatVelocity(ushort boatIndex)
        {
            if (boatIndex == BoatLocator.NoBoat) return Vector3.zero;
            CoopBehaviour coop = CoopBehaviour.Instance;
            BoatSync boats = coop != null ? coop.Boats : null;
            return boats != null ? boats.GetAuthoritativeVelocity(boatIndex) : Vector3.zero;
        }

        public bool TryGetItemId(Component shipItemOrSaveable, out uint itemId)
        {
            itemId = 0u;
            if (shipItemOrSaveable == null) return false;
            CoopBehaviour coop = CoopBehaviour.Instance;
            ItemSync items = coop != null ? coop.Items : null;
            if (items != null && items.TryGetTrackedItemId(shipItemOrSaveable, out itemId))
                return true;

            SaveablePrefab sav = shipItemOrSaveable as SaveablePrefab;
            if (sav == null) sav = shipItemOrSaveable.GetComponent<SaveablePrefab>();
            if (sav == null) sav = shipItemOrSaveable.GetComponentInParent<SaveablePrefab>();
            if (sav != null && sav.instanceId > 0)
            {
                itemId = (uint)sav.instanceId;
                return true;
            }
            return false;
        }

        public bool TryGetItem(uint itemId, out GameObject itemObject)
        {
            if (itemId == 0u || itemId > int.MaxValue) { itemObject = null; return false; }
            CoopBehaviour coop = CoopBehaviour.Instance;
            return TryGetProjectedItem(coop != null ? coop.Items : null, itemId, out itemObject);
        }

        internal static bool TryGetProjectedItem(ItemSync items, uint itemId, out GameObject itemObject)
        {
            itemObject = null;
            if (itemId == 0u || itemId > int.MaxValue || items == null) return false;
            ShipItem item = items.FindByInstanceId((int)itemId);
            if (item == null) return false;
            itemObject = item.gameObject;
            return itemObject != null;
        }

        public ushort GetItemSupportBoat(uint itemId)
        {
            if (itemId == 0u || itemId > int.MaxValue) return BoatLocator.NoBoat;
            CoopBehaviour coop = CoopBehaviour.Instance;
            ItemSync items = coop != null ? coop.Items : null;
            return items != null ? items.GetTrackedItemSupportBoat(itemId) : BoatLocator.NoBoat;
        }

        public bool TrySetItemPoseSafe(uint itemId, Vector3 worldPos, Quaternion worldRot, bool kinematic = false)
        {
            CoopBehaviour coop = CoopBehaviour.Instance;
            ItemSync items = coop != null ? coop.Items : null;
            return items != null && items.TrySetModItemPoseSafe(itemId, worldPos, worldRot, kinematic);
        }

        public bool TryGetPlayer(uint netId, out ModPlayerInfo info)
        {
            info = null;
            if (netId == 0u) return false;
            CoopBehaviour coop = CoopBehaviour.Instance;
            PlayerSync players = coop != null ? coop.Players : null;

            uint localNet = SessionGateway.LocalNetId();
            bool isLocal = netId == localNet;
            Transform root = null;
            ushort aboard = BoatLocator.NoBoat;
            int layer = 0;
            bool hasRealPos = false;
            Vector3 realPos = Vector3.zero;
            bool isPlaced = false;

            bool foundInPlayers = players != null && players.TryGetModPlayerInfo(netId, out root, out aboard, out layer);
            if (isLocal)
            {
                Transform body = root != null ? root : (players != null ? players.ResolveLocalPlayerBodyNow() : null);
                if (body != null && CoordSpace.Ready)
                {
                    hasRealPos = true;
                    realPos = CoordSpace.LocalToReal(body.position);
                    isPlaced = true;
                }
            }
            else if (players != null)
            {
                isPlaced = players.IsRemoteAvatarPlaced(netId);
                hasRealPos = players.TryGetRemoteVoiceRealPos(netId, out realPos);
            }

            if (!foundInPlayers && !isLocal && !hasRealPos && !ModApiRuntime.IsKnownSessionPeer(netId))
                return false;

            string name = "";
            if (!ModApiRuntime.TryResolveExactPlayerName(netId, out name) || string.IsNullOrEmpty(name))
            {
                if (coop != null && coop.Dedicated != null && coop.Dedicated.IsActive)
                {
                    name = isLocal
                        ? (coop.Dedicated.LocalPlayerName ?? ("Player " + netId))
                        : ("Player " + netId);
                }
            }
            info = new ModPlayerInfo
            {
                NetId = netId,
                PlayerId = ModApiRuntime.TryResolvePlayerId(netId, out Guid pid) ? pid : Guid.Empty,
                PlayerName = name,
                IsLocal = isLocal,
                AvatarRoot = root,
                AboardBoatIndex = aboard,
                RenderLayer = layer,
                HasRealPosition = hasRealPos,
                RealPosition = realPos,
                IsAvatarPlaced = isPlaced,
            };
            return true;
        }

        public Transform GetLocalPlayerRenderBody()
        {
            CoopBehaviour coop = CoopBehaviour.Instance;
            PlayerSync players = coop != null ? coop.Players : null;
            return players != null ? players.ResolveLocalPlayerBodyNow() : null;
        }

        public Transform GetLocalBoat()
        {
            CoopBehaviour coop = CoopBehaviour.Instance;
            PlayerSync players = coop != null ? coop.Players : null;
            return players != null ? players.LocalBoat : null;
        }

        public Camera PickRenderCamera()
        {
            CoopBehaviour coop = CoopBehaviour.Instance;
            PlayerSync players = coop != null ? coop.Players : null;
            if (players != null) return players.PickRenderCamera();
            return Camera.main;
        }

        public uint[] GetSessionPeerNetIds() => ModApiRuntime.GetSessionPeerNetIds();

        public void RegisterCustomPrefabs(ICoopModHandle mod, IEnumerable<GameObject> prefabs)
        {
            if (mod == null) throw new ArgumentNullException(nameof(mod));
            if (!ModApiRuntime.TryRegisterLegacyPrefabs(mod, prefabs))
                throw new InvalidOperationException("The native prefab catalog is invalid, conflicts with another binding, or is already in use.");
        }
    }
}
