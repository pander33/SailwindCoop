using System;
using System.Collections.Generic;
using System.Linq;
using LiteNetLib.Utils;
using SailwindCoop.Net;

namespace ProtocolSmoke
{
    internal static partial class Program
    {
        private static void TestScrollPresentationCapability(List<string> failures)
        {
            void Check(bool ok, string detail) { if (!ok) failures.Add("Scroll presentation capability: " + detail); }
            byte[] Write(INetMessage msg) => Protocol.Write(msg).CopyData();
            INetMessage Read(byte[] data) => Protocol.ReadBody((MsgType)data[0], new NetDataReader(data, 1, data.Length));
            bool Preserved(byte[] data) => Read(data) is INetMessage decoded && Write(decoded).SequenceEqual(data);
            var scrollTag = new byte[] { (byte)'W', (byte)'S', (byte)'P', (byte)'1' };
            var hello = new HelloExtMsg
            {
                RequestedMode = 1 | HelloExtMsg.ModeFlagWorldContent, ProtocolVersion = Protocol.Version,
                CoreFeatures = HelloExtClientFeatures.ScopedItemStreamsV1,
                NativeDomains = NativeDomainContract.Charts,
            };
            var legacyProof = Write(hello);
            var newProof = legacyProof.Concat(scrollTag).ToArray();
            Check(Preserved(legacyProof), "new client/server must retain the old authenticated proof byte-for-byte.");
            Check(Preserved(newProof), "an offered WSP1 after NCP1 must survive the authenticated proof.");
            var adminTag = new byte[] { (byte)'A', (byte)'W', (byte)'B', (byte)'1' };
            var bothProofs = newProof.Concat(adminTag).ToArray();
            Check(Preserved(bothProofs) && Read(bothProofs) is HelloExtMsg both && both.WorldContentScrollPresentation && both.AdminWorkbenchV1,
                "AWB1 must follow WSP1 without changing its bytes.");
            Check(Read(legacyProof.Concat(adminTag).Concat(scrollTag).ToArray()) == null, "reordered AWB1/WSP1 accepted.");
            Check(Read(bothProofs.Concat(adminTag).ToArray()) == null, "duplicate AWB1 accepted.");
            var boatTag = new byte[] { (byte)'B', (byte)'S', (byte)'R', (byte)'1' };
            var allProofs = legacyProof.Concat(boatTag).Concat(scrollTag).Concat(adminTag).ToArray();
            Check(Preserved(allProofs) && Read(allProofs) is HelloExtMsg all && all.StampedBoatState && all.WorldContentScrollPresentation && all.AdminWorkbenchV1,
                "BSR1, WSP1 and AWB1 must keep their independent meaning and canonical order on protocol 153.");
            Check(Read(newProof.Concat(boatTag).Concat(adminTag).ToArray()) == null, "reordered WSP1/BSR1/AWB1 accepted.");
            for (int i = 1; i < adminTag.Length; ++i)
                Check(Read(newProof.Concat(adminTag.Take(i)).ToArray()) == null, "truncated AWB1 accepted.");
            hello.NativeDomains = NativeDomainContract.None;
            Check(Preserved(Write(hello).Concat(scrollTag).ToArray()), "WSP1 must not require NCP1 when no native profile was negotiated.");
            Check(Read(newProof.Concat(scrollTag).ToArray()) == null, "duplicate WSP1 accepted.");
            Check(Read(newProof.Concat(new byte[] { 0 }).ToArray()) == null, "trailing proof byte accepted.");
            for (int i = 1; i < scrollTag.Length; ++i)
                Check(Read(legacyProof.Concat(scrollTag.Take(i)).ToArray()) == null, "truncated WSP1 accepted.");
            var oldNcp1 = legacyProof.Skip(legacyProof.Length - 5).ToArray();
            Check(Read(Write(hello).Concat(scrollTag).Concat(oldNcp1).ToArray()) == null, "reordered NCP1/WSP1 accepted.");
            hello.RequestedMode = 0;
            Check(Read(Write(hello).Concat(scrollTag).ToArray()) == null, "unauthenticated probe accepted a proof trailer.");

            // Exercise the same predicates used by the challenge, proof and grant handlers.
            foreach (bool newClient in new[] { false, true })
            foreach (bool newServer in new[] { false, true })
            foreach (bool catalog in new[] { false, true })
            {
                var challenge = new HelloExtAckMsg
                {
                    Mode = 0, ServerFlags = catalog ? (uint)HelloExtServerFlags.WorldContent : 0,
                    WorldContentScrollPresentation = newServer && catalog,
                };
                var offer = (HelloExtAckMsg)Read(Write(challenge));
                bool clientEcho = newClient && offer.OffersWorldContentScrollPresentation;
                var proof = new HelloExtMsg
                {
                    ProtocolVersion = Protocol.Version, RequestedMode = (byte)(catalog ? (1 | HelloExtMsg.ModeFlagWorldContent) : 1),
                    CoreFeatures = HelloExtClientFeatures.ScopedItemStreamsV1,
                };
                var oldWire = Write(proof);
                proof.WorldContentScrollPresentation = clientEcho;
                var proofWire = Write(proof);
                var decodedProof = (HelloExtMsg)Read(proofWire);
                bool paired = newServer && newClient && catalog;
                Check(proofWire.SequenceEqual(paired ? oldWire.Concat(scrollTag) : oldWire) &&
                    decodedProof.RequestsWorldContentScrollPresentation == paired,
                    "an unpaired peer received WSP1 or a paired peer missed it.");
                var grant = new HelloExtAckMsg { Mode = 1, WorldEpoch = 5, ServerFlags = challenge.ServerFlags };
                var oldGrant = Write(grant);
                grant.WorldContentScrollPresentation = offer.OffersWorldContentScrollPresentation && decodedProof.RequestsWorldContentScrollPresentation;
                var grantWire = Write(grant);
                var decodedGrant = (HelloExtAckMsg)Read(grantWire);
                Check(grantWire.SequenceEqual(oldGrant) == !paired && decodedGrant.MatchesScrollPresentationGrant(clientEcho),
                    "mixed-version pair received a changed grant or failed compatible fallback.");
                grant.WorldContentScrollPresentation = !grant.WorldContentScrollPresentation;
                Check(!grant.MatchesScrollPresentationGrant(clientEcho), "server changed a grant after the proof.");
            }

            // Even a manually set feature cannot emit/accept WSP1 without the authenticated World Content mode.
            hello.WorldContentScrollPresentation = true;
            foreach (byte mode in new byte[] { 0, 1, HelloExtMsg.ModeFlagWorldContent })
            {
                hello.RequestedMode = mode;
                byte[] plain = Write(hello);
                Check(Read(plain) is HelloExtMsg noScroll && !noScroll.WorldContentScrollPresentation &&
                    Read(plain.Concat(scrollTag).ToArray()) == null, "proof without world content/authentication enabled scrolls.");
            }
            var invalid = new HelloExtAckMsg { Mode = 0, WorldContentScrollPresentation = true };
            Check(!invalid.OffersWorldContentScrollPresentation, "offer without world content was accepted.");
            invalid.Mode = 1;
            Check(!invalid.MatchesScrollPresentationGrant(true), "grant without world content was accepted.");

            foreach (byte mode in new byte[] { 0, 1 })
            {
                var oldAck = new HelloExtAckMsg
                {
                    Mode = mode, WorldEpoch = 5, NativeRescueV2 = true, HandTransfersV1 = true, CanonicalMissionAcceptV1 = true,
                    PreparedMissionHistory = true, AtomicNativeShipyardV1 = true, NativeShipyardLeaseContinuity = true,
                    NativeOnsenPurchaseV1 = true, ScopedItemStreamsV1 = true, DedicatedCaulkV1 = true, NativeConsumptionV1 = true,
                    AtomicNativeWaterV1 = true, AtomicStarterSetV1 = true, DeckCharts = true, NativeShelfCheckoutV1 = true,
                    CompleteNativeConsumption = true, NativeWaterReceiptV3 = true, NativeDomainContracts = true,
                };
                byte[] old = Write(oldAck);
                ushort oldCount = (ushort)(mode == 0 ? 15 : 16);
                int countPos = old.Length - (oldCount + 1) * sizeof(ushort);
                Check(BitConverter.ToUInt16(old, countPos) == oldCount, "legacy CAP1 count changed.");
                byte[] Add(byte[] prior, ushort id)
                {
                    var next = prior.Concat(BitConverter.GetBytes(id)).ToArray();
                    ++next[countPos]; // little-endian CAP1 count (bounded to 17).
                    return next;
                }
                var negotiated = Add(old, 25);
                // Old readers ignore unknown ID 25 in a sorted challenge of <=16.
                // Simulate the frozen legacy structural limits separately from the upgraded decoder.
                bool LegacyFits(byte[] frame)
                {
                    var count = BitConverter.ToUInt16(frame, countPos);
                    if (count == 0 || count > 16 || frame.Length != countPos + 2 + count * 2) return false;
                    ushort last = 0;
                    for (int i = 0; i < count; ++i)
                    {
                        ushort id = BitConverter.ToUInt16(frame, countPos + 2 + i * 2);
                        if (id <= last) return false;
                        last = id;
                    }
                    return true;
                }
                Check(LegacyFits(old) && LegacyFits(negotiated) == (mode == 0), "mixed-version CAP1 size contract failed.");
                oldAck.WorldContentScrollPresentation = true;
                var parsed = Read(negotiated) as HelloExtAckMsg;
                Check(Write(oldAck).SequenceEqual(negotiated) && parsed?.WorldContentScrollPresentation == true,
                    "CAP1/25 must survive " + (mode == 0 ? "the 16-ID challenge." : "the 17-ID negotiated grant."));
                Check(Read(old) is HelloExtAckMsg legacy && !legacy.WorldContentScrollPresentation, "legacy grant/challenge rejected.");
                if (mode == 1) Check(Read(Add(old, 45)) == null, "17th ID accepted without an explicit negotiated scroll grant.");
                var boundedUnknown = (byte[])old.Clone(); boundedUnknown[boundedUnknown.Length - 2] = 45;
                Check(Read(boundedUnknown) is HelloExtAckMsg, "unknown sorted capability within legacy bounds rejected.");
                var bad = (byte[])negotiated.Clone(); bad[bad.Length - 2] = 24;
                Check(Read(bad) == null, "duplicate/unordered CAP1 ID accepted.");
                Check(Read(negotiated.Take(negotiated.Length - 1).ToArray()) == null, "incomplete CAP1 count accepted.");
                Check(Read(Add(negotiated, 26)) == null, "phase-specific capability count limit exceeded.");
                Check(Read(Add(negotiated, 45)) == null, "unknown capability cannot increase the extended count limit.");
                // CAP1/27 extends a mode-one grant only after its own explicit echo.
                var withAdmin = Add(mode == 0 ? old : negotiated, 27);
                oldAck.WorldContentScrollPresentation = mode == 1;
                oldAck.AdminWorkbenchV1 = true;
                var parsedAdmin = Read(withAdmin) as HelloExtAckMsg;
                Check(Write(oldAck).SequenceEqual(withAdmin) && parsedAdmin?.AdminWorkbenchV1 == true &&
                    parsedAdmin.WorldContentScrollPresentation == (mode == 1), "CAP1/27 roundtrip and sorted order.");
                Check(LegacyFits(withAdmin) == (mode == 0), "AWB1 challenge must fit old readers; extended grant follows negotiation.");
                Check(Read(Add(withAdmin, 45)) == null, "no extra unknown ID beyond the negotiated limit.");
                if (mode == 0)
                {
                    // The actual server challenge never advertises authenticated-only
                    // hand transfer, mission accept or mission history flags. Both new
                    // optional offers plus WSP1 still fit the 16-entry legacy reader.
                    oldAck.HandTransfersV1 = oldAck.CanonicalMissionAcceptV1 = false;
                    oldAck.StampedBoatState = oldAck.WorldContentScrollPresentation = true;
                    var allOffers = Write(oldAck);
                    var actual = Read(allOffers) as HelloExtAckMsg;
                    Check(BitConverter.ToUInt16(allOffers, allOffers.Length - 34) == 16 && actual?.StampedBoatState == true &&
                        actual.AdminWorkbenchV1 && actual.WorldContentScrollPresentation, "all mode-zero offers must fit legacy CAP1 count 16.");
                }
            }
        }
    }
}
