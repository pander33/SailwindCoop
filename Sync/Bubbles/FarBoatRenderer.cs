using System.Collections.Generic;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Renders distant HorizonGhost vessels (2400..7500 m ring) from FarBoatState packets
    /// without simulating local PhysX or spawning deck items.
    /// </summary>
    public sealed class FarBoatRenderer
    {
        private const float StaleTimeoutSec = 8f;

        private sealed class FarEntry
        {
            public ushort BoatIndex;
            public Vector3 RealPos;
            public Quaternion Rot;
            public Vector3 RealVel;
            public float RecvUnscaledTime;
        }

        private readonly IAuthorityContext _authority;
        private readonly Dictionary<ushort, FarEntry> _entries = new Dictionary<ushort, FarEntry>();
        private readonly List<ushort> _stale = new List<ushort>();

        public FarBoatRenderer(IAuthorityContext authority)
        {
            _authority = authority;
        }

        public int ActiveCount => _entries.Count;

        public void OnFarBoatState(FarBoatStateMsg msg)
        {
            if (msg == null) return;
            if (_authority != null && (_authority.SimulatesBoat(msg.BoatIndex) || _authority.DrivesRemoteBoat(msg.BoatIndex)))
            {
                _entries.Remove(msg.BoatIndex);
                return;
            }

            if (!_entries.TryGetValue(msg.BoatIndex, out FarEntry entry))
            {
                entry = new FarEntry { BoatIndex = msg.BoatIndex };
                _entries[msg.BoatIndex] = entry;
            }
            entry.RealPos = msg.RealPos;
            entry.Rot = msg.Rot;
            entry.RealVel = msg.RealVel;
            entry.RecvUnscaledTime = Time.unscaledTime;
        }

        public void Tick(float dt)
        {
            if (_entries.Count == 0 || !CoordSpace.Ready) return;
            float now = Time.unscaledTime;
            _stale.Clear();

            foreach (var kv in _entries)
            {
                FarEntry entry = kv.Value;
                if (now - entry.RecvUnscaledTime > StaleTimeoutSec)
                {
                    _stale.Add(kv.Key);
                    continue;
                }
                if (_authority != null && (_authority.SimulatesBoat(entry.BoatIndex) || _authority.DrivesRemoteBoat(entry.BoatIndex)))
                {
                    _stale.Add(kv.Key);
                    continue;
                }

                Transform boat = BoatLocator.FindByIndex(entry.BoatIndex);
                if (boat == null) continue;

                Rigidbody rb = boat.GetComponent<Rigidbody>() ?? boat.GetComponentInParent<Rigidbody>();
                if (rb != null && !rb.isKinematic)
                    rb.isKinematic = true;

                float age = Mathf.Clamp(now - entry.RecvUnscaledTime, 0f, 1.5f);
                Vector3 localPos = CoordSpace.RealToLocal(entry.RealPos + entry.RealVel * age);
                Transform target = rb != null ? rb.transform : boat;
                target.SetPositionAndRotation(
                    Vector3.Lerp(target.position, localPos, Mathf.Clamp01(dt * 6f)),
                    Quaternion.Slerp(target.rotation, entry.Rot, Mathf.Clamp01(dt * 6f)));
            }

            for (int i = 0; i < _stale.Count; i++)
                _entries.Remove(_stale[i]);
            _stale.Clear();
        }

        public void Clear()
        {
            _entries.Clear();
            _stale.Clear();
        }
    }
}
