using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class ServerModCompatCoordinator
    {
        internal bool CargoPriceGridActive { get; set; }
        internal bool CargoCreditActive { get; set; }
        internal byte[] EconomyAuthorityPayload(bool authority, ModFeatures features)
        {
            const ModFeatures required = ModFeatures.SharedMarkets | ModFeatures.EconomyOverhaul;
            if (!authority || (features & required) != required || CargoPriceGridActive ||
                !_hasMarket || _marketVanillaStock || !_marketHasFx)
                return new[] { (byte)(authority ? 1 : 0) };
            return DedicatedFxGrant.Encode(_marketRevision, _marketFxDay, _marketFxCargo, _marketFxShops);
        }

        private EoMarketContinuation _marketContinuation;
        internal PairedMarketWal PairedMarketJournal { private get; set; }
        private bool _pairedMarketJournalFailed;
        internal bool HasNativeMarketContinuation => _marketContinuation != null && !CargoPriceGridActive;
        internal bool SupportsVanillaWarehouseStockFence => !CargoPriceGridActive && !RequiresEconomyOverhaulAdapter(_config) &&
            (!_hasMarket || _marketVanillaStock) && !HasNativeMarketContinuation && !HasPairedFleet;
        internal bool CanLeadNativeMarkets(WorldClientSession session) =>
            session != null && !CargoPriceGridActive &&
            (session.ModFeatures & ModFeatures.EoMarketContinuation124) != 0 &&
            !_eoFleetInvalid && (!HasPairedFleet || (session.ModFeatures & EoTraderFleetMsg.Feature) == EoTraderFleetMsg.Feature) &&
            SettingsMatch(session.EoMarketSettings);

        private bool SettingsMatch(string settings) => EoMarketContinuation.ValidSettings(settings) &&
            (_marketContinuation == null || _marketContinuation.SettingsSha256 == settings);

        private const uint MarketRevisionFooter = 0x31564D45; // EMV1

        private bool HandleEconomicEvents(EconomicEventsStateMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if (CargoPriceGridActive || !IsEconomyAuthoritySender(sender) || (sender.ModFeatures & ModFeatures.EconomicEvents) == 0 || msg.Entries == null)
                return false;
            if (msg.Entries.Length > 512) return false;

            if (msg.Full)
            {
                if (_economicEventsRevision > 0 && msg.Revision <= _economicEventsRevision) return false;
                _economicEvents.Clear();
            }
            else
            {
                if (msg.BaseRevision != _economicEventsRevision || msg.Revision <= _economicEventsRevision) return false;
            }

            for (int i = 0; i < msg.Entries.Length; i++)
            {
                EconomicEventEntry e = msg.Entries[i];
                if (e.Event < 0) _economicEvents.Remove(e.Port);
                else if (_economicEvents.Count < 512 || _economicEvents.ContainsKey(e.Port))
                    _economicEvents[e.Port] = e;
            }
            _economicEventsRevision = Math.Max(msg.Revision, _economicEventsRevision + 1u);
            _compatEconomyRevision++;
            SaveEconomicEvents();
            Broadcast(transport, peers, sender.NetId, ModFeatures.EconomicEvents, msg);
            return true;
        }


        private bool HandleFinancedCargo(FinancedCargoMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if (CargoPriceGridActive || !IsEconomyAuthoritySender(sender) || (sender.ModFeatures & ModFeatures.EconomyOverhaul) == 0 ||
                msg.InstanceIds == null || msg.InstanceIds.Length > MaxEntriesPerMap)
                return false;

            if (_config.OwnerBoundFinancedCargo)
                return ApplyLoanChange(msg, sender, transport, peers);
            if (msg.Revision != 0) return false;
            _hasFinancedCargo = true;
            _financedEnabled = msg.Enabled;
            _financedInstanceIds = (int[])msg.InstanceIds.Clone();
            SaveFinancedCargo();
            Broadcast(transport, peers, sender.NetId, ModFeatures.EconomyOverhaul, msg);
            return true;
        }

        private bool HandleOfficeState(OfficeStateMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if (CargoPriceGridActive || !IsEconomyAuthoritySender(sender) || (sender.ModFeatures & ModFeatures.EconomyOverhaul) == 0 ||
                msg.Data == null || msg.Data.Length > OfficeStateMsg.MaxBytes)
                return false;

            _officeData = (byte[])msg.Data.Clone();
            SaveOfficeState();
            Broadcast(transport, peers, sender.NetId, ModFeatures.EconomyOverhaul, msg);
            return true;
        }

        private bool HandleEconomyState(EconomyStateMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if (CargoPriceGridActive) return false;
            ModFeatures feature = msg.VanillaStock ? ModFeatures.None : ModFeatures.SharedMarkets;
            if (!sender.IsBubbleLeader || (feature != ModFeatures.None && (sender.ModFeatures & feature) == 0))
                return false;

            bool transition = _hasMarket && _marketVanillaStock != msg.VanillaStock;
            if (msg.VanillaStock)
            {
                if (msg.HasDemand || RequiresEconomyOverhaulAdapter(_config)) return false;
                if (!IsEconomyAuthoritySender(sender)) return false;
                if (_hasMarket && !_marketVanillaStock)
                {
                    bool anyEoPeer = false;
                    if (peers != null)
                    {
                        for (int i = 0; i < peers.Count; i++)
                            if (peers[i] != null && peers[i].IsPlaying && (peers[i].ModFeatures & ModFeatures.SharedMarkets) != 0)
                            {
                                anyEoPeer = true;
                                break;
                            }
                    }
                    if (anyEoPeer) return false;
                }
            }
            else if (!IsEconomyAuthoritySender(sender))
            {
                return false;
            }

            if (!ValidateEconomyStateMsg(msg)) return false;
            var continuation = msg.NativeContinuation;
            double fleetClock = 0;
            // Do not advance demand/FX without the same observation's routes (or vice versa).
            if (_eoFleetInvalid || (msg.NativeFleet != null
                ? continuation == null || !TryPreparePairedFleet(msg.NativeFleet, continuation, sender, out fleetClock)
                : HasPairedFleet || !msg.VanillaStock && SupportsEoFleet(sender))) return false;
            if (continuation != null &&
                ((sender.ModFeatures & ModFeatures.EoMarketContinuation124) == 0 || !continuation.IsValid(msg) ||
                 !SettingsMatch(sender.EoMarketSettings) || continuation.SettingsSha256 != sender.EoMarketSettings ||
                 !IsValidPositiveRates(msg.Basis) || !IsValidPositiveRates(msg.Smooth) ||
                 msg.FxDay > Math.Max(_db.GameDay, 0))) return false;
            if (_marketContinuation != null && continuation == null) return false;
            if (continuation != null)
            {
                // A timer without the canonical stock would start from local defaults on handoff.
                // Validate the post-merge view. A provider switch clears the old
                // markets and cannot inherit stock just because a port ID matches.
                if (msg.Ports == null) return false;
                var incoming = new HashSet<short>();
                int count = transition ? 0 : _marketPorts.Count;
                foreach (var port in msg.Ports)
                {
                    if (port.Port < 0 || !incoming.Add(port.Port) || port.Supply == null || port.Supply.Length == 0)
                        return false;
                    if (transition || !_marketPorts.TryGetValue(port.Port, out var saved)) count++;
                    else if (_marketContinuation != null && saved.Supply?.Length != port.Supply.Length) return false;
                }
                if (count > EconomyStateMsg.MaxPorts) return false;
                foreach (var clock in continuation.Clocks)
                    if (!incoming.Contains(clock.Port) && (transition ||
                        !_marketPorts.TryGetValue(clock.Port, out var saved) || saved.Supply == null || saved.Supply.Length == 0))
                        return false;
            }
            if (msg.HasFx && !IsValidPositiveRates(msg.Rates)) return false;
            if (msg.MarketRevision != _marketRevision || _marketRevision == ulong.MaxValue ||
                (!transition && !msg.VanillaStock && _marketHasFx && msg.HasFx && msg.FxDay < _marketFxDay))
            {
                if (_eoFleet != null && msg.NativeFleet != null)
                    RebaseEoFleetWriter(transport, sender);
                else
                    transport?.SendToPeer(sender.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered,
                        BuildMarketSnapshotMsg(0u, (sender.ModFeatures & ModFeatures.EoMarketContinuation124) != 0));
                return false;
            }

            bool paired = msg.NativeFleet != null;
            if (paired)
            {
                // Stage a complete pair. Nothing visible changes until its WAL
                // frame has been flushed; a retry/restart must not split an arrival.
                if (PairedMarketJournal == null || _pairedMarketJournalFailed) return false;
                var ports = transition ? new Dictionary<short, MarketPort>() :
                    new Dictionary<short, MarketPort>(_marketPorts);
                foreach (var port in msg.Ports) ports[port.Port] = port;
                var absolute = new EconomyStateMsg
                {
                    HasFx = true, FxDay = msg.FxDay, Rates = msg.Rates, Basis = msg.Basis,
                    Smooth = msg.Smooth, Closes = msg.Closes, HasDemand = true, Events = msg.Events,
                    Ports = ports.Values.OrderBy(port => port.Port).ToArray(),
                };
                bool resetPressure = transition || (_marketHasFx && msg.FxDay > _marketFxDay);
                var pressure = resetPressure ? new double[4] : null;
                using var buffer = new MemoryStream();
                using var writer = new BinaryWriter(buffer);
                writer.Write(SidecarMagic);
                WriteMarketRecord(writer, absolute, _marketRevision + 1, continuation, msg.NativeFleet.Data,
                    pressure ?? _marketFxCargo, pressure ?? _marketFxShops);
                writer.Flush();
                try { PairedMarketJournal.Commit(buffer.ToArray()); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    // Append may have failed after writing data. Do not retry
                    // from this in-memory basis: operator restart must replay WAL.
                    _pairedMarketJournalFailed = true;
                    throw;
                }
            }

            if (transition)
            {
                // An explicitly permitted change of market provider must not mix an
                // old provider's offers, FX data or event prices into the new view.
                _marketPorts.Clear();
                ClearMissionOffices();
                InvalidateQuotes(_marketRevision + 1);
                _marketHasFx = _marketHasDemand = false;
                _marketContinuation = null;
                _marketFxDay = 0;
                _marketEvents = Array.Empty<MarketEvent>();
                _marketRates = _marketBasis = _marketSmooth = _marketCloses = Array.Empty<double>();
                Array.Clear(_marketFxCargo, 0, _marketFxCargo.Length);
                Array.Clear(_marketFxShops, 0, _marketFxShops.Length);
            }

            _hasMarket = true;
            _marketVanillaStock = msg.VanillaStock;

            if (msg.HasFx)
            {
                if (_marketHasFx && msg.FxDay > _marketFxDay && !_marketVanillaStock)
                {
                    // The native leader has settled this day. Old pressure totals
                    // are not a replay log and cannot be credited to a later day.
                    Array.Clear(_marketFxCargo, 0, _marketFxCargo.Length);
                    Array.Clear(_marketFxShops, 0, _marketFxShops.Length);
                }
                // Converted EO quotes also depend on the market's local currency,
                // not only the requested currency. Reject late pre-rollover samples.
                if (continuation != null && (!_marketHasFx || msg.FxDay != _marketFxDay ||
                    !_marketSmooth.SequenceEqual(msg.Smooth) || !_marketRates.SequenceEqual(msg.Rates)))
                    InvalidateQuotes(_marketRevision + 1);
                _marketHasFx = true;
                _marketFxDay = msg.FxDay;
                UpdateMarketRates((double[])msg.Rates.Clone());
                _marketBasis = (double[])(msg.Basis ?? Array.Empty<double>()).Clone();
                _marketSmooth = (double[])(msg.Smooth ?? Array.Empty<double>()).Clone();
                _marketCloses = (double[])(msg.Closes ?? Array.Empty<double>()).Clone();
            }

            if (msg.HasDemand)
            {
                _marketHasDemand = true;
                _marketEvents = (MarketEvent[])(msg.Events ?? Array.Empty<MarketEvent>()).Clone();
            }

            if (msg.Ports != null)
            {
                for (int i = 0; i < msg.Ports.Length; i++)
                {
                    MarketPort p = msg.Ports[i];
                    if (_marketPorts.Count >= EconomyStateMsg.MaxPorts && !_marketPorts.ContainsKey(p.Port))
                        continue;
                    _quotes[p.Port] = new PortQuotes { MinimumRevision = _marketRevision + 1 };
                    _marketPorts[p.Port] = new MarketPort
                    {
                        Port = p.Port,
                        Bonus = p.Bonus,
                        Supply = (float[])(p.Supply ?? Array.Empty<float>()).Clone(),
                    };
                }
            }

            RecordMissionOffices(msg);
            _marketContinuation = continuation;
            msg.MarketRevision = ++_marketRevision;
            _compatEconomyRevision++;
            if (paired)
            {
                CommitPairedFleet(msg.NativeFleet, fleetClock);
                msg.NativeFleet = null; // A grant belongs to the writer, never broadcast its token.
            }
            if (!paired) SaveMarket();
            if (paired) BroadcastPairedFleet(sender.NetId, transport, peers);
            if (continuation == null)
                Broadcast(transport, peers, 0u, feature, msg);
            else if (transport != null && peers != null)
            {
                var legacy = new EconomyStateMsg
                {
                    AckSeq = msg.AckSeq, MarketRevision = msg.MarketRevision, VanillaStock = msg.VanillaStock,
                    HasFx = msg.HasFx, FxDay = msg.FxDay, Rates = msg.Rates, Basis = msg.Basis,
                    Smooth = msg.Smooth, Closes = msg.Closes, HasDemand = msg.HasDemand,
                    Events = msg.Events, Ports = msg.Ports,
                };
                foreach (var target in peers)
                {
                    if (target == null || !target.IsPlaying || target.SessionId == 0 ||
                        (target.ModFeatures & ModFeatures.SharedMarkets) == 0) continue;
                    transport.SendToPeer(target.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered,
                        (target.ModFeatures & ModFeatures.EoMarketContinuation124) != 0 ? msg : legacy);
                }
            }
            return true;
        }

        private bool HandleEconomyDelta(EconomyDeltaMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            bool isVanilla = _hasMarket ? _marketVanillaStock : (sender.ModFeatures & ModFeatures.SharedMarkets) == 0;
            if (!isVanilla && (_marketContinuation != null ||
                (sender.ModFeatures & ModFeatures.EoMarketContinuation124) != 0) &&
                msg.Changes != null && msg.Changes.Length <= EconomyStateMsg.MaxPorts * 4)
            {
                foreach (var change in msg.Changes)
                {
                    if (_marketPorts.TryGetValue(change.Port, out var port) && port.Supply != null &&
                        change.Good >= 0 && change.Good < port.Supply.Length) continue;
                    // Do not partially mutate stock/FX then acknowledge the whole
                    // sequence. The compatibility dispatcher still sends the
                    // corrective baseline to clear the actor's optimistic overlay.
                    transport?.SendToPeer(sender.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered,
                        new GameplayNoticeMsg { Kind = GameplayNoticeKind.ActionUnavailable, ActorNetId = sender.NetId,
                            Detail = "Market adjustment not recorded. Wait for the port's shared stock to load." });
                    return false;
                }
            }
            if (!isVanilla && (sender.ModFeatures & ModFeatures.SharedMarkets) == 0) return false;
            if (_eoFleetInvalid) return false;
            if (isVanilla && (!_hasMarket || RequiresEconomyOverhaulAdapter(_config))) return false;
            if (isVanilla && ((msg.Cargo != null && msg.Cargo.Length > 0) || (msg.Shops != null && msg.Shops.Length > 0)))
                return false;
            if (msg.Changes == null || msg.Changes.Length > EconomyStateMsg.MaxPorts * 4) return false;
            if (!AreDoublesFinite(msg.Cargo) || !AreDoublesFinite(msg.Shops) || !AreDoublesFinite(msg.Rates))
                return false;
            if ((msg.Cargo != null && msg.Cargo.Length > 4) || (msg.Shops != null && msg.Shops.Length > 4))
                return false;
            for (int i = 0; i < msg.Changes.Length; i++)
                if (!IsFinite(msg.Changes[i].Delta)) return false;

            // Validate post-addition FX rates before mutating state so Usable(rates) never breaks.
            double[] candidateRates = null;
            bool applyRates = _marketHasFx && msg.Rates != null && msg.Rates.Length > 0;
            if (applyRates)
            {
                if (_marketRates.Length != msg.Rates.Length) return false;
                candidateRates = new double[_marketRates.Length];
                for (int i = 0; i < _marketRates.Length; i++)
                {
                    double nextRate = _marketRates[i] + msg.Rates[i];
                    if (!IsFinite(nextRate) || nextRate <= 0.0001) return false;
                    candidateRates[i] = nextRate;
                }
            }

            // Validate cumulative supply sums atomically before committing.
            var stagedSupply = new Dictionary<short, float[]>();
            var touched = new HashSet<short>();
            for (int i = 0; i < msg.Changes.Length; i++)
            {
                MarketChange ch = msg.Changes[i];
                if (ch.Good < 0 || ch.Good >= EconomyStateMsg.MaxGoods) continue;
                if (!stagedSupply.TryGetValue(ch.Port, out float[] supply))
                {
                    if (!_marketPorts.TryGetValue(ch.Port, out MarketPort existingPort) || existingPort.Supply == null)
                        continue;
                    supply = (float[])existingPort.Supply.Clone();
                    stagedSupply[ch.Port] = supply;
                }
                if (ch.Good < supply.Length)
                {
                    float nextSupply = supply[ch.Good] + ch.Delta;
                    if (!IsFinite(nextSupply)) return false;
                    supply[ch.Good] = nextSupply;
                    touched.Add(ch.Port);
                }
            }

            if (msg.Cargo != null)
            {
                for (int i = 0; i < msg.Cargo.Length && i < 4; i++)
                {
                    double v = _marketFxCargo[i] + msg.Cargo[i];
                    if (!IsFinite(v)) return false;
                }
            }
            if (msg.Shops != null)
            {
                for (int i = 0; i < msg.Shops.Length && i < 4; i++)
                {
                    double v = _marketFxShops[i] + msg.Shops[i];
                    if (!IsFinite(v)) return false;
                }
            }

            var offices = isVanilla && _marketRevision != ulong.MaxValue ? TakeFromMissionOffices(msg.Takes) : null;
            bool marketChanged = touched.Count > 0 || candidateRates != null || offices != null;
            if (marketChanged && _marketRevision == ulong.MaxValue) return false;
            foreach (short p in touched)
            {
                MarketPort port = _marketPorts[p];
                _quotes[p] = new PortQuotes { MinimumRevision = _marketRevision + 1 };
                port.Supply = stagedSupply[p];
                _marketPorts[p] = port;
            }
            if (candidateRates != null)
                UpdateMarketRates(candidateRates);
            if (msg.Cargo != null)
                for (int i = 0; i < msg.Cargo.Length && i < 4; i++)
                    _marketFxCargo[i] += msg.Cargo[i];
            if (msg.Shops != null)
                for (int i = 0; i < msg.Shops.Length && i < 4; i++)
                    _marketFxShops[i] += msg.Shops[i];

            if (marketChanged) _marketRevision++;
            if (marketChanged ||
                (msg.Cargo != null && msg.Cargo.Length > 0) ||
                (msg.Shops != null && msg.Shops.Length > 0))
            {
                _hasMarket = true;
                _compatEconomyRevision++;
                SaveMarket();
            }

            var updatedPorts = new List<MarketPort>(touched.Count);
            foreach (short p in touched)
                if (_marketPorts.TryGetValue(p, out MarketPort port))
                    updatedPorts.Add(CloneMarketPort(port));
            if (transport != null && sender.SessionId != 0u)
            {
                var ack = new EconomyStateMsg
                {
                    AckSeq = msg.Seq,
                    MarketRevision = _marketRevision,
                    VanillaStock = isVanilla,
                    HasFx = _marketHasFx && candidateRates != null,
                    FxDay = _marketFxDay,
                    Rates = _marketHasFx ? (double[])_marketRates.Clone() : Array.Empty<double>(),
                    Basis = _marketHasFx ? (double[])_marketBasis.Clone() : Array.Empty<double>(),
                    Smooth = _marketHasFx ? (double[])_marketSmooth.Clone() : Array.Empty<double>(),
                    Closes = _marketHasFx ? (double[])_marketCloses.Clone() : Array.Empty<double>(),
                    Ports = updatedPorts.ToArray(),
                    Offices = offices,
                };
                transport.SendToPeer(sender.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, ack);
            }

            if (updatedPorts.Count > 0 || candidateRates != null || offices != null)
            {
                var relay = new EconomyStateMsg
                {
                    AckSeq = 0u,
                    MarketRevision = _marketRevision,
                    VanillaStock = isVanilla,
                    HasFx = _marketHasFx && candidateRates != null,
                    FxDay = _marketFxDay,
                    Rates = _marketHasFx ? (double[])_marketRates.Clone() : Array.Empty<double>(),
                    Basis = _marketHasFx ? (double[])_marketBasis.Clone() : Array.Empty<double>(),
                    Smooth = _marketHasFx ? (double[])_marketSmooth.Clone() : Array.Empty<double>(),
                    Closes = _marketHasFx ? (double[])_marketCloses.Clone() : Array.Empty<double>(),
                    Ports = updatedPorts.ToArray(),
                    Offices = offices,
                };
                Broadcast(transport, peers, sender.NetId, isVanilla ? ModFeatures.None : ModFeatures.SharedMarkets, relay);
            }

            if (!isVanilla &&
                ((msg.Cargo != null && msg.Cargo.Length > 0) ||
                 (msg.Shops != null && msg.Shops.Length > 0)))
            {
                ForwardFxPressureToEconomyAuthority(transport, peers, sender, msg.Cargo, msg.Shops);
            }
            return true;
        }


        private bool HandlePostalBoard(PostalBoardMsg msg, ModCompatSenderContext sender, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> peers)
        {
            if (!sender.IsBubbleLeader || (sender.ModFeatures & ModFeatures.PostalExpansion) == 0 ||
                msg.Address == null || msg.Offers?.Missions == null || msg.Total < 0)
                return false;

            long key = ((long)sender.BubbleId << 32) | msg.Address.Request;
            if (_postalTargets.TryGetValue(key, out Queue<PendingRequester> q) && q.Count > 0)
            {
                PendingRequester req = q.Dequeue();
                if (q.Count == 0) _postalTargets.Remove(key);
                ModCompatSenderContext targetPeer = FindPeerInBubble(peers, sender.BubbleId, req.NetId, ModFeatures.PostalExpansion);
                if (targetPeer != null)
                    transport?.SendToPeer(targetPeer.SessionId, PeerExt.ChannelFor(msg.Type), DeliveryMethod.ReliableOrdered, msg);
            }
            return true;
        }


        private void ForwardFxPressureToEconomyAuthority(
            IWorldServerTransport transport,
            IReadOnlyList<ModCompatSenderContext> peers,
            ModCompatSenderContext sender,
            double[] cargo,
            double[] shops)
        {
            if (transport == null || peers == null || sender == null ||
                _primaryEconomyNetId == 0u || _primaryEconomyNetId == sender.NetId)
                return;

            ModCompatSenderContext ecoLeader = null;
            for (int i = 0; i < peers.Count; i++)
            {
                ModCompatSenderContext p = peers[i];
                if (p != null && p.IsPlaying && p.NetId == _primaryEconomyNetId &&
                    p.SessionId != 0u && p.BubbleId != 0u && p.BubbleEpoch != 0u &&
                    (p.ModFeatures & ModFeatures.SharedMarkets) != 0)
                {
                    ecoLeader = p;
                    break;
                }
            }
            if (ecoLeader == null) return;

            var fwd = new EconomyDeltaMsg
            {
                Seq = 0u,
                Changes = Array.Empty<MarketChange>(),
                Cargo = cargo != null && cargo.Length > 0 ? (double[])cargo.Clone() : Array.Empty<double>(),
                Shops = shops != null && shops.Length > 0 ? (double[])shops.Clone() : Array.Empty<double>(),
                Rates = Array.Empty<double>(),
            };
            var writer = new NetDataWriter();
            fwd.Serialize(writer);
            transport.SendRawEnvelope(
                ecoLeader.SessionId,
                PeerExt.MarketChannel,
                DeliveryMethod.ReliableOrdered,
                ecoLeader.BubbleId,
                ecoLeader.BubbleEpoch,
                sender.NetId,
                MsgType.EconomyDelta,
                new ArraySegment<byte>(writer.Data, 0, writer.Length));
        }


        private void SaveFinancedCargo() => WriteSidecar(SidecarFinancedCargo, w =>
        {
            w.Write(_hasFinancedCargo);
            w.Write(_financedEnabled);
            w.Write(_financedInstanceIds.Length);
            for (int i = 0; i < _financedInstanceIds.Length; i++)
                w.Write(_financedInstanceIds[i]);
        });

        private void LoadFinancedCargo() => ReadSidecar(SidecarFinancedCargo, r =>
        {
            _hasFinancedCargo = r.ReadBoolean();
            _financedEnabled = r.ReadBoolean();
            int count = ReadBoundedCount(r, MaxEntriesPerMap);
            _financedInstanceIds = new int[count];
            for (int i = 0; i < count; i++)
                _financedInstanceIds[i] = r.ReadInt32();
        });

        internal byte[] CaptureOfficeWagesBasis()
        {
            if (CargoPriceGridActive || _officeData == null || _officeData.Length == 0) return null;
            using var sha = SHA256.Create();
            return sha.ComputeHash(_officeData);
        }

        internal bool CanCommitOfficeWages(byte[] basis, byte[] result, OfficeWagesRequest debt)
        {
            if (CargoPriceGridActive || basis == null || _officeData == null) return false;
            using var sha = SHA256.Create();
            return sha.ComputeHash(_officeData).SequenceEqual(basis) &&
                OfficeWagesSnapshot.IsPayment(_officeData, result, debt, _marketHasFx ? _marketSmooth : null);
        }

        internal void CommitOfficeWages(byte[] result, IWorldServerTransport transport,
            IReadOnlyList<ModCompatSenderContext> peers, uint authority)
        {
            _officeData = (byte[])result.Clone();
            Broadcast(transport, peers, authority, ModFeatures.EconomyOverhaul, new OfficeStateMsg { Data = _officeData });
        }

        private void SaveOfficeState() => _db.Sidecars[SidecarOfficeState] = EncodeOfficeSidecar(_officeData);

        internal static byte[] EncodeOfficeSidecar(byte[] data)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(SidecarMagic);
            writer.Write(data.Length);
            writer.Write(data);
            writer.Flush();
            return stream.ToArray();
        }

        private void LoadOfficeState() => ReadSidecar(SidecarOfficeState, r =>
        {
            int len = ReadBoundedCount(r, OfficeStateMsg.MaxBytes);
            // Keep the legacy header/body format. An exact zero-length body is
            // an explicit clear; missing or corrupt sidecars leave _officeData null.
            if (r.BaseStream.Length - r.BaseStream.Position != len) return;
            _officeData = r.ReadBytes(len);
        });

        private void SaveMarket() => WriteSidecar(SidecarMarket, w =>
            WriteMarketRecord(w, BuildMarketSnapshotMsg(0u), _marketRevision, _marketContinuation, _eoFleet,
                _marketFxCargo, _marketFxShops));

        private static void WriteMarketRecord(BinaryWriter w, EconomyStateMsg msg, ulong revision,
            EoMarketContinuation native, byte[] fleet, double[] cargo, double[] shops)
        {
            var writer = new NetDataWriter();
            msg.WriteState(writer);
            if (writer.Length > 2 * 1024 * 1024) throw new InvalidDataException("Market sidecar body exceeds its read bound.");
            w.Write(writer.Length);
            w.Write(writer.Data, 0, writer.Length);
            for (int i = 0; i < 4; i++) w.Write(cargo[i]);
            for (int i = 0; i < 4; i++) w.Write(shops[i]);
            // Append to the existing disk format, leaving the packet body unchanged.
            w.Write(MarketRevisionFooter);
            w.Write(revision);
            if (native != null)
            {
                var continuation = new NetDataWriter();
                native.Write(continuation);
                if (fleet != null)
                {
                    w.Write(EconomyStateMsg.PairedFleetMarker);
                    w.Write(fleet.Length);
                    w.Write(fleet);
                }
                else w.Write(EoMarketContinuation.Marker);
                w.Write(continuation.Length);
                w.Write(continuation.Data, 0, continuation.Length);
            }
        }

        internal static bool VerifyPairedMarketRecord(byte[] snapshot, int day)
        {
            using var r = new BinaryReader(new MemoryStream(snapshot, writable: false));
            if (r.ReadUInt32() != SidecarMagic) return false;
            int len = ReadBoundedCount(r, 2 * 1024 * 1024);
            var state = new NetDataReader(r.ReadBytes(len));
            var msg = new EconomyStateMsg();
            msg.ReadState(state);
            if (state.AvailableBytes != 0 || !ValidateEconomyStateMsg(msg) || !msg.HasFx || msg.FxDay > day ||
                msg.VanillaStock || !IsValidPositiveRates(msg.Rates) || !IsValidPositiveRates(msg.Smooth) ||
                !IsValidPositiveRates(msg.Basis)) return false;
            for (int i = 0; i < 8; i++) if (!IsFinite(r.ReadDouble())) return false;
            if (r.ReadUInt32() != MarketRevisionFooter || r.ReadUInt64() == 0 ||
                r.ReadByte() != EconomyStateMsg.PairedFleetMarker) return false;
            int size = ReadBoundedCount(r, EoTraderFleetMsg.MaxPayload);
            var fleet = r.ReadBytes(size);
            int length = ReadBoundedCount(r, 64 * 1024);
            if (r.BaseStream.Length - r.BaseStream.Position != length) return false;
            var native = EoMarketContinuation.Read(new NetDataReader(r.ReadBytes(length)));
            var visible = new HashSet<short>();
            foreach (var port in msg.Ports)
                if (port.Port < 0 || port.Supply == null || port.Supply.Length == 0 || !visible.Add(port.Port)) return false;
            return native.IsValid(msg) && EoMarketContinuation.ValidSettings(native.SettingsSha256) &&
                native.Clocks.All(c => visible.Contains(c.Port)) && EoTraderFleetState.Decode(fleet).Covers(native);
        }

        private void LoadMarket()
        {
            // ReadSidecar deliberately swallows corrupt payloads. Stage the complete record
            // before enabling either domain, including the original trailer-less layouts.
            _eoFleetInvalid = _db.Sidecars.ContainsKey(SidecarMarket);
            ReadSidecar(SidecarMarket, r =>
            {
                int len = ReadBoundedCount(r, 2 * 1024 * 1024);
                byte[] bytes = r.ReadBytes(len);
                if (bytes.Length != len) return;
                var state = new NetDataReader(bytes);
                var msg = new EconomyStateMsg();
                msg.ReadState(state);
                if (state.AvailableBytes != 0 || !ValidateEconomyStateMsg(msg)) return;
                var cargo = new double[4];
                var shops = new double[4];
                ulong revision = 0;
                EoMarketContinuation native = null;
                byte[] fleet = null;
                double clock = 0;
                if (r.BaseStream.Position < r.BaseStream.Length)
                {
                    for (int i = 0; i < 4; i++) cargo[i] = r.ReadDouble();
                    for (int i = 0; i < 4; i++) shops[i] = r.ReadDouble();
                    for (int i = 0; i < 4; i++) if (!IsFinite(cargo[i]) || !IsFinite(shops[i])) return;
                    if (r.BaseStream.Position < r.BaseStream.Length)
                    {
                        if (r.ReadUInt32() != MarketRevisionFooter) return;
                        revision = r.ReadUInt64();
                    }
                }
                if (r.BaseStream.Position < r.BaseStream.Length)
                {
                    byte marker = r.ReadByte();
                    if (marker == EconomyStateMsg.PairedFleetMarker)
                    {
                        int size = ReadBoundedCount(r, EoTraderFleetMsg.MaxPayload);
                        fleet = r.ReadBytes(size);
                        if (fleet.Length != size) return;
                    }
                    else if (marker != EoMarketContinuation.Marker) return;
                    int length = ReadBoundedCount(r, 64 * 1024);
                    if (r.BaseStream.Length - r.BaseStream.Position != length) return;
                    native = EoMarketContinuation.Read(new NetDataReader(r.ReadBytes(length)));
                    if (!native.IsValid(msg)) return;
                    if (fleet != null)
                    {
                        var routes = EoTraderFleetState.Decode(fleet);
                        if (!routes.Covers(native)) return;
                        clock = routes.TrafficTime;
                    }
                }
                if (r.BaseStream.Position != r.BaseStream.Length) return;
                _hasMarket = true;
                _marketVanillaStock = msg.VanillaStock;
                _marketHasFx = msg.HasFx;
                _marketFxDay = msg.FxDay;
                _marketRates = msg.Rates ?? Array.Empty<double>();
                _marketBasis = msg.Basis ?? Array.Empty<double>();
                _marketSmooth = msg.Smooth ?? Array.Empty<double>();
                _marketCloses = msg.Closes ?? Array.Empty<double>();
                _marketHasDemand = msg.HasDemand;
                _marketEvents = msg.Events ?? Array.Empty<MarketEvent>();
                _marketRevision = revision;
                _marketPorts.Clear();
                if (msg.Ports != null)
                {
                    for (int i = 0; i < msg.Ports.Length; i++)
                        _marketPorts[msg.Ports[i].Port] = CloneMarketPort(msg.Ports[i]);
                }
                Array.Copy(cargo, _marketFxCargo, 4);
                Array.Copy(shops, _marketFxShops, 4);
                _marketContinuation = native;
                _eoFleet = fleet;
                _eoFleetClock = clock;
                _fleetViewerSequence = fleet == null ? 0UL : 1UL;
                _eoFleetInvalid = false;
                InvalidateQuotes(_marketRevision);
                _compatEconomyRevision++;
            });
        }

        private void SaveEconomicEvents() => WriteSidecar(SidecarEconomicEvents, w =>
        {
            w.Write(_economicEventsRevision);
            w.Write(_economicEvents.Count);
            foreach (var e in _economicEvents.Values)
            {
                w.Write(e.Port);
                w.Write(e.Event);
                w.Write(e.StartDay);
                w.Write(e.EndDay);
            }
        });

        private void LoadEconomicEvents() => ReadSidecar(SidecarEconomicEvents, r =>
        {
            _economicEventsRevision = r.ReadUInt32();
            int count = ReadBoundedCount(r, 512);
            for (int i = 0; i < count; i++)
            {
                var e = new EconomicEventEntry
                {
                    Port = r.ReadInt32(),
                    Event = r.ReadInt32(),
                    StartDay = r.ReadInt32(),
                    EndDay = r.ReadInt32(),
                };
                _economicEvents[e.Port] = e;
            }
            _compatEconomyRevision++;
        });

        internal ulong CompatEconomyRevision => _compatEconomyRevision;

        internal void PopulateEconomySnapshot(
            out EconomySourceFlags flags,
            out int fxDay,
            out double[] rates,
            out double[] closes,
            out List<PortMarketWorldSnapshot> livePorts,
            out DemandEventWorldSnapshot[] demandEvents,
            out RegionalEventWorldSnapshot[] regionalEvents)
        {
            flags = EconomySourceFlags.None;
            fxDay = 0;
            rates = Array.Empty<double>();
            closes = Array.Empty<double>();
            livePorts = new List<PortMarketWorldSnapshot>(_marketPorts.Count);
            demandEvents = Array.Empty<DemandEventWorldSnapshot>();
            regionalEvents = Array.Empty<RegionalEventWorldSnapshot>();

            if (_hasMarket)
            {
                flags |= _marketVanillaStock ? EconomySourceFlags.VanillaTradeBook : EconomySourceFlags.EconomyOverhaul;
                if (_marketHasFx)
                {
                    fxDay = _marketFxDay;
                    rates = _marketRates != null ? (double[])_marketRates.Clone() : Array.Empty<double>();
                    closes = _marketCloses != null ? (double[])_marketCloses.Clone() : Array.Empty<double>();
                }
                foreach (var kv in _marketPorts)
                {
                    MarketPort mp = kv.Value;
                    _quotes.TryGetValue(mp.Port, out var entry);
                    var buys = new int[4][];
                    var sells = new int[4][];
                    var times = new long[4];
                    for (int c = 0; c < 4; c++)
                    {
                        var price = entry.Prices?[c];
                        if (price == null || price.MarketRevision < _currencyQuoteFloors[c])
                        {
                            buys[c] = sells[c] = Array.Empty<int>();
                            continue;
                        }
                        buys[c] = (int[])price.Buy.Clone();
                        sells[c] = (int[])price.Sell.Clone();
                        times[c] = entry.ReceivedUtcMs[c];
                    }
                    int local = entry.LocalCurrency;
                    var book = entry.Prices?[local] as TradeBookQuotesMsg;
                    livePorts.Add(new PortMarketWorldSnapshot
                    {
                        PortIndex = mp.Port,
                        QuoteUtcMs = times[local],
                        QuoteCurrencyIndex = entry.Prices == null ? -1 : local,
                        BuyPrices = (int[])buys[local].Clone(),
                        SellPrices = (int[])sells[local].Clone(),
                        AvailableToBuy = book == null ? Array.Empty<int>() : (int[])book.Available.Clone(),
                        AllowsConversion = entry.AllowsConversion,
                        CurrencyBuys = buys,
                        CurrencySells = sells,
                        CurrencyQuoteTimes = times,
                        Bonus = mp.Bonus,
                        Supply = mp.Supply != null ? (float[])mp.Supply.Clone() : Array.Empty<float>(),
                        PortRevision = 0u,
                        DatabaseGoods = Array.Empty<MarketGoodsDto>(),
                    });
                }
                if (_marketHasDemand && _marketEvents != null && _marketEvents.Length > 0)
                {
                    demandEvents = new DemandEventWorldSnapshot[_marketEvents.Length];
                    for (int i = 0; i < _marketEvents.Length; i++)
                    {
                        MarketEvent ev = _marketEvents[i];
                        demandEvents[i] = new DemandEventWorldSnapshot
                        {
                            EventId = ev.Id,
                            DemandPort = ev.Demand,
                            ProducerPort = ev.Producer,
                            GoodIndex = ev.Good,
                            StartDay = ev.StartDay,
                            Amount = ev.Amount,
                            Added = ev.Added,
                        };
                    }
                }
            }

            if (_economicEvents.Count > 0)
            {
                flags |= EconomySourceFlags.EconomicEvents;
                regionalEvents = new RegionalEventWorldSnapshot[_economicEvents.Count];
                int idx = 0;
                foreach (var kv in _economicEvents)
                {
                    EconomicEventEntry ev = kv.Value;
                    regionalEvents[idx++] = new RegionalEventWorldSnapshot
                    {
                        PortIndex = ev.Port,
                        EventCode = ev.Event,
                        StartDay = ev.StartDay,
                        EndDay = ev.EndDay,
                    };
                }
            }
        }


        private EconomyStateMsg BuildMarketSnapshotMsg(uint ackSeq, bool includeNative = false)
        {
            var ports = new MarketPort[_marketPorts.Count];
            int idx = 0;
            foreach (var p in _marketPorts.Values) ports[idx++] = CloneMarketPort(p);
            return new EconomyStateMsg
            {
                AckSeq = ackSeq,
                MarketRevision = _marketRevision,
                VanillaStock = _marketVanillaStock,
                HasFx = _marketHasFx,
                FxDay = _marketFxDay,
                Rates = (double[])_marketRates.Clone(),
                Basis = (double[])_marketBasis.Clone(),
                Smooth = (double[])_marketSmooth.Clone(),
                Closes = (double[])_marketCloses.Clone(),
                HasDemand = _marketHasDemand,
                Events = (MarketEvent[])_marketEvents.Clone(),
                Ports = ports,
                Offices = _marketVanillaStock ? MissionOfficeRows() : null,
                NativeContinuation = includeNative ? _marketContinuation : null,
            };
        }


        private static bool ValidateEconomyStateMsg(EconomyStateMsg msg)
        {
            if (msg.ClassicCargo != null || msg.ClassicFeeLevels != null || !ValidMissionOffices(msg))
                return false;

            if (msg.HasFx &&
                (!AreDoublesFinite(msg.Rates) || !AreDoublesFinite(msg.Basis) ||
                 !AreDoublesFinite(msg.Smooth) || !AreDoublesFinite(msg.Closes)))
                return false;

            if (msg.HasDemand && msg.Events != null)
            {
                if (msg.Events.Length > EconomyStateMsg.MaxEvents) return false;
                for (int i = 0; i < msg.Events.Length; i++)
                    if (!IsFinite(msg.Events[i].Amount) || !IsFinite(msg.Events[i].Added)) return false;
            }

            if (msg.Ports != null)
            {
                if (msg.Ports.Length > EconomyStateMsg.MaxPorts) return false;
                for (int i = 0; i < msg.Ports.Length; i++)
                {
                    MarketPort p = msg.Ports[i];
                    if (float.IsInfinity(p.Bonus)) return false;
                    if (p.Supply != null)
                    {
                        if (p.Supply.Length > EconomyStateMsg.MaxGoods) return false;
                        for (int g = 0; g < p.Supply.Length; g++)
                            if (!IsFinite(p.Supply[g])) return false;
                    }
                }
            }
            return true;
        }


    }
}
