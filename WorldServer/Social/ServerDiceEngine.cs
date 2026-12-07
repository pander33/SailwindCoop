using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using SailwindCoop.Sync;

namespace SailwindCoop.WorldServer
{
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
            public uint Epoch = 1;
            public uint Revision;
            public bool StakesPaid;
            public readonly DiceGame Game = new DiceGame();
        }

        private readonly object _diceLock = new object();
        private readonly Dictionary<uint, TableSession> _tables = new Dictionary<uint, TableSession>();
        private readonly EconomyEngine _economy;
        private readonly Random _rng;

        public ServerDiceEngine(EconomyEngine economy, int? seed = null)
        {
            _economy = economy;
            _rng = seed.HasValue ? new Random(seed.Value) : new Random();
        }

        public bool HandleRequest(Guid playerId, uint playerNetId, string playerName, uint bubbleId, DiceRequestMsg req, long nowUtcMs)
        {
            if (req == null) return false;
            lock (_diceLock)
            {
                TableSession table;
                if (!_tables.TryGetValue(req.TableId, out table))
                {
                    if (req.Action != DiceAction.Place && req.Action != DiceAction.Join)
                        return false;

                    table = new TableSession
                    {
                        TableId = req.TableId,
                        BubbleId = bubbleId,
                        BoatIndex = req.BoatIndex,
                        OwnerPlayerId = playerId,
                    };
                    table.Game.Phase = DicePhase.Lobby;
                    _tables[req.TableId] = table;
                }

                DiceGame g = table.Game;
                int actorSeat = FindSeat(g, playerId);
                bool canConfigureInLobby = g.Phase == DicePhase.Lobby && (actorSeat >= 0 || table.OwnerPlayerId == playerId);
                switch (req.Action)
                {
                    case DiceAction.Place:
                        table.Revision++;
                        return true;

                    case DiceAction.Join:
                        if (!g.Join(playerId, playerNetId, string.IsNullOrEmpty(playerName) ? "Player" : playerName))
                            return false;
                        table.Revision++;
                        return true;

                    case DiceAction.SetMode:
                        if (!canConfigureInLobby || !g.SetMode((byte)req.Mask)) return false;
                        table.Revision++;
                        return true;

                    case DiceAction.SetStake:
                        if (!canConfigureInLobby || !g.SetStake(req.Stake, (byte)req.Mask)) return false;
                        table.Revision++;
                        return true;

                    case DiceAction.Ready:
                    {
                        if (actorSeat < 0 || !g.SetReady(actorSeat, req.Flag)) return false;
                        table.Revision++;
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
                            if (_economy != null && !CollectStakes(g, req.TableId, nowUtcMs))
                                return false;
                        }
                        table.StakesPaid = g.Stake > 0;
                        if (!g.Start(() => (byte)_rng.Next(1, 7))) return false;
                        table.Revision++;
                        return true;

                    case DiceAction.Roll:
                    {
                        if (actorSeat < 0 || actorSeat != g.Seat) return false;
                        byte[] rollFaces = { (byte)_rng.Next(1, 7), (byte)_rng.Next(1, 7), (byte)_rng.Next(1, 7) };
                        if (!g.Roll(rollFaces, nowUtcMs)) return false;
                        g.Advance(nowUtcMs + DiceGame.RollDurationMs + 1);
                        if (g.Phase == DicePhase.Completed) SettleWinners(table, nowUtcMs);
                        table.Revision++;
                        return true;
                    }

                    case DiceAction.SetHeldMask:
                        if (actorSeat < 0 || actorSeat != g.Seat) return false;
                        if (!g.SetHeld(req.Mask)) return false;
                        table.Revision++;
                        return true;

                    case DiceAction.Bank:
                        if (actorSeat < 0 || actorSeat != g.Seat) return false;
                        if (!g.Bank()) return false;
                        if (g.Phase == DicePhase.Completed) SettleWinners(table, nowUtcMs);
                        table.Revision++;
                        return true;

                    case DiceAction.LiarBid:
                    {
                        if (actorSeat < 0 || actorSeat != g.Seat) return false;
                        if (!LiarDiceGame.CanRaise(req.Stake, req.Mask, g.Liar.Quantity, g.Liar.Face, g.Liar.TotalDice))
                            return false;
                        if (!g.LiarBid((ushort)req.Stake, req.Mask)) return false;
                        table.Revision++;
                        return true;
                    }

                    case DiceAction.LiarChallenge:
                    {
                        if (actorSeat < 0 || actorSeat != g.Seat) return false;
                        if (!g.LiarChallenge()) return false;
                        if (g.Phase == DicePhase.Completed) SettleWinners(table, nowUtcMs);
                        table.Revision++;
                        return true;
                    }

                    case DiceAction.LiarNext:
                        if (actorSeat < 0 || !g.LiarNext(() => (byte)_rng.Next(1, 7))) return false;
                        table.Revision++;
                        return true;

                    default:
                        return false;
                }
            }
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
                    Mode = g.Mode,
                    Seat = (byte)g.Seat,
                    FirstSeat = (byte)g.FirstSeat,
                    Round = (byte)g.Round,
                    Phase = (byte)g.Phase,
                    ResumePhase = (byte)g.ResumePhase,
                    Faces = (byte[])g.Faces.Clone(),
                    HeldMask = g.HeldMask,
                    RollHeldMask = g.RollHeldMask,
                    Stake = g.Stake,
                    StakeCurrency = g.StakeCurrency,
                    StakesAllowed = true,
                    BoatIndex = table.BoatIndex,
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

        public void HandlePlayerDisconnected(Guid playerId, long nowUtcMs)
        {
            lock (_diceLock)
            {
                foreach (var table in _tables.Values)
                {
                    int idx = FindSeat(table.Game, playerId);
                    if (idx < 0) continue;
                    if (table.Game.Phase == DicePhase.Lobby)
                    {
                        table.Game.Leave(idx);
                    }
                    else if (DiceGame.InProgress(table.Game.Phase))
                    {
                        table.Game.Seats[idx].Connected = false;
                        table.Game.Cancel();
                        if (table.StakesPaid && _economy != null)
                            RefundStakes(table, nowUtcMs);
                    }
                    table.Revision++;
                }
            }
        }

        private bool CollectStakes(DiceGame g, uint tableId, long nowUtcMs)
        {
            var debited = new List<Guid>();
            for (int i = 0; i < g.Seats.Count; i++)
            {
                OperationReceiptMsg rec = _economy.ApplyBalanceAdjustment(
                    g.Seats[i].Identity,
                    Guid.NewGuid(),
                    g.StakeCurrency,
                    -g.Stake,
                    nowUtcMs);
                if (rec.Status == (byte)OperationReceiptStatus.Rejected)
                {
                    for (int r = 0; r < debited.Count; r++)
                        _economy.ApplyBalanceAdjustment(debited[r], Guid.NewGuid(), g.StakeCurrency, g.Stake, nowUtcMs);
                    return false;
                }
                debited.Add(g.Seats[i].Identity);
            }
            return true;
        }

        private void RefundStakes(TableSession table, long nowUtcMs)
        {
            if (!table.StakesPaid || table.Game.Stake == 0) return;
            table.StakesPaid = false;
            for (int i = 0; i < table.Game.Seats.Count; i++)
            {
                _economy.ApplyBalanceAdjustment(
                    table.Game.Seats[i].Identity,
                    Guid.NewGuid(),
                    table.Game.StakeCurrency,
                    table.Game.Stake,
                    nowUtcMs);
            }
        }

        private void SettleWinners(TableSession table, long nowUtcMs)
        {
            if (!table.StakesPaid || table.Game.Stake == 0 || _economy == null) return;
            table.StakesPaid = false;
            DiceGame g = table.Game;
            long potLong = (long)g.Stake * g.Seats.Count;
            int pot = potLong > int.MaxValue ? int.MaxValue : (int)potLong;
            int[] winners = g.Winners();
            if (winners.Length == 0) return;
            int share = pot / winners.Length;
            int remainder = pot - share * winners.Length;
            for (int i = 0; i < winners.Length; i++)
            {
                int seat = winners[i];
                _economy.ApplyBalanceAdjustment(
                    g.Seats[seat].Identity,
                    Guid.NewGuid(),
                    g.StakeCurrency,
                    share + (i == 0 ? remainder : 0),
                    nowUtcMs);
            }
        }

        private static int FindSeat(DiceGame g, Guid playerId)
        {
            for (int i = 0; i < g.Seats.Count; i++)
                if (g.Seats[i].Identity == playerId) return i;
            return -1;
        }
    }
}
