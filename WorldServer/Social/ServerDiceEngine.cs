using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using SailwindCoop.Sync;

namespace SailwindCoop.WorldServer
{
    public sealed class DiceTableAdminSnapshot
    {
        public uint TableId;
        public ushort BoatIndex;
        public uint BubbleId;
        public Guid OwnerPlayerId;
        public string Phase = "";
        public int Stake;
        public byte CurrencyRegion;
        public bool StakesPaid;
        public uint Revision;
        public readonly List<string> SeatNames = new List<string>();
        public readonly List<Guid> SeatPlayerIds = new List<Guid>();
    }

    public readonly struct AdvancedDiceTable
    {
        public readonly uint TableId;
        public readonly uint BubbleId;
        public readonly bool Completed;
        public readonly bool Removed;

        public AdvancedDiceTable(uint tableId, uint bubbleId, bool completed, bool removed = false)
        {
            TableId = tableId;
            BubbleId = bubbleId;
            Completed = completed;
            Removed = removed;
        }
    }

    /// <summary>
    /// Server-authoritative pure-C# dice and Liar's Dice table engine wrapping DiceGame/LiarDiceGame.
    /// Keeps secret hands on the server and projects viewer-scoped DiceStateMsg per seat.
    /// </summary>
    public sealed class ServerDiceEngine
    {
        private sealed class TableSession
        {
            public uint TableId;
            public uint BubbleId;
            public ushort BoatIndex;
            public Guid OwnerPlayerId;
            public uint OwnerNetId;
            public float X, Y, Z, Yaw;
            public uint Epoch = 1;
            public uint Revision;
            public bool StakesPaid;
            public Guid EscrowId;
            // Set from the first stake (or start) until the one terminal decision about this MatchId is stored.
            public bool MatchOpen;
            public long AnchorClockMs;
            public long? OwnerLeftUtcMs;
            public readonly string ClockEpoch = Guid.NewGuid().ToString("N");
            public readonly DiceGame Game = new DiceGame();
        }

        // Keep a disconnected owner's table briefly for reconnect, then reclaim idle tables.
        private const long OwnerReconnectGraceMs = 60000;
        private readonly object _diceLock = new object();
        internal bool HasTableOn(ushort boat)
        {
            lock (_diceLock)
                foreach (var t in _tables.Values)
                    if (t.BoatIndex == boat && t.Game.Phase != DicePhase.Removed) return true;
            return false;
        }

        public List<DiceTableAdminSnapshot> ListTables()
        {
            var result = new List<DiceTableAdminSnapshot>();
            lock (_diceLock)
            {
                foreach (var t in _tables.Values)
                {
                    if (t == null || t.Game.Phase == DicePhase.Removed) continue;
                    var snap = new DiceTableAdminSnapshot
                    {
                        TableId = t.TableId,
                        BoatIndex = t.BoatIndex,
                        BubbleId = t.BubbleId,
                        OwnerPlayerId = t.OwnerPlayerId,
                        Phase = t.Game.Phase.ToString(),
                        Stake = t.Game.Stake,
                        CurrencyRegion = t.Game.StakeCurrency,
                        StakesPaid = t.StakesPaid,
                        Revision = t.Revision,
                    };
                    for (int i = 0; i < t.Game.Seats.Count; i++)
                    {
                        snap.SeatNames.Add(t.Game.Seats[i].Name ?? "");
                        snap.SeatPlayerIds.Add(t.Game.Seats[i].Identity);
                    }
                    result.Add(snap);
                }
            }
            result.Sort((a, b) => a.TableId.CompareTo(b.TableId));
            return result;
        }

        public bool AdminCloseTable(uint tableId, long nowUtcMs, out uint affectedBubbleId, out List<Guid> refundedPlayerIds)
        {
            affectedBubbleId = 0u;
            refundedPlayerIds = new List<Guid>();
            lock (_diceLock)
            {
                if (!_tables.TryGetValue(tableId, out TableSession table) || table == null)
                    return false;
                affectedBubbleId = table.BubbleId;
                if (table.StakesPaid && _economy != null)
                {
                    for (int i = 0; i < table.Game.Seats.Count; i++)
                        refundedPlayerIds.Add(table.Game.Seats[i].Identity);
                }
                CloseMatch(table, nowUtcMs);
                table.Game.Phase = DicePhase.Removed;
                _tables.Remove(tableId);
                RecordRemovedTableId(tableId);
                _maxRevision++;
                return true;
            }
        }

        private const int MaxRemovedTableIds = 4096;
        private readonly Dictionary<uint, TableSession> _tables = new Dictionary<uint, TableSession>();
        private readonly HashSet<uint> _removedTableIds = new HashSet<uint>();
        private readonly Queue<uint> _removedTableIdOrder = new Queue<uint>();

        private void RecordRemovedTableId(uint tableId)
        {
            if (tableId == 0u || !_removedTableIds.Add(tableId)) return;
            _removedTableIdOrder.Enqueue(tableId);
            while (_removedTableIds.Count > MaxRemovedTableIds && _removedTableIdOrder.Count > 0)
                _removedTableIds.Remove(_removedTableIdOrder.Dequeue());
        }
        private readonly EconomyEngine _economy;
        private readonly Random _rng;
        private readonly bool _deferRollAdvance;
        private uint _nextTableId = 1;
        private uint _maxRevision = 1;

        public uint MaxRevision
        {
            get { lock (_diceLock) return _maxRevision; }
        }

        private uint BumpRevision(TableSession table)
        {
            uint r = ++_maxRevision;
            table.Revision = r;
            return r;
        }

        public ServerDiceEngine(EconomyEngine economy, int? seed = null, bool deferRollAdvance = false)
        {
            _economy = economy;
            _rng = seed.HasValue ? new Random(seed.Value) : new Random();
            _deferRollAdvance = deferRollAdvance;
        }

        public bool HandleRequest(Guid playerId, uint playerNetId, string playerName, uint bubbleId, DiceRequestMsg req, long nowUtcMs)
            => HandleRequest(playerId, playerNetId, playerName, bubbleId, req, nowUtcMs, out _, out _, nowUtcMs, out _);

        public bool HandleRequest(Guid playerId, uint playerNetId, string playerName, uint bubbleId, DiceRequestMsg req, long nowUtcMs, out uint resolvedTableId)
            => HandleRequest(playerId, playerNetId, playerName, bubbleId, req, nowUtcMs, out resolvedTableId, out _, nowUtcMs, out _);

        public bool HandleRequest(Guid playerId, uint playerNetId, string playerName, uint bubbleId, DiceRequestMsg req, long nowUtcMs, out uint resolvedTableId, out uint displacedBubbleId)
            => HandleRequest(playerId, playerNetId, playerName, bubbleId, req, nowUtcMs, out resolvedTableId, out displacedBubbleId, nowUtcMs, out _);

        public bool HandleRequest(Guid playerId, uint playerNetId, string playerName, uint bubbleId, DiceRequestMsg req, long nowUtcMs, out uint resolvedTableId, out uint displacedBubbleId, long clockMs)
            => HandleRequest(playerId, playerNetId, playerName, bubbleId, req, nowUtcMs, out resolvedTableId, out displacedBubbleId, clockMs, out _);

        public bool HandleRequest(Guid playerId, uint playerNetId, string playerName, uint bubbleId, DiceRequestMsg req, long nowUtcMs, out uint resolvedTableId, out uint displacedBubbleId, long clockMs, out List<Guid> refundedPlayerIds)
        {
            resolvedTableId = 0;
            displacedBubbleId = 0;
            refundedPlayerIds = null;
            if (req == null) return false;
            lock (_diceLock)
            {
                TableSession table;
                if (req.Action == DiceAction.Place)
                {
                    // Decide admission before changing the old table or refunding its stakes.
                    // Even all bubbles merged must fit into the single wire baseline.
                    uint tid = req.TableId;
                    if (tid != 0 && (_tables.ContainsKey(tid) || _removedTableIds.Contains(tid)))
                        return false;
                    TableSession oldOwned = null;
                    int inBubble = 0, active = 0;
                    foreach (var existing in _tables.Values)
                    {
                        if (existing.OwnerPlayerId == playerId)
                            oldOwned = existing;
                        else if (existing.Game.Phase != DicePhase.Removed)
                        {
                            active++;
                            if (existing.BubbleId == bubbleId) inBubble++;
                        }
                    }
                    if (active >= byte.MaxValue || inBubble >= DiceTablePlace.MaxTables)
                        return false;
                    if (oldOwned != null)
                    {
                        if (DiceGame.InProgress(oldOwned.Game.Phase))
                            return false;
                        if (oldOwned.BubbleId != bubbleId)
                            displacedBubbleId = oldOwned.BubbleId;
                        if (oldOwned.StakesPaid && _economy != null)
                        {
                            refundedPlayerIds = new List<Guid>(oldOwned.Game.Seats.Count);
                            for (int s = 0; s < oldOwned.Game.Seats.Count; s++)
                                refundedPlayerIds.Add(oldOwned.Game.Seats[s].Identity);
                        }
                        CloseMatch(oldOwned, nowUtcMs);
                        _tables.Remove(oldOwned.TableId);
                        RecordRemovedTableId(oldOwned.TableId);
                    }

                    if (tid == 0)
                    {
                        do
                        {
                            tid = _nextTableId++;
                            if (_nextTableId == 0) _nextTableId = 1;
                        }
                        while (tid == 0 || _tables.ContainsKey(tid) || _removedTableIds.Contains(tid));
                    }

                    table = new TableSession
                    {
                        TableId = tid,
                        BubbleId = bubbleId,
                        BoatIndex = req.BoatIndex,
                        OwnerPlayerId = playerId,
                        OwnerNetId = playerNetId,
                        X = req.X,
                        Y = req.Y,
                        Z = req.Z,
                        Yaw = req.Yaw,
                        AnchorClockMs = clockMs,
                    };
                    table.Game.Phase = DicePhase.Lobby;
                    table.Game.PresentationAtMs = 0L;
                    _tables[tid] = table;
                    BumpRevision(table);
                    resolvedTableId = tid;
                    return true;
                }

                if (req.TableId == 0)
                    return false;

                if (!_tables.TryGetValue(req.TableId, out table) || table.BubbleId != bubbleId)
                {
                    return false;
                }

                resolvedTableId = table.TableId;
                DiceGame g = table.Game;
                int actorSeat = FindSeat(g, playerId);
                bool canConfigureInLobby = g.Phase == DicePhase.Lobby && (actorSeat >= 0 || table.OwnerPlayerId == playerId);
                switch (req.Action)
                {
                    case DiceAction.Join:
                        if (!g.Join(playerId, playerNetId, string.IsNullOrEmpty(playerName) ? "Player" : playerName))
                            return false;
                        BumpRevision(table);
                        return true;

                    case DiceAction.Leave:
                    {
                        if (actorSeat < 0) return false;
                        if (g.Phase == DicePhase.Lobby)
                        {
                            if (!g.Leave(actorSeat)) return false;
                        }
                        else
                        {
                            if (!g.Cancel()) return false;
                            CloseMatch(table, nowUtcMs);
                        }
                        BumpRevision(table);
                        return true;
                    }

                    case DiceAction.SetMode:
                        if (!canConfigureInLobby || !g.SetMode((byte)req.Mask)) return false;
                        BumpRevision(table);
                        return true;

                    case DiceAction.SetStake:
                        if (!canConfigureInLobby || !g.SetStake(req.Stake, (byte)req.Mask)) return false;
                        BumpRevision(table);
                        return true;

                    case DiceAction.Ready:
                    {
                        if (actorSeat < 0 || !g.SetReady(actorSeat, req.Flag)) return false;
                        if (req.Flag && g.Seats.Count >= 2)
                        {
                            bool allReady = true;
                            for (int i = 0; i < g.Seats.Count; i++)
                            {
                                if (!g.Seats[i].Ready || !g.Seats[i].Connected)
                                {
                                    allReady = false;
                                    break;
                                }
                            }
                            if (allReady)
                            {
                                if (g.Stake > 0 && _economy != null && !CollectStakes(table, nowUtcMs))
                                {
                                    g.SetReady(actorSeat, false);
                                    return false;
                                }
                                OpenMatch(table);
                                if (g.RollId == 0) g.FirstSeat = _rng.Next(g.Seats.Count);
                                if (!g.Start(() => (byte)_rng.Next(1, 7)))
                                {
                                    AbandonStart(table, nowUtcMs);
                                    return false;
                                }
                                g.PresentationAtMs = Math.Max(0L, clockMs - table.AnchorClockMs);
                            }
                        }
                        BumpRevision(table);
                        return true;
                    }

                    case DiceAction.Start:
                        if (playerId != table.OwnerPlayerId || actorSeat < 0 || g.Phase != DicePhase.Lobby || g.Seats.Count < 2)
                            return false;
                        if (g.Stake > 0)
                        {
                            for (int i = 0; i < g.Seats.Count; i++)
                            {
                                if (g.Seats[i].Identity != playerId && !g.Seats[i].Ready)
                                    return false;
                            }
                            if (_economy != null && !CollectStakes(table, nowUtcMs))
                                return false;
                        }
                        OpenMatch(table);
                        if (!g.Start(() => (byte)_rng.Next(1, 7)))
                        {
                            AbandonStart(table, nowUtcMs);
                            return false;
                        }
                        g.PresentationAtMs = Math.Max(0L, clockMs - table.AnchorClockMs);
                        BumpRevision(table);
                        return true;

                    case DiceAction.Roll:
                    {
                        if (actorSeat < 0 || actorSeat != g.Seat) return false;
                        byte[] rollFaces = { (byte)_rng.Next(1, 7), (byte)_rng.Next(1, 7), (byte)_rng.Next(1, 7) };
                        long elapsedAtRoll = Math.Max(0L, clockMs - table.AnchorClockMs);
                        if (!g.Roll(rollFaces, elapsedAtRoll)) return false;
                        if (!_deferRollAdvance)
                        {
                            g.Advance(elapsedAtRoll + DiceGame.RollDurationMs + 1);
                            if (g.Phase == DicePhase.Completed) CloseMatch(table, nowUtcMs);
                        }
                        BumpRevision(table);
                        return true;
                    }

                    case DiceAction.SetHeldMask:
                        if (actorSeat < 0 || actorSeat != g.Seat) return false;
                        if (!g.SetHeld(req.Mask)) return false;
                        BumpRevision(table);
                        return true;

                    case DiceAction.Bank:
                        if (actorSeat < 0 || actorSeat != g.Seat) return false;
                        if (!g.Bank()) return false;
                        if (g.Phase == DicePhase.Completed) CloseMatch(table, nowUtcMs);
                        BumpRevision(table);
                        return true;

                    case DiceAction.LiarBid:
                    {
                        if (actorSeat < 0 || actorSeat != g.Seat) return false;
                        if (!LiarDiceGame.CanRaise(req.Stake, req.Mask, g.Liar.Quantity, g.Liar.Face, g.Liar.TotalDice))
                            return false;
                        if (!g.LiarBid((ushort)req.Stake, req.Mask)) return false;
                        BumpRevision(table);
                        return true;
                    }

                    case DiceAction.LiarChallenge:
                    {
                        if (actorSeat < 0 || actorSeat != g.Seat) return false;
                        if (!g.LiarChallenge()) return false;
                        if (g.Phase == DicePhase.Completed) CloseMatch(table, nowUtcMs);
                        BumpRevision(table);
                        return true;
                    }

                    case DiceAction.LiarNext:
                        if (actorSeat < 0 || !g.LiarNext(() => (byte)_rng.Next(1, 7))) return false;
                        g.PresentationAtMs = Math.Max(0L, clockMs - table.AnchorClockMs);
                        BumpRevision(table);
                        return true;

                    case DiceAction.Pause:
                        if (actorSeat < 0 || !g.Pause()) return false;
                        BumpRevision(table);
                        return true;

                    case DiceAction.Presence:
                        if (actorSeat < 0 || req.Flag || !g.Pause()) return false;
                        BumpRevision(table);
                        return true;

                    case DiceAction.ResumeReady:
                        if (actorSeat < 0 || !g.SetResumeReady(actorSeat, req.Flag)) return false;
                        BumpRevision(table);
                        return true;

                    case DiceAction.CancelVote:
                        if (actorSeat < 0 || !g.VoteCancel(actorSeat)) return false;
                        if (g.Phase == DicePhase.Cancelled) CloseMatch(table, nowUtcMs);
                        BumpRevision(table);
                        return true;

                    case DiceAction.Remove:
                        if (playerId != table.OwnerPlayerId || DiceGame.InProgress(g.Phase) ||
                            g.Phase == DicePhase.Folding || g.Phase == DicePhase.Removed)
                            return false;
                        CloseMatch(table, nowUtcMs);
                        table.StakesPaid = false;
                        if (_deferRollAdvance)
                        {
                            long elapsedAtRemove = Math.Max(0L, clockMs - table.AnchorClockMs);
                            if (!g.Fold(elapsedAtRemove))
                                g.Phase = DicePhase.Removed;
                        }
                        else
                        {
                            g.Phase = DicePhase.Removed;
                        }
                        if (g.Phase == DicePhase.Removed)
                            RecordRemovedTableId(table.TableId);
                        BumpRevision(table);
                        return true;

                    case DiceAction.Rematch:
                        if (actorSeat < 0 && g.Seats.Count > 0 && playerId != table.OwnerPlayerId ||
                            g.Phase != DicePhase.Completed && g.Phase != DicePhase.Cancelled)
                            return false;
                        CloseMatch(table, nowUtcMs); // Rematch replaces the MatchId and the scores.
                        if (!g.Rematch()) return false;
                        BumpRevision(table);
                        return true;

                    default:
                        return false;
                }
            }
        }

        public List<AdvancedDiceTable> AdvanceTables(long nowClockMs, long nowUtcMs)
        {
            List<AdvancedDiceTable> advanced = null;
            lock (_diceLock)
            {
                foreach (var table in _tables.Values)
                {
                    DiceGame g = table.Game;
                    if (g.Phase == DicePhase.Removed) continue;
                    if (table.OwnerLeftUtcMs.HasValue && nowUtcMs - table.OwnerLeftUtcMs.Value >= OwnerReconnectGraceMs &&
                        !table.StakesPaid && (g.Phase == DicePhase.Lobby || g.Phase == DicePhase.Completed || g.Phase == DicePhase.Cancelled) &&
                        !g.Seats.Exists(seat => seat.Connected))
                    {
                        g.Phase = DicePhase.Removed;
                        RecordRemovedTableId(table.TableId);
                        BumpRevision(table);
                        if (advanced == null) advanced = new List<AdvancedDiceTable>();
                        advanced.Add(new AdvancedDiceTable(table.TableId, table.BubbleId, false, true));
                        continue;
                    }
                    if (table.MatchOpen && (g.Phase == DicePhase.Completed || g.Phase == DicePhase.Cancelled))
                    {
                        // An earlier settlement was refused. The players may have left, so ask again without them.
                        if (!TryCloseMatch(table, nowUtcMs)) continue;
                        BumpRevision(table);
                        if (advanced == null) advanced = new List<AdvancedDiceTable>();
                        advanced.Add(new AdvancedDiceTable(table.TableId, table.BubbleId, true));
                        continue;
                    }
                    DicePhase active = g.Phase == DicePhase.Paused ? g.ResumePhase : g.Phase;
                    if (active != DicePhase.RollingInitial &&
                        active != DicePhase.RollingReroll &&
                        active != DicePhase.Folding)
                        continue;

                    long elapsed = Math.Max(0L, nowClockMs - table.AnchorClockMs);
                    if (!g.Advance(elapsed)) continue;

                    bool completed = g.Phase == DicePhase.Completed;
                    bool removed = g.Phase == DicePhase.Removed;
                    if (completed && !TryCloseMatch(table, nowUtcMs)) continue;
                    if (removed) RecordRemovedTableId(table.TableId);
                    BumpRevision(table);
                    if (advanced == null) advanced = new List<AdvancedDiceTable>();
                    advanced.Add(new AdvancedDiceTable(table.TableId, table.BubbleId, completed, removed));
                }
            }
            return advanced;
        }

        public DiceStateMsg BuildStateForViewer(uint tableId, Guid viewerPlayerId)
        {
            lock (_diceLock)
            {
                if (!_tables.TryGetValue(tableId, out TableSession table)) return null;
                DiceGame g = table.Game;
                int viewerSeat = FindSeat(g, viewerPlayerId);

                var players = new DicePlayerData[g.Seats.Count];
                for (int i = 0; i < g.Seats.Count; i++)
                {
                    DiceSeat s = g.Seats[i];
                    players[i] = new DicePlayerData
                    {
                        Identity = s.Identity.ToString("N"),
                        Name = s.Name ?? "",
                        NetId = s.NetId,
                        Connected = s.Connected,
                        Ready = s.Ready,
                        ResumeReady = s.ResumeReady,
                        CancelVote = s.CancelVote,
                        Scores = (int[])s.Scores.Clone(),
                        Scored = (bool[])s.Scored.Clone(),
                    };
                }

                byte[] diceLeftPadded = new byte[DiceGame.MaxSeats];
                if (g.Liar.DiceLeft != null)
                    Array.Copy(g.Liar.DiceLeft, 0, diceLeftPadded, 0, Math.Min(DiceGame.MaxSeats, g.Liar.DiceLeft.Length));

                return new DiceStateMsg
                {
                    TableId = table.TableId,
                    Epoch = table.Epoch,
                    Revision = table.Revision,
                    TurnId = g.TurnId,
                    RollId = g.RollId,
                    ClockRevision = 1u,
                    ClockEpoch = table.ClockEpoch,
                    Mode = g.Mode,
                    Seat = (byte)g.Seat,
                    FirstSeat = (byte)g.FirstSeat,
                    Round = (byte)g.Round,
                    Phase = (byte)g.Phase,
                    ResumePhase = (byte)g.ResumePhase,
                    Rerolled = g.Rerolled,
                    Running = g.Phase != DicePhase.Removed,
                    AnchorTick = table.AnchorClockMs,
                    ElapsedMs = 0L,
                    PresentationAtMs = g.PresentationAtMs,
                    Faces = (byte[])g.Faces.Clone(),
                    HeldMask = g.HeldMask,
                    RollHeldMask = g.RollHeldMask,
                    Stake = g.Stake,
                    StakeCurrency = g.StakeCurrency,
                    OwnerNetId = table.OwnerNetId,
                    StakesAllowed = true,
                    BoatIndex = table.BoatIndex,
                    X = table.X,
                    Y = table.Y,
                    Z = table.Z,
                    Yaw = table.Yaw,
                    MatchId = g.MatchId.ToString("N"),
                    LiarSeat = g.Liar.BidSeat < 0 ? (byte)0 : (byte)g.Liar.BidSeat,
                    LiarLoser = g.Liar.Loser < 0 ? (byte)255 : (byte)g.Liar.Loser,
                    LiarFace = g.Liar.Face,
                    LiarQuantity = g.Liar.Quantity,
                    LiarActual = (byte)g.Liar.Actual,
                    LiarRound = g.Liar.Round,
                    LiarRevealed = g.Liar.Revealed,
                    DiceLeft = diceLeftPadded,
                    LiarHands = g.Mode == 1 ? g.Liar.VisibleHands(viewerSeat) : new byte[DiceGame.MaxSeats * LiarDiceGame.StartingDice],
                    Players = players,
                };
            }
        }

        public uint[] GetBubbleTableIds(uint bubbleId)
        {
            lock (_diceLock)
            {
                var ids = new List<uint>();
                foreach (var kv in _tables)
                {
                    if (kv.Value.BubbleId == bubbleId && kv.Value.Game.Phase != DicePhase.Removed)
                        ids.Add(kv.Key);
                }
                return ids.ToArray();
            }
        }

        public bool TryGetTableInfo(uint tableId, out uint bubbleId, out List<Guid> seatPlayerIds)
        {
            lock (_diceLock)
            {
                seatPlayerIds = null;
                bubbleId = 0;
                if (!_tables.TryGetValue(tableId, out TableSession table))
                    return false;
                bubbleId = table.BubbleId;
                seatPlayerIds = new List<Guid>(table.Game.Seats.Count);
                for (int i = 0; i < table.Game.Seats.Count; i++)
                    seatPlayerIds.Add(table.Game.Seats[i].Identity);
                return true;
            }
        }

        public void PurgeIfRemoved(uint tableId)
        {
            lock (_diceLock)
            {
                if (_tables.TryGetValue(tableId, out TableSession table) && table.Game.Phase == DicePhase.Removed)
                {
                    _tables.Remove(tableId);
                    RecordRemovedTableId(tableId);
                }
            }
        }

        public void ReassignOwnerBubble(uint ownerNetId, uint newBubbleId)
            => ReassignOwnerBubble(Guid.Empty, ownerNetId, newBubbleId, null);

        public void ReassignOwnerBubble(
            Guid ownerPlayerId,
            uint ownerNetId,
            uint newBubbleId,
            IReadOnlyDictionary<ushort, uint> boatToBubbleId = null)
        {
            lock (_diceLock)
            {
                if (boatToBubbleId != null)
                {
                    foreach (var table in _tables.Values)
                    {
                        if (table.Game.Phase == DicePhase.Removed || table.BoatIndex == ushort.MaxValue) continue;
                        if (boatToBubbleId.TryGetValue(table.BoatIndex, out uint boatBubbleId) && boatBubbleId != 0u)
                            table.BubbleId = boatBubbleId;
                    }
                }

                if ((ownerPlayerId == Guid.Empty && ownerNetId == 0u) || newBubbleId == 0u) return;
                foreach (var table in _tables.Values)
                {
                    if (table.Game.Phase == DicePhase.Removed) continue;
                    bool matches = (ownerPlayerId != Guid.Empty && table.OwnerPlayerId == ownerPlayerId) ||
                                   (ownerNetId != 0u && table.OwnerNetId == ownerNetId);
                    if (!matches) continue;
                    table.OwnerLeftUtcMs = null;
                    if (table.BoatIndex == ushort.MaxValue || boatToBubbleId == null || !boatToBubbleId.ContainsKey(table.BoatIndex))
                        table.BubbleId = newBubbleId;
                    if (ownerNetId != 0u && table.OwnerNetId != ownerNetId)
                    {
                        table.OwnerNetId = ownerNetId;
                        BumpRevision(table);
                    }
                }
            }
        }

        public List<uint> HandlePlayerDisconnected(Guid playerId, long nowUtcMs)
            => HandlePlayerDisconnected(playerId, nowUtcMs, out _);

        public List<uint> HandlePlayerDisconnected(Guid playerId, long nowUtcMs, out List<Guid> refundedPlayerIds)
        {
            var affectedTables = new List<uint>();
            refundedPlayerIds = new List<Guid>();
            lock (_diceLock)
            {
                foreach (var table in _tables.Values)
                {
                    int idx = FindSeat(table.Game, playerId);
                    if (idx < 0 && table.OwnerPlayerId != playerId) continue;
                    if (table.OwnerPlayerId == playerId && !table.OwnerLeftUtcMs.HasValue)
                        table.OwnerLeftUtcMs = nowUtcMs;
                    bool changed = false;
                    if (idx >= 0)
                    {
                        if (table.Game.Phase == DicePhase.Lobby)
                        {
                            table.Game.Leave(idx);
                            changed = true;
                        }
                        else if (table.Game.Phase == DicePhase.Completed || table.Game.Phase == DicePhase.Cancelled)
                        {
                            // Preserve the result and settlement; Rematch drops disconnected seats.
                            changed = table.Game.Seats[idx].Connected;
                            table.Game.Seats[idx].Connected = false;
                        }
                        else if (DiceGame.InProgress(table.Game.Phase) || table.Game.Phase == DicePhase.Paused)
                        {
                            table.Game.Seats[idx].Connected = false;
                            table.Game.Cancel();
                            bool staked = table.StakesPaid && _economy != null;
                            // A refused refund stays with the table, and AdvanceTables asks again and announces it.
                            // The rest of this disconnect must still run.
                            changed = TryCloseMatch(table, nowUtcMs);
                            if (changed && staked)
                                for (int s = 0; s < table.Game.Seats.Count; s++)
                                    refundedPlayerIds.Add(table.Game.Seats[s].Identity);
                        }
                    }
                    if (changed)
                    {
                        BumpRevision(table);
                        affectedTables.Add(table.TableId);
                    }
                }
            }
            return affectedTables;
        }

        private bool CollectStakes(TableSession table, long nowUtcMs)
        {
            DiceGame game = table.Game;
            Guid id = Guid.NewGuid();
            var players = new Guid[game.Seats.Count];
            for (int i = 0; i < players.Length; i++)
                players[i] = game.Seats[i].Identity;
            if (!_economy.TryFundDiceMatch(game.MatchId, id, RecordedMode(game), game.StakeCurrency, game.Stake, players, nowUtcMs)) return false;
            table.EscrowId = id;
            return true;
        }

        // The request carries any byte, and the rules play everything except 1 as Three Rounds.
        private static byte RecordedMode(DiceGame game) => game.Mode == 1 ? (byte)1 : (byte)0;

        private static void OpenMatch(TableSession table)
        {
            table.StakesPaid = table.Game.Stake > 0;
            table.MatchOpen = true;
        }

        // Stakes were taken but play never began. That MatchId is closed, so the next attempt needs its own.
        private void AbandonStart(TableSession table, long nowUtcMs)
        {
            CloseMatch(table, nowUtcMs);
            table.Game.MatchId = Guid.NewGuid();
        }

        /// <summary>
        /// The only way a match ends. The phase decides the outcome: a completed match is never refunded, any other is.
        /// The economy stores the result and moves the stakes in one operation; if that throws, the match stays open
        /// here, nothing is announced, and the world's storage recovery decides from what reached the disk.
        /// </summary>
        private void CloseMatch(TableSession table, long nowUtcMs)
        {
            if (!table.MatchOpen) return;
            DiceGame game = table.Game;
            if (_economy != null)
            {
                bool completed = game.Phase == DicePhase.Completed;
                var seats = new DiceMatchSeat[game.Seats.Count];
                for (int i = 0; i < seats.Length; i++)
                {
                    DiceSeat s = game.Seats[i];
                    seats[i] = new DiceMatchSeat { Player = s.Identity, Name = WalFactsCodec.SanitizePlayerName(s.Name) };
                    if (!completed) continue;
                    seats[i].Scores = (int[])s.Scores.Clone();
                    seats[i].Pairs = s.Pairs;
                    seats[i].Triples = s.Triples;
                }
                _economy.FinishDiceMatch(new DiceMatchResult
                {
                    MatchId = game.MatchId, EscrowId = table.EscrowId, Mode = RecordedMode(game),
                    Outcome = completed ? DiceMatchOutcome.Completed : DiceMatchOutcome.Cancelled,
                    Currency = table.EscrowId == Guid.Empty ? (byte)0 : game.StakeCurrency,
                    Stake = table.EscrowId == Guid.Empty ? (ushort)0 : game.Stake,
                    EndedUtcMs = Math.Max(0L, nowUtcMs), Seats = seats,
                }, nowUtcMs);
            }
            table.EscrowId = Guid.Empty;
            table.StakesPaid = false;
            table.MatchOpen = false;
        }

        // For the server loop and disconnects: one refused table must not stop the rest. A failed write is an
        // IOException and still ends the session; the journal then requires recovery and nothing may be retried here.
        private bool TryCloseMatch(TableSession table, long nowUtcMs)
        {
            try { CloseMatch(table, nowUtcMs); return true; }
            catch (InvalidOperationException) { return false; }
        }

        private static int FindSeat(DiceGame g, Guid playerId)
        {
            for (int i = 0; i < g.Seats.Count; i++)
                if (g.Seats[i].Identity == playerId) return i;
            return -1;
        }
    }
}
