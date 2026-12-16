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
            internal ClassicCarrierAccount Account => Session.Authenticated
                ? ClassicCarrierAccount.Pair(Session.HostKey, Session.ActorKey) : default;
            public void Dispose() => Session.Dispose();
        }

        // Separate state per actual transport connection. The net ID is only
        // a routing hint and is never part of a persistent key or signature.
        private readonly Dictionary<uint, LanCartLink> _lanGuests = new Dictionary<uint, LanCartLink>();
        private LanCartLink _lanHost;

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
            if (_net.OverSteam || SessionGateway.IsDedicatedActive || !IsClientSession ||
                Plugin.LanCartPair == null || !_net.IsHostPeer(peer) ||
                (_net.HostModFeatures & ModFeatures.ClassicLanCarrierRecovery) == 0) return;
            if (_lanHost != null && _lanHost.Peer == peer && _lanHost.Session.World == _tradeWorld) return;
            _lanHost?.Dispose();
            _lanHost = null;
            _classicCarrierClient = null;
            try
            {
                if (!Plugin.LanCartPair.Start(_tradeWorld, null, out var session, out var hello)) return;
                _lanHost = new LanCartLink { Peer = peer, Session = session };
                SessionGateway.Send(_net, LanPacket(hello), DeliveryMethod.ReliableOrdered);
            }
            catch (Exception error) { Plugin.Logger.LogWarning("[LAN cart] " + error.Message); }
        }

        internal void OnClassicLanCart(WorldAdminEnvelopeMsg envelope, NetPeer peer)
        {
            if (_net == null || _net.OverSteam || SessionGateway.IsDedicatedActive || Plugin.LanCartPair == null ||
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
                    if (!_lanGuests.TryGetValue(actor, out var link))
                    {
                        if (bytes.Length != ClassicLanCarrierAuth.HelloBytes ||
                            !Plugin.LanCartPair.Start(HostTradeWorld(), bytes, out var session, out var challenge)) return;
                        _lanGuests.Add(actor, new LanCartLink { Session = session, Peer = peer });
                        SessionGateway.Send(_net, peer, LanPacket(challenge), DeliveryMethod.ReliableOrdered);
                        return;
                    }
                    if (link.Peer != peer || link.Session.World != HostTradeWorld()) return;
                    if (!link.Session.Authenticated)
                    {
                        if (!link.Session.FinishHost(bytes, out var ack)) return;
                        foreach (var other in _lanGuests.Values)
                            if (other != link && other.Account.Scope == link.Account.Scope)
                            {
                                link.Dispose();
                                return;
                            }
                        SessionGateway.Send(_net, peer, LanPacket(ack), DeliveryMethod.ReliableOrdered);
                        return;
                    }
                    if (!link.Session.TryOpen(bytes, out var order)) return;
                    if ((order.Step == ClassicCarrierStep.Quote || order.Step == ClassicCarrierStep.Confirm) &&
                        ((_net.FeaturesOf(peer) & ModFeatures.ClassicLanCarrierCheckout) == 0 ||
                         !AdvertiseLanCartCheckout(_net))) return;
                    ReceiveClassicCarrierOrder(order, actor, link.Account, peer);
                }
                else if (IsClientSession && _net.IsHostPeer(peer) && _lanHost?.Peer == peer &&
                    _lanHost.Session.World == _tradeWorld &&
                    (_net.HostModFeatures & ModFeatures.ClassicLanCarrierRecovery) != 0)
                {
                    var auth = _lanHost.Session;
                    if (auth.Authenticated)
                    {
                        if (auth.TryOpen(bytes, out var reply)) ReceiveClassicCarrierReply(reply);
                    }
                    else if (auth.ProveActor(bytes, out var proof))
                        SessionGateway.Send(_net, LanPacket(proof), DeliveryMethod.ReliableOrdered);
                    else auth.FinishActor(bytes);
                }
            }
            catch (Exception error) { Plugin.Logger.LogWarning("[LAN cart] " + error.Message); }
        }

        private void SendLanCart(LanCartLink link, ClassicCarrierMessage message)
        {
            if (link == null || _net.OverSteam || SessionGateway.IsDedicatedActive ||
                !link.Session.TrySeal(message, out var payload)) return;
            if (IsClientSession && _net.IsHostPeer(link.Peer))
                SessionGateway.Send(_net, LanPacket(payload), DeliveryMethod.ReliableOrdered);
            else if (SessionGateway.IsP2PHost(_net) && _net.CanPeerExchangeItems(link.Peer))
                SessionGateway.Send(_net, link.Peer, LanPacket(payload), DeliveryMethod.ReliableOrdered);
        }

        private void ClearLanCart()
        {
            _lanHost?.Dispose();
            _lanHost = null;
            foreach (var link in _lanGuests.Values) link.Dispose();
            _lanGuests.Clear();
        }
    }
}
