using System;
using System.Collections.Generic;
using System.IO;
using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class ServerModCompatCoordinator
    {
        // A live route to the simulator which actually received a buy. This is
        // NOT a durable receipt: native pet spawning and the wallet delta are
        // still separate legacy operations. Missing evidence is unknown.
        private sealed class PetPurchaseAdmission
        {
            internal Guid Player, LeaderPlayer;
            internal uint LeaderSession, LeaderNetId;
            internal long Order;
        }

        private readonly Dictionary<Guid, PetPurchaseAdmission> _petPurchaseAdmissions =
            new Dictionary<Guid, PetPurchaseAdmission>();

        private static bool PetPurchaseIdentity(byte[] frame, out Guid world, out Guid purchase)
        {
            world = purchase = Guid.Empty;
            if (frame == null || frame.Length < 41) return false;
            var bytes = new byte[16];
            Buffer.BlockCopy(frame, 9, bytes, 0, bytes.Length);
            world = new Guid(bytes);
            Buffer.BlockCopy(frame, 25, bytes, 0, bytes.Length);
            purchase = new Guid(bytes);
            return world != Guid.Empty && purchase != Guid.Empty;
        }

        private bool IsPetPurchaseWorld(Guid world)
        {
            if (!PurchaseWorldFrame(_petDogPurchaseWorldData)) return false;
            var bytes = new byte[16];
            Buffer.BlockCopy(_petDogPurchaseWorldData, 9, bytes, 0, bytes.Length);
            return new Guid(bytes) == world;
        }

        private void SendCanonicalPetPurchaseWorld(IWorldServerTransport transport, uint session)
        {
            if (PurchaseWorldFrame(_petDogPurchaseWorldData) && session != 0)
                transport?.SendToPeer(session, PeerExt.ChannelFor(MsgType.PetState), DeliveryMethod.ReliableOrdered,
                    new PetStateMsg { Data = (byte[])_petDogPurchaseWorldData.Clone() });
        }

        private void ForgetPetPurchaseTargets(Guid purchase)
        {
            string suffix = ":" + purchase.ToString("N");
            foreach (string key in new List<string>(_petPurchaseTargets.Keys))
                if (key.EndsWith(suffix, StringComparison.Ordinal)) _petPurchaseTargets.Remove(key);
        }

        // Called on the authenticated WorldServer request path, not for untrusted
        // client-provided player ids. The old wire has no stable receipt or wallet
        // op id. Only the original simulator can know the outcome of an old buy.
        internal bool AdmitPetPurchaseRequest(PetRequestMsg message, ModCompatSenderContext buyer,
            ModCompatSenderContext leader, IWorldServerTransport transport, DeliveryMethod delivery)
        {
            byte[] frame = message?.Data;
            if (frame == null || frame.Length == 0) return false;
            byte kind = frame[0];
            if (delivery != DeliveryMethod.ReliableOrdered ||
                (kind == 15 ? frame.Length != 62 : kind != 18 || frame.Length != 41) ||
                !PetPurchaseIdentity(frame, out Guid world, out Guid purchase) ||
                buyer == null || leader == null || !buyer.IsPlaying || !leader.IsPlaying ||
                buyer.PlayerId == Guid.Empty || leader.PlayerId == Guid.Empty ||
                (buyer.ModFeatures & ModFeatures.FurstMate) == 0 || (leader.ModFeatures & ModFeatures.FurstMate) == 0 ||
                !leader.IsBubbleLeader || buyer.BubbleId != leader.BubbleId || buyer.BubbleId == 0) return false;
            if (!IsPetPurchaseWorld(world))
            {
                SendCanonicalPetPurchaseWorld(transport, buyer.SessionId);
                return false;
            }

            if (!_petPurchaseAdmissions.TryGetValue(purchase, out var admission))
            {
                if (kind != 15) return false; // unknown after restart / eviction is not a failure
                if (_petPurchaseAdmissions.Count >= MaxPendingRequesters)
                {
                    Guid oldest = Guid.Empty;
                    long order = long.MaxValue;
                    foreach (var existing in _petPurchaseAdmissions)
                        if (existing.Value.Order < order) { oldest = existing.Key; order = existing.Value.Order; }
                    if (oldest == Guid.Empty) return false;
                    _petPurchaseAdmissions.Remove(oldest);
                    ForgetPetPurchaseTargets(oldest);
                }
                admission = new PetPurchaseAdmission { Player = buyer.PlayerId, LeaderPlayer = leader.PlayerId,
                    LeaderSession = leader.SessionId, LeaderNetId = leader.NetId };
                _petPurchaseAdmissions.Add(purchase, admission);
            }
            if (admission.Player != buyer.PlayerId || admission.LeaderSession == 0 ||
                admission.LeaderSession != leader.SessionId || admission.LeaderNetId != leader.NetId ||
                admission.LeaderPlayer != leader.PlayerId) return false;
            admission.Order = ++_requesterOrder;

            // A rejoin of the same authenticated buyer can replace its query
            // route, but an unrelated buyer cannot steal an outstanding result.
            ForgetPetPurchaseTargets(purchase);
            RecordPetPurchaseRequester(buyer.BubbleId, purchase, buyer.SessionId, buyer.NetId);
            return true;
        }

        private void RetirePetPurchaseSimulator(uint netId)
        {
            foreach (var entry in _petPurchaseAdmissions)
                if (entry.Value.LeaderNetId == netId)
                {
                    // A reused net/session id cannot revive an old simulator's
                    // admission; retain its bounded tombstone until retirement.
                    entry.Value.LeaderSession = 0;
                    ForgetPetPurchaseTargets(entry.Key);
                }
        }

        private bool TryGetPetPurchaseReplyOwner(PetStateMsg message, ModCompatSenderContext leader,
            out PetPurchaseAdmission admission)
        {
            admission = null;

            if (!PetPurchaseIdentity(message.Data, out Guid world, out Guid purchase) || !IsPetPurchaseWorld(world) ||
                !_petPurchaseAdmissions.TryGetValue(purchase, out admission) || admission.LeaderSession == 0 ||
                admission.LeaderSession != leader.SessionId || admission.LeaderNetId != leader.NetId ||
                admission.LeaderPlayer != leader.PlayerId) return false;
            try
            {
                using var reader = new BinaryReader(new MemoryStream(message.Data, false));
                reader.BaseStream.Position = 41;
                bool success = reader.ReadBoolean();
                string result = reader.ReadString();
                if (reader.BaseStream.Position != reader.BaseStream.Length) return false;
                // Older p158 clients synthesize this exact negative result for a
                // missing journal entry. It is not a witnessed purchase decline.
                // Keep compatibility with real failures; do not refund an unknown.
                return FurstMatePurchaseOutcome.IsWitnessed(success, result);
            }
            catch (Exception e) when (e is IOException || e is FormatException || e is ArgumentException) { return false; }
        }
    }
}
