using System;
using System.Collections.Generic;
using System.Linq;
using LiteNetLib;
using OpenWorldSample;
using SailwindCoop.ModApi;
using SailwindCoop.ModBridge;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;
using Bridge = SailwindCoop.ModBridge.CoopModBridge;
using Key = SailwindCoop.ModBridge.CoopModBridge.StateKey;

internal static partial class Program
{
    /// <summary>
    /// One game process running the author sample: the real binding core over real packets of one admitted player.
    /// Nothing reaches it until <see cref="Pump"/>, so a test can hold back what the server has already sent.
    /// </summary>
    private partial class SamplePlayer : IAuthorSampleHost, IModStateBindingPort, IDisposable
    {
        private readonly WorldServerHost _host;
        private readonly ModApiSmokeTransport _transport;
        internal readonly uint Sid, Net, ModId;
        internal readonly Guid Player;
        internal readonly string Name;
        internal readonly ModStateBindingCore Core;
        internal BoundWorldCounters Counters;
        private readonly Dictionary<string, ModStateDeltaEntry> _cache = new Dictionary<string, ModStateDeltaEntry>();
        private readonly HashSet<ModStateKeyRef> _granted = new HashSet<ModStateKeyRef>();
        private readonly HashSet<ushort> _boats = new HashSet<ushort>();
        private uint _bubble, _epoch;
        private int _read;
        private float _now;
        internal double Hours;
        internal bool Connected = true, Inactive;
        internal readonly List<ModStateWriteMsg> Writes = new List<ModStateWriteMsg>();

        internal SamplePlayer(WorldServerHost host, ModApiSmokeTransport transport, uint sid, uint net, Guid player, uint modId, double hours)
        {
            _host = host; _transport = transport; Sid = sid; Net = net; Player = player; ModId = modId; Hours = hours;
            Name = "sample-" + Guid.NewGuid().ToString("N");
            Core = new ModStateBindingCore(this, () => Connected ? Hours : (double?)null);
            Bridge.Hosts[Name] = this;
            StartOperations();
        }

        partial void StartOperations();
        partial void ReadOperation(ModPacketReliableMsg packet);
        partial void TickOperations();

        internal void StartCounters()
        {
            Counters = new BoundWorldCounters(Name, VesselId, k => InSession && !Inactive && IsAuthorityFor(k), MarkChanged);
            Assert(Counters.Start(), "The sample binds both counters");
            SendModWireMsg(_host, Sid, ModScopeWire.WriteExecutorReady(ModId, true));
        }

        internal Guid VesselId(ushort boat) => _host.Database.TryGetVesselByBoatIndex(boat, out VesselRecord v) ? v.VesselId : Guid.Empty;

        /// <summary>Delivers everything the server has sent, then runs the game loop for a while.</summary>
        internal void Pump(int seconds = 3)
        {
            Deliver();
            for (int i = 0; i < seconds; i++)
            {
                _now += 1f;
                if (Connected) Core.Tick(Hours, _now);
                TickOperations();
                Deliver();
            }
        }

        private void Deliver()
        {
            for (; _read < _transport.Sent.Count; _read++)
            {
                var packet = _transport.Sent[_read];
                if (packet.SessionId != Sid || !Connected) continue;
                if (packet.Msg is ModStateBaselineMsg b) foreach (var e in b.Entries) Store(e);
                else if (packet.Msg is ModStateDeltaMsg d) foreach (var e in d.Entries) { if (d.ModId == ModId) { e.ModId = ModId; Store(e); } }
                else if (packet.Msg is OperationReceiptMsg r) Receipt(r);
                else if (packet.Msg is BubbleControlEnvelopeMsg env && env.SubType == (ushort)ModBubbleControlSubType.ScopeAuthorityChanged)
                    Granted(env);
                else if (packet.Msg is ModPacketReliableMsg m && m.ModId == ModId) ReadOperation(m);
                else if (packet.Msg is VesselHandoverFreezeMsg freeze) HandOver(freeze);
                else if (packet.Msg is VesselHandoverSnapshotMsg offer)
                    SendModWireMsg(_host, Sid, new VesselHandoverCommitMsg { HandoverId = offer.HandoverId, NewEpoch = offer.NewEpoch, BoatIndex = offer.BoatIndex, EngagedAtTick = offer.Tick + 1 });

            }
            Regroup();
        }

        // The leaving leader saves what is still unsaved, then gives the ship away.
        private void HandOver(VesselHandoverFreezeMsg freeze)
        {
            foreach (ushort boat in freeze.BoatIndices)
            {
                Core.Flush(ModStateKeyRef.Vessel(boat));
                VesselRecord v = _host.Database.Vessels[VesselId(boat)];
                SendModWireMsg(_host, Sid, new VesselHandoverSnapshotMsg { HandoverId = freeze.HandoverId, NewEpoch = freeze.NewEpoch, BoatIndex = boat,
                    Generation = v.Generation, Tick = v.LastCheckpointTick + 1, RealPos = v.RealPos, Rot = Quaternion.identity });
            }
        }

        private void Regroup()
        {
            ActiveBubble mine = _host.Clusterer.CurrentBubbles.Values.SingleOrDefault(b => b.MemberNetIds.Contains(Net));
            var now = mine != null && mine.LeaderNetId == Net ? mine.SimulatedBoatIndices.ToArray() : new ushort[0];
            foreach (ushort lost in _boats.Except(now).ToArray())
            {
                _boats.Remove(lost);
                Core.OnAuthorityChanged(ModStateKeyRef.Vessel(lost), false);
                Counters?.Released(Key.Vessel(lost));
            }
            foreach (ushort won in now) if (_boats.Add(won)) Core.OnAuthorityChanged(ModStateKeyRef.Vessel(won), true);
            uint id = mine?.BubbleId ?? 0, epoch = mine?.BubbleEpoch ?? 0;
            if (id == _bubble && epoch == _epoch) return;
            _bubble = id; _epoch = epoch;
            Counters?.VesselTopologyChanged();
        }

        private void Granted(BubbleControlEnvelopeMsg env)
        {
            Assert(ModScopeWire.TryReadAuthorityChanged(env.Payload, out uint mod, out ModStateScope scope, out string scene, out bool on), "A grant decodes");
            if (mod != ModId) return;
            ModStateKeyRef key = scope == ModStateScope.Global ? ModStateKeyRef.Global() : ModStateKeyRef.Scene(scene);
            if (on) _granted.Add(key); else _granted.Remove(key);
            Core.OnAuthorityChanged(key, on);
            if (!on) Counters?.Released(Key.From(key));
        }

        private static ModStateKeyRef KeyOf(ModStateDeltaEntry e)
        {
            switch (e.Scope)
            {
                case ModStateScope.Vessel: return ModStateKeyRef.Vessel((ushort)e.EntityUInt);
                case ModStateScope.Item: return ModStateKeyRef.Item(e.EntityUInt);
                case ModStateScope.Player: return ModStateKeyRef.Player(e.EntityGuid);
                case ModStateScope.Scene: return ModStateKeyRef.Scene(e.EntitySceneKey);
                default: return ModStateKeyRef.Global();
            }
        }

        private void Store(ModStateDeltaEntry e)
        {
            if (e.ModId != ModId) return;
            _cache[KeyOf(e) + "/" + e.KeyId] = e;
            Feed(e);
        }

        private void Feed(ModStateDeltaEntry e)
        {
            bool gone = (e.DeltaFlags & ModStateDeltaFlags.Deleted) != 0;
            Core.OnStored(KeyOf(e), e.KeyId, gone ? null : e.Value, e.Revision, gone);
        }

        private void Receipt(OperationReceiptMsg r)
        {
            uint[] revisions = null;
            if (r.Status != (byte)OperationReceiptStatus.Rejected) ModStateStore.TryDecodeTransactionResultPayload(r.ResultPayload, out revisions);
            Core.OnReceipt(r.ClientRequestGuid, (OperationReceiptStatus)r.Status, revisions);
        }

        internal string Describe(ushort boat) => "vessel " + VesselId(boat) + ", boats " + string.Join(",", _boats) + ", bubble " + _bubble + "/" + _epoch +
            ", cached " + string.Join(";", _cache.Select(c => c.Key + "@" + c.Value.Revision)) + ", writes " + Writes.Count;
        public bool InSession => Connected;
        public byte WorldStatus => Inactive ? Bridge.WorldInactive : Bridge.WorldOptional;
        public bool IsAuthorityFor(Key key) => IsAuthorityFor(key.Native());
        public bool IsAuthorityFor(ModStateKeyRef key) => Connected && (key.Scope == ModStateScope.Vessel ? _boats.Contains(key.BoatIndex) :
            key.Scope == ModStateScope.Player ? key.PlayerId == Player : _granted.Contains(key));
        public bool IsLoaded(ModStateKeyRef key) => true;
        public bool MarkChanged(Key key, ushort keyId) => !Inactive && Core.MarkChanged(key.Native(), keyId);
        public void Fault(string site, Exception error) => throw new Exception(site, error);
        public void Warn(string message) => throw new Exception(message);

        public bool Bind(byte scope, ushort keyId, ModStateBinding binding)
        {
            Core.Bind((ModStateScope)scope, keyId, binding);
            if (binding != null) // As the runtime does: the world may already have sent its values.
                foreach (var e in _cache.Values.Where(e => (byte)e.Scope == scope && e.KeyId == keyId).ToArray()) Feed(e);
            return true;
        }

        public Func<Key, Tuple<byte[], bool>> OpenView(byte scope, ushort keyId)
        {
            var read = Core.OpenConfirmedBindingView((ModStateScope)scope, keyId, () => Connected ? Hours : (double?)null);
            return read == null ? null : (Func<Key, Tuple<byte[], bool>>)(k => read(k.Native()));
        }

        public Guid Submit(IReadOnlyList<ModBindingWrite> writes)
        {
            if (!Connected) return Guid.Empty;
            var msg = new ModStateWriteMsg
            {
                ClientRequestGuid = Guid.NewGuid(), ModId = ModId, BubbleEpoch = _epoch, WriteMode = ModStateWriteMode.DurableWalTransaction,
                Ops = writes.Select(w => new ModStateWriteOp
                {
                    Scope = w.Key.Scope, KeyId = w.KeyId, EntityUInt = w.Key.Scope == ModStateScope.Vessel ? w.Key.BoatIndex : w.Key.ItemId,
                    EntityGuid = w.Key.PlayerId, EntitySceneKey = w.Key.SceneKey, WritePolicy = ModWritePolicy.ScopeAuthorityOnly,
                    ExpectedRevision = w.ExpectedRevision, Value = w.Value ?? new byte[0],
                    OpFlags = ModStateOpFlags.Persistent | ModStateOpFlags.CheckExpectedRevision | (w.Value == null ? ModStateOpFlags.Delete : 0),
                }).ToArray(),
            };
            Writes.Add(msg);
            SendModWireMsg(_host, Sid, msg);
            return msg.ClientRequestGuid;
        }

        public void Dispose() { Connected = false; Bridge.Hosts.Remove(Name); }
    }

    // The sample's counters on the real server: two archipelagos, a meeting, a change of the responsible players,
    // skipped days, an inactive mod and a crash.
    private static void TestModApiV5AuthorCounters(string tempRoot)
    {
        ClientIdentity[] id = Enumerable.Range(0, 4).Select(_ => IdentityCrypto.GenerateIdentity()).ToArray();
        Vector3 west = new Vector3(400f, 0f, 0f), east = new Vector3(100000f, 0f, 0f), side = new Vector3(20f, 0f, 0f);
        Guid westHull = Guid.NewGuid(), eastHull = Guid.NewGuid();
        const ushort westBoat = 1210, eastBoat = 1211;
        const string name = "v5-counters";
        var open = new List<SamplePlayer>();

        SamplePlayer Enter(V5World w, uint sid, ClientIdentity who, Vector3 at, double hours)
        {
            w.Join(sid, who, at);
            var p = new SamplePlayer(w.Host, w.T, sid, w.Net(sid), who.PlayerId, w.ModId, hours);
            open.Add(p);
            p.Pump(1);
            p.StartCounters();
            return p;
        }
        void Run(V5World w, int seconds, double hours, params SamplePlayer[] all)
        {
            for (int i = 0; i < seconds; i++)
            {
                w.Step();
                foreach (var p in all) { p.Hours = hours; p.Counters.ObserveCalendar(hours); p.Pump(1); }
            }
        }
        int Visits(SamplePlayer p, ushort boat) => p.Counters.TryReadBoat(boat, out int n) ? n : -1;
        int Days(SamplePlayer p) => p.Counters.TryReadDays(out int n) ? n : -1;
        int DayWrites(IEnumerable<SamplePlayer> all) => all.Sum(p => p.Writes.Count(m => m.Ops.Any(o => o.KeyId == BoundWorldCounters.DayId)));
        void Visit(V5World w, SamplePlayer p, ushort boat, double hours, params SamplePlayer[] all)
        {
            Assert(p.Counters.TryVisit(boat), "The responsible player records a visit to " + boat + ": " + p.Describe(boat));
            Assert(!p.Counters.TryVisit(boat), "One action is recorded once while it is being saved");
            Run(w, 4, hours, all);
        }

        using (var setup = new V5World(tempRoot, name)) // Closing writes the checkpoint with both ships.
            foreach (var ship in new[] { (Hull: westHull, Boat: westBoat, At: west), (Hull: eastHull, Boat: eastBoat, At: east) })
            {
                setup.Host.Database.Vessels[ship.Hull] = new VesselRecord { VesselId = ship.Hull, BoatIndex = ship.Boat, PrefabIndex = 10, Generation = 1, RealPos = ship.At };
                setup.Host.Database.VesselByBoatIndex[ship.Boat] = ship.Hull;
            }

        var world = new V5World(tempRoot, name);
        try
        {
            var a = Enter(world, 10, id[0], west, 50); var b = Enter(world, 11, id[1], east, 50);
            Run(world, 12, 50, a, b);
            Assert(world.Group(10).BubbleId != world.Group(11).BubbleId, "Two archipelagos");
            Assert(Days(a) == 2 && Days(b) == 2 && DayWrites(open) == 1, "One player of the whole world counted the first two days: " + Days(a) + "/" + Days(b));
            Visit(world, a, westBoat, 50, a, b); Visit(world, b, eastBoat, 50, a, b); Visit(world, b, eastBoat, 50, a, b);
            Assert(!a.Counters.TryVisit(eastBoat) && !b.Counters.TryVisit(westBoat), "Nobody counts for the other archipelago");
            Assert(Visits(a, westBoat) == 1 && Visits(b, westBoat) == 1 && Visits(a, eastBoat) == 2 && Visits(b, eastBoat) == 2, "Both players see both ships");

            // Merge: the eastern ship and its player arrive. One leader continues both counts.
            world.Host.Database.Vessels[eastHull].RealPos = west + side; world.Move(11, west + side);
            Run(world, 12, 60, a, b);
            Assert(world.Group(10).BubbleId == world.Group(11).BubbleId, "They meet");
            var lead = world.Leader(10, 11) == 10 ? a : b; var other = lead == a ? b : a;
            Assert(!other.Counters.TryVisit(westBoat) && !other.Counters.TryVisit(eastBoat), "Only the common leader counts");
            Visit(world, lead, westBoat, 60, a, b); Visit(world, lead, eastBoat, 60, a, b);
            Assert(Visits(other, westBoat) == 2 && Visits(other, eastBoat) == 3 && Visits(lead, westBoat) == 2 && Visits(lead, eastBoat) == 3,
                "Counts continue through a merge: " + Visits(lead, westBoat) + "/" + Visits(lead, eastBoat));

            // Split again; every count continues with its new responsible player. Five days pass at once.
            world.Host.Database.Vessels[eastHull].RealPos = east; world.Move(11, east);
            Run(world, 14, 60, a, b);
            Assert(world.Group(10).BubbleId != world.Group(11).BubbleId, "They part: " + string.Join(" | ", world.Host.Clusterer.CurrentBubbles.Values.Select(g => string.Join(",", g.MemberNetIds) + ":" + string.Join(",", g.SimulatedBoatIndices) + "@" + g.Centroid.x)) + " ship " + world.Host.Database.Vessels[eastHull].RealPos.x);
            Visit(world, b, eastBoat, 180, a, b); Visit(world, a, westBoat, 180, a, b);
            Assert(Visits(a, eastBoat) == 4 && Visits(b, westBoat) == 3, "Counts continue after a split");
            Assert(Days(a) == 7 && Days(b) == 7 && DayWrites(open) == 2, "Skipped days are counted in one step, once: " + Days(a) + ", writes " + DayWrites(open));

            // The world executor leaves. The next one takes over without counting the same days again.
            var leaving = a.IsAuthorityFor(Key.Global()) ? a : b; var staying = leaving == a ? b : a;
            world.Leave(leaving.Sid); leaving.Dispose();
            Run(world, 6, 180, staying);
            Assert(staying.IsAuthorityFor(Key.Global()) && Days(staying) == 7 && DayWrites(open) == 2, "Taking over repeats no day");
            Run(world, 4, 193, staying);
            Assert(Days(staying) == 8 && DayWrites(open) == 3, "The next executor counts the next day");
            staying.Inactive = true;
            Run(world, 4, 400, staying);
            ushort own = staying == a ? westBoat : eastBoat;
            Assert(!staying.Counters.TryVisit(own) && Days(staying) == 8 && Visits(staying, own) == (own == westBoat ? 3 : 4) && DayWrites(open) == 3,
                "An inactive mod still reads and writes nothing");
        }
        finally { world.Host.SimulateCrashDispose(); foreach (var p in open) p.Dispose(); open.Clear(); }

        using (var again = new V5World(tempRoot, name))
        {
            var c = Enter(again, 12, id[2], west, 193);
            Run(again, 8, 193, c);
            Assert(Visits(c, westBoat) == 3 && Visits(c, eastBoat) == 4 && Days(c) == 8 && DayWrites(open) == 0,
                "A new player continues after the crash: " + Visits(c, westBoat) + "/" + Visits(c, eastBoat) + "/" + Days(c));
            Visit(again, c, westBoat, 217, c);
            Assert(Visits(c, westBoat) == 4 && Days(c) == 9 && DayWrites(open) == 1, "And counts on from there");
            foreach (var p in open) p.Dispose();
        }
    }
}
