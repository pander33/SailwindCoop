using System;
using Bridge = SailwindCoop.ModBridge.CoopModBridge;
using Key = SailwindCoop.ModBridge.CoopModBridge.StateKey;

namespace OpenWorldSample
{
    // One instance per admitted session. The world owns all values. Drafts exist only so a
    // delayed Capture can describe a user action; readers never see them as committed data.
    internal sealed class BoundWorldCounters
    {
        internal const ushort DayId = 3, BoatId = 5;
        private sealed class Lane
        {
            internal byte Scope;
            internal ushort Id;
            internal Func<Key, Tuple<byte[], bool>> Read;
            internal Key Requested;
            internal Guid Vessel;
            internal byte[] Draft;
        }

        private readonly string _mod;
        private readonly Func<ushort, Guid> _vessel;
        private readonly Func<Key, bool> _mayWrite;
        private readonly Func<Key, ushort, bool> _mark;
        private readonly Func<string, byte, ushort, Func<Key, Tuple<byte[], bool>>> _open;
        private Lane _boat, _day;

        internal BoundWorldCounters(string mod, Func<ushort, Guid> vessel, Func<Key, bool> mayWrite,
            Func<Key, ushort, bool> mark, Func<string, byte, ushort, Func<Key, Tuple<byte[], bool>>> open = null)
        {
            _mod = mod; _vessel = vessel; _mayWrite = mayWrite; _mark = mark;
            _open = open ?? Bridge.OpenConfirmedBindingView;
        }

        // A standalone server and a player hosting their own world run the same WorldServer.
        internal static bool RunsIn(byte topology)
        {
            return topology == Bridge.TopologyDedicated || topology == Bridge.TopologyEmbeddedBubble;
        }

        internal bool Start()
        {
            Stop();
            Attach(Bridge.ScopeVessel, BoatId); Attach(Bridge.ScopeGlobal, DayId);
            if (_boat.Read != null && _day.Read != null) return true;
            Stop(); return false;
        }

        private void Attach(byte scope, ushort id)
        {
            var lane = new Lane { Scope = scope, Id = id };
            if (scope == Bridge.ScopeVessel) _boat = lane; else _day = lane;
            if (Bridge.BindStateAfterWriteClock(_mod, scope, id, key => Capture(lane, key),
                // Apply is intentionally side-effect free. The registered reader sees only the
                // runtime's accepted value at the latest ordered cut, never an old callback's copy.
                (key, bytes, elapsed) => { }, key => scope == Bridge.ScopeGlobal || _vessel(key.BoatIndex) != Guid.Empty,
                () => lane.Draft = null))
                lane.Read = _open(_mod, scope, id);
        }

        internal void Stop()
        {
            var boat = _boat; var day = _day; _boat = null; _day = null;
            if (boat != null) Bridge.UnbindState(_mod, boat.Scope, boat.Id);
            if (day != null) Bridge.UnbindState(_mod, day.Scope, day.Id);
        }

        internal void Released(Key key)
        {
            var lane = key.Scope == Bridge.ScopeGlobal ? _day : key.Scope == Bridge.ScopeVessel ? _boat : null;
            if (lane != null && lane.Draft != null && lane.Requested.BoatIndex == key.BoatIndex) Attach(lane.Scope, lane.Id);
        }

        internal void VesselTopologyChanged()
        {
            if (_boat != null && _boat.Draft != null) Released(_boat.Requested);
        }

        private bool Current(Lane lane) { return lane != null && ReferenceEquals(lane, lane.Scope == Bridge.ScopeVessel ? _boat : _day); }

        private byte[] Capture(Lane lane, Key key)
        {
            if (!Current(lane)) return null;
            if (lane.Draft == null || lane.Requested.BoatIndex != key.BoatIndex || !_mayWrite(key) ||
                (key.Scope == Bridge.ScopeVessel && _vessel(key.BoatIndex) != lane.Vessel))
            {
                // Invalidate this ordered registration, including the capture that is currently
                // on the stack. Returning null on a still-current binding would request deletion.
                Attach(lane.Scope, lane.Id); return null;
            }
            return (byte[])lane.Draft.Clone();
        }

        private bool Queue(Lane lane, Key key, Guid vessel, byte[] payload)
        {
            if (lane == null || lane.Read == null || !_mayWrite(key)) return false;
            if (lane.Draft != null)
            {
                var old = lane.Read(lane.Requested);
                if (old == null || old.Item2) return false;
                lane.Draft = null;
            }
            if (!_mark(key, lane.Id) || !Current(lane)) return false;
            lane.Vessel = vessel; lane.Requested = key; lane.Draft = payload; return true;
        }

        private static bool IntAt(byte[] data, int offset, out int value)
        {
            value = 0;
            if (data == null || data.Length != offset + 4) return false;
            value = BitConverter.ToInt32(data, offset); return value >= 0;
        }

        private static bool BoatValue(byte[] bytes, Guid vessel, out int count)
        {
            count = 0;
            if (vessel == Guid.Empty || !IntAt(bytes, 16, out count)) return false;
            byte[] id = vessel.ToByteArray();
            for (int i = 0; i < id.Length; i++) if (id[i] != bytes[i]) { count = 0; return false; }
            return true;
        }

        internal bool TryVisit(ushort index)
        {
            var key = Key.Vessel(index);
            var vessel = _vessel(index);
            if (_boat == null || _boat.Read == null || vessel == Guid.Empty || !_mayWrite(key)) return false;
            var observed = _boat.Read(key); int count = 0;
            if (observed == null || observed.Item2 || (observed.Item1 != null && !BoatValue(observed.Item1, vessel, out count)) ||
                count == int.MaxValue) return false;
            byte[] payload = new byte[20]; vessel.ToByteArray().CopyTo(payload, 0); BitConverter.GetBytes(count + 1).CopyTo(payload, 16);
            return Queue(_boat, key, vessel, payload);
        }

        internal bool TryReadBoat(ushort index, out int count)
        {
            count = 0; var vessel = _vessel(index);
            var current = _boat == null || _boat.Read == null || vessel == Guid.Empty ? null : _boat.Read(Key.Vessel(index));
            return current != null && BoatValue(current.Item1, vessel, out count);
        }

        internal bool ObserveCalendar(double hours)
        {
            var key = Key.Global();
            if (!(hours >= 0) || hours / 24 >= int.MaxValue + 1.0 || _day == null || _day.Read == null || !_mayWrite(key)) return false;
            var observed = _day.Read(key); int completed;
            int day = (int)Math.Floor(hours / 24.0);
            if (observed == null || observed.Item2 || (observed.Item1 != null && (!IntAt(observed.Item1, 0, out completed) || completed >= day))) return false;
            // Store a high-water mark, not "+1 per callback". The unchanged 4-byte payload is
            // the number of completed calendar days since this world's day zero.
            return Queue(_day, key, Guid.Empty, BitConverter.GetBytes(day));
        }

        internal bool TryReadDays(out int completed)
        {
            completed = 0; var read = _day == null || _day.Read == null ? null : _day.Read(Key.Global());
            return read != null && IntAt(read.Item1, 0, out completed);
        }
    }
}
