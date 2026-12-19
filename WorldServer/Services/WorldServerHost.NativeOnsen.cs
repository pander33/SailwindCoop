using System;
using System.IO;
using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        internal void HandleNativeOnsenPurchase(WorldClientSession session, WorldAdminEnvelopeMsg envelope, long now)
        {
            if (session.Stage != PeerJoinStage.Playing || !session.SupportsNativeOnsenPurchase || !Config.NativeOnsenPurchases ||
                !OnsenBuyIntent.TryRead(envelope, out var intent))
                return;

            if (session.NativeRescue?.HoldingWallet == true || session.NativeRescue?.WaitingForShore == true ||
                IsSharedCheckoutWalletRecovering(session.PlayerId))
            {
                // Do not debit, and do not send a normal wallet snapshot in the
                // middle of the native recovery's ordered wallet projection.
                _transport.SendToPeer(session.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered,
                    new OnsenBuyReply(intent, OnsenBuyStatus.RecoveryPending).Pack());
                return;
            }

            OnsenBuyReply reply;
            bool opened = false;
            if (IsDraining)
                reply = new OnsenBuyReply(intent, OnsenBuyStatus.Uncertain);
            else
            {
                try
                {
                    reply = Economy.BuyNativeOnsen(session.PlayerId, intent,
                        NativeOnsen104.InReach(session.Routing.RealPos), now, out opened);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException)
                {
                    // A failed flush/apply is ambiguous until replay; never
                    // tell a client to debit or to start a new local purchase.
                    EmitLog("Native onsen purchase could not be verified: " + ex.Message);
                    reply = new OnsenBuyReply(intent, OnsenBuyStatus.Uncertain);
                }
            }

            if (opened) BroadcastWalletStateToCrew(session.PlayerId);
            else SendPersonalWalletSnapshot(session);
            if (reply.Status == OnsenBuyStatus.Paid || reply.Status == OnsenBuyStatus.AlreadyOpen)
            {
                if (opened) _unlockedOnsenPaths.Add(NativeOnsen104.SitePath);
                var state = new SleepStateMsg
                {
                    Revision = 1, CycleActor = session.NetId, CycleId = 1, Phase = SleepPhase.Awake,
                    Requester = opened ? session.NetId : 0u, Reply = SleepReply.Applied, EntranceCommitted = true,
                    Entrance = new SleepAddress { Source = SleepSource.Onsen, Path = NativeOnsen104.SitePath },
                };
                foreach (var target in _sessionsById.Values)
                    if (target.Stage == PeerJoinStage.Playing && (opened || target == session))
                        _transport.SendToPeer(target.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, state);
            }

            // Only the requester gets the receipt. The market wallet snapshot
            // ahead of it already represents the sole authoritative debit.
            _transport.SendToPeer(session.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, reply.Pack());
        }
    }
}
