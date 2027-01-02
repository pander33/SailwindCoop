using System;
using System.Collections.Generic;
using System.IO;
using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    internal sealed class NativeShelfPreparedQuote
    {
        internal readonly NativeShelfCheckoutWire.Intent Intent;
        internal readonly NativeShelfOffer Offer;
        internal readonly uint Revision;
        internal readonly Guid Treasury;
        internal readonly long ExpiresAtLogicMs;

        internal NativeShelfPreparedQuote(NativeShelfCheckoutWire.Intent intent, NativeShelfOffer offer, uint revision, long now,
            Guid treasury = default)
        {
            Intent = intent; Offer = offer; Revision = revision; Treasury = treasury;
            ExpiresAtLogicMs = now + NativeShelfCheckoutWire.PreparedQuoteLeaseSeconds * 1000L;
        }

        internal bool Identifies(NativeShelfCheckoutWire.Intent purchase) =>
            Intent.Id == purchase.Id && Intent.Site == purchase.Site && Revision == purchase.ExpectedRevision &&
            Intent.Bubble == purchase.Bubble && Intent.Epoch == purchase.Epoch;

        internal bool CanStillCommit(Guid id, ushort site, long now) =>
            Intent.Id == id && Intent.Site == site && now <= ExpiresAtLogicMs;

        internal bool CanUse(NativeShelfCheckoutWire.Intent purchase, NativeShelfOffer current, long now,
            Guid treasury = default) => Matches(purchase, current, purchase.ExpectedRevision, now, treasury);

        internal bool Matches(NativeShelfCheckoutWire.Intent request, NativeShelfOffer current, uint revision,
            long now, Guid treasury) =>
            now <= ExpiresAtLogicMs && Treasury == treasury && Intent.Id == request.Id && Intent.Site == request.Site &&
            Intent.Bubble == request.Bubble && Intent.Epoch == request.Epoch && Revision == revision &&
            WorldServerHost.SameShelfTerms(Offer, current);
    }

    public sealed partial class WorldServerHost
    {
        // Staging is intentionally inert: the marker is not a switch for
        // unsurveyed retail data. A qualified provider must resolve both the
        // audited site and its current server-authored vanilla retail formula.
        internal Func<Guid, ushort, NativeShelfOffer> ResolveQualifiedNativeShelfOffer { get; set; }
        internal IReadOnlyList<ushort> QualifiedNativeShelfSites { get; set; } = Array.Empty<ushort>();
        partial void ConfigureNativeShelfPilot();

        private bool TryQualifiedNativeShelf(WorldClientSession session, ushort site, out NativeShelfOffer offer) =>
            TryQualifiedNativeShelf(session, site, ResolveQualifiedNativeShelfOffer, out offer);

        private bool TryQualifiedNativeShelf(WorldClientSession session, ushort site,
            Func<Guid, ushort, NativeShelfOffer> resolver, out NativeShelfOffer offer)
        {
            offer = null;
            if ((session.ModFeatures & NativeShelfCheckoutWire.ConflictingMods) != 0 ||
                resolver == null ||
                !VanillaShelfSites.IsNativeCheckoutSite(site) ||
                !VanillaShelfSites.TryGet(site, out int prefab, out Vector3 anchor) ||
                IsManagedConsumablePrefab(session, prefab))
                return false;
            offer = resolver(session.PlayerId, site);
            return offer != null && offer.IsValid && offer.Site == site && offer.Prefab == prefab &&
                NativeShelfGeometry.Same(offer.Anchor, anchor) &&
                Ports != null && !Ports.HasPortOverride(offer.Port) && Ports.TryGetPort(offer.Port, out _);
        }

        private bool CanActAtNativeShelf(WorldClientSession session, NativeShelfCheckoutWire.Intent intent,
            NativeShelfOffer offer) => CanActAtNativeShelf(session, intent, offer, ResolveQualifiedNativeShelfOffer);

        private bool CanActAtNativeShelf(WorldClientSession session, NativeShelfCheckoutWire.Intent intent,
            NativeShelfOffer offer, Func<Guid, ushort, NativeShelfOffer> resolver)
        {
            if (IsDraining || IsPaused || !session.ScopedGrantSent || session.Stage != PeerJoinStage.Playing ||
                session.AboardBoatIndex != 0 || session.PendingTeleportVesselId != Guid.Empty ||
                session.NativeRescue?.HoldingWallet == true || session.NativeRescue?.WaitingForShore == true ||
                IsSharedCheckoutWalletRecovering(session.PlayerId) ||
                !TryQualifiedNativeShelf(session, intent.Site, resolver, out var current) || !SameShelfTerms(offer, current) ||
                !_sessionsById.TryGetValue(session.SessionId, out var live) || !ReferenceEquals(live, session) ||
                !Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out var bubble) ||
                bubble.BubbleId != intent.Bubble || bubble.BubbleEpoch != intent.Epoch ||
                session.Routing.BubbleEpoch != intent.Epoch || !bubble.MemberNetIds.Contains(session.NetId) ||
                !IsFiniteInternal(session.Routing.RealPos) ||
                (session.Routing.RealPos - current.Anchor).sqrMagnitude > 12f * 12f ||
                !Ports.FindNearestPort(session.Routing.RealPos, out var port, out _) || port.PortIndex != current.Port)
                return false;
            return Config.ShopsOpenAtNight || current.IsOpenAt(Database.TimeOfDay, session.Routing.RealPos.x);
        }

        internal static bool SameShelfTerms(NativeShelfOffer prior, NativeShelfOffer current) =>
            prior != null && current != null &&
            prior.Site == current.Site && prior.Port == current.Port && prior.Prefab == current.Prefab &&
            prior.Currency == current.Currency && prior.Debit == current.Debit && prior.DayOnly == current.DayOnly &&
            prior.Scene == current.Scene && prior.Anchor.Equals(current.Anchor) && prior.Rotation.Equals(current.Rotation) &&
            prior.Health.Equals(current.Health) && prior.Amount.Equals(current.Amount) &&
            prior.Reputation == current.Reputation && prior.Fx.Equals(current.Fx);

        private Guid CurrentNativeShelfTreasury(Guid player)
        {
            if (!Database.Players.TryGetValue(player, out var profile)) return Guid.Empty;
            Economy.ResolveActiveWallet(profile, out var crew);
            return crew?.CrewId ?? Guid.Empty;
        }

        internal void HandleNativeShelfCheckout(WorldClientSession session, WorldAdminEnvelopeMsg message, long now, long logicNow)
        {
            if (!RequiresScopedAuthorityV1 || !NativeShelfCheckoutWal.IsEnabled(Database) || !session.SupportsNativeShelfCheckout ||
                session.Stage != PeerJoinStage.Playing || !session.ScopedGrantSent ||
                !NativeShelfCheckoutWire.TryIntent(message, out var intent))
                return;

            var statusLookup = intent.ExpectedRevision == NativeShelfCheckoutWire.StatusRevision;
            var quote = intent.ExpectedRevision == NativeShelfCheckoutWire.QuoteRevision;
            NativeShelfOffer offer = null;
            if (!statusLookup && !TryQualifiedNativeShelf(session, intent.Site, out offer)) offer = null;
            OperationReceiptMsg receipt;
            ItemRecord committed;
            try
            {
                receipt = Economy.NativeShelfCheckout(session.PlayerId, intent, offer, now,
                    () => CanActAtNativeShelf(session, intent, offer) &&
                          (quote || session.PreparedNativeShelfQuote?.CanUse(intent, offer, logicNow,
                              CurrentNativeShelfTreasury(session.PlayerId)) == true),
                    out committed, originalQuoteKnown: session.PreparedNativeShelfQuote?.Identifies(intent) == true,
                    quoteStillActive: statusLookup && session.PreparedNativeShelfQuote?.CanStillCommit(
                        intent.Id, intent.Site, logicNow) == true);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException)
            {
                // In doubt, leave the original request pending for status after
                // recovery. A failed flush/apply is not proof of no purchase.
                EmitLog("Native shelf checkout could not be verified: " + ex.Message);
                return;
            }

            if (quote && receipt.Status == (byte)OperationReceiptStatus.Applied &&
                NativeShelfCheckoutWire.TryProjection(receipt.ResultPayload, out var projection))
            {
                var oldQuote = session.PreparedNativeShelfQuote;
                Guid treasury = CurrentNativeShelfTreasury(session.PlayerId);
                if (oldQuote?.Intent.Id != intent.Id)
                    session.PreparedNativeShelfQuote = new NativeShelfPreparedQuote(intent, offer, projection.Revision, logicNow, treasury);
                else if (!oldQuote.Matches(intent, offer, projection.Revision, logicNow, treasury))
                {
                    // A retry of the original quote cannot silently renew it
                    // or substitute a new price behind an existing confirm UI.
                    receipt.Status = (byte)OperationReceiptStatus.Conflict;
                    receipt.ResultPayload = System.Text.Encoding.UTF8.GetBytes("Shelf quote expired or changed. Request a new quote.");
                }
            }

            if (committed != null)
            {
                session.PreparedNativeShelfQuote = null;
                if (Database.Items.TryGetValue(committed.ItemId, out var item) && ReferenceEquals(item, committed) &&
                    item.Placement == ItemPlacementKind.WorldShore)
                    PublishScopedPluginItemSpawn(item, null, BuildDirectItemSpawnMsg(item, null));
                BroadcastWalletStateToCrew(session.PlayerId);
                var packet = BuildNativeShelfStock(intent.Site, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                // The pilot has six tiny public rows. Deliver them globally so
                // a ship arriving in port after the sale sees the same cooldown.
                // The actual item spawn stays shore-scoped and the receipt private.
                foreach (var peer in new List<WorldClientSession>(_sessionsById.Values))
                {
                    if (!peer.SupportsNativeShelfCheckout) continue;
                    if (peer.Stage == PeerJoinStage.LoadingBootstrap)
                        EnqueueCatchUp(peer, PeerExt.MarketChannel, packet);
                    else if (peer.Stage == PeerJoinStage.Playing || peer.Stage == PeerJoinStage.WaitingCatchUpAck)
                        _transport.SendToPeer(peer.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, packet);
                }
            }
            else if (receipt.Status == (byte)OperationReceiptStatus.DuplicateCached &&
                     session.NativeRescue?.HoldingWallet != true && session.NativeRescue?.WaitingForShore != true &&
                     !IsSharedCheckoutWalletRecovering(session.PlayerId))
                SendPersonalWalletSnapshot(session);

            if (committed == null && (receipt.Status == (byte)OperationReceiptStatus.Applied ||
                receipt.Status == (byte)OperationReceiptStatus.DuplicateCached))
                _transport.SendToPeer(session.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered,
                    BuildNativeShelfStock(intent.Site, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));

            _transport.SendToPeer(session.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered,
                NativeShelfCheckoutWire.EncodeResult(receipt));
        }

        private WorldAdminEnvelopeMsg BuildNativeShelfStock(ushort site, long now)
        {
            var state = NativeShelfCheckoutWal.ReadStock(Database, site);
            return NativeShelfCheckoutWire.EncodeStock(new NativeShelfCheckoutWire.Stock(site, state.Revision, state.ReadyUtcMs, now));
        }

        private void SendNativeShelfStockBaseline(WorldClientSession session)
        {
            if (!NativeShelfCheckoutWal.IsEnabled(Database) || !session.SupportsNativeShelfCheckout || !session.ScopedGrantSent) return;
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (ushort site in QualifiedNativeShelfSites)
            {
                // Show committed cooldowns from any location, even outside
                // trading hours or after the retail quote has changed.
                if (!VanillaShelfSites.IsNativeCheckoutSite(site)) continue;
                var state = NativeShelfCheckoutWal.ReadStock(Database, site);
                if (state.Revision == 0) continue;
                _transport.SendToPeer(session.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered,
                    NativeShelfCheckoutWire.EncodeStock(new NativeShelfCheckoutWire.Stock(site, state.Revision, state.ReadyUtcMs, now)));
            }
        }

        internal bool BlocksUntrustedNativeShelfTaken(ShopTakenMsg message)
        {
            if (!NativeShelfCheckoutWal.IsEnabled(Database)) return false;
            // Do not publish a legacy sight for a catalogue item anywhere it
            // could affect server-owned pilot stock on an ordinary client.
            // Match all candidates, even when strict quote geometry is ambiguous.
            foreach (ushort site in VanillaShelfSites.NativeCheckoutSites)
                if (VanillaShelfSites.TryGet(site, out int prefab, out Vector3 anchor) &&
                    prefab == message.PrefabIndex && NativeShelfGeometry.MayAffectLegacyShelf(message.Pos, anchor))
                    return true;
            return false;
        }
    }
}
