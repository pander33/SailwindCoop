using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed class CustomPortRegistration
    {
        public int PortIndex;
        public string Name = "";
        public int Region;
        public bool IsShipyardHub;
        public Vector3 Position;
        public VesselSpawnService.PierBerthSpec[] Berths = Array.Empty<VesselSpawnService.PierBerthSpec>();
        public VesselSpawnService.AnchorageSpec Anchorage;
    }

    /// <summary>
    /// Unified port, pier berth, and anchorage catalog service backed by <see cref="WorldPortCatalog"/>,
    /// embedded <c>port-berths.json</c>, optional world-local <c>port-berths.override.json</c>,
    /// and runtime custom port registrations from server plugins (e.g., island/map mods).
    /// </summary>
    public sealed class PortCatalogService
    {
        internal const string OverrideFileName = "port-berths.override.json";
        private readonly Dictionary<int, CustomPortRegistration> _customPorts = new Dictionary<int, CustomPortRegistration>();
        private readonly Dictionary<int, List<VesselSpawnService.PierBerthSpec>> _extraBerthsByPort = new Dictionary<int, List<VesselSpawnService.PierBerthSpec>>();
        private readonly Dictionary<int, VesselSpawnService.AnchorageSpec> _customAnchoragesByPort = new Dictionary<int, VesselSpawnService.AnchorageSpec>();
        private readonly Action<string> _log;
        public string OverrideDigestHex { get; private set; } = "";
        // Replay in registration order so unloading an override reveals the previous owner.
        private sealed class Registration
        {
            public string Owner;
            public Action Apply;
        }

        private readonly List<Registration> _registrations = new List<Registration>();
        internal event Action BerthsChanged;

        private void Register(string owner, Action apply)
        {
            apply();
            _registrations.Add(new Registration { Owner = owner, Apply = apply });
            BerthsChanged?.Invoke();
        }

        internal void UnregisterOwner(string owner)
        {
            if (string.IsNullOrEmpty(owner) ||
                _registrations.RemoveAll(r => string.Equals(r.Owner, owner, StringComparison.OrdinalIgnoreCase)) == 0) return;
            _customPorts.Clear();
            _extraBerthsByPort.Clear();
            _customAnchoragesByPort.Clear();
            foreach (var registration in _registrations) registration.Apply();
            BerthsChanged?.Invoke();
        }

        internal IEnumerable<VesselSpawnService.PierBerthSpec> ExtraBerths
        {
            get
            {
                foreach (var list in _extraBerthsByPort.Values)
                    foreach (var berth in list) yield return berth;
            }
        }

        public IEnumerable<PortCatalogEntry> GetAllPorts()
        {
            foreach (var port in WorldPortCatalog.Ports)
                if (!_customPorts.ContainsKey(port.PortIndex)) yield return port;
            foreach (int id in _customPorts.Keys)
                if (TryGetPort(id, out var port)) yield return port;
        }

        public PortCatalogService(string worldDir = null, Action<string> log = null)
        {
            _log = log;
            if (!string.IsNullOrWhiteSpace(worldDir))
                TryLoadWorldOverride(worldDir);
        }

        public IReadOnlyList<PortCatalogEntry> GetVanillaPorts() => WorldPortCatalog.Ports;

        internal bool HasPortOverride(int portIndex) => _customPorts.ContainsKey(portIndex);

        public bool TryGetPort(int portIndex, out PortCatalogEntry entry)
        {
            if (_customPorts.TryGetValue(portIndex, out CustomPortRegistration custom))
            {
                entry = new PortCatalogEntry(custom.PortIndex, custom.Name, custom.Region, custom.IsShipyardHub, custom.Position.x, custom.Position.z);
                return true;
            }
            return WorldPortCatalog.TryGetPort(portIndex, out entry);
        }

        public bool FindNearestPort(Vector3 realPos, out PortCatalogEntry nearest, out float distance)
        {
            if (_customPorts.Count == 0) return WorldPortCatalog.FindNearestPort(realPos, out nearest, out distance);
            nearest = default;
            distance = float.MaxValue;
            bool found = false;
            float bestDistSq = float.MaxValue;
            foreach (var port in GetAllPorts())
            {
                float dx = realPos.x - port.X;
                float dz = realPos.z - port.Z;
                float dSq = dx * dx + dz * dz;
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    nearest = port;
                    distance = (float)Math.Sqrt(dSq);
                    found = true;
                }
            }
            return found;
        }

        public bool HasSurveyedAnchorage(int portIndex)
        {
            if (_customAnchoragesByPort.ContainsKey(portIndex))
                return true;
            return VesselSpawnService.HasSurveyedAnchorage(portIndex);
        }

        public IReadOnlyList<VesselSpawnService.PierBerthSpec> GetBerthsForPort(int portIndex)
        {
            return MergeBerths(portIndex, VesselSpawnService.GetSurveyedBerths(portIndex));
        }

        public bool HasAnySurveyedAnchorage(int portIndex) =>
            _customAnchoragesByPort.ContainsKey(portIndex) || VesselSpawnService.HasAnySurveyedAnchorage(portIndex);

        public bool HasAnySurveyedBerth(int portIndex) =>
            VesselSpawnService.HasAnySurveyedBerth(portIndex) ||
            (_extraBerthsByPort.TryGetValue(portIndex, out var extras) && extras.Count != 0);

        public IReadOnlyList<VesselSpawnService.PierBerthSpec> GetAllBerthsForPort(int portIndex)
            => MergeBerths(portIndex, VesselSpawnService.GetAllSurveyedBerths(portIndex));

        private IReadOnlyList<VesselSpawnService.PierBerthSpec> MergeBerths(int portIndex, VesselSpawnService.PierBerthSpec[] baseBerths)
        {
            if (!_extraBerthsByPort.TryGetValue(portIndex, out List<VesselSpawnService.PierBerthSpec> extras) || extras.Count == 0)
                return baseBerths;

            var merged = new List<VesselSpawnService.PierBerthSpec>(baseBerths.Length + extras.Count);
            merged.AddRange(baseBerths);
            merged.AddRange(extras);
            return merged;
        }

        public bool TryGetCustomAnchorageForPort(int portIndex, out VesselSpawnService.AnchorageSpec anchorage)
            => _customAnchoragesByPort.TryGetValue(portIndex, out anchorage);

        public bool TryGetAnchorageForPort(int portIndex, out VesselSpawnService.AnchorageSpec anchorage)
        {
            if (_customAnchoragesByPort.TryGetValue(portIndex, out anchorage))
                return true;
            return VesselSpawnService.TryGetSurveyedAnchorage(portIndex, out anchorage);
        }

        public void RegisterCustomPort(CustomPortRegistration registration, string owner = null)
        {
            if (registration == null) throw new ArgumentNullException(nameof(registration));
            if (registration.PortIndex < 0) throw new ArgumentOutOfRangeException(nameof(registration.PortIndex));
            if (registration.Berths != null)
                foreach (var berth in registration.Berths) ValidateBerth(berth);
            Register(owner, () => ApplyPort(registration));
        }

        private static void ValidateBerth(VesselSpawnService.PierBerthSpec berth)
        {
            if (berth == null || string.IsNullOrWhiteSpace(berth.BollardA) ||
                Encoding.UTF8.GetByteCount(berth.BollardA) + Encoding.UTF8.GetByteCount(berth.BollardB) > 8000)
                throw new ArgumentException("Custom berth needs a named bollard and must fit the network entry.");
        }

        private void ApplyPort(CustomPortRegistration registration)
        {
            _customPorts[registration.PortIndex] = registration;
            _extraBerthsByPort.Remove(registration.PortIndex);
            _customAnchoragesByPort.Remove(registration.PortIndex);
            if (registration.Berths != null && registration.Berths.Length > 0)
            {
                _extraBerthsByPort[registration.PortIndex] = new List<VesselSpawnService.PierBerthSpec>(registration.Berths);
            }
            if (registration.Anchorage != null)
                _customAnchoragesByPort[registration.PortIndex] = registration.Anchorage;
        }

        public void RegisterCustomBerth(int portIndex, VesselSpawnService.PierBerthSpec berth, string owner = null)
        {
            ValidateBerth(berth);
            Register(owner, () => ApplyBerth(portIndex, berth));
        }

        private void ApplyBerth(int portIndex, VesselSpawnService.PierBerthSpec berth)
        {
            if (!_extraBerthsByPort.TryGetValue(portIndex, out List<VesselSpawnService.PierBerthSpec> list))
            {
                list = new List<VesselSpawnService.PierBerthSpec>();
                _extraBerthsByPort[portIndex] = list;
            }
            list.Add(berth);
        }

        public void RegisterCustomAnchorage(int portIndex, VesselSpawnService.AnchorageSpec anchorage, string owner = null)
        {
            if (anchorage == null) throw new ArgumentNullException(nameof(anchorage));
            Register(owner, () => _customAnchoragesByPort[portIndex] = anchorage);
        }

        private void TryLoadWorldOverride(string worldDir)
        {
            try
            {
                string root = Path.GetFullPath(worldDir);
                string overridePath = Path.Combine(root, OverrideFileName);
                if (!File.Exists(overridePath))
                    return;
                if ((File.GetAttributes(overridePath) & FileAttributes.ReparsePoint) != 0)
                {
                    _log?.Invoke("[PortCatalog] Ignored symlink port-berths.override.json");
                    return;
                }
                ApplyWorldOverrideImage(File.ReadAllBytes(overridePath));
            }
            catch (Exception ex)
            {
                _log?.Invoke("[PortCatalog] Failed to load port-berths.override.json: " + ex.Message);
            }
        }

        // The offline author checker applies the same immutable bytes into an empty catalog.
        // No world path or host is required; normal runtime loading keeps its existing policy.
        internal void ApplyWorldOverrideImage(byte[] rawBytes)
        {
            string json = Encoding.UTF8.GetString(rawBytes);
            Dictionary<string, object> parsed = SimpleJson.ParseObject(json);
            OverrideDigestHex = CatalogOverrideGuard.ComputeSha256Hex(rawBytes);
            if (!parsed.TryGetValue("ports", out object portsObj) || !(portsObj is List<object> ports))
                return;

            int count = 0;
            for (int i = 0; i < ports.Count; i++)
            {
                if (!(ports[i] is Dictionary<string, object> pMap)) continue;
                int portIndex = SimpleJson.GetInt(pMap, "portIndex", -1);
                if (portIndex < 0) continue;
                bool vanilla = WorldPortCatalog.TryGetPort(portIndex, out var original);
                string name = SimpleJson.GetString(pMap, "name", vanilla ? original.Name : "Custom Port " + portIndex);
                int region = SimpleJson.GetInt(pMap, "region", vanilla ? original.Region : 0);
                bool isShipyard = SimpleJson.GetBool(pMap, "isShipyardHub", vanilla && original.IsShipyardHub);
                Vector3 pos;
                if (pMap.ContainsKey("portPos"))
                    pos = ReadPortPos(pMap, "portPos");
                else if (pMap.ContainsKey("pos"))
                    pos = ReadPortPos(pMap, "pos");
                else
                    pos = vanilla ? new Vector3(original.X, 0f, original.Z) : Vector3.zero;
                var reg = new CustomPortRegistration
                {
                    PortIndex = portIndex,
                    Name = name,
                    IsShipyardHub = isShipyard,
                    Region = region,
                    Position = pos,
                };
                if (pMap.TryGetValue("berths", out object berthsObj) && berthsObj is List<object> bList)
                {
                    var parsedBerths = new List<VesselSpawnService.PierBerthSpec>();
                    for (int b = 0; b < bList.Count; b++)
                    {
                        if (!(bList[b] is Dictionary<string, object> bm)) continue;
                        parsedBerths.Add(VesselSpawnService.ParseBerthSpecFromJson(bm));
                    }
                    reg.Berths = parsedBerths.ToArray();
                }
                if (pMap.TryGetValue("anchorage", out object ancObj) && ancObj is Dictionary<string, object> am)
                {
                    reg.Anchorage = VesselSpawnService.ParseAnchorageSpecFromJson(am);
                }
                RegisterCustomPort(reg);
                count++;
            }
            if (count > 0)
                _log?.Invoke("[PortCatalog] Loaded " + count + " custom/override port(s) from port-berths.override.json");
        }

        private static Vector3 ReadPortPos(Dictionary<string, object> map, string key)
        {
            if (map != null && map.TryGetValue(key, out object obj) && obj is List<object> arr)
            {
                if (arr.Count >= 3)
                    return new Vector3(ToFloat(arr[0]), ToFloat(arr[1]), ToFloat(arr[2]));
                if (arr.Count == 2)
                    return new Vector3(ToFloat(arr[0]), 0f, ToFloat(arr[1]));
            }
            return Vector3.zero;
        }

        private static float ToFloat(object v)
        {
            if (v is double d && !double.IsNaN(d) && !double.IsInfinity(d)) return (float)d;
            if (v is long l) return l;
            if (v is int i) return i;
            return 0f;
        }
    }
}
