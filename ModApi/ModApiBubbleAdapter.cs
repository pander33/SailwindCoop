using System;
using System.Collections.Generic;
using System.IO;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.ModApi
{
    internal sealed class ModBubbleAdapter : IModBubbleService
    {
        private sealed class LeaseState
        {
            public ModBubbleLinkLease Lease;
            public float NextRenewRealtime;
        }

        private readonly uint _modId;
        private readonly List<LeaseState> _leases = new List<LeaseState>();
        private readonly object _lock = new object();

        public ModBubbleAdapter(uint modId)
        {
            _modId = modId;
        }

        public ModBubbleLinkLease AcquireVesselLink(ushort boatIndexA, ushort boatIndexB, string reason, float ttlSeconds = 15f)
        {
            if (boatIndexA == 0 || boatIndexA == BoatLocator.NoBoat)
                throw new ArgumentOutOfRangeException(nameof(boatIndexA));
            if (boatIndexB == 0 || boatIndexB == BoatLocator.NoBoat || boatIndexA == boatIndexB)
                throw new ArgumentOutOfRangeException(nameof(boatIndexB));

            // A lease queued in Solo or during bootstrap would renew in the next world.
            if (!ModApiRuntime.IsInSession) return null;
            var lease = new ModBubbleLinkLease(this, _modId, boatIndexA, boatIndexB, reason, ttlSeconds);
            float renewInterval = Mathf.Max(0.5f, lease.TtlSeconds * 0.5f);
            lock (_lock)
            {
                _leases.Add(new LeaseState
                {
                    Lease = lease,
                    NextRenewRealtime = SafeRealtime() + renewInterval,
                });
            }
            SendLeaseEnvelope(ModBubbleControlSubType.VesselLinkLease, lease);
            return lease;
        }

        internal bool ContainsLease(ModBubbleLinkLease lease)
        {
            lock (_lock)
            {
                for (int i = 0; i < _leases.Count; i++)
                {
                    if (ReferenceEquals(_leases[i].Lease, lease))
                        return true;
                }
                return false;
            }
        }

        internal void ReleaseLease(ModBubbleLinkLease lease)
        {
            bool removed = false;
            lock (_lock)
            {
                for (int i = _leases.Count - 1; i >= 0; i--)
                {
                    if (ReferenceEquals(_leases[i].Lease, lease))
                    {
                        _leases.RemoveAt(i);
                        removed = true;
                        break;
                    }
                }
            }
            if (removed)
                SendLeaseEnvelope(ModBubbleControlSubType.VesselLinkRelease, lease);
        }

        internal void TickRenewals()
        {
            float now = SafeRealtime();
            List<ModBubbleLinkLease> due = null;
            lock (_lock)
            {
                for (int i = 0; i < _leases.Count; i++)
                {
                    LeaseState st = _leases[i];
                    if (now >= st.NextRenewRealtime)
                    {
                        st.NextRenewRealtime = now + Mathf.Max(0.5f, st.Lease.TtlSeconds * 0.5f);
                        (due ?? (due = new List<ModBubbleLinkLease>())).Add(st.Lease);
                    }
                }
            }
            if (due != null)
            {
                for (int i = 0; i < due.Count; i++)
                    SendLeaseEnvelope(ModBubbleControlSubType.VesselLinkLease, due[i]);
            }
        }

        internal void ClearSession()
        {
            lock (_lock) _leases.Clear();
        }

        private static void SendLeaseEnvelope(ModBubbleControlSubType subType, ModBubbleLinkLease lease)
        {
            uint ttlMs = (uint)Mathf.RoundToInt(Mathf.Clamp(lease.TtlSeconds * 1000f, 1000f, 30000f));
            byte[] payload;
            using (var ms = new MemoryStream(12))
            using (var bw = new BinaryWriter(ms))
            {
                bw.Write(lease.ModId);
                bw.Write(lease.BoatIndexA);
                bw.Write(lease.BoatIndexB);
                if (subType == ModBubbleControlSubType.VesselLinkLease)
                    bw.Write(ttlMs);
                payload = ms.ToArray();
            }

            ModApiRuntime.SendBubbleControlEnvelope(subType, payload);
        }

        private static float SafeRealtime() => ModApiRuntime.SafeRealtime();
    }
}
