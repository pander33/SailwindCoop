using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        private sealed class LanCartLink : IDisposable
        {
            internal NetPeer Peer;
            internal ClassicLanCarrierAuth Session;
            internal ClassicLanCarrierPair Pair;
            internal bool MatchesProfile(ClassicLanCarrierPair pair) => pair != null && ReferenceEquals(Pair, pair);
            internal ClassicCarrierAccount Account => MatchesProfile(Plugin.LanCartPair) && Session.Authenticated
                ? ClassicCarrierAccount.Pair(Session.HostKey, Session.ActorKey) : default;
            public void Dispose() => Session.Dispose();
        }

        // Separate state per actual transport connection. The net ID is only
        // a routing hint and is never part of a persistent key or signature.
        private readonly Dictionary<uint, LanCartLink> _lanGuests = new Dictionary<uint, LanCartLink>();
        private LanCartLink _lanHost;
        private NetPeer _lanPendingHost;

        internal static bool AdvertiseLanCartRecovery(CoopNet net) =>
            net != null && !net.OverSteam && !SessionGateway.IsDedicatedActive && SessionGateway.IsP2PHost(net) &&
            Plugin.LanCartPair != null && SavePatches.CargoSaveReady && SavePatches.StagedLoadReady;

        internal static bool AdvertiseLanCartCheckout(CoopNet net) =>
            AdvertiseLanCartRecovery(net) && Plugin.Cfg.ClassicHostCarrierTransactions.Value &&
            !Plugin.Cfg.SharedWallet.Value && PaidCartNativeHooks.ClassicReady &&
            ItemPatches.ClassicCarrierFenceReady && EconomyOverhaulCompat.ClassicCarrierGuardReady;

        private static WorldAdminEnvelopeMsg LanPacket(byte[] bytes) => new WorldAdminEnvelopeMsg
        {
            SubType = (ushort)WorldAdminSubType.ClassicLanCarrier,
            Payload = bytes
        };

        private ClassicCarrierAccount PairedHost => !_net.OverSteam && _lanHost != null &&
            _net.IsHostPeer(_lanHost.Peer) && _lanHost.Session.World == _tradeWorld ? _lanHost.Account : default;

        private void BeginLanCart(NetPeer peer)
        {
            var pair = Plugin.LanCartPair;
            if (_net.OverSteam || SessionGateway.IsDedicatedActive || !IsClientSession ||
                pair == null || !_net.IsHostPeer(peer) ||
                (_net.HostModFeatures & ModFeatures.ClassicLanCarrierRecovery) == 0) return;
            if (_lanHost != null && _lanHost.MatchesProfile(pair) &&
                _lanHost.Peer == peer && _lanHost.Session.World == _tradeWorld) return;
            _lanHost?.Dispose();
            _lanHost = null;
            _classicCarrierClient = null;
            _lanPendingHost = peer;
            if (!_net.CanSendClassicLanCart(peer)) return;
            try
            {
                if (!pair.Start(CoopProfile.LanCartKeyPath, _tradeWorld, null, out var session, out var hello)) return;
                if (!SendLanCartProof(session, peer, hello)) return;
                _lanHost = new LanCartLink { Peer = peer, Session = session, Pair = pair };
                _lanPendingHost = null;
            }
            catch (Exception error)
            {
                _lanPendingHost = null;
                Plugin.Logger.LogWarning("[LAN cart] " + error.Message);
            }
        }

        internal void OnClassicLanCart(WorldAdminEnvelopeMsg envelope, NetPeer peer)
        {
            var pair = Plugin.LanCartPair;
            if (_net == null || _net.OverSteam || SessionGateway.IsDedicatedActive || pair == null ||
                envelope?.SubType != (ushort)WorldAdminSubType.ClassicLanCarrier || envelope.Payload == null) return;
            try
            {
                byte[] bytes = envelope.Payload;
                if (SessionGateway.IsP2PHost(_net))
                {
                    if (!AdvertiseLanCartRecovery(_net) || !_net.CanPeerExchangeItems(peer) ||
                        (_net.FeaturesOf(peer) & ModFeatures.ClassicLanCarrierRecovery) == 0) return;
                    uint actor = _net.PlayerNetIdForPeer(peer);
                    if (actor == 0) return;
                    if (!_lanGuests.TryGetValue(actor, out var link) ||
                        !link.MatchesProfile(pair) || link.Peer != peer || link.Session.World != HostTradeWorld())
                    {
                        if (link != null)
                        {
                            link.Dispose();
                            _lanGuests.Remove(actor);
                        }
                        if (bytes.Length != ClassicLanCarrierAuth.HelloBytes ||
                            !pair.Start(CoopProfile.LanCartKeyPath, HostTradeWorld(), bytes, out var session, out var challenge)) return;
                        if (SendLanCartProof(session, peer, challenge))
                            _lanGuests.Add(actor, new LanCartLink { Session = session, Peer = peer, Pair = pair });
                        return;
                    }
                    if (!link.Session.Authenticated)
                    {
                        if (!link.Session.FinishHost(bytes, out var ack)) return;
                        if (HasOtherLanCartLink(link))
                        {
                            link.Dispose();
                            _lanGuests.Remove(actor);
                            return;
                        }
                        if (!SendLanCartProof(link.Session, peer, ack)) _lanGuests.Remove(actor);
                        return;
                    }
                    if (!link.Session.TryOpen(bytes, out var order)) return;
                    if ((order.Step == ClassicCarrierStep.Quote || order.Step == ClassicCarrierStep.Confirm) &&
                        ((_net.FeaturesOf(peer) & ModFeatures.ClassicLanCarrierCheckout) == 0 ||
                         !AdvertiseLanCartCheckout(_net))) return;
                    ReceiveClassicCarrierOrder(order, actor, link.Account, peer);
                }
                else if (IsClientSession && _net.IsHostPeer(peer) && _lanHost?.Peer == peer &&
                    _lanHost.MatchesProfile(pair) && _lanHost.Session.World == _tradeWorld &&
                    (_net.HostModFeatures & ModFeatures.ClassicLanCarrierRecovery) != 0)
                {
                    var auth = _lanHost.Session;
                    if (auth.Authenticated)
                    {
                        if (auth.TryOpen(bytes, out var reply)) ReceiveClassicCarrierReply(reply);
                    }
                    else if (auth.ProveActor(bytes, out var proof))
                    {
                        if (!SendLanCartProof(auth, peer, proof)) ReportLanCartReconnect();
                    }
                    else if (auth.FinishActor(bytes)) _nextClassicCarrierStatus = 0f;
                }
            }
            catch (Exception error) { Plugin.Logger.LogWarning("[LAN cart] " + error.Message); }
        }

        private bool HasOtherLanCartLink(LanCartLink link)
        {
            foreach (var other in _lanGuests.Values)
                if (other != link && other.Account.Scope == link.Account.Scope) return true;
            return false;
        }

        private bool SendLanCartProof(ClassicLanCarrierAuth session, NetPeer peer, byte[] payload)
        {
            try
            {
                if (_net.TrySendClassicLanCart(peer, LanPacket(payload))) return true;
                session.Dispose();
                return false;
            }
            catch
            {
                session.Dispose();
                throw;
            }
        }

        private void SendLanCart(LanCartLink link, ClassicCarrierMessage message)
        {
            if (link == null || !link.MatchesProfile(Plugin.LanCartPair) ||
                SessionGateway.IsDedicatedActive || !_net.CanSendClassicLanCart(link.Peer)) return;
            try
            {
                // Both directions use an explicit connection, not Broadcast,
                // and recheck eligibility immediately before enqueueing.
                link.Session.TrySend(message, payload => _net.TrySendClassicLanCart(link.Peer, LanPacket(payload)));
            }
            catch (Exception error)
            {
                // The exact receipt/escrow remains durable even if the live
                // channel was lost. Rejoin instead of replaying a confirmation.
                Plugin.Logger.LogWarning("[LAN cart] " + error.Message);
                if (IsClientSession) ReportLanCartReconnect();
            }
        }

        private static void ReportLanCartReconnect() =>
            Runtime.CoopBehaviour.Notice("LAN cart connection interrupted. Rejoin to recover any pending fee.");

        internal void InvalidateLanCartProfile()
        {
            ClearLanCart();
            _classicCarrierClient = null;
            _nextClassicCarrierStatus = 0f;
        }

        private void ClearLanCart()
        {
            _lanHost?.Dispose();
            _lanHost = null;
            _lanPendingHost = null;
            foreach (var link in _lanGuests.Values) link.Dispose();
            _lanGuests.Clear();
        }
    }
}
