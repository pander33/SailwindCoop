using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Money between players. Wallets stay personal (<c>PlayerGold.currency</c> on each machine); a
    /// player can give part of theirs to another player. The giver takes the amount out of its own
    /// wallet and sends <see cref="MoneyTransferMsg"/>; the host credits itself or passes the message
    /// on; the receiver adds the amount. The Classic host returns a transfer it cannot route,
    /// but a disconnect after routing has no cross-profile settlement receipt.
    ///
    /// Handing money over in person adds <see cref="MoneyOfferMsg"/> in front of that: the giver
    /// announces what it holds out, the other player takes it, and only then the giver sends the
    /// transfer. An offer moves no money, so a lost or stale one costs nothing.
    /// </summary>
    public sealed class WalletSync
    {
        public static WalletSync Instance { get; private set; }

        private readonly CoopNet _net;

        public string WalletText { get; private set; } = "—";

        public WalletSync(CoopNet net)
        {
            _net = net;
            Instance = this;
        }

        /// <summary>The local wallet exists: a world is loaded on this machine.</summary>
        public static bool Ready => PlayerGold.currency != null && GameState.playing;

        public static int CurrencyCount => PlayerGold.currency != null ? PlayerGold.currency.Length : 0;

        public static int Balance(int currency)
        {
            return currency >= 0 && currency < CurrencyCount ? PlayerGold.currency[currency] : 0;
        }

        /// <summary>Requests a transfer. Null means no local error, not confirmed receipt.</summary>
        public string Give(uint toNetId, int currency, int amount)
        {
            try
            {
                if (!SessionGateway.IsConnected(_net)) return "No active session";
                if (Shared)
                {
                    if (!SessionGateway.IsDedicatedPlaying || IsDedicatedTeammate(toNetId))
                        return "The crew shares one wallet";
                }
                if (!Ready || currency < 0 || currency >= CurrencyCount) return "Your wallet is not loaded yet";
                uint myNetId = SessionGateway.LocalNetId(_net);
                if (toNetId == myNetId) return "Pick another player";
                if (amount <= 0) return "Enter an amount above zero";
                string unit = PlayerGold.GetCurrencyName(currency);
                if (PlayerGold.currency[currency] < amount)
                    return "You have only " + PlayerGold.currency[currency] + " " + unit;

                var msg = new MoneyTransferMsg
                {
                    FromNetId = myNetId, ToNetId = toNetId, Currency = (byte)currency, Amount = amount,
                };
                if (SessionGateway.IsDedicatedPlaying)
                {
                    if (Runtime.CoopBehaviour.Instance?.Dedicated?.SupportsHandTransfers == true)
                        return "This world requires a confirmed hand offer.";
                    // Same reliable channel as earlier wallet changes. A delayed
                    // native expense cannot be overtaken by this transfer.
                    FlushDedicatedDelta();
                    if (Runtime.CoopBehaviour.Instance?.Dedicated?.SendWalletTransfer(msg) != true)
                        return "The connection closed before the transfer was sent.";
                }
                else
                {
                    // Only Classic transfers mutate a local wallet before routing.
                    PlayerGold.currency[currency] -= amount;
                    if (SessionGateway.IsP2PHost(_net))
                    {
                        if (!_net.SendToPlayer(toNetId, msg, DeliveryMethod.ReliableOrdered))
                        {
                            PlayerGold.currency[currency] += amount;
                            return SessionGateway.GetPlayerName(_net, toNetId) + " is not in the world yet";
                        }
                    }
                    else
                    {
                        SessionGateway.Send(_net, msg, DeliveryMethod.ReliableOrdered);
                        MissionSync.Instance?.SaveGuestProfileNow("money given");
                    }
                }
                Remember("transfer requested: " + amount + " " + unit + " to " + SessionGateway.GetPlayerName(_net, toNetId) + " (" + toNetId + ")");
                return null;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[Wallet] Give: " + e);
                return "Could not give money: " + e.Message;
            }
        }

        public void OnMoneyTransfer(MoneyTransferMsg msg, NetPeer fromPeer)
        {
            try
            {
                if (SessionGateway.IsP2PHost(_net)) HostRoute(msg, fromPeer);
                else if (SessionGateway.IsP2PClientOrDedicated(_net)) Receive(msg);
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[Wallet] OnMoneyTransfer: " + e); }
        }

        private void HostRoute(MoneyTransferMsg msg, NetPeer fromPeer)
        {
            uint from = _net.PlayerNetIdForPeer(fromPeer);
            if (from == 0) return;
            msg.FromNetId = from;   // the giver is whoever sent it
            msg.Returned = false;
            if (msg.ToNetId == _net.MyNetId)
            {
                if (Credit(msg, false)) return;
            }
            else if (msg.ToNetId != from && _net.SendToPlayer(msg.ToNetId, msg, DeliveryMethod.ReliableOrdered))
            {
                Plugin.Logger.LogInfo("[Wallet] role=Host passed " + msg.Amount + " cur=" + msg.Currency +
                                      " from=" + from + " to=" + msg.ToNetId);
                return;
            }
            msg.Returned = true;
            fromPeer.Send(msg, DeliveryMethod.ReliableOrdered);
            Plugin.Logger.LogWarning("[Wallet] role=Host returned " + msg.Amount + " cur=" + msg.Currency + " to " + from +
                                     ": player " + msg.ToNetId + " is not in the world");
        }

        private void Receive(MoneyTransferMsg msg)
        {
            if (msg.Returned)
            {
                if (!Credit(msg, true))
                    Plugin.Logger.LogWarning("[Wallet] role=Client returned money could not be credited: " + msg.Amount +
                                             " cur=" + msg.Currency);
                return;
            }
            if (Credit(msg, false)) return;
            if (SessionGateway.IsDedicatedPlaying) return; // the balance snapshot can arrive before Ready
            // No Classic wallet here yet: hand it back through the host as a gift to the giver.
            SessionGateway.Send(_net, new MoneyTransferMsg
            {
                FromNetId = SessionGateway.LocalNetId(_net), ToNetId = msg.FromNetId, Currency = msg.Currency, Amount = msg.Amount,
            }, DeliveryMethod.ReliableOrdered);
            Plugin.Logger.LogWarning("[Wallet] role=Client no wallet, sent back " + msg.Amount + " cur=" + msg.Currency +
                                     " to " + msg.FromNetId);
        }

        private bool Credit(MoneyTransferMsg msg, bool returned)
        {
            int currency = msg.Currency;
            if (!Ready || currency >= CurrencyCount) return false;
            if (!SessionGateway.IsDedicatedPlaying) PlayerGold.currency[currency] += msg.Amount;
            string unit = PlayerGold.GetCurrencyName(currency);
            string text = returned
                ? SessionGateway.IsDedicatedPlaying
                    ? "The server did not complete that transfer. No money was taken for it."
                    : SessionGateway.GetPlayerName(_net, msg.ToNetId) + " could not take your " + msg.Amount + " " + unit + ". The money is back in your wallet."
                : SessionGateway.GetPlayerName(_net, msg.FromNetId) + " gave you " + msg.Amount + " " + unit + ".";
            if (NotificationUi.instance != null) { try { NotificationUi.instance.ShowNotification(text); } catch { } }
            if (MoneyNotification.instance != null) { try { MoneyNotification.instance.PlayNotif(msg.Amount, currency); } catch { } }
            if (!returned && UISoundPlayer.instance != null) { try { UISoundPlayer.instance.PlayGoldSound(); } catch { } }
            Remember((returned ? "got back " : "received ") + msg.Amount + " " + unit +
                     (returned ? " (to " + msg.ToNetId + ")" : " from " + SessionGateway.GetPlayerName(_net, msg.FromNetId) + " (" + msg.FromNetId + ")"));
            if (!SessionGateway.IsDedicatedPlaying && _net.Role == Role.Client) MissionSync.Instance?.SaveGuestProfileNow("money received");
            return true;
        }

        // Hand to hand

        private struct Incoming
        {
            public MoneyOfferTerms Terms;
            public float At;
        }

        private const float OfferRepeatSecs = 1f;     // an offer is repeated while the hand is out
        private const float OfferChangeSecs = 0.15f;  // a changing amount is sent no more often than this

        private readonly Dictionary<uint, Incoming> _incoming = new Dictionary<uint, Incoming>();
        private bool _offerActive;
        private bool _offerDirty;
        private bool _offerTaken;
        private uint _offerTo;
        private float _offerSentAt, _offerStartedAt, _offerStatusAt;
        private MoneyOfferTerms _offerTerms, _publishedOffer;
        private MoneyOfferKind? _offerStatus;

        private bool UsesExactOffer() =>
            SessionGateway.IsDedicatedPlaying
                ? Runtime.CoopBehaviour.Instance?.Dedicated?.SupportsExactMoneyOffers == true
                : SessionGateway.IsP2PHost(_net) || (_net.HostModFeatures & ModFeatures.ClassicExactMoneyOffers) != 0;

        internal MoneyOfferDeliveryState GetOfferDeliveryState(uint target)
        {
            if (!_offerActive || target != _offerTo) return MoneyOfferDeliveryState.Unavailable;
            float now = Time.unscaledTime;
            return _offerTerms.DeliveryState(now - _offerStartedAt, _offerStatus, now - _offerStatusAt);
        }

        private void ObserveOfferStatus(MoneyOfferMsg reply)
        {
            float now = Time.unscaledTime;
            if (!_offerActive || !_offerTerms.MatchesStatus(reply, _offerTo, _publishedOffer.Generation, now - _offerSentAt))
                return;
            _offerStatus = reply.Kind;
            _offerStatusAt = now;
        }

        /// <summary>The local player holds out money. Call every frame while the hand is out.</summary>
        public void HoldOffer(uint toNetId, int currency, int amount)
        {
            bool exact = UsesExactOffer();
            if (amount <= 0 || currency < 0 || currency >= CurrencyCount ||
                currency > byte.MaxValue || (exact && currency >= 4)) { DropOffer(); return; }
            float now = Time.unscaledTime;
            if (_offerActive && (_offerTo != toNetId || exact != (_offerTerms.Generation != Guid.Empty))) DropOffer();
            bool first = !_offerActive;
            if (first || _offerTerms.Currency != currency || _offerTerms.Amount != amount)
            {
                _offerTerms = new MoneyOfferTerms(exact ? Guid.NewGuid() : Guid.Empty, (byte)currency, amount);
                _offerStartedAt = now;
                _offerStatus = null;
                _offerDirty = true;
            }
            _offerActive = true;
            _offerTo = toNetId;
            float since = now - _offerSentAt;
            if (first || since >= OfferRepeatSecs || _offerDirty && since >= OfferChangeSecs)
            {
                _offerSentAt = now;
                _offerDirty = false;
                _publishedOffer = _offerTerms;
                SendOffer(exact ? MoneyOfferKind.OfferExact : MoneyOfferKind.Offer, toNetId, _publishedOffer);
            }
            if (SessionGateway.IsDedicatedPlaying)
                Runtime.CoopBehaviour.Instance?.Dedicated?.ConfirmCurrentHandOffer(this);
        }

        /// <summary>The local player lowered the hand.</summary>
        public void DropOffer()
        {
            if (!_offerActive) return;
            _offerActive = false;
            var withdrawn = _publishedOffer;
            _publishedOffer = default;
            SendOffer(withdrawn.Generation == Guid.Empty ? MoneyOfferKind.Withdraw : MoneyOfferKind.WithdrawExact,
                _offerTo, new MoneyOfferTerms(withdrawn.Generation, withdrawn.Currency, 0));
        }

        /// <summary>True once after the other player took what the local player held out.</summary>
        public bool ConsumeOfferTaken()
        {
            bool taken = _offerTaken;
            _offerTaken = false;
            return taken;
        }

        /// <summary>What that player is holding out to the local player right now.</summary>
        public bool TryGetOffer(uint fromNetId, out int currency, out int amount)
        {
            bool ready = TryGetOffer(fromNetId, out MoneyOfferTerms terms);
            currency = terms.Currency;
            amount = terms.Amount;
            return ready;
        }

        internal bool TryGetOffer(uint fromNetId, out MoneyOfferTerms terms)
        {
            terms = default;
            if (!_incoming.TryGetValue(fromNetId, out var offer)) return false;
            if (Time.unscaledTime - offer.At > MoneyOfferTerms.LifetimeSeconds)
            {
                _incoming.Remove(fromNetId);
                return false;
            }
            terms = offer.Terms;
            return terms.Currency < CurrencyCount;
        }

        /// <summary>The local player takes what that player holds out.</summary>
        public void Take(uint fromNetId)
        {
            if (TryGetOffer(fromNetId, out MoneyOfferTerms terms)) TakeDisplayedOffer(fromNetId, terms);
        }

        internal bool TakeDisplayedOffer(uint fromNetId, MoneyOfferTerms shown)
        {
            if (!TryGetOffer(fromNetId, out MoneyOfferTerms current) || !current.Same(shown)) return false;
            _incoming.Remove(fromNetId);
            SendOffer(shown.Generation == Guid.Empty ? MoneyOfferKind.Take : MoneyOfferKind.TakeExact, fromNetId, shown);
            Plugin.Logger.LogInfo("[Wallet] role=" + _net.Role + " takes the offer of " + fromNetId);
            return true;
        }

        private void SendOffer(MoneyOfferKind kind, uint toNetId, MoneyOfferTerms terms)
        {
            if (!SessionGateway.IsConnected(_net)) return;
            var msg = new MoneyOfferMsg
            {
                FromNetId = SessionGateway.LocalNetId(_net), ToNetId = toNetId, Kind = kind,
                Currency = terms.Currency, Amount = terms.Amount, Generation = terms.Generation,
            };
            if (SessionGateway.IsP2PHost(_net))
            {
                if (msg.IsExact && !_net.ReadyPlayerSupports(toNetId, ModFeatures.ClassicExactMoneyOffers))
                {
                    if (msg.Kind == MoneyOfferKind.OfferExact)
                        ObserveOfferStatus(msg.Refusal(ClassicOfferRefusal(toNetId)));
                }
                else if (!_net.SendToPlayer(toNetId, msg, DeliveryMethod.ReliableOrdered) &&
                    msg.Kind == MoneyOfferKind.OfferExact)
                    ObserveOfferStatus(msg.Refusal(MoneyOfferKind.UnavailableExact));
            }
            else if (SessionGateway.IsDedicatedPlaying &&
                Runtime.CoopBehaviour.Instance?.Dedicated?.SupportsHandTransfers == true)
                Runtime.CoopBehaviour.Instance.Dedicated.SendHandOffer(msg);
            else SessionGateway.Send(_net, msg, DeliveryMethod.ReliableOrdered);
        }

        internal bool CanConfirmHandTransfer(HandTransferWire.Control authorization) =>
            _offerActive && _offerTo == authorization.Other && Ready &&
            CanHandTransferTo(_offerTo) && authorization.Currency < CurrencyCount &&
            PlayerGold.currency[authorization.Currency] >= authorization.Amount &&
            _offerTerms.AllowsTake(authorization.Terms, _publishedOffer.Generation, Time.unscaledTime - _offerSentAt) &&
            GetOfferDeliveryState(_offerTo) == MoneyOfferDeliveryState.Received;

        internal void RetireConfirmedHandOffer()
        {
            _offerActive = false;
            _offerTaken = true;
        }

        private MoneyOfferKind ClassicOfferRefusal(uint target) => _net.ReadyPlayerSupports(target, ModFeatures.None)
            ? MoneyOfferKind.UpgradeRequiredExact : MoneyOfferKind.UnavailableExact;

        public void OnMoneyOffer(MoneyOfferMsg msg, NetPeer fromPeer)
        {
            try
            {
                if (SessionGateway.IsP2PHost(_net))
                {
                    uint from = _net.PlayerNetIdForPeer(fromPeer);
                    if (from == 0 || msg.IsRelayRefusal || msg.ToNetId == 0 || msg.ToNetId == from) return;
                    bool senderExact = (_net.FeaturesOf(fromPeer) & ModFeatures.ClassicExactMoneyOffers) != 0;
                    if (msg.IsExact && !senderExact) return;
                    msg.FromNetId = from;   // the sender is whoever sent it
                    if (msg.ToNetId != _net.MyNetId)
                    {
                        bool bothExact = senderExact && _net.ReadyPlayerSupports(msg.ToNetId, ModFeatures.ClassicExactMoneyOffers);
                        if (msg.IsExact == bothExact)
                        {
                            if (!_net.SendToPlayer(msg.ToNetId, msg, DeliveryMethod.ReliableOrdered) && msg.Kind == MoneyOfferKind.OfferExact)
                                fromPeer.Send(msg.Refusal(MoneyOfferKind.UnavailableExact), DeliveryMethod.ReliableOrdered);
                        }
                        else if (msg.Kind == MoneyOfferKind.OfferExact && msg.Terms.IsDisplayable)
                        {
                            fromPeer.Send(msg.Refusal(ClassicOfferRefusal(msg.ToNetId)), DeliveryMethod.ReliableOrdered);
                        }
                        return;
                    }
                    if (msg.IsExact != senderExact) return;
                }
                else if (!SessionGateway.IsP2PClientOrDedicated(_net)) return;
                else if (msg.IsExact &&
                    (SessionGateway.IsDedicatedPlaying
                        ? Runtime.CoopBehaviour.Instance?.Dedicated?.SupportsExactMoneyOffers != true ||
                            !SessionGateway.IsServerPushInDedicated(_net, fromPeer)
                        : (_net.FeaturesOf(fromPeer) & ModFeatures.ClassicExactMoneyOffers) == 0)) return;

                if (msg.FromNetId == 0 || msg.FromNetId == msg.ToNetId ||
                    msg.ToNetId != SessionGateway.LocalNetId(_net)) return;
                switch (msg.Kind)
                {
                    case MoneyOfferKind.Offer:
                    case MoneyOfferKind.OfferExact:
                        if (!Ready || !msg.Terms.IsDisplayable || msg.Currency >= CurrencyCount) break;
                        if (!msg.IsExact && TryGetOffer(msg.FromNetId, out MoneyOfferTerms existing) &&
                            existing.Generation != Guid.Empty) break; // an exact offer cannot silently downgrade
                        _incoming[msg.FromNetId] = new Incoming { Terms = msg.Terms, At = Time.unscaledTime };
                        if (msg.IsExact) SendOffer(MoneyOfferKind.ReceivedExact, msg.FromNetId, msg.Terms);
                        break;
                    case MoneyOfferKind.ReceivedExact:
                    case MoneyOfferKind.UnavailableExact:
                    case MoneyOfferKind.UpgradeRequiredExact:
                        ObserveOfferStatus(msg);
                        break;
                    case MoneyOfferKind.Withdraw:
                    case MoneyOfferKind.WithdrawExact:
                        if (_incoming.TryGetValue(msg.FromNetId, out var received) &&
                            received.Terms.Generation == msg.Generation)
                            _incoming.Remove(msg.FromNetId);
                        break;
                    case MoneyOfferKind.Take:
                    case MoneyOfferKind.TakeExact:
                        if (SessionGateway.IsDedicatedPlaying &&
                            Runtime.CoopBehaviour.Instance?.Dedicated?.SupportsHandTransfers == true) break;
                        if (!_offerActive || _offerTo != msg.FromNetId ||
                            !_offerTerms.AllowsTake(msg.Terms, _publishedOffer.Generation, Time.unscaledTime - _offerSentAt) ||
                            (msg.IsExact && GetOfferDeliveryState(msg.FromNetId) != MoneyOfferDeliveryState.Received)) break;
                        _offerActive = false;
                        _offerTaken = true;
                        string refused = Give(msg.FromNetId, _offerTerms.Currency, _offerTerms.Amount);
                        string text = refused ?? "Transfer requested: " + _offerTerms.Amount + " " + PlayerGold.GetCurrencyName(_offerTerms.Currency) +
                                                 " to " + SessionGateway.GetPlayerName(_net, msg.FromNetId) + "." +
                                                 (SessionGateway.IsDedicatedPlaying ? "" : " Check with the recipient before retrying.");
                        try
                        {
                            NotificationUi nui = NotificationUi.instance;
                            if (nui != null) nui.ShowNotification(text);
                        }
                        catch { }
                        break;
                }
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[Wallet] OnMoneyOffer: " + e); }
        }

        /// <summary>A player left: their offer and the offer made to them are gone.</summary>
        public void ClearRemoteActor(uint netId)
        {
            _told.Remove(netId);
            _ackByClient.Remove(netId);
            _incoming.Remove(netId);
            if (_offerActive && _offerTo == netId) _offerActive = false;
        }

        // Shared wallet (host option Economy/SharedWallet)
        //
        // The host's PlayerGold.currency is the crew's wallet. A client sets its own money aside,
        // shows the host's balance in its place and lets the game spend and earn against it as
        // usual. Whatever the game changed is sent to the host as a difference; the host adds it
        // and sends the new balance back. Nothing in the shops, the shipyard or the port has to
        // know about it.

        // Host
        private bool _hostShared;
        private int[] _hostSent;                                             // the balance the clients know
        private readonly HashSet<uint> _told = new HashSet<uint>();           // clients that have the current balance
        private readonly Dictionary<uint, uint> _ackByClient = new Dictionary<uint, uint>();
        private const float HostScanSecs = 0.5f;
        private float _hostScanAt;

        // Client
        private const uint DedicatedSharedSeqFlag = 0x80000000u;
        private struct DedicatedPendingDelta
        {
            internal uint Seq;
            internal bool WasShared;
            internal int[] Delta;
        }
        private int[] _personal;          // own money, set aside while the host's wallet is used
        private int[] _synced;            // the wallet as of the last look at it
        private int[] _dedicatedBaseline;
        private bool _dedicatedShared;
        private readonly List<DedicatedPendingDelta> _dedicatedPending = new List<DedicatedPendingDelta>();
        private uint _seq;
        private WalletStateMsg _waiting;  // arrived before the wallet existed
        private readonly List<KeyValuePair<uint, int[]>> _pending = new List<KeyValuePair<uint, int[]>>();

        private Runtime.CoopLog.Repeat _tickFailures;

        /// <summary>The crew uses a shared wallet right now.</summary>
        public bool Shared => SessionGateway.IsP2PHost(_net)
            ? _hostShared
            : (SessionGateway.IsDedicatedPlaying ? _dedicatedShared : _personal != null);

        internal bool CanHandTransferTo(uint toNetId)
            => !Shared || (SessionGateway.IsDedicatedPlaying && !IsDedicatedTeammate(toNetId));

        private static bool IsDedicatedTeammate(uint netId)
        {
            var coop = Runtime.CoopBehaviour.Instance;
            var ded = coop != null ? coop.Dedicated : null;
            var roster = ded != null ? ded.LatestCrewRoster : null;
            if (roster == null) return true;
            if (roster.CrewMode == 1) return true;
            if (roster.Members == null) return false;
            for (int i = 0; i < roster.Members.Length; i++)
            {
                if (roster.Members[i] != null && roster.Members[i].Online && roster.Members[i].OnlineNetId == netId)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// What a guest's profile must store as its money: the wallet set aside, not the shared
        /// balance that stands in <c>PlayerGold.currency</c> while the crew shares the host's.
        /// </summary>
        public static int[] WalletForProfile
        {
            get { return Instance != null && Instance._personal != null ? Instance._personal : PlayerGold.currency; }
        }

        public void Tick()
        {
            try
            {
                if (!SessionGateway.IsConnected(_net)) return;
                if (SessionGateway.IsDedicatedPlaying) TickDedicated();
                else if (_net.Role == Role.Host) TickHost();
                else if (_net.Role == Role.Client) TickClient();
            }
            catch (Exception e) { Plugin.Logger.ReportError("[Wallet] Tick failed", e, ref _tickFailures); }
        }

        private void TickHost()
        {
            bool want = Plugin.Cfg.SharedWallet.Value;
            if (want != _hostShared)
            {
                _hostShared = want;
                _hostScanAt = 0f;
                _told.Clear();
                _hostSent = null;
                if (!want)
                    foreach (uint id in _net.ReadyClientIds())
                        _net.SendToPlayer(id, new WalletStateMsg { Shared = false }, DeliveryMethod.ReliableOrdered);
                Remember(want ? "shared wallet on: the crew uses the host's money" : "shared wallet off: personal wallets");
            }
            if (!_hostShared || !Ready) return;

            bool changed = !Same(_hostSent, PlayerGold.currency);
            // The balance is compared every frame; who still has to be told is looked up only when it
            // changed, and otherwise a couple of times a second (a client that has just loaded in, or
            // an acknowledgement owed for a change that left the balance the same).
            float now = Time.unscaledTime;
            if (!changed && now < _hostScanAt) return;
            _hostScanAt = now + HostScanSecs;
            uint[] ready = _net.ReadyClientIds();
            _told.RemoveWhere(id => Array.IndexOf(ready, id) < 0);
            if (changed) _hostSent = (int[])PlayerGold.currency.Clone();
            foreach (uint id in ready)
            {
                if (!changed && _told.Contains(id)) continue;
                uint ack;
                _ackByClient.TryGetValue(id, out ack);
                _net.SendToPlayer(id, new WalletStateMsg { Shared = true, AckSeq = ack, Currency = _hostSent },
                                  DeliveryMethod.ReliableOrdered);
                _told.Add(id);
            }
        }

        public void OnWalletDelta(WalletDeltaMsg msg, NetPeer fromPeer)
        {
            try
            {
                if (_net.Role != Role.Host) return;
                uint from = _net.PlayerNetIdForPeer(fromPeer);
                if (from == 0) return;
                _ackByClient[from] = msg.Seq;
                _told.Remove(from);   // the answer carries the acknowledgement even when the balance ends up the same
                if (!_hostShared || !Ready) return;   // switched off meanwhile: the client is being told
                int count = Math.Min(msg.Delta.Length, PlayerGold.currency.Length);
                var text = new System.Text.StringBuilder();
                for (int i = 0; i < count; i++)
                {
                    if (msg.Delta[i] == 0) continue;
                    PlayerGold.currency[i] += msg.Delta[i];
                    text.Append(' ').Append(PlayerGold.GetCurrencySymbol(i)).Append(msg.Delta[i] > 0 ? "+" : "").Append(msg.Delta[i]);
                }
                Remember("shared wallet:" + text + " by " + SessionGateway.GetPlayerName(_net, from) + " (" + from + ")");
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[Wallet] OnWalletDelta: " + e); }
        }

        public void OnWalletState(WalletStateMsg msg)
        {
            try
            {
                if (SessionGateway.IsDedicatedPlaying || SessionGateway.IsDedicatedCatchingUp)
                {
                    if (msg == null || msg.Currency == null) return;
                    if (SessionGateway.IsDedicatedPlaying && Ready)
                    {
                        _waiting = null;
                        FlushDedicatedDelta();
                        _dedicatedShared = msg.Shared;
                        ApplyDedicatedSnapshot(msg);
                    }
                    else
                    {
                        _waiting = msg;
                    }
                    return;
                }
                if (_net.Role != Role.Client) return;
                if (!msg.Shared)
                {
                    _waiting = null;
                    if (RestorePersonal())
                    {
                        try
                        {
                            NotificationUi nui = NotificationUi.instance;
                            if (nui != null) nui.ShowNotification("Wallets are personal again.");
                        }
                        catch { }
                    }
                    return;
                }
                if (Ready) ApplyShared(msg);
                else _waiting = msg;
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[Wallet] OnWalletState: " + e); }
        }

        private void TickDedicated()
        {
            if (!Ready) return;
            if (_waiting != null)
            {
                WalletStateMsg waiting = _waiting;
                _waiting = null;
                FlushDedicatedDelta();
                _dedicatedShared = waiting.Shared;
                if (waiting.Currency != null)
                    ApplyDedicatedSnapshot(waiting);
            }
            FlushDedicatedDelta();
        }

        internal void FlushDedicatedDelta()
        {
            if (!Ready || Runtime.CoopBehaviour.Instance?.Dedicated?.HoldsNativeRescueWallet == true) return;
            int[] wallet = PlayerGold.currency;
            if (wallet == null) return;
            if (_dedicatedBaseline == null)
            {
                _dedicatedBaseline = (int[])wallet.Clone();
                return;
            }
            if (Same(wallet, _dedicatedBaseline)) return;
            var delta = new int[wallet.Length];
            for (int i = 0; i < wallet.Length; i++)
                delta[i] = wallet[i] - (i < _dedicatedBaseline.Length ? _dedicatedBaseline[i] : 0);
            _dedicatedBaseline = (int[])wallet.Clone();
            SendDedicatedDelta(delta, _dedicatedShared);
        }

        private void SendDedicatedDelta(int[] delta, bool wasShared)
        {
            _seq = (_seq + 1u) & 0x7FFFFFFFu;
            if (_seq == 0u) _seq = 1u;
            _dedicatedPending.Add(new DedicatedPendingDelta { Seq = _seq, WasShared = wasShared, Delta = delta });
            uint wireSeq = wasShared ? (_seq | DedicatedSharedSeqFlag) : _seq;
            SessionGateway.Send(_net, new WalletDeltaMsg { Seq = wireSeq, Delta = delta }, DeliveryMethod.ReliableOrdered);
        }

        // The server ordered this absolute state immediately before the confirmed recovery.
        // Do not feed a server debit back through the client delta detector.
        internal bool ApplyNativeRescueWallet(WalletStateMsg msg)
        {
            if (!Ready || msg?.Currency == null || PlayerGold.currency == null ||
                msg.Currency.Length != 4 || PlayerGold.currency.Length != 4) return false;
            uint ack = msg.AckSeq & 0x7FFFFFFFu;
            for (int i = 0; i < _dedicatedPending.Count; i++)
                if (_dedicatedPending[i].Seq > ack) return false;
            _dedicatedPending.Clear();
            _waiting = null;
            _dedicatedShared = msg.Shared;
            Array.Copy(msg.Currency, PlayerGold.currency, 4);
            _dedicatedBaseline = (int[])msg.Currency.Clone();
            return true;
        }

        private void ApplyDedicatedSnapshot(WalletStateMsg msg)
        {
            int[] wallet = PlayerGold.currency;
            int[] currency = msg.Currency;
            if (wallet == null || currency == null) return;

            uint rawAck = msg.AckSeq & 0x7FFFFFFFu;
            _dedicatedPending.RemoveAll(p => p.Seq <= rawAck);
            int[] unsent = new int[wallet.Length];
            if (_dedicatedBaseline != null)
            {
                for (int i = 0; i < wallet.Length; i++)
                    unsent[i] = wallet[i] - (i < _dedicatedBaseline.Length ? _dedicatedBaseline[i] : 0);
            }

            int count = Math.Min(wallet.Length, currency.Length);
            if (_dedicatedBaseline == null || _dedicatedBaseline.Length != wallet.Length)
                _dedicatedBaseline = new int[wallet.Length];
            for (int i = 0; i < count; i++)
            {
                int val = currency[i];
                for (int p = 0; p < _dedicatedPending.Count; p++)
                {
                    DedicatedPendingDelta pending = _dedicatedPending[p];
                    if (pending.WasShared == msg.Shared && pending.Delta != null && i < pending.Delta.Length)
                        val += pending.Delta[i];
                }
                wallet[i] = val + unsent[i];
                _dedicatedBaseline[i] = val;
            }
        }

        private void TickClient()
        {
            if (!Ready) return;
            if (_waiting != null)
            {
                WalletStateMsg waiting = _waiting;
                _waiting = null;
                ApplyShared(waiting);
            }
            if (_personal != null) FlushLocal();
        }

        private void ApplyShared(WalletStateMsg msg)
        {
            int[] wallet = PlayerGold.currency;
            if (_personal == null)
            {
                _personal = (int[])wallet.Clone();
                _synced = (int[])wallet.Clone();
                _pending.Clear();
                try { if (NotificationUi.instance != null) NotificationUi.instance.ShowNotification("The crew shares the host's wallet. Your own money is kept for you."); } catch { }
                Remember("shared wallet on; own money set aside");
            }
            else FlushLocal();   // a change made since the last look must not be overwritten

            _pending.RemoveAll(p => p.Key <= msg.AckSeq);
            int count = Math.Min(wallet.Length, msg.Currency.Length);
            for (int i = 0; i < count; i++)
            {
                int value = msg.Currency[i];
                // Changes the host has not counted yet are still ours to show.
                foreach (var p in _pending) value += p.Value[i];
                foreach (var trade in ItemSync.Instance?.PendingCargoTradeBatches ?? Array.Empty<TradePurchaseMsg>())
                    if (i < trade.SharedWallet.Length && ItemSync.Instance?.OverlayCargoTrade(trade) == true)
                        value += trade.SharedWallet[i];
                wallet[i] = value;
                _synced[i] = value;
            }
        }

        internal int[] CaptureCargoTradeDelta(int[] before)
        {
            int[] wallet = PlayerGold.currency;
            if (_net.Role != Role.Client || _personal == null || before == null || wallet == null ||
                _synced == null || before.Length != wallet.Length || _synced.Length != wallet.Length)
                return Array.Empty<int>();
            var delta = CargoTradeDifference(before);
            for (int i = 0; i < wallet.Length; i++)
                _synced[i] += delta[i];
            return delta;
        }

        internal static int[] CargoTradeDifference(int[] before)
        {
            int[] wallet = PlayerGold.currency;
            if (before == null || wallet == null || before.Length != wallet.Length) return Array.Empty<int>();
            var delta = new int[wallet.Length];
            for (int i = 0; i < wallet.Length; i++) delta[i] = wallet[i] - before[i];
            return delta;
        }

        internal static void ReversePersonalCargoTrade(int[] delta)
        {
            int[] wallet = WalletForProfile;
            if (wallet == null) return;
            for (int i = 0; i < delta.Length && i < wallet.Length; i++) wallet[i] -= delta[i];
        }

        internal void ApplyCargoTradeDelta(int[] delta)
        {
            if (!SessionGateway.IsBubbleLeader(_net) || delta.Length == 0 || !Ready) return;
            for (int i = 0; i < delta.Length && i < PlayerGold.currency.Length; i++)
                PlayerGold.currency[i] += delta[i];
        }

        internal void SendCargoTradeBalance(NetPeer peer, int[] delta)
        {
            if (delta.Length == 0 || !_hostShared || !Ready) return;
            uint id = _net.PlayerNetIdForPeer(peer);
            _ackByClient.TryGetValue(id, out uint ack);
            peer.Send(new WalletStateMsg { Shared = true, AckSeq = ack, Currency = PlayerGold.currency },
                DeliveryMethod.ReliableOrdered);
        }

        /// <summary>Send the host what the game changed in the wallet since the last look.</summary>
        private void FlushLocal()
        {
            int[] wallet = PlayerGold.currency;
            if (Same(wallet, _synced)) return;
            var delta = new int[wallet.Length];
            for (int i = 0; i < wallet.Length; i++) delta[i] = wallet[i] - (i < _synced.Length ? _synced[i] : 0);
            _synced = (int[])wallet.Clone();
            _seq++;
            _pending.Add(new KeyValuePair<uint, int[]>(_seq, delta));
            _net.Broadcast(new WalletDeltaMsg { Seq = _seq, Delta = delta }, DeliveryMethod.ReliableOrdered);
        }

        /// <summary>
        /// Client, shared wallet: the game has just taken a recovery fee from the balance it sees,
        /// which is the crew's. Whoever is recovered pays: the amount goes back before it is sent
        /// to the host, and the same share is taken from the money set aside.
        /// </summary>
        /// <returns>What the player paid.</returns>
        internal int MoveFeeToOwn(int currency, int taken, float share)
        {
            int[] wallet = PlayerGold.currency;
            if (SessionGateway.IsDedicatedPlaying && _dedicatedShared)
            {
                if (wallet == null || currency < 0 || currency >= wallet.Length || currency >= 4 || taken < 0)
                    return taken;
                // Undo vanilla's debit before the next shared-wallet diff. Only the player
                // being recovered owes the fee, even when the visible treasury is empty.
                wallet[currency] += taken;
                var session = Runtime.CoopBehaviour.Instance?.Dedicated;
                var reserve = session?.LatestCrewRoster?.PersonalReserve ?? session?.Bootstrap?.LastBootstrap?.Player?.PersonalReserve;
                int balance = reserve != null && currency < reserve.Length ? Math.Max(0, reserve[currency]) : 0;
                int fee = share >= 1f ? balance : Mathf.RoundToInt(balance * Mathf.Clamp01(share));
                if (fee > 0)
                {
                    var delta = new int[4];
                    delta[currency] = -fee;
                    SendDedicatedDelta(delta, false);
                }
                return fee;
            }
            if (_net.Role != Role.Client || _personal == null || wallet == null || currency < 0 ||
                currency >= wallet.Length || currency >= _personal.Length) return taken;
            wallet[currency] += taken;
            int own = Mathf.RoundToInt(_personal[currency] * share);
            _personal[currency] -= own;
            if (taken != 0 || own != 0)
                Remember("recovery fee " + PlayerGold.GetCurrencySymbol(currency) + own + " from own money, " +
                         taken + " back to the shared wallet");
            return own;
        }

        /// <summary>Client: put the own money back. False when it was not set aside.</summary>
        private bool RestorePersonal()
        {
            if (_personal == null) return false;
            int[] wallet = PlayerGold.currency;
            if (wallet != null) Array.Copy(_personal, wallet, Math.Min(_personal.Length, wallet.Length));
            _personal = null;
            _synced = null;
            _pending.Clear();
            Remember("shared wallet off; own money is back");
            return true;
        }

        private static bool Same(int[] a, int[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        public void Clear()
        {
            RestorePersonal();
            _waiting = null;
            _dedicatedBaseline = null;
            _dedicatedShared = false;
            _dedicatedPending.Clear();
            _seq = 0;
            _hostShared = false;
            _hostSent = null;
            _told.Clear();
            _ackByClient.Clear();
            WalletText = "—";
            _incoming.Clear();
            _offerActive = _offerDirty = _offerTaken = false;
            _offerTerms = _publishedOffer = default;
        }

        private void Remember(string text)
        {
            WalletText = text;
            Plugin.Logger.LogInfo("[Wallet] role=" + _net.Role + " " + text);
        }
    }
}
