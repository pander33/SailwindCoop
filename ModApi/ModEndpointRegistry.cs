using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.ModApi
{
    /// <summary>
    /// Tracks negotiated and dynamically advertised server plugin endpoints (system key 0x53574550),
    /// custom server pier berths, and per-peer mod schemas / identities across Dedicated and LegacyP2P sessions.
    /// Callers synchronize access under ModApiRuntime's lock.
    /// </summary>
    internal sealed class ModEndpointRegistry
    {
        private readonly Dictionary<uint, Dictionary<uint, ushort>> _peerModSchemasByNetId = new Dictionary<uint, Dictionary<uint, ushort>>();
        private readonly Dictionary<uint, NegotiatedModApiEntry> _negotiatedServerEndpoints = new Dictionary<uint, NegotiatedModApiEntry>();
        private readonly Dictionary<uint, ushort> _advertisedServerEndpoints = new Dictionary<uint, ushort>();
        private readonly List<VesselSpawnService.PierBerthSpec> _serverBerths = new List<VesselSpawnService.PierBerthSpec>();
        private readonly Dictionary<uint, Guid> _peerPlayerIdByNetId = new Dictionary<uint, Guid>();
        private readonly Dictionary<uint, string> _peerNameByNetId = new Dictionary<uint, string>();
        private bool _hasServerEndpointsAdvertisement;
        private bool _dedicatedSession;

        public void ResetForDedicatedHandshake(NegotiatedModApiEntry[] effectiveModApis, uint localNetId, Guid localPlayerId)
        {
            Clear();
            _dedicatedSession = true;

            if (effectiveModApis != null)
            {
                for (int i = 0; i < effectiveModApis.Length; i++)
                {
                    NegotiatedModApiEntry e = effectiveModApis[i];
                    if (e != null && e.ModId != 0u)
                        _negotiatedServerEndpoints[e.ModId] = e;
                }
            }
            if (localNetId != 0u && localPlayerId != Guid.Empty)
                _peerPlayerIdByNetId[localNetId] = localPlayerId;
        }

        public bool TryApplySystemStateEntry(ModStateDeltaEntry e, out uint peerDirectoryNetId, out int peerDirectoryChange)
        {
            peerDirectoryNetId = 0u;
            peerDirectoryChange = 0;
            if (e == null) return false;
            if (e.ModId == ModStateStore.SystemPeerDirectoryModId)
            {
                ApplySystemPeerDirectoryEntry(e, out peerDirectoryNetId, out peerDirectoryChange);
                return true;
            }
            if (e.ModId == WorldServerHost.SystemServerEndpointsModId && e.KeyId == WorldServerHost.SystemBerthKeyId)
            {
                if (e.EntityUInt == 0) _serverBerths.Clear();
                if ((e.DeltaFlags & ModStateDeltaFlags.Deleted) == 0 && e.Value != null)
                {
                    try { _serverBerths.Add(VesselSpawnService.PierBerthSpec.DecodeDock(e.Value)); }
                    catch (IOException) { }
                    catch (FormatException) { }
                }
                return true;
            }
            if (e.ModId == WorldServerHost.SystemServerEndpointsModId && e.KeyId == WorldServerHost.SystemServerEndpointsKeyId)
            {
                ApplySystemServerEndpointsEntry(e);
                return true;
            }
            return false;
        }

        public bool TryIdentifyServerBerth(Vector3 pos, out WorldDatabase.StarterPierBerth berth)
            => VesselSpawnService.TryIdentifyPierBerth(pos, out berth, _serverBerths);

        internal bool TryGetNegotiated(uint modId, out NegotiatedModApiEntry entry)
            => _negotiatedServerEndpoints.TryGetValue(modId, out entry);

        // A common endpoint advertisement or another player's inventory cannot enable a locally inactive mod.
        internal bool IsInactive(uint modId) => _dedicatedSession && TryGetNegotiated(modId, out NegotiatedModApiEntry e) &&
            ModWorldPolicy.StatusFromFlags(e.NegotiatedFlags) == ModWorldStatus.Inactive;

        // A server endpoint and a remote player are distinct capabilities (P2P host = player 1).
        internal void CheckPeerSchemas(uint modId, ushort schemaVersion, uint selfNetId,
            out bool compatible, out bool mismatch)
        {
            compatible = mismatch = false;
            if (IsInactive(modId)) return;
            foreach (var peer in _peerModSchemasByNetId)
            {
                if (peer.Key == selfNetId || !peer.Value.TryGetValue(modId, out ushort remote)) continue;
                if (remote == schemaVersion) compatible = true;
                else mismatch = true;
            }
        }

        public bool HasActiveRemotePeer(uint modId, ushort schemaVersion, uint selfNetId)
        {
            if (IsInactive(modId)) return false;
            foreach (KeyValuePair<uint, Dictionary<uint, ushort>> kv in _peerModSchemasByNetId)
            {
                if (kv.Key == selfNetId) continue;
                if (kv.Value.TryGetValue(modId, out ushort s) && s == schemaVersion)
                    return true;
            }
            if (_hasServerEndpointsAdvertisement)
            {
                if (_advertisedServerEndpoints.TryGetValue(modId, out ushort advSchema) && advSchema == schemaVersion)
                    return true;
            }
            else if (_negotiatedServerEndpoints.TryGetValue(modId, out NegotiatedModApiEntry ep) &&
                (ep.NegotiatedFlags & 1u) != 0u && ep.SchemaVersion == schemaVersion)
            {
                return true;
            }
            return false;
        }

        public bool HasServerEndpoint(uint modId)
        {
            if (IsInactive(modId)) return false;
            if (_hasServerEndpointsAdvertisement)
                return _advertisedServerEndpoints.TryGetValue(modId, out ushort advSchema) && advSchema > 0;
            return _negotiatedServerEndpoints.TryGetValue(modId, out NegotiatedModApiEntry ep) &&
                   (ep.NegotiatedFlags & 1u) != 0u;
        }

        public ushort GetServerEndpointSchemaVersion(uint modId)
        {
            if (IsInactive(modId)) return 0;
            if (_hasServerEndpointsAdvertisement)
                return _advertisedServerEndpoints.TryGetValue(modId, out ushort advSchema) ? advSchema : (ushort)0;
            if (_negotiatedServerEndpoints.TryGetValue(modId, out NegotiatedModApiEntry ep) &&
                (ep.NegotiatedFlags & 1u) != 0u)
                return ep.SchemaVersion;
            return 0;
        }

        public bool IsPeerCompatible(uint modId, ushort schemaVersion, uint peerNetId)
        {
            if (peerNetId == 0u || IsInactive(modId)) return false;
            // Classic's host is an ordinary mod peer; Dedicated/Embedded reserve 1 for the server.
            if (peerNetId == 1u && _dedicatedSession)
            {
                if (_hasServerEndpointsAdvertisement)
                    return _advertisedServerEndpoints.TryGetValue(modId, out ushort advSchema) && advSchema == schemaVersion;
                if (_negotiatedServerEndpoints.TryGetValue(modId, out NegotiatedModApiEntry ep) &&
                    (ep.NegotiatedFlags & 1u) != 0u && ep.SchemaVersion == schemaVersion)
                    return true;
                return false;
            }
            return IsPeerSchemaMatch(peerNetId, modId, schemaVersion);
        }

        public ushort PeerSchema(uint netId, uint modId)
            => !IsInactive(modId) && _peerModSchemasByNetId.TryGetValue(netId, out Dictionary<uint, ushort> map) &&
               map.TryGetValue(modId, out ushort s) ? s : (ushort)0;

        public bool IsPeerSchemaMatch(uint netId, uint modId, ushort schemaVersion)
            => schemaVersion != 0 && PeerSchema(netId, modId) == schemaVersion;

        public void SetPeerPlayerId(uint netId, Guid playerId)
        {
            if (netId != 0u && playerId != Guid.Empty)
                _peerPlayerIdByNetId[netId] = playerId;
        }

        public void RegisterP2PPeer(uint netId, Guid playerId, ModRegistrationRecord[] mods)
        {
            if (netId == 0u) return;
            if (playerId != Guid.Empty)
                _peerPlayerIdByNetId[netId] = playerId;

            var map = new Dictionary<uint, ushort>();
            if (mods != null)
            {
                for (int i = 0; i < mods.Length; i++)
                {
                    ModRegistrationRecord r = mods[i];
                    if (r != null && r.ModId != 0u)
                        map[r.ModId] = r.SchemaVersion == 0 ? (ushort)1 : r.SchemaVersion;
                }
            }
            _peerModSchemasByNetId[netId] = map;
        }

        public void RemovePeer(uint netId)
        {
            _peerModSchemasByNetId.Remove(netId);
            _peerPlayerIdByNetId.Remove(netId);
            _peerNameByNetId.Remove(netId);
        }

        public bool TryGetPeerPlayerId(uint netId, out Guid playerId)
            => _peerPlayerIdByNetId.TryGetValue(netId, out playerId) && playerId != Guid.Empty;

        public bool TryGetPeerName(uint netId, out string name)
            => _peerNameByNetId.TryGetValue(netId, out name) && !string.IsNullOrEmpty(name);

        public bool IsKnownPeer(uint netId)
            => _peerModSchemasByNetId.ContainsKey(netId) ||
               _peerNameByNetId.ContainsKey(netId) ||
               _peerPlayerIdByNetId.ContainsKey(netId);

        public void CollectKnownPeerNetIds(uint selfNetId, HashSet<uint> target)
        {
            if (target == null) return;
            foreach (uint id in _peerModSchemasByNetId.Keys)
                if (id != 0u && id != selfNetId) target.Add(id);
            foreach (uint id in _peerNameByNetId.Keys)
                if (id != 0u && id != selfNetId) target.Add(id);
            foreach (uint id in _peerPlayerIdByNetId.Keys)
                if (id != 0u && id != selfNetId) target.Add(id);
        }

        public void Clear()
        {
            _dedicatedSession = false;
            _peerModSchemasByNetId.Clear();
            _negotiatedServerEndpoints.Clear();
            _advertisedServerEndpoints.Clear();
            _hasServerEndpointsAdvertisement = false;
            _serverBerths.Clear();
            _peerPlayerIdByNetId.Clear();
            _peerNameByNetId.Clear();
        }

        private void ApplySystemPeerDirectoryEntry(ModStateDeltaEntry e, out uint peerNetId, out int change)
        {
            uint peerNet = e.EntityUInt;
            peerNetId = peerNet;
            change = 0;
            if (peerNet == 0u) return;

            bool existed = _peerModSchemasByNetId.ContainsKey(peerNet);
            bool deleted = (e.DeltaFlags & ModStateDeltaFlags.Deleted) != 0;
            if (deleted)
            {
                RemovePeer(peerNet);
                if (existed) change = -1;
                return;
            }

            if (e.EntityGuid != Guid.Empty)
                _peerPlayerIdByNetId[peerNet] = e.EntityGuid;

            var schemas = new Dictionary<uint, ushort>();
            if (e.Value != null && e.Value.Length >= 2)
            {
                try
                {
                    using (var ms = new MemoryStream(e.Value, false))
                    using (var br = new BinaryReader(ms, Encoding.UTF8, true))
                    {
                        ushort count = br.ReadUInt16();
                        for (int i = 0; i < count && ms.Position + 6 <= ms.Length; i++)
                        {
                            uint modId = br.ReadUInt32();
                            ushort schema = br.ReadUInt16();
                            if (modId != 0u) schemas[modId] = schema;
                        }
                        if (ms.Position < ms.Length)
                        {
                            string peerName = br.ReadString();
                            if (!string.IsNullOrEmpty(peerName))
                                _peerNameByNetId[peerNet] = peerName;
                        }
                    }
                }
                catch { }
            }
            _peerModSchemasByNetId[peerNet] = schemas;
            if (!existed) change = 1;
        }

        private void ApplySystemServerEndpointsEntry(ModStateDeltaEntry e)
        {
            _hasServerEndpointsAdvertisement = true;
            _advertisedServerEndpoints.Clear();
            if ((e.DeltaFlags & ModStateDeltaFlags.Deleted) != 0 || e.Value == null || e.Value.Length < 3)
                return;
            try
            {
                using (var ms = new MemoryStream(e.Value, false))
                using (var br = new BinaryReader(ms, Encoding.UTF8, true))
                {
                    byte formatVersion = br.ReadByte();
                    if (formatVersion != 1) return;
                    ushort count = br.ReadUInt16();
                    for (int i = 0; i < count && ms.Position + 6 <= ms.Length; i++)
                    {
                        uint modId = br.ReadUInt32();
                        ushort schema = br.ReadUInt16();
                        if (modId != 0u && schema > 0)
                            _advertisedServerEndpoints[modId] = schema;
                    }
                }
            }
            catch { }
        }
    }
}
