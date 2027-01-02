using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private bool IsActiveTeamCrew(Guid crewId)
        {
            if (Config.IsSingleCrewMode || crewId == Guid.Empty)
                return false;
            return Database.Crews.TryGetValue(crewId, out CrewRecord c) &&
                   c != null &&
                   (c.IsExplicitTeam || c.MemberPlayerIds.Count > 1);
        }

        private void HandleDiceRequest(WorldClientSession session, DiceRequestMsg diceReq, long wallNowMs)
        {
            if (session.Stage != PeerJoinStage.Playing ||
                !IsFinite(diceReq.X) || !IsFinite(diceReq.Y) || !IsFinite(diceReq.Z) || !IsFinite(diceReq.Yaw))
                return;

            if (diceReq.Action == DiceAction.RequestBaseline)
            {
                SendBubbleDiceBaselineToSession(session, session.Routing.BubbleId);
                return;
            }

            long logicNowMs = CurrentLogicMs();
            if (Dice.HandleRequest(session.PlayerId, session.NetId, session.PlayerName, session.Routing.BubbleId, diceReq, wallNowMs, out uint tableId, out uint displacedBubbleId, logicNowMs, out List<Guid> refundedPlayerIds) &&
                tableId != 0)
            {
                bool syncWallets =
                    diceReq.Action == DiceAction.Ready ||
                    diceReq.Action == DiceAction.Start ||
                    diceReq.Action == DiceAction.Roll ||
                    diceReq.Action == DiceAction.Bank ||
                    diceReq.Action == DiceAction.LiarChallenge ||
                    diceReq.Action == DiceAction.CancelVote ||
                    diceReq.Action == DiceAction.Remove ||
                    diceReq.Action == DiceAction.Leave;
                BroadcastDiceTableState(session.Routing.BubbleId, tableId, syncWallets, sendBaseline: diceReq.Action == DiceAction.Place);
                if (refundedPlayerIds != null)
                {
                    for (int i = 0; i < refundedPlayerIds.Count; i++)
                    {
                        if (_onlineSessionByPlayerId.TryGetValue(refundedPlayerIds[i], out uint rSessId) &&
                            _sessionsById.TryGetValue(rSessId, out WorldClientSession rSess) &&
                            rSess.Stage == PeerJoinStage.Playing)
                        {
                            SendPersonalWalletSnapshot(rSess);
                        }
                    }
                }
                if (displacedBubbleId != 0 && displacedBubbleId != session.Routing.BubbleId &&
                    Clusterer.CurrentBubbles.TryGetValue(displacedBubbleId, out ActiveBubble displacedBubble))
                {
                    uint[] displacedTables = Dice.GetBubbleTableIds(displacedBubbleId);
                    var displacedBaseline = new DiceBaselineMsg { Revision = Dice.MaxRevision, Tables = displacedTables };
                    for (int i = 0; i < displacedBubble.MemberNetIds.Count; i++)
                    {
                        if (_sessionsByNetId.TryGetValue(displacedBubble.MemberNetIds[i], out WorldClientSession dSess) &&
                            dSess.Stage == PeerJoinStage.Playing)
                        {
                            _transport.SendToPeer(dSess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, displacedBaseline);
                        }
                    }
                }
                Dice.PurgeIfRemoved(tableId);
            }
            else
            {
                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new DiceResultMsg
                {
                    RequestId = diceReq.RequestId,
                    Result = DiceResultKind.ResyncNeeded,
                });
            }
        }

        private void SendBubbleDiceBaselineToSession(WorldClientSession sess, uint bubbleId)
        {
            if (sess == null || sess.Stage != PeerJoinStage.Playing) return;
            uint[] tableIds = Dice.GetBubbleTableIds(bubbleId);
            uint maxRev = Dice.MaxRevision;
            for (int i = 0; i < tableIds.Length; i++)
            {
                DiceStateMsg st = Dice.BuildStateForViewer(tableIds[i], sess.PlayerId);
                if (st == null) continue;
                if (st.Revision > maxRev) maxRev = st.Revision;
                _transport.SendToPeer(sess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, st);
            }
            _transport.SendToPeer(sess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new DiceBaselineMsg
            {
                Revision = maxRev,
                Tables = tableIds,
            });
            SendDiceHistoryToSession(sess);
        }

        private void BroadcastDiceTableState(uint bubbleId, uint tableId, bool syncSeatedWallets, bool sendBaseline = false)
        {
            List<Guid> seatedPlayers = null;
            if (syncSeatedWallets)
                Dice.TryGetTableInfo(tableId, out _, out seatedPlayers);

            uint[] baselineIds = sendBaseline ? Dice.GetBubbleTableIds(bubbleId) : null;
            if (Clusterer.CurrentBubbles.TryGetValue(bubbleId, out ActiveBubble bubble))
            {
                for (int i = 0; i < bubble.MemberNetIds.Count; i++)
                {
                    if (!_sessionsByNetId.TryGetValue(bubble.MemberNetIds[i], out WorldClientSession mSess) ||
                        mSess.Stage != PeerJoinStage.Playing)
                        continue;

                    DiceStateMsg view = Dice.BuildStateForViewer(tableId, mSess.PlayerId);
                    if (view == null) continue;
                    _transport.SendToPeer(mSess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, view);
                    if (sendBaseline && baselineIds != null)
                    {
                        _transport.SendToPeer(mSess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new DiceBaselineMsg
                        {
                            Revision = Dice.MaxRevision,
                            Tables = baselineIds,
                        });
                    }
                }
            }

            if (syncSeatedWallets && seatedPlayers != null)
            {
                for (int i = 0; i < seatedPlayers.Count; i++)
                {
                    if (_onlineSessionByPlayerId.TryGetValue(seatedPlayers[i], out uint sId) &&
                        _sessionsById.TryGetValue(sId, out WorldClientSession seatSess) &&
                        seatSess.Stage == PeerJoinStage.Playing)
                    {
                        SendPersonalWalletSnapshot(seatSess);
                    }
                }
            }
        }

        // Says nothing when this world keeps no history: the client then shows it as unavailable, not as empty.
        private void SendDiceHistoryToSession(WorldClientSession sess)
        {
            string text = Economy.BuildDiceHistoryText(sess.PlayerId);
            if (text != null)
                _transport.SendToPeer(sess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new DiceJournalMsg { Text = text });
        }

        private void FlushDiceHistoryNotices()
        {
            foreach (Guid player in Economy.TakeDiceHistoryNotices())
                if (_onlineSessionByPlayerId.TryGetValue(player, out uint id) && _sessionsById.TryGetValue(id, out var session) &&
                    session.Stage == PeerJoinStage.Playing)
                    SendDiceHistoryToSession(session);
        }

        private void FlushDiceWalletNotices()
        {
            var changed = Economy.TakeDiceWalletNotices();
            if (changed.Length == 0 || _sessionsById.Count == 0) return;
            var treasury = new HashSet<Guid>();
            var personal = new HashSet<Guid>();
            var reserve = new HashSet<Guid>();
            foreach (var target in changed)
            {
                if (target.Kind == EconomyEngine.DiceWalletKind.Treasury) treasury.Add(target.Id);
                else if (target.Kind == EconomyEngine.DiceWalletKind.Reserve) reserve.Add(target.Id);
                else personal.Add(target.Id);
            }
            foreach (WorldClientSession session in _sessionsById.Values)
            {
                if (session.Stage != PeerJoinStage.Playing ||
                    !Database.Players.TryGetValue(session.PlayerId, out PlayerRecord player)) continue;
                // The old crew may still have members after the dice seat switched teams.
                bool crewChanged = treasury.Contains(player.CrewId);
                if (crewChanged || personal.Contains(player.PlayerId))
                    SendPersonalWalletSnapshot(session);
                // Only each recipient's normal viewer-scoped roster contains their reserve.
                if (crewChanged || reserve.Contains(player.PlayerId))
                    SendCrewRosterToSession(session);
            }
        }

        private void SendPersonalWalletSnapshot(WorldClientSession target)
        {
            if (target == null || !Database.Players.TryGetValue(target.PlayerId, out PlayerRecord pr))
                return;
            int[] active = Economy.ResolveActiveWallet(pr, out CrewRecord sharedCrew);
            _transport.SendToPeer(target.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, new WalletStateMsg
            {
                Shared = sharedCrew != null,
                AckSeq = target.LastWalletDeltaSeq,
                Currency = (int[])(active ?? new int[4]).Clone(),
            });
        }

        private bool IsSharedCheckoutWalletRecovering(Guid playerId)
        {
            if (!Database.Players.TryGetValue(playerId, out var player)) return false;
            Economy.ResolveActiveWallet(player, out var sharedCrew);
            if (sharedCrew == null) return false;
            foreach (var member in sharedCrew.MemberPlayerIds)
                if (member != playerId && _onlineSessionByPlayerId.TryGetValue(member, out uint id) &&
                    _sessionsById.TryGetValue(id, out var session) && session.Stage == PeerJoinStage.Playing &&
                    (session.NativeRescue?.HoldingWallet == true || session.NativeRescue?.WaitingForShore == true))
                    return true;
            return false;
        }

        private void BroadcastWalletStateToCrew(Guid playerId, uint excludeSessionId = 0u, bool refreshRoster = false)
        {
            if (!Database.Players.TryGetValue(playerId, out PlayerRecord pr))
                return;
            Economy.ResolveActiveWallet(pr, out CrewRecord sharedCrew);
            if (sharedCrew != null)
            {
                for (int i = 0; i < sharedCrew.MemberPlayerIds.Count; i++)
                {
                    if (_onlineSessionByPlayerId.TryGetValue(sharedCrew.MemberPlayerIds[i], out uint mSessId) &&
                        mSessId != excludeSessionId &&
                        _sessionsById.TryGetValue(mSessId, out WorldClientSession mSess) &&
                        mSess.Stage == PeerJoinStage.Playing)
                    {
                        SendPersonalWalletSnapshot(mSess);
                        if (refreshRoster) SendCrewRosterToSession(mSess);
                    }
                }
            }
            else if (_onlineSessionByPlayerId.TryGetValue(playerId, out uint sessId) &&
                     sessId != excludeSessionId &&
                     _sessionsById.TryGetValue(sessId, out WorldClientSession pSess) &&
                     pSess.Stage == PeerJoinStage.Playing)
            {
                SendPersonalWalletSnapshot(pSess);
                if (refreshRoster) SendCrewRosterToSession(pSess);
            }
        }

        private void EnqueueEconomyReceiptToLoadingPeers(uint excludeSessionId, OperationReceiptMsg receipt)
        {
            // EnqueueCatchUp may disconnect a loading peer and mutate _sessionsById on Mono.
            foreach (var s in new List<WorldClientSession>(_sessionsById.Values))
            {
                if (s.SessionId != excludeSessionId && s.Stage == PeerJoinStage.LoadingBootstrap)
                    EnqueueCatchUp(s, PeerExt.MarketChannel, receipt);
            }
        }

        private void BeginVesselJoin(WorldClientSession session, VesselRecord vr, long logicNowMs, AdminVesselJoin adminJoin = null)
        {
            if (vr.IsDynamicClone)
            {
                VesselManifestDto cloneManifest = BuildVesselManifest(vr);
                ReviveEvictedVesselItemsForPeer(session, vr.VesselId);
                SendManifestItemOwnerships(session, enqueueIfLoading: false, cloneManifest);
                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new BubblePrewarmMsg
                {
                    TargetLeaderNetId = 0u,
                    LeaderOriginStepsX = 0,
                    LeaderOriginStepsZ = 0,
                    IncomingVessels = new[] { cloneManifest },
                    Cycle = new WaveCycleDto { ServerTick = logicNowMs, CurrentTime = -1f },
                    PhasesWindAndInertia = Array.Empty<float>(),
                });
                NoteCartManifestProjection(session, cloneManifest);
            }
            // Route the incoming player into the target bubble for prewarming.
            // Keep the durable anchor untouched until an actual deck frame arrives.
            session.PendingAdminVesselJoin = adminJoin;
            session.PendingTeleportSourcePos = session.Routing.RealPos;
            session.PendingTeleportVesselId = vr.VesselId;
            session.PendingTeleportGeneration = vr.Generation;
            session.AdvancePlayerPoseEpoch();
            session.AboardBoatIndex = 0;
            session.Routing.RealPos = vr.RealPos;
            session.HasMirrorPose = false;
            session.PendingTeleportTargetPos = vr.RealPos;
            session.PendingTeleportTargetBoatIndex = vr.BoatIndex;
            session.PendingTeleportGuardUntilMs = logicNowMs + 20000L; // Client waits up to 15 s, plus network grace.
            Clusterer.ResetPlayerBubbleAffinity(session.NetId);
            StepClustering(logicNowMs, forceRun: true);
            if (session.PendingTeleportVesselId != vr.VesselId) return;

            uint leaderNetId = session.NetId;
            if (Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble targetBubble))
                leaderNetId = targetBubble.LeaderNetId;

            _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new SpawnGrantMsg
            {
                PoseEpoch = session.PlayerPoseEpoch,
                BubbleId = session.Routing.BubbleId,
                BubbleEpoch = session.Routing.BubbleEpoch,
                LeaderNetId = leaderNetId,
                SupportKind = (byte)SupportAnchorKind.Vessel,
                VesselId = vr.VesselId,
                BoatIndex = vr.BoatIndex,
                Generation = vr.Generation,
                PosePos = vr.RealPos + (vr.Rot * new Vector3(0f, 1.8f, 0f)),
                PoseRot = vr.Rot,
                CatchUpBarrierSeq = Array.Empty<uint>(),
            });
            BroadcastCrewRosterToAllPlaying();
        }

        private void HandleCrewActionRequest(WorldClientSession session, CrewActionRequestMsg req, long logicNowMs, long wallNowMs)
        {
            if (session.Stage != PeerJoinStage.Playing || req == null || (session.AdminDirectTeleportPending||session.AdminPlayerMoveToken!=Guid.Empty||session.AdminPlayerMoveLanding) && req.Action == CrewActionKind.TeleportToCrewVessel)
                return;
            if (!Database.Players.TryGetValue(session.PlayerId, out PlayerRecord actor))
                return;

            RefreshPendingCrewInvites(wallNowMs);

            if (Events != null && Events.HasSubscribers<SailwindCoop.Server.Contracts.CrewActionValidatingEvent>())
            {
                var crewEvt = new SailwindCoop.Server.Contracts.CrewActionValidatingEvent
                {
                    ActionKind = (byte)req.Action,
                    PlayerId = session.PlayerId,
                    ActorNetId = session.NetId,
                    TargetPlayerId = req.TargetPlayerId,
                    TargetCrewId = req.TargetCrewId,
                    Argument = req.TextArg ?? "",
                };
                Events.Publish(crewEvt);
                if (crewEvt.Verdict.IsDenied)
                {
                    if (crewEvt.Verdict.Decision == SailwindCoop.Server.Contracts.PluginHookDecision.DenyWithNotice &&
                        !string.IsNullOrWhiteSpace(crewEvt.Verdict.Reason))
                    {
                        SendGameplayNoticeExternal(session.NetId, 0u, GameplayNoticeKind.ActionUnavailable, crewEvt.Verdict.Reason);
                    }
                    return;
                }
            }

            switch (req.Action)
            {
                case CrewActionKind.RefreshOnlineRoster:
                    if (logicNowMs >= session.NextOnlineRosterRequestMs)
                    {
                        session.NextOnlineRosterRequestMs = logicNowMs + 8000L;
                        SendCrewRosterToSession(session);
                    }
                    return;
                case CrewActionKind.RequestVesselRoster:
                    if (logicNowMs >= session.NextVesselRosterRequestMs && Config.LockVesselsToCrew &&
                        Database.TryGetVesselByBoatIndex(req.TargetBoatIndex, out var requestedBoat) && !requestedBoat.IsStored)
                    {
                        session.NextVesselRosterRequestMs = logicNowMs + 1000L;
                        session.RequestedRosterBoat = requestedBoat.BoatIndex;
                        SendCrewRosterToSession(session);
                    }
                    return;
                case CrewActionKind.SetVesselAccess:
                    if (Economy.SetVesselAccess(actor, req.TargetVesselId, req.BoolArg, wallNowMs))
                        BroadcastCrewRosterToAllPlaying();
                    return;
                case CrewActionKind.SetItemAccess:
                    if (Economy.ChangeAccess(actor, req.TargetItemId, (ItemAccessMode)req.CurrencyRegion, req.TargetPlayerId, wallNowMs))
                        FlushPendingCargoChanges();
                    return;
                case CrewActionKind.RequestJoinTeam:
                case CrewActionKind.DeclineJoinRequest:
                case CrewActionKind.SetJoinPolicy:
                    if (Economy.TeamAction(actor, req, wallNowMs)) BroadcastCrewRosterToAllPlaying();
                    else SendCrewRosterToSession(session);
                    return;
                case CrewActionKind.ApproveJoinRequest:
                case CrewActionKind.JoinOpenTeam:
                {
                    bool approve = req.Action == CrewActionKind.ApproveJoinRequest;
                    Guid joining = approve ? req.TargetPlayerId : actor.PlayerId;
                    if (Config.IsSingleCrewMode || !Database.Crews.TryGetValue(req.TargetCrewId, out CrewRecord target) ||
                        !target.IsExplicitTeam || target.IsGlobalSingleCrew ||
                        !Database.Players.TryGetValue(joining, out PlayerRecord player) ||
                        !Database.Crews.TryGetValue(player.CrewId, out CrewRecord source) || source.IsExplicitTeam ||
                        source.MemberPlayerIds.Count != 1) return;
                    if (approve)
                    {
                        if (target.LeaderPlayerId != actor.PlayerId || actor.CrewId != target.CrewId ||
                            target.JoinPolicy != CrewJoinPolicy.ByRequest || !target.PendingJoinRequests.Contains(joining)) return;
                    }
                    else if (target.JoinPolicy != CrewJoinPolicy.Open) return;
                    if (!Economy.JoinCrew(joining, target.CrewId, wallNowMs, out _)) return;
                    FlushPendingCargoChanges();
                    PrunePlayerCrewInvites(joining);
                    BroadcastWalletStateForCrewId(target.CrewId);
                    BroadcastCrewRosterToAllPlaying();
                    if (_rosterDue) SendCrewRosterNowToCrew(target.CrewId);
                    BroadcastCrewMissions(target.CrewId, 0u, false, 0, 0, 0, 0, false);
                    if (Database.OwnedHouses.Count > 0) BroadcastHouseOwnershipSyncToAll(0u, 0u);
                    return;
                }
                case CrewActionKind.CreateOrRename:
                {
                    if (!Economy.CreateOrRenameCrew(session.PlayerId, req.TextArg, req.BoolArg, wallNowMs, out string err))
                    {
                        EmitLog("[Crew] CreateOrRename denied for " + SanitizeForLog(session.PlayerName) + ": " + err);
                        SendCrewRosterToSession(session);
                        return;
                    }
                    FlushPendingCargoChanges();
                    BroadcastWalletStateToCrew(session.PlayerId);
                    BroadcastCrewRosterToAllPlaying();
                    return;
                }

                case CrewActionKind.InvitePlayer:
                {
                    if (Config.IsSingleCrewMode)
                    {
                        SendCrewRosterToSession(session);
                        return;
                    }
                    if (req.TargetPlayerId == Guid.Empty || req.TargetPlayerId == session.PlayerId)
                        return;
                    if (!Database.Players.TryGetValue(req.TargetPlayerId, out PlayerRecord targetPr) || !targetPr.IsOnline)
                    {
                        SendCrewInviteError(session, "This player is no longer online.");
                        return;
                    }
                    if (!Database.Crews.TryGetValue(actor.CrewId, out CrewRecord crew) ||
                        !CanInviteToCrew(actor, crew))
                    {
                        SendCrewInviteError(session, "Only the team leader can invite players.");
                        return;
                    }
                    if (!IsSoloInviteRecipient(targetPr))
                    {
                        SendCrewInviteError(session, "This player already belongs to a team.");
                        return;
                    }
                    if (crew.MemberPlayerIds.Count >= CrewRosterStateMsg.MaxMembers)
                    {
                        SendCrewInviteError(session, "Your team is full.");
                        return;
                    }

                    int pending = 0;
                    foreach (var inv in _pendingCrewInvites.Values)
                    {
                        if (inv.TargetPlayerId != req.TargetPlayerId) continue;
                        pending++;
                        if (inv.CrewId == crew.CrewId)
                        {
                            inv.ExpiresAtMs = wallNowMs + 180000L;
                            if (_onlineSessionByPlayerId.TryGetValue(req.TargetPlayerId, out uint exSessId) &&
                                _sessionsById.TryGetValue(exSessId, out WorldClientSession exTarget))
                                SendCrewRosterToSession(exTarget);
                            SendCrewInviteNotice(session, GameplayNoticeKind.CrewInviteSent, "Invitation renewed for " + SanitizeForLog(targetPr.Name, 64) + ".");
                            return;
                        }
                    }
                    if (pending >= CrewRosterStateMsg.MaxInvites)
                    {
                        SendCrewInviteError(session, "This player's invite list is full.");
                        return;
                    }

                    uint inviteId = _nextInviteId++;
                    if (_nextInviteId == 0) _nextInviteId = 1;
                    _pendingCrewInvites[inviteId] = new PendingCrewInvite
                    {
                        InviteId = inviteId,
                        FromPlayerId = session.PlayerId,
                        FromPlayerName = session.PlayerName ?? "",
                        TargetPlayerId = req.TargetPlayerId,
                        CrewId = crew.CrewId,
                        ExpiresAtMs = wallNowMs + 180000L,
                    };
                    if (_onlineSessionByPlayerId.TryGetValue(req.TargetPlayerId, out uint targetSessId) &&
                        _sessionsById.TryGetValue(targetSessId, out WorldClientSession targetSession))
                        SendCrewRosterToSession(targetSession);
                    SendCrewInviteNotice(session, GameplayNoticeKind.CrewInviteSent, "Invitation sent to " + SanitizeForLog(targetPr.Name, 64) + ".");
                    return;
                }

                case CrewActionKind.AcceptInvite:
                {
                    if (!_pendingCrewInvites.TryGetValue(req.InviteId, out PendingCrewInvite inv) ||
                        inv.TargetPlayerId != session.PlayerId)
                    {
                        SendCrewInviteError(session, "This invitation is no longer available.");
                        return;
                    }
                    if (!IsSoloInviteRecipient(actor))
                    {
                        SendCrewInviteError(session, "Leave your current team before accepting an invitation.");
                        return;
                    }
                    Guid prevCrewId = actor.CrewId;
                    if (!Economy.JoinCrew(session.PlayerId, inv.CrewId, wallNowMs, out string err))
                    {
                        EmitLog("[Crew] AcceptInvite failed for " + SanitizeForLog(session.PlayerName) + ": " + err);
                        SendCrewInviteError(session, err);
                        return;
                    }
                    PrunePlayerCrewInvites(session.PlayerId);
                    FlushPendingCargoChanges();
                    BroadcastWalletStateToCrew(session.PlayerId);
                    BroadcastCrewRosterToAllPlaying();
                    if (_rosterDue)
                    {
                        SendCrewRosterNowToCrew(inv.CrewId);
                        if (prevCrewId != Guid.Empty && prevCrewId != inv.CrewId)
                            SendCrewRosterNowToCrew(prevCrewId);
                    }
                    BroadcastCrewMissions(inv.CrewId, excludeSessionId: 0u, false, 0, 0, 0, 0, false);
                    if (prevCrewId != Guid.Empty && prevCrewId != inv.CrewId)
                        BroadcastCrewMissions(prevCrewId, excludeSessionId: 0u, false, 0, 0, 0, 0, false);
                    RefreshPendingCrewInvites(wallNowMs);
                    if (Database.OwnedHouses.Count > 0)
                        BroadcastHouseOwnershipSyncToAll(requestId: 0u, requesterSessionId: 0u);
                    return;
                }

                case CrewActionKind.DeclineInvite:
                {
                    if (_pendingCrewInvites.TryGetValue(req.InviteId, out PendingCrewInvite inv) &&
                        inv.TargetPlayerId == session.PlayerId)
                    {
                        _pendingCrewInvites.Remove(req.InviteId);
                    }
                    SendCrewRosterToSession(session);
                    return;
                }

                case CrewActionKind.LeaveToSolo:
                {
                    Guid prevCrewId = actor.CrewId;
                    if (!Economy.LeaveCrewToSolo(session.PlayerId, session.PlayerId, bypassLeaderCheck: false, wallNowMs, out string err))
                    {
                        EmitLog("[Crew] LeaveToSolo denied for " + SanitizeForLog(session.PlayerName) + ": " + err);
                        SendCrewRosterToSession(session);
                        return;
                    }
                    FlushPendingCargoChanges();
                    SendPersonalWalletSnapshot(session);
                    SendCrewRosterToSession(session);
                    SendCrewMissionsToSession(session);
                    if (prevCrewId != Guid.Empty && Database.Crews.ContainsKey(prevCrewId))
                    {
                        BroadcastWalletStateForCrewId(prevCrewId);
                    }
                    BroadcastCrewRosterToAllPlaying();
                    if (Database.OwnedHouses.Count > 0)
                        BroadcastHouseOwnershipSyncToAll(requestId: 0u, requesterSessionId: 0u);
                    return;
                }

                case CrewActionKind.KickMember:
                {
                    Guid targetCrewId = actor.CrewId;
                    if (!Economy.LeaveCrewToSolo(session.PlayerId, req.TargetPlayerId, bypassLeaderCheck: false, wallNowMs, out string err))
                    {
                        EmitLog("[Crew] KickMember denied: " + err);
                        SendCrewRosterToSession(session);
                        return;
                    }
                    FlushPendingCargoChanges();
                    if (_onlineSessionByPlayerId.TryGetValue(req.TargetPlayerId, out uint kickedSessId) &&
                        _sessionsById.TryGetValue(kickedSessId, out WorldClientSession kickedSess) &&
                        kickedSess.Stage == PeerJoinStage.Playing)
                    {
                        SendPersonalWalletSnapshot(kickedSess);
                        SendCrewRosterToSession(kickedSess);
                        SendCrewMissionsToSession(kickedSess);
                    }
                    if (targetCrewId != Guid.Empty && Database.Crews.ContainsKey(targetCrewId))
                        BroadcastWalletStateForCrewId(targetCrewId);
                    BroadcastCrewRosterToAllPlaying();
                    if (Database.OwnedHouses.Count > 0)
                        BroadcastHouseOwnershipSyncToAll(requestId: 0u, requesterSessionId: 0u);
                    return;
                }

                case CrewActionKind.PromoteLeader:
                {
                    if (!Economy.PromoteCrewLeader(session.PlayerId, req.TargetPlayerId, bypassLeaderCheck: false, wallNowMs, out string err))
                    {
                        EmitLog("[Crew] PromoteLeader denied: " + err);
                        SendCrewRosterToSession(session);
                        return;
                    }
                    BroadcastCrewRosterToAllPlaying();
                    return;
                }

                case CrewActionKind.SetSharedTreasury:
                {
                    if (!Economy.SetCrewSharedTreasury(session.PlayerId, actor.CrewId, req.BoolArg, bypassLeaderCheck: false, wallNowMs, out string err))
                    {
                        EmitLog("[Crew] SetSharedTreasury denied: " + err);
                        SendCrewRosterToSession(session);
                        return;
                    }
                    BroadcastWalletStateForCrewId(actor.CrewId);
                    BroadcastCrewRosterToAllPlaying();
                    return;
                }

                case CrewActionKind.DepositToTreasury:
                {
                    if (!Economy.DepositReserveToTreasury(session.PlayerId, req.CurrencyRegion, req.Amount, wallNowMs, out _, out string err))
                    {
                        EmitLog("[Crew] DepositToTreasury denied: " + err);
                        SendCrewRosterToSession(session);
                        return;
                    }
                    BroadcastWalletStateForCrewId(actor.CrewId);
                    BroadcastCrewRosterToAllPlaying();
                    return;
                }

                case CrewActionKind.CancelVesselTeleport:
                    if (session.PendingTeleportVesselId != Guid.Empty && req.TargetVesselId == session.PendingTeleportVesselId)
                    {
                        AbortVesselJoin(session);
                        StepClustering(logicNowMs, forceRun: true);
                    }
                    return;

                case CrewActionKind.TeleportToCrewVessel:
                {
                    if (!Config.AllowCrewVesselTeleport)
                    {
                        SendGameplayNoticeExternal(session.NetId, 0u, GameplayNoticeKind.ActionUnavailable, "Vessel joins are disabled on this server.");
                        return;
                    }
                    if (session.PendingTeleportVesselId != Guid.Empty)
                    {
                        SendGameplayNoticeExternal(session.NetId, 0u, GameplayNoticeKind.ActionUnavailable, "A vessel join is already in progress.");
                        return;
                    }
                    if (!Database.Vessels.TryGetValue(req.TargetVesselId, out VesselRecord vr) || vr == null || vr.IsStored ||
                        vr.BoatIndex == 0 || vr.BoatIndex == ushort.MaxValue ||
                        (!Config.IsSingleCrewMode && (vr.OwnerCrewId != actor.CrewId || !vr.AllowsControls(actor.PlayerId))))
                    {
                        SendGameplayNoticeExternal(session.NetId, 0u, GameplayNoticeKind.ActionUnavailable, "That vessel is unavailable or private.");
                        SendCrewRosterToSession(session);
                        return;
                    }

                    BeginVesselJoin(session, vr, logicNowMs);
                    return;
                }

                case CrewActionKind.ClaimStarterSet:
                {
                    if (!session.Routing.IsBubbleLeader || session.Routing.BubbleId == 0u)
                        return;
                    VesselRecord cvr = null;
                    if (req.TargetVesselId != Guid.Empty)
                        Database.Vessels.TryGetValue(req.TargetVesselId, out cvr);
                    else if (req.TargetBoatIndex > 0)
                        Database.TryGetVesselByBoatIndex(req.TargetBoatIndex, out cvr);
                    if (cvr == null || cvr.IsStored || !cvr.StarterSetPending)
                        return;
                    if (!Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble stBubble) ||
                        !stBubble.SimulatedBoatIndices.Contains(cvr.BoatIndex))
                        return;
                    if (ScopedDeckAssignmentPending(cvr.BoatIndex) || ShouldDeferScopedStarterSet(cvr, logicNowMs))
                        return;
                    // A missing extension on a negotiated session must never consume the
                    // one-shot grant via the legacy path.
                    if (session.SupportsAtomicStarterSet != (req.StarterItems != null)) return;
                    if (req.StarterItems != null)
                    {
                        if (req.TargetVesselId != cvr.VesselId || req.TargetBoatIndex != cvr.BoatIndex ||
                            req.StarterItems.Any(t => !Database.AllowsPrefab(t.PrefabIndex) || IsManagedConsumablePrefab(session, t.PrefabIndex))) return;
                        var granted = Economy.GrantStarterItems(session.PlayerId, cvr.VesselId, req.StarterItems, wallNowMs);
                        if (granted == null) return;
                        foreach (var item in granted)
                        {
                            var spawn = BuildDirectItemSpawnMsg(item, cvr);
                            spawn.StarterItem = true;
                            PublishScopedPluginItemSpawn(item, cvr, spawn);
                        }
                    }
                    else if (!Economy.ClaimStarterSet(session.PlayerId, cvr.VesselId, wallNowMs))
                        return;

                    byte starterRegion = (cvr.PrefabIndex == 90 || cvr.PrefabIndex == 80) ? (byte)1 : (cvr.PrefabIndex == 40 ? (byte)2 : (byte)0);
                    _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new VesselLifecycleStateMsg
                    {
                        Kind = VesselLifecycleStateMsg.KindStarterSetGranted,
                        Succeeded = true,
                        BoatIndex = cvr.BoatIndex,
                        VesselId = cvr.VesselId,
                        OwnerCrewId = cvr.OwnerCrewId,
                        StarterRegion = starterRegion,
                    });
                    return;
                }

                case CrewActionKind.SellVessel:
                {
                    int housesBeforeSell = Database.OwnedHouses.Count;
                    VesselRecord targetSoldVr = null;
                    if (req.TargetVesselId != Guid.Empty)
                        Database.Vessels.TryGetValue(req.TargetVesselId, out targetSoldVr);
                    else if (req.TargetBoatIndex > 0)
                        Database.TryGetVesselByBoatIndex(req.TargetBoatIndex, out targetSoldVr);
                    List<uint> candidateSoldItemIds = null;
                    if (targetSoldVr != null)
                    {
                        foreach (var kvItem in Database.Items)
                        {
                            ItemRecord item = kvItem.Value;
                            if (item != null &&
                                item.Placement != ItemPlacementKind.Tombstone &&
                                Database.IsItemAttachedToVessel(item, targetSoldVr.VesselId))
                            {
                                (candidateSoldItemIds ?? (candidateSoldItemIds = new List<uint>())).Add(item.ItemId);
                            }
                        }
                    }

                    if (Events != null && Events.HasSubscribers<SailwindCoop.Server.Contracts.VesselActionValidatingEvent>())
                    {
                        var sellEvt = new SailwindCoop.Server.Contracts.VesselActionValidatingEvent
                        {
                            Action = "sell",
                            PlayerId = session.PlayerId,
                            ActorNetId = session.NetId,
                            BoatIndex = targetSoldVr != null ? targetSoldVr.BoatIndex : req.TargetBoatIndex,
                            VesselId = targetSoldVr != null ? targetSoldVr.VesselId : req.TargetVesselId,
                            PrefabIndex = targetSoldVr != null ? targetSoldVr.PrefabIndex : 0,
                        };
                        Events.Publish(sellEvt);
                        if (sellEvt.Verdict.IsDenied)
                        {
                            _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new VesselLifecycleStateMsg
                            {
                                Kind = VesselLifecycleStateMsg.KindRemovedSoldVessel,
                                Succeeded = false,
                                ErrorReason = sellEvt.Verdict.Reason,
                                BoatIndex = req.TargetBoatIndex,
                                VesselId = req.TargetVesselId,
                            });
                            return;
                        }
                    }

                    if (!Economy.SellCrewVessel(
                        session.PlayerId,
                        req.TargetVesselId,
                        req.TargetBoatIndex,
                        boatIdx => FindSessionAboardBoat(boatIdx, Guid.Empty) != null,
                        HasMissionCargoOnVessel,
                        wallNowMs,
                        out VesselRecord soldVr,
                        out int refundGold,
                        out string sellErr))
                    {
                        _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new VesselLifecycleStateMsg
                        {
                            Kind = VesselLifecycleStateMsg.KindRemovedSoldVessel,
                            Succeeded = false,
                            ErrorReason = sellErr,
                            BoatIndex = req.TargetBoatIndex,
                            VesselId = req.TargetVesselId,
                        });
                        return;
                    }

                    InvalidateRefitLeasesForBoat(soldVr.BoatIndex);
                    ResetVesselPoseHead(soldVr.BoatIndex);
                    ModCompat?.ForgetVesselPaint(soldVr.VesselId);
                    ModCompat?.ForgetSoldVesselSails(soldVr.BoatIndex);
                    Handovers.PurgeMissingVessels(Database);
                    var modDeleteDeltas = ModApi != null ? new List<ModStateDeltaEntry>() : null;
                    if (ModApi != null)
                        ModApi.PruneOrphanedState(Database, modDeleteDeltas);
                    StepClustering(logicNowMs, forceRun: true);
                    PublishVesselLifecycleEvent("removed", soldVr);
                    if (candidateSoldItemIds != null)
                    {
                        for (int idx = 0; idx < candidateSoldItemIds.Count; idx++)
                        {
                            uint iid = candidateSoldItemIds[idx];
                            if (Database.Items.TryGetValue(iid, out ItemRecord curItem) &&
                                curItem != null &&
                                curItem.Placement != ItemPlacementKind.Tombstone)
                                continue;
                            _liveMissionCargoItemIds.Remove(iid);
                            var dso = new DespawnObjectMsg
                            {
                                Kind = (byte)NetObjKind.Item,
                                InstanceId = unchecked((int)iid),
                            };
                            var recipients = new List<WorldClientSession>(_sessionsById.Values);
                            for (int ri = 0; ri < recipients.Count; ri++)
                            {
                                WorldClientSession s = recipients[ri];
                                if (s.Stage == PeerJoinStage.Playing || s.Stage == PeerJoinStage.WaitingCatchUpAck)
                                    _transport.SendToPeer(s.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, dso);
                                else if (s.Stage == PeerJoinStage.LoadingBootstrap)
                                    EnqueueCatchUp(s, PeerExt.InteractiveChannel, dso);
                            }
                        }
                    }
                    if (modDeleteDeltas != null && modDeleteDeltas.Count > 0)
                        BroadcastModDeltas(1u, modDeleteDeltas);
                    BroadcastWalletStateForCrewId(soldVr.OwnerCrewId);
                    SendPersonalWalletSnapshot(session);
                    BroadcastCrewRosterToAllPlaying();
                    if (Database.OwnedHouses.Count != housesBeforeSell)
                        BroadcastHouseOwnershipSyncToAll(requestId: 0u, requesterSessionId: 0u);

                    var removedNotice = new VesselLifecycleStateMsg
                    {
                        Kind = VesselLifecycleStateMsg.KindRemovedSoldVessel,
                        Succeeded = true,
                        BoatIndex = soldVr.BoatIndex,
                        VesselId = soldVr.VesselId,
                        OwnerCrewId = soldVr.OwnerCrewId,
                    };
                    var sellRecipients = new List<WorldClientSession>(_sessionsById.Values);
                    for (int ri = 0; ri < sellRecipients.Count; ri++)
                    {
                        WorldClientSession s = sellRecipients[ri];
                        if (s.Stage == PeerJoinStage.Playing || s.Stage == PeerJoinStage.WaitingCatchUpAck)
                            _transport.SendToPeer(s.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, removedNotice);
                        else if (s.Stage == PeerJoinStage.LoadingBootstrap)
                            EnqueueCatchUp(s, PeerExt.InteractiveChannel, removedNotice);
                    }
                    EmitLog("[Economy] Player \"" + SanitizeForLog(session.PlayerName) + "\" sold vessel #" + soldVr.BoatIndex +
                        " for " + refundGold + " Gold.");
                    return;
                }

                case CrewActionKind.RenameVessel:
                {
                    if (!Economy.RenameCrewVessel(session.PlayerId, req.TargetVesselId, req.TargetBoatIndex, req.TextArg, bypassAuth: false, wallNowMs, out VesselRecord renamedVr, out string err))
                    {
                        EmitLog("[Crew] RenameVessel denied for " + SanitizeForLog(session.PlayerName) + ": " + err);
                        SendCrewRosterToSession(session);
                        return;
                    }
                    EmitLog("[Fleet] \"" + SanitizeForLog(session.PlayerName) + "\" renamed vessel #" + renamedVr.BoatIndex +
                        " to \"" + SanitizeForLog(renamedVr.CustomName, VesselManifestDto.MaxCustomNameChars) + "\"");
                    BroadcastCrewRosterToAllPlaying();
                    return;
                }

                case CrewActionKind.TransferVesselToCrew:
                {
                    Guid targetCrewId = Guid.Empty;
                    if (!string.IsNullOrWhiteSpace(req.TextArg))
                        Guid.TryParse(req.TextArg.Trim(), out targetCrewId);
                    if (!Economy.TransferCrewVessel(
                        session.PlayerId,
                        req.TargetVesselId,
                        req.TargetBoatIndex,
                        targetCrewId,
                        req.TargetPlayerId,
                        boatIdx => FindSessionAboardBoat(boatIdx, Guid.Empty) != null,
                        wallNowMs,
                        out VesselRecord transferredVr,
                        out string err))
                    {
                        EmitLog("[Crew] TransferVesselToCrew denied for " + SanitizeForLog(session.PlayerName) + ": " + err);
                        SendCrewRosterToSession(session);
                        return;
                    }
                    InvalidateRefitLeasesForBoat(transferredVr.BoatIndex);
                    StepClustering(logicNowMs, forceRun: true);
                    EmitLog("[Fleet] \"" + SanitizeForLog(session.PlayerName) + "\" transferred vessel #" + transferredVr.BoatIndex +
                        " to crew " + transferredVr.OwnerCrewId.ToString("N"));
                    BroadcastCrewRosterToAllPlaying();
                    return;
                }

                case CrewActionKind.WithdrawFromTreasury:
                {
                    if (!Economy.WithdrawFromTreasury(session.PlayerId, req.CurrencyRegion, req.Amount, wallNowMs, out int withdrawnAmt, out string err))
                    {
                        EmitLog("[Crew] WithdrawFromTreasury denied for " + SanitizeForLog(session.PlayerName) + ": " + err);
                        SendCrewRosterToSession(session);
                        return;
                    }
                    BroadcastWalletStateForCrewId(actor.CrewId);
                    SendPersonalWalletSnapshot(session);
                    BroadcastCrewRosterToAllPlaying();
                    EmitLog("[Crew] \"" + SanitizeForLog(session.PlayerName) + "\" withdrew " + withdrawnAmt + " (currency=" + req.CurrencyRegion + ") to personal reserve.");
                    return;
                }

                case CrewActionKind.ClaimStarterBoat:
                {
                    if (Config.IsSingleCrewMode)
                    {
                        _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new VesselLifecycleStateMsg
                        {
                            Kind = VesselLifecycleStateMsg.KindSpawnedPurchasedClone,
                            Succeeded = false,
                            ErrorReason = "Starter boats are shared in single_crew mode.",
                        });
                        SendCrewRosterToSession(session);
                        return;
                    }

                    Vector3 playerPos = IsReasonablePos(session.Routing.RealPos) && session.Routing.RealPos != Vector3.zero
                        ? session.Routing.RealPos
                        : ResolveInitialSessionWorldPos(actor, session.SupportsInteractiveSpawn);
                    int matchedRegion = -1;
                    float bestSq = ClaimStarterPortRadiusMeters * ClaimStarterPortRadiusMeters;
                    for (int r = 0; r < 3; r++)
                    {
                        WorldDatabase.GetRegionStarterSpec(r, out _, out _, out _, out Vector3 dockPos, out _, out _, out _, out _, out _, out _);
                        float sq = (playerPos - dockPos).sqrMagnitude;
                        if (sq <= bestSq)
                        {
                            bestSq = sq;
                            matchedRegion = r;
                        }
                    }

                    if (matchedRegion < 0)
                    {
                        _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new VesselLifecycleStateMsg
                        {
                            Kind = VesselLifecycleStateMsg.KindSpawnedPurchasedClone,
                            Succeeded = false,
                            ErrorReason = "Move to Neverdin, Crab Beach, or Siren Song to claim your starter boat.",
                        });
                        SendCrewRosterToSession(session);
                        return;
                    }

                    if (!Economy.ClaimStarterBoatLater(session.PlayerId, matchedRegion, wallNowMs, out VesselRecord claimedVr, out string claimErr))
                    {
                        _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new VesselLifecycleStateMsg
                        {
                            Kind = VesselLifecycleStateMsg.KindSpawnedPurchasedClone,
                            Succeeded = false,
                            ErrorReason = claimErr ?? "Cannot claim starter boat.",
                        });
                        SendCrewRosterToSession(session);
                        return;
                    }

                    BroadcastStarterVesselSpawn(claimedVr);
                    StepClustering(logicNowMs, forceRun: true);
                    BroadcastCrewRosterToAllPlaying();
                    EmitLog("[Starter] Player \"" + SanitizeForLog(session.PlayerName) + "\" claimed starter boat #" +
                        claimedVr.BoatIndex + " in region " + matchedRegion + ".");
                    return;
                }
            }
        }

        private void SendNativeCreditMissionUnavailable(WorldClientSession session) =>
            SendGameplayNoticeExternal(session.NetId, 0u, GameplayNoticeKind.ActionUnavailable,
                "Native missions are disabled in this cargo-credit world. Use server-authorized contracts.");

        private void HandleMissionReward(WorldClientSession session, MissionRewardMsg reward, long wallNowMs)
        {
            if (session.Stage != PeerJoinStage.Playing ||
                !Database.Players.TryGetValue(session.PlayerId, out PlayerRecord actor) ||
                !Database.Crews.TryGetValue(actor.CrewId, out CrewRecord crew))
                return;
            if (HasCanonicalCargoCredit)
            {
                SendPersonalWalletSnapshot(session);
                SendNativeCreditMissionUnavailable(session);
                return;
            }

            if (AtomicMissionStageConfigured)
            {
                // A notification without an exact freight/item identity cannot
                // settle a second path in a staged world. Verified ordinary
                // hand-ins still use their existing PreparedDelivery entry.
                SendPersonalWalletSnapshot(session);
                return;
            }

            CreditAndNotifyMissionReward(session, actor, crew, reward, wallNowMs, null);
        }

        private bool CreditAndNotifyMissionReward(WorldClientSession session, PlayerRecord actor, CrewRecord crew,
            MissionRewardMsg reward, long wallNowMs, EconomyEngine.PreparedDelivery delivery)
        {
            var crewIds = new List<Guid>();
            var recipients = new List<WorldClientSession>();
            foreach (Guid playerId in crew.MemberPlayerIds)
            {
                if (playerId == actor.PlayerId ||
                    !_onlineSessionByPlayerId.TryGetValue(playerId, out uint sessionId) ||
                    !_sessionsById.TryGetValue(sessionId, out WorldClientSession teammate) ||
                    teammate.Stage != PeerJoinStage.Playing)
                    continue;
                crewIds.Add(playerId);
                recipients.Add(teammate);
            }

            int total = reward.Amount;
            int each, actorAmount;
            bool shared;
            lock (Economy.TxSyncRoot)
            {
                // Both ownership selection and the old mutation meet at the
                // same writer. Do not send legacy notices while holding it.
                if (delivery != null && BlocksLegacyAtomicBoundMission(delivery.Item) ||
                    !Economy.CreditCrewMissionReward(actor.PlayerId, reward.Region, total, crewIds, wallNowMs,
                        out each, out actorAmount, out shared, delivery))
                    return false;
            }

            // Split the actual payment and the late fee separately. Splitting
            // nominal and actual totals independently can assign the submitter
            // less expected cash than they received when the remainders differ.
            int withholding = delivery == null ? 0 : Math.Max(0, reward.ExpectedReward - total);
            int splitCount = shared ? 1 : recipients.Count + 1;
            // A teammate with no payout does not display a delivery line.
            // Keep the entire fee in the actor's visible line in that case.
            int teammateWithholding = each == 0 ? 0 : WalletShare.Each(withholding, splitCount);
            int actorWithholding = withholding - teammateWithholding * (splitCount - 1);
            SendPersonalWalletSnapshot(session);
            if (delivery != null)
            {
                // New recipients see an idempotent private history snapshot.
                // Keep the original one-shot projection for old peers only.
                if (SendPreparedMissionHistory(session))
                {
                    SendNativeMissionMoneyNotice(session, reward.Region, actorAmount);
                }
                else
                {
                    _transport.SendToPeer(session.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered,
                        new MissionRewardMsg { Region = reward.Region, Amount = actorAmount, RepAmount = reward.RepAmount,
                            GoodPrefabIndex = reward.GoodPrefabIndex, DestinationName = reward.DestinationName,
                            ExpectedReward = actorAmount + actorWithholding });
                }
            }
            if (shared)
            {
                foreach (var teammate in recipients)
                    SendPersonalWalletSnapshot(teammate);
                return true;
            }
            if (delivery == null && actorAmount != total)
            {
                _transport.SendToPeer(session.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered,
                    new MissionRewardMsg { Region = reward.Region, Amount = actorAmount, LocalDelivery = true });
            }

            reward.Amount = each;
            reward.ExpectedReward = delivery == null ? WalletShare.Each(reward.ExpectedReward, splitCount) :
                each + teammateWithholding;
            reward.LocalDelivery = false;
            foreach (var teammate in recipients)
            {
                SendPersonalWalletSnapshot(teammate);
                if (delivery != null && teammate.SupportsPreparedMissionHistory)
                {
                    if (each > 0) SendPreparedMissionHistory(teammate);
                    SendNativeMissionMoneyNotice(teammate, reward.Region, each);
                }
                else
                    _transport.SendToPeer(teammate.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, reward);
            }
            return true;
        }

        // Each bubble sees a different point in time. Only apply slots that this sender
        // actually changed, and reject competing edits to the same slot atomically.
        internal static bool TryMergeJournal(IList<MissionEntry> current, CrewMissionRequestMsg req,
            out MissionEntry[] merged, out bool refresh)
        {
            merged = null;
            refresh = false;
            const int count = CrewMissionRequestMsg.MaxMissions;
            MissionEntry?[] Index(IList<MissionEntry> entries)
            {
                var slots = new MissionEntry?[count];
                foreach (var m in entries)
                {
                    if (m.MissionIndex >= count || slots[m.MissionIndex].HasValue) return null;
                    if (m.PostalKind == 0)
                    {
                        if (m.GoodCount <= 0 || m.GoodPrefabIndex <= 0 || m.DeliveredGoods < 0 ||
                            m.DeliveredGoods > m.GoodCount) return null;
                    }
                    else
                    {
                        if (m.GoodCount < 0 || m.GoodPrefabIndex < 0 || m.DeliveredGoods < 0 ||
                            (m.GoodCount > 0 && m.DeliveredGoods > m.GoodCount)) return null;
                    }
                    slots[m.MissionIndex] = m;
                }
                return slots;
            }
            var live = Index(current);
            var baseline = Index(req.BaseMissions);
            var next = Index(req.Missions);
            if (live == null || baseline == null || next == null) return false;
            var result = new List<MissionEntry>(count);
            for (int i = 0; i < count; i++)
            {
                if (!Nullable.Equals(baseline[i], next[i]))
                {
                    if (!Nullable.Equals(live[i], baseline[i])) return false;
                    live[i] = next[i];
                }
                else if (!Nullable.Equals(live[i], next[i])) refresh = true;
                if (live[i].HasValue) result.Add(live[i].Value);
            }
            merged = result.ToArray();
            return true;
        }

        // Legacy journal messages carry a single region. For regular freight
        // recover the second region from the accepted *prior* journal entry.
        // Mail parcels pay both regions like freight. Never infer a route from a replacement slot or a letter.
        private int DeliveredOriginRegion(WorldClientSession session, CrewRecord crew, MissionEntry[] merged, int destination)
        {
            int region = -1;
            foreach (var before in crew.SavedMissions)
            {
                if (before.PostalKind != 0 && !before.IsMailParcel || before.DeliveredGoods >= before.GoodCount) continue;
                int index = Array.FindIndex(merged, m => m.MissionIndex == before.MissionIndex);
                if (index < 0)
                {
                    if (before.DeliveredGoods + 1 != before.GoodCount) continue;
                }
                else
                {
                    var after = merged[index];
                    if (after.DeliveredGoods != before.DeliveredGoods + 1 || after.PostalKind != before.PostalKind ||
                        after.OriginPort != before.OriginPort || after.DestinationPort != before.DestinationPort ||
                        after.GoodPrefabIndex != before.GoodPrefabIndex || after.GoodCount != before.GoodCount ||
                        after.DueDay != before.DueDay || after.TotalPrice != before.TotalPrice) continue;
                }
                if (!ResolveNativeOrLegacyMissionPort(session, before.DestinationPort, out var end) || end.Region != destination ||
                    !ResolveNativeOrLegacyMissionPort(session, before.OriginPort, out var start) || start.Region == destination ||
                    start.Region < 0 || start.Region >= 4) continue;
                if (region != -1) return -1;
                region = start.Region;
            }
            return region;
        }

        private bool ResolveNativeOrLegacyMissionPort(WorldClientSession session, int port, out PortCatalogEntry endpoint)
        {
            // The navigation catalog stores a separate Lagoon region, while
            // vanilla 1.0.3 pays and applies reputation in Emerald. Do not
            // overwrite operator overrides or infer native data for modded scenes.
            return session.SurveyedVanillaMissionScene &&
                PreparedMissionPorts.TryResolve(Ports, port, surveyedVanilla: true, out endpoint) ||
                Ports.TryGetPort(port, out endpoint);
        }

        private void HandleCrewMissionRequest(WorldClientSession session, CrewMissionRequestMsg req, long wallNowMs)
        {
            if (session.Stage != PeerJoinStage.Playing || req == null)
                return;
            if (!Database.Players.TryGetValue(session.PlayerId, out PlayerRecord actor) ||
                !Database.Crews.TryGetValue(actor.CrewId, out CrewRecord crew))
                return;

            if (req.Op == CrewMissionOp.RequestFullState)
            {
                SendCrewMissionsToSession(session);
                return;
            }

            // The legacy cross-crew client optimistically sends this edit ahead of a
            // separate, uncorrelated crate request. Decline both halves without saving a phantom entry.
            if (req.Op == CrewMissionOp.AcceptOrUpdateSlot && req.FreightId == Guid.Empty)
            {
                RefuseLegacyForeignMissionAccept(session);
                return;
            }

            if (req.Op > CrewMissionOp.DeliverCargo || req.SourceCrewId != crew.CrewId || req.Slot >= CrewMissionRequestMsg.MaxMissions ||
                !TryMergeJournal(crew.SavedMissions, req, out var merged, out bool refresh))
            {
                SendCrewMissionsToSession(session);
                return;
            }

            if (req.FreightId != Guid.Empty)
            {
                HandleFreightJournal(session, actor, crew, req, merged, wallNowMs);
                return;
            }
            // A legacy journal is not permission to replace, abandon or advance a
            // generation-bound slot. Unchanged neighbors still merge normally.
            if (crew.SavedMissions.Any(m => (!merged.Contains(m) || req.Op == CrewMissionOp.DeliverCargo && req.Slot == m.MissionIndex) &&
                Economy.FreightId(crew.CrewId, m.MissionIndex) != Guid.Empty))
            {
                SendCrewMissionsToSession(session);
                return;
            }

            // Native journal changes alone cannot prove a server-authorized reward
            // and must never complete, create or advance a mission in credit mode.
            // Read/abandon remain available for earlier saved native missions.
            if (HasCanonicalCargoCredit &&
                (req.Op == CrewMissionOp.AcceptOrUpdateSlot || req.Op == CrewMissionOp.DeliverCargo ||
                 (req.Op == CrewMissionOp.SyncSnapshot && !crew.SavedMissions.SequenceEqual(merged)) ||
                 (req.Op == CrewMissionOp.AbandonSlot && !crew.SavedMissions
                    .Where(m => m.MissionIndex != req.Slot).SequenceEqual(merged))))
            {
                SendNativeCreditMissionUnavailable(session);
                SendCrewMissionsToSession(session);
                return;
            }

            bool journalUnchanged = System.Linq.Enumerable.SequenceEqual(crew.SavedMissions, merged);
            if (journalUnchanged &&
                (req.Op != CrewMissionOp.DeliverCargo || (req.RepAmount == 0 && req.RewardAmount == 0 && !req.MissionCompleted)))
            {
                if (refresh || req.Op == CrewMissionOp.DeliverCargo) SendCrewMissionsToSession(session);
                return;
            }
            if (!journalUnchanged) FenceLegacyReleasedMissions(crew, merged);
            byte safeCurrencyRegion = req.CurrencyRegion < 4 ? req.CurrencyRegion : (byte)0;
            byte safeRepRegion = req.RepRegion < 4 ? req.RepRegion : (byte)0;

            if (req.Op == CrewMissionOp.DeliverCargo)
            {
                int origin = !journalUnchanged && req.RepAmount > 0 && req.RepRegion < 4
                    ? DeliveredOriginRegion(session, crew, merged, req.RepRegion) : -1;
                if (!journalUnchanged)
                {
                    Economy.SyncCrewMissions(session.PlayerId, crew.CrewId, merged, wallNowMs);
                    FlushPendingCargoChanges();
                }

                if (!HasCanonicalCargoCredit && req.RepAmount != 0)
                {
                    Economy.ApplyCrewMissionReputation(session.PlayerId, crew.CrewId, safeRepRegion, req.RepAmount, wallNowMs);
                    if (origin >= 0)
                    {
                        Economy.ApplyCrewMissionReputation(session.PlayerId, crew.CrewId, (byte)origin, req.RepAmount, wallNowMs);
                        // A second reputation-only notice keeps old clients in sync without
                        // a duplicate payout or completion. The actor already got both.
                        BroadcastCrewMissions(crew.CrewId, session.SessionId, true, 0,
                            safeCurrencyRegion, (byte)origin, req.RepAmount, false);
                    }
                    for (int i = 0; i < crew.MemberPlayerIds.Count; i++)
                    {
                        if (_onlineSessionByPlayerId.TryGetValue(crew.MemberPlayerIds[i], out uint rSessId) &&
                            _sessionsById.TryGetValue(rSessId, out WorldClientSession rSess))
                        {
                            rSess.SkipRepOverwriteUntilWallMs = wallNowMs + 5000L;
                        }
                    }
                }

                BroadcastCrewMissions(
                    crew.CrewId,
                    excludeSessionId: session.SessionId,
                    hasRewardNotice: (!HasCanonicalCargoCredit && (req.RewardAmount != 0 || req.RepAmount != 0)) || req.MissionCompleted,
                    HasCanonicalCargoCredit ? 0 : req.RewardAmount,
                    safeCurrencyRegion,
                    safeRepRegion,
                    HasCanonicalCargoCredit ? 0 : req.RepAmount,
                    req.MissionCompleted);
                if (refresh) SendCrewMissionsToSession(session);
                if (!crew.IsExplicitTeam) SendCrewRosterToSession(session);
                return;
            }

            Economy.SyncCrewMissions(session.PlayerId, crew.CrewId, merged, wallNowMs);
            FlushPendingCargoChanges();
            if (refresh) SendCrewMissionsToSession(session);
            if (!crew.IsExplicitTeam) SendCrewRosterToSession(session);
            BroadcastCrewMissions(crew.CrewId, excludeSessionId: session.SessionId, false, 0, 0, 0, 0, false);
        }

        private void BroadcastWalletStateForCrewId(Guid crewId)
        {
            if (!Database.Crews.TryGetValue(crewId, out CrewRecord crew))
                return;
            for (int i = 0; i < crew.MemberPlayerIds.Count; i++)
            {
                if (_onlineSessionByPlayerId.TryGetValue(crew.MemberPlayerIds[i], out uint mSessId) &&
                    _sessionsById.TryGetValue(mSessId, out WorldClientSession mSess) &&
                    mSess.Stage == PeerJoinStage.Playing)
                {
                    SendPersonalWalletSnapshot(mSess);
                }
            }
        }

        private void SendCrewMissionsToSession(WorldClientSession session, bool projectReputation = false, bool retryReputation = false)
        {
            if (session == null || !Database.Players.TryGetValue(session.PlayerId, out PlayerRecord pr))
                return;
            if (!Database.Crews.TryGetValue(pr.CrewId, out CrewRecord crew))
                return;
            var state = new CrewMissionStateMsg
            {
                CrewId = crew.CrewId,
                Revision = (uint)(Database.DomainRevision & 0xFFFFFFFFUL),
                Missions = crew.SavedMissions != null ? crew.SavedMissions.ToArray() : Array.Empty<MissionEntry>(),
            };
            StampFreightProjection(state, session, crew);
            if (projectReputation && session.SupportsPreparedMissionReputationFence && !HasCanonicalCargoCredit)
                StampPreparedReputation(session, pr, state, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), retryReputation);
            _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, state);
        }

        // Scope this counter to an authenticated subscription. The native projection
        // is private to the player, never a crew member's profile broadcast.
        private static void StampPreparedReputation(WorldClientSession session, PlayerRecord pr,
            CrewMissionStateMsg state, long now, bool retry = false)
        {
            if (session.RequiredReputationGeneration == 0)
                session.RequiredReputationGeneration = ((ulong)session.SubscriptionId << 32) | 1UL;
            else if (!retry) session.RequiredReputationGeneration++;
            state.ReputationGeneration = session.RequiredReputationGeneration;
            state.AbsoluteReputation = new int[CrewMissionStateMsg.NativeReputationRegions];
            for (int i = 0; i < state.AbsoluteReputation.Length; i++)
                if (pr.Reputation != null && i < pr.Reputation.Length)
                    state.AbsoluteReputation[i] = Math.Max(0, Math.Min(999999, pr.Reputation[i]));
            session.NextReputationProjectionWallMs = now + 2000L;
        }

        private void BroadcastCrewMissions(
            Guid crewId,
            uint excludeSessionId,
            bool hasRewardNotice,
            int rewardAmount,
            byte currencyRegion,
            byte repRegion,
            int repAmount,
            bool missionCompleted)
        {
            if (!Database.Crews.TryGetValue(crewId, out CrewRecord crew))
                return;
            var journal = crew.SavedMissions != null ? crew.SavedMissions.ToArray() : Array.Empty<MissionEntry>();
            uint revision = (uint)Database.DomainRevision;
            for (int i = 0; i < crew.MemberPlayerIds.Count; i++)
            {
                if (_onlineSessionByPlayerId.TryGetValue(crew.MemberPlayerIds[i], out uint mSessId) &&
                    mSessId != excludeSessionId &&
                    _sessionsById.TryGetValue(mSessId, out WorldClientSession mSess) &&
                    mSess.Stage == PeerJoinStage.Playing)
                {
                    if (mSess.SupportsBoundMissionCargo && !hasRewardNotice) SendCrewMissionsToSession(mSess);
                    else
                    {
                        var msg = new CrewMissionStateMsg
                        {
                            CrewId = crew.CrewId,
                            Revision = revision,
                            Missions = journal,
                            HasRewardNotice = hasRewardNotice,
                            RewardAmount = rewardAmount,
                            CurrencyRegion = currencyRegion,
                            RepRegion = repRegion,
                            RepAmount = repAmount,
                            MissionCompleted = missionCompleted,
                        };
                        StampFreightProjection(msg, mSess, crew);
                        _transport.SendToPeer(mSess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, msg);
                    }
                }
            }
        }

        private void SendCrewRosterToSession(WorldClientSession session)
        {
            if (session == null || session.Stage != PeerJoinStage.Playing)
                return;
            CrewRosterStateMsg roster = BuildCrewRosterStateMsg(session.PlayerId, session.RequestedRosterBoat);
            if (roster != null)
                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, roster);
        }

        private void SendCrewRosterNowToCrew(Guid crewId)
        {
            if (crewId == Guid.Empty || !Database.Crews.TryGetValue(crewId, out CrewRecord crew) || crew == null)
                return;
            for (int i = 0; i < crew.MemberPlayerIds.Count; i++)
            {
                if (_onlineSessionByPlayerId.TryGetValue(crew.MemberPlayerIds[i], out uint sid) &&
                    _sessionsById.TryGetValue(sid, out WorldClientSession peer) &&
                    peer.Stage == PeerJoinStage.Playing)
                    SendCrewRosterToSession(peer);
            }
        }

        private void BroadcastCrewRosterToAllPlaying()
        {
            FlushPendingCargoChanges();
            if (ClockMs >= _rosterNextMs) { SendCrewRosterToAll(); return; }
            _rosterDue = true;
            _rostersDeferred++;
        }

        // Every player gets the whole list, so its cost grows with players x (players + boats).
        // A small world sends each change at once. A large one sends the first change and joins the next ones.
        private long _rosterNextMs;
        private bool _rosterDue;
        private uint _rostersDeferred;
        private RosterShared _rosterShared;

        internal static int RosterPauseMs(int players, int boats)
        {
            long pause = (long)players * (players + boats) / 50;
            return pause < 100 ? 0 : (int)Math.Min(5000, pause);
        }

        private void TickCrewRoster()
        {
            if (_rosterDue && ClockMs >= _rosterNextMs) SendCrewRosterToAll();
        }

        private void SendCrewRosterToAll()
        {
            _rosterDue = false;
            int players = 0;
            _rosterShared = new RosterShared();
            try
            {
                foreach (var s in _sessionsById.Values)
                {
                    if (s.Stage != PeerJoinStage.Playing || s.PlayerId == Guid.Empty) continue;
                    SendCrewRosterToSession(s);
                    players++;
                }
            }
            finally { _rosterShared = null; }
            _rosterNextMs = ClockMs + RosterPauseMs(players, Database.Vessels.Count);
        }

        // The parts of a roster that are the same for every viewer of one broadcast.
        private sealed class RosterShared
        {
            internal List<VesselRecord> Vessels;
            internal OnlinePlayerEntryDto[] Online;
            internal readonly Dictionary<Guid, string> Places = new Dictionary<Guid, string>();
        }

        private string DescribeVesselPlace(RosterShared shared, VesselRecord vessel)
        {
            if (!shared.Places.TryGetValue(vessel.VesselId, out string place))
                shared.Places[vessel.VesselId] = place = WorldPortCatalog.FormatLocationHint(vessel.RealPos);
            return place;
        }

        internal CrewRosterStateMsg BuildCrewRosterStateMsg(Guid viewerPlayerId, ushort requestedBoatIndex = 0)
        {
            if (!Database.Players.TryGetValue(viewerPlayerId, out PlayerRecord viewer) ||
                !Database.Crews.TryGetValue(viewer.CrewId, out CrewRecord crew))
                return null;

            string viewerPubKeyHex = "";
            uint viewerBubbleId = 0;
            if (_onlineSessionByPlayerId.TryGetValue(viewerPlayerId, out uint viewerSessId) &&
                _sessionsById.TryGetValue(viewerSessId, out WorldClientSession viewerSess))
            {
                viewerPubKeyHex = viewerSess.IdentityPubKeyHex ?? "";
                viewerBubbleId = viewerSess.Routing.BubbleId;
            }
            bool viewerIsAdmin = Identity.IsAdmin(viewerPlayerId, viewerPubKeyHex);

            byte crewMode = (byte)(Config.IsSingleCrewMode ? 1 : 0);
            int memberLimit = CrewRosterStateMsg.MaxMembers;
            IEnumerable<Guid> memberIds = crew.MemberPlayerIds;
            // A global crew can include years of offline profiles. Keep every playing member visible.
            if (Config.IsSingleCrewMode && crew.MemberPlayerIds.Count > memberLimit)
                memberIds = memberIds.OrderByDescending(id => _onlineSessionByPlayerId.TryGetValue(id, out uint sid) &&
                    _sessionsById.TryGetValue(sid, out var peer) && peer.Stage == PeerJoinStage.Playing);
            var members = new List<CrewMemberDto>();
            foreach (Guid mid in memberIds)
            {
                if (members.Count == memberLimit) break;
                if (!Database.Players.TryGetValue(mid, out PlayerRecord mpr))
                    continue;
                uint netId = 0u;
                ushort aboard = 0;
                Vector3 memberRealPos = mpr.SupportPos;
                if (mpr.IsOnline && _onlineSessionByPlayerId.TryGetValue(mid, out uint sId) &&
                    _sessionsById.TryGetValue(sId, out WorldClientSession ms))
                {
                    netId = ms.NetId;
                    aboard = ms.AboardBoatIndex;
                    memberRealPos = ms.Routing.RealPos;
                    if (memberRealPos == Vector3.zero && aboard != 0 &&
                        Database.TryGetVesselByBoatIndex(aboard, out VesselRecord mav) && mav != null)
                        memberRealPos = mav.RealPos;
                }
                else if (mpr.SupportKind == SupportAnchorKind.Vessel)
                {
                    VesselRecord ov = null;
                    if (mpr.SupportVesselId != Guid.Empty)
                        Database.Vessels.TryGetValue(mpr.SupportVesselId, out ov);
                    if (ov == null && mpr.SupportBoatIndex != 0 && mpr.SupportBoatIndex != ushort.MaxValue)
                        Database.TryGetVesselByBoatIndex(mpr.SupportBoatIndex, out ov);
                    memberRealPos = (ov != null && !ov.IsStored) ? ov.RealPos : Database.DefaultSpawnPos;
                }
                members.Add(new CrewMemberDto
                {
                    PlayerId = mid,
                    Name = SanitizeForLog(mpr.Name),
                    OnlineNetId = netId,
                    Online = mpr.IsOnline,
                    IsLeader = crew.LeaderPlayerId == mid,
                    AboardBoatIndex = aboard,
                    LocationHint = WorldPortCatalog.FormatLocationHint(memberRealPos),
                });
            }

            var crewBoats = new List<ushort>();
            var boatOwners = new List<BoatCrewOwnerDto>();
            RosterShared common = _rosterShared ?? new RosterShared();
            if (common.Vessels == null)
            {
                common.Vessels = new List<VesselRecord>();
                foreach (var vessel in Database.Vessels.Values)
                    if (vessel != null && !vessel.IsStored)
                        common.Vessels.Add(vessel);
                common.Vessels.Sort((a, b) => a.BoatIndex.CompareTo(b.BoatIndex));
            }
            List<VesselRecord> vesselsSorted = common.Vessels;
            if (vesselsSorted.Count > CrewRosterStateMsg.MaxBoats)
            {
                vesselsSorted = new List<VesselRecord>(vesselsSorted);
                int Priority(VesselRecord vessel)
                {
                    if (vessel.BoatIndex == requestedBoatIndex) return 0;
                    if (vessel.VesselId == viewer.SupportVesselId) return 1;
                    if (vessel.OwnerCrewId == crew.CrewId) return 2;
                    if (viewerBubbleId != 0 && vessel.AssignedBubbleId == viewerBubbleId) return 3;
                    return 4;
                }
                vesselsSorted.Sort((a, b) =>
                {
                    int priority = Priority(a).CompareTo(Priority(b));
                    return priority != 0 ? priority : a.BoatIndex.CompareTo(b.BoatIndex);
                });
                // Only distant boats of other crews may be left out. The client asks for one when it needs it.
                int keep = Math.Max(CrewRosterStateMsg.MaxBoats, vesselsSorted.Count(vessel => Priority(vessel) < 4));
                vesselsSorted.RemoveRange(keep, vesselsSorted.Count - keep);
                vesselsSorted.Sort((a, b) => a.BoatIndex.CompareTo(b.BoatIndex));
            }
            foreach (var vr in vesselsSorted)
            {
                if (vr.OwnerCrewId == crew.CrewId)
                    crewBoats.Add(vr.BoatIndex);

                string ownerName = "";
                if (vr.OwnerCrewId != Guid.Empty && Database.Crews.TryGetValue(vr.OwnerCrewId, out CrewRecord ownerCrew))
                    ownerName = SanitizeForLog(ownerCrew.Name);

                VesselCatalogService vesselCatalog = VesselCatalog ?? VesselCatalogService.Default;
                string vesselName = !string.IsNullOrWhiteSpace(vr.CustomName)
                    ? SanitizeForLog(vr.CustomName, VesselManifestDto.MaxCustomNameChars)
                    : vesselCatalog.DescribeHull(vr.PrefabIndex);

                bool ownCrewBoat = Config.IsSingleCrewMode || vr.OwnerCrewId == crew.CrewId;
                boatOwners.Add(new BoatCrewOwnerDto
                {
                    BoatIndex = vr.BoatIndex,
                    VesselId = vr.VesselId,
                    PrefabIndex = vr.PrefabIndex,
                    OwnerCrewId = vr.OwnerCrewId,
                    OwnerName = ownerName,
                    VesselName = vesselName,
                    SellRefundGold = vesselCatalog.GetSellRefundGold(vr.PrefabIndex, vr.PurchasePriceGold),
                    IsPersonalOwner = vr.OriginalOwnerPlayerId == viewerPlayerId,
                    PrivateControls = vr.PrivateControls && vr.OriginalOwnerPlayerId != Guid.Empty,
                    LocationHint = ownCrewBoat ? DescribeVesselPlace(common, vr) : "",
                });
            }

            if (common.Online == null) common.Online = BuildOnlinePlayers();

            var invites = new List<CrewInviteDto>();
            foreach (var inv in _pendingCrewInvites.Values)
            {
                if (inv.TargetPlayerId != viewerPlayerId) continue;
                string cName = "";
                bool shared = false;
                if (Database.Crews.TryGetValue(inv.CrewId, out CrewRecord invCrew))
                {
                    cName = SanitizeForLog(invCrew.Name);
                    shared = invCrew.UseSharedTreasury;
                }
                invites.Add(new CrewInviteDto
                {
                    InviteId = inv.InviteId,
                    FromPlayerId = inv.FromPlayerId,
                    FromPlayerName = SanitizeForLog(inv.FromPlayerName),
                    CrewId = inv.CrewId,
                    CrewName = cName,
                    UseSharedTreasury = shared,
                });
                if (invites.Count >= CrewRosterStateMsg.MaxInvites)
                    break;
            }

            var teams = new List<PublicTeamDto>();
            var applications = new List<CrewMemberDto>();
            int active = crew.ActiveContracts.Count;
            foreach (var mission in crew.SavedMissions)
                if (mission.GoodCount != 0 || mission.GoodPrefabIndex != 0) active++;
            if (!Config.IsSingleCrewMode)
            {
                if (!crew.IsExplicitTeam)
                {
                    foreach (var candidate in Database.Crews.Values)
                    {
                        if (!candidate.IsExplicitTeam || candidate.IsGlobalSingleCrew || candidate.MemberPlayerIds.Count == 0) continue;
                        Database.Players.TryGetValue(candidate.LeaderPlayerId, out PlayerRecord leader);
                        teams.Add(new PublicTeamDto
                        {
                            CrewId = candidate.CrewId, Name = candidate.Name, LeaderName = leader?.Name ?? "",
                            MemberCount = (byte)Math.Min(CrewRosterStateMsg.MaxMembers, candidate.MemberPlayerIds.Count),
                            JoinPolicy = (byte)candidate.JoinPolicy, Shared = candidate.UseSharedTreasury,
                            Applied = candidate.PendingJoinRequests.Contains(viewerPlayerId),
                        });
                        if (teams.Count == CrewRosterStateMsg.MaxTeams) break;
                    }
                    teams.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
                }
                if (crew.LeaderPlayerId == viewerPlayerId)
                    foreach (Guid id in crew.PendingJoinRequests)
                        if (Database.Players.TryGetValue(id, out PlayerRecord applicant))
                            applications.Add(new CrewMemberDto { PlayerId = id, Name = applicant.Name });
            }
            return new CrewRosterStateMsg
            {
                Teams = teams.ToArray(),
                Applications = applications.ToArray(),
                SoloMissions = crew.IsExplicitTeam ? (byte)0 : (byte)Math.Min(5, active),
                JoinPolicy = (byte)crew.JoinPolicy,
                OwnershipPolicy = (byte)Config.ItemOwnershipPolicy,
                CrewMode = crewMode,
                AllowCrewVesselTeleport = Config.AllowCrewVesselTeleport,
                LockVesselsToCrew = Config.LockVesselsToCrew,
                PassOutRecoverToPort = Config.PassOutRecoverToPort,
                ShopsOpenAtNight = Config.ShopsOpenAtNight,
                ViewerIsAdmin = viewerIsAdmin,
                LocalPlayerId = viewerPlayerId,
                CrewId = crew.CrewId,
                CrewName = SanitizeForLog(crew.Name),
                LeaderPlayerId = crew.LeaderPlayerId,
                IsSoloCrew = IsSoloInviteRecipient(viewer),
                UseSharedTreasury = crew.UseSharedTreasury,
                CanClaimStarterBoat = !Config.IsSingleCrewMode && viewer != null && viewer.HasCompletedInitialSpawn && !viewer.StarterBoatGranted,
                Treasury = (int[])(crew.Treasury ?? new int[4]).Clone(),
                PersonalCurrencies = (int[])(viewer.Currencies ?? new int[4]).Clone(),
                PersonalReserve = (int[])(viewer.PersonalReserve ?? new int[4]).Clone(),
                Members = members.ToArray(),
                CrewBoatIndices = crewBoats.ToArray(),
                BoatOwners = boatOwners.ToArray(),
                OnlinePlayers = common.Online,
                PendingInvites = invites.ToArray(),
            };
        }

        private OnlinePlayerEntryDto[] BuildOnlinePlayers()
        {
            var onlinePlayers = new List<OnlinePlayerEntryDto>();
            foreach (var s in _sessionsById.Values)
            {
                if (s.Stage != PeerJoinStage.Playing || s.PlayerId == Guid.Empty) continue;
                if (!Database.Players.TryGetValue(s.PlayerId, out PlayerRecord opr)) continue;
                string cName = "";
                if (Database.Crews.TryGetValue(opr.CrewId, out CrewRecord oCrew))
                    cName = SanitizeForLog(oCrew.Name);
                onlinePlayers.Add(new OnlinePlayerEntryDto
                {
                    PlayerId = s.PlayerId,
                    NetId = s.NetId,
                    Name = SanitizeForLog(opr.Name),
                    CrewId = opr.CrewId,
                    CrewName = cName,
                    IsSolo = IsSoloInviteRecipient(opr),
                    PingMs = s.HasPingSample
                        ? (ushort)Math.Min((int)OnlinePlayerEntryDto.UnknownPing - 1, s.PingMs)
                        : OnlinePlayerEntryDto.UnknownPing,
                });
                if (onlinePlayers.Count >= CrewRosterStateMsg.MaxOnlinePlayers)
                    break;
            }
            return onlinePlayers.ToArray();
        }

        private void PrunePlayerCrewInvites(Guid playerId)
        {
            if (_pendingCrewInvites.Count == 0 || playerId == Guid.Empty) return;
            List<uint> removeKeys = null;
            foreach (var kv in _pendingCrewInvites)
            {
                if (kv.Value.FromPlayerId == playerId || kv.Value.TargetPlayerId == playerId)
                    (removeKeys ?? (removeKeys = new List<uint>())).Add(kv.Key);
            }
            if (removeKeys != null)
            {
                for (int i = 0; i < removeKeys.Count; i++)
                    _pendingCrewInvites.Remove(removeKeys[i]);
            }
        }

        private bool IsSoloInviteRecipient(PlayerRecord player)
            => Database.Crews.TryGetValue(player.CrewId, out var crew) && !crew.IsExplicitTeam &&
               !crew.IsGlobalSingleCrew && crew.MemberPlayerIds.Count == 1 && crew.MemberPlayerIds[0] == player.PlayerId;

        private static bool CanInviteToCrew(PlayerRecord player, CrewRecord crew)
            => player.CrewId == crew.CrewId && crew.LeaderPlayerId == player.PlayerId && !crew.IsGlobalSingleCrew;

        private void SendCrewInviteError(WorldClientSession session, string detail)
        {
            SendCrewRosterToSession(session);
            SendCrewInviteNotice(session, GameplayNoticeKind.ActionUnavailable, detail);
        }

        private void SendCrewInviteNotice(WorldClientSession session, GameplayNoticeKind kind, string detail)
        {
            _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                new GameplayNoticeMsg { Kind = kind, Detail = detail });
        }

        internal void RefreshPendingCrewInvites(long nowWallMs)
        {
            if (_pendingCrewInvites.Count == 0) return;
            List<uint> expired = null;
            HashSet<Guid> recipients = null;
            foreach (var kv in _pendingCrewInvites)
            {
                var invite = kv.Value;
                if (nowWallMs < invite.ExpiresAtMs &&
                    Database.Crews.TryGetValue(invite.CrewId, out var crew) &&
                    Database.Players.TryGetValue(invite.FromPlayerId, out var sender) && CanInviteToCrew(sender, crew) &&
                    Database.Players.TryGetValue(invite.TargetPlayerId, out var recipient) && IsSoloInviteRecipient(recipient))
                    continue;
                (expired ?? (expired = new List<uint>())).Add(kv.Key);
                (recipients ?? (recipients = new HashSet<Guid>())).Add(invite.TargetPlayerId);
            }
            if (expired == null) return;
            foreach (uint id in expired) _pendingCrewInvites.Remove(id);
            foreach (Guid recipient in recipients)
            {
                if (_onlineSessionByPlayerId.TryGetValue(recipient, out uint sessionId) &&
                    _sessionsById.TryGetValue(sessionId, out var session) && session.Stage == PeerJoinStage.Playing)
                    SendCrewRosterToSession(session);
            }
        }

    }
}
