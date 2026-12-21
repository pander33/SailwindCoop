#if EMBEDDED_OWNER_UNITY_QA
using System;
using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.Runtime
{
    // Descriptor only, not a received packet, verified identity or grant.
    // These are exact object references, inaccessible across game processes.
    internal sealed class EmbeddedUnityClientOfferCapture
    {
        internal readonly object Link;
        private readonly object _incomingPeer;
        private readonly long _ticket;
        internal readonly EmbeddedUnityOfferDescriptor Description;

        internal EmbeddedUnityClientOfferCapture(object link, object incomingPeer, long ticket,
            EmbeddedUnityOfferDescriptor description)
        {
            Link = link; _incomingPeer = incomingPeer; _ticket = ticket; Description = description;
        }

        internal bool Matches(object link, object incomingPeer, long ticket) =>
            link != null && incomingPeer != null && ticket > 0L && ReferenceEquals(Link, link) &&
            ReferenceEquals(_incomingPeer, incomingPeer) && _ticket == ticket && Description != null;
    }

    public sealed partial class EmbeddedHostController
    {
        // Read-only freshness within the synchronous receive callback. Do not
        // close the host or reenter the client while it compares a manifest.
        internal bool IsPrivateUnityQaOfferLinkObservable(PrivateQaOwnerLink link) =>
            link != null && ReferenceEquals(_unityQaOwnerLink, link) &&
            ReferenceEquals(_unityQaWholeAttempt, link.Attempt) && IsCurrentUnityQaOwner(link.Preparation) &&
            link.Attempt.IsObservable(link.Preparation);

        internal EmbeddedUnityClientOfferCapture CapturePrivateUnityQaIncomingOffer(DedicatedClientSession client,
            long ticket, NetPeer incomingPeer, ModManifestMsg offer)
        {
            try
            {
                var link = _unityQaOwnerLink;
                if (!IsPrivateUnityQaOfferLinkObservable(link) || client == null ||
                    !ReferenceEquals(link.Preparation.Client, client) || ticket != link.Ticket ||
                    client.State != DedicatedClientState.CheckingMods ||
                    !ReferenceEquals(client.PrivateQaIncomingManifestPeer, incomingPeer) ||
                    !client.MatchesPrivateQaOwnerClientEndpoint(ticket, link.Port, link.Preparation.Pin, incomingPeer) ||
                    !_startCandidates.TryReadUnityQaOrdinaryOfferWitness(link.Preparation.Candidate, link.Port, out var witness))
                    return null;
                var shape = EmbeddedUnityOfferDescriptor.CaptureComparableDescription(offer, witness);
                if (shape == null || !IsPrivateUnityQaOfferLinkObservable(link) ||
                    !client.MatchesPrivateQaOwnerClientEndpoint(ticket, link.Port, link.Preparation.Pin, incomingPeer))
                    return null;
                return new EmbeddedUnityClientOfferCapture(link, incomingPeer, ticket, shape);
            }
            catch (Exception) { return null; } // Never affect ordinary comparison or admission.
        }

        // Diagnostic match after the ordinary published route pair. Proves
        // equality of canonical descriptions only, not raw datagram contents,
        // new permissions, provenance, or a separately witnessed live run.
        internal bool HasPrivateUnityQaMatchingCanonicalOffers(PrivateQaOwnerLink link)
        {
            if (!TryReadPrivateUnityQaRoutePair(link, out var published) ||
                !link.Preparation.Client.TryReadPrivateQaComparedOffer(link, published, out var local)) return false;
            var server = _startCandidates.ReadUnityQaOrdinaryOfferSendReturned(link.Preparation.Candidate, published);
            return server != null && local.SameDescription(server.Description) &&
                ReferenceEquals(_unityQaOwnerLink, link) &&
                CanAdvancePrivateUnityQaOrdinary(link.Preparation, link.Attempt) &&
                link.Preparation.Client.TryReadPrivateQaComparedOffer(link, published, out var current) &&
                ReferenceEquals(local, current);
        }
    }
}
#endif
