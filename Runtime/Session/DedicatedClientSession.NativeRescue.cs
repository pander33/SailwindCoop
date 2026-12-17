using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    internal enum NativeRescueClientPhase { Preparing, Confirming, Checking, Historical }

    internal sealed class NativeRescueClientAttempt
    {
        internal readonly ulong Epoch, Session;
        internal readonly Guid Player, Nonce;
        internal Guid Ticket, Vessel;
        internal ushort Boat;
        internal uint Generation;
        internal NativeRescueClientPhase Phase;
        internal float Deadline;
        internal WalletStateMsg Wallet;

        internal NativeRescueClientAttempt(ulong epoch, ulong session, Guid player, Guid nonce)
        { Epoch = epoch; Session = session; Player = player; Nonce = nonce; }

        internal bool CanUse(NativeRescueWire.ReplyBody reply, ulong session, Guid player)
        {
            if (reply == null || reply.Epoch != Epoch || session != Session || player != Player) return false;
            if (Phase == NativeRescueClientPhase.Preparing)
                return reply.Kind == NativeRescueRequest.Prepare && reply.Id == Nonce;
            if (Ticket == Guid.Empty || reply.Id != Ticket) return false;
            if (Phase == NativeRescueClientPhase.Historical) return reply.Kind == NativeRescueRequest.Status;
            return reply.Kind == NativeRescueRequest.Confirm || (Phase == NativeRescueClientPhase.Checking &&
                reply.Kind == NativeRescueRequest.Status);
        }

        internal bool CanProject(NativeRescueWire.ReplyBody reply, ulong session, Guid player) =>
            Phase != NativeRescueClientPhase.Historical && Phase != NativeRescueClientPhase.Preparing &&
            CanUse(reply, session, player) && reply.Status == NativeRescueResult.Committed && reply.CanProject;

        internal bool MatchesResult(NativeRescueOutcome outcome, Guid vessel, ushort boat, uint generation)
        {
            if (outcome != NativeRescueOutcome.VesselAndShore &&
                (vessel != Guid.Empty || boat != 0 || generation != 0)) return false;
            if (outcome == NativeRescueOutcome.ShoreOnly) return true;
            if (Vessel == Guid.Empty || Boat == 0 || Generation == 0) return false;
            if (outcome == NativeRescueOutcome.ShoreOnlyOccupied) return true;
            return outcome == NativeRescueOutcome.VesselAndShore && vessel == Vessel &&
                boat == Boat && Generation != uint.MaxValue && generation == Generation + 1u;
        }

        internal bool RequireExplicitRetryAfter(bool projected, bool wasRequired, bool receiptFound) =>
            Phase == NativeRescueClientPhase.Historical ? wasRequired || !receiptFound : !projected;
    }

    public sealed partial class DedicatedClientSession
    {
        internal bool SupportsNativeRescueV2 { get; private set; }
        private bool _offeredNativeRescue, _checkedNativeRescueJournal, _rescueJournalBlocked;
        private ulong _appliedNativeRescueOperation;
        private uint _nativePoseSequence, _nativeCharacterSequence;
        private NativeRescueClientAttempt _nativeRescue;
        private bool _nativeRecoveryHeld;
        private bool _needsExplicitRescueRetry;
        private string _nativeRescueJournal;
        internal bool HoldsNativeRescueWallet => _nativeRecoveryHeld;

        private bool NativeRescueIsLive => SupportsNativeRescueV2 && IsConnected &&
            State == DedicatedClientState.Playing && _joinCommitted && (!SupportsScopedAuthorityV1 || _scopedLiveReceived);
        private bool NativeRescueCanProject => NativeRescueIsLive && GameState.playing && !GameState.currentlyLoading;

        private static bool TryGetNativeRescueGameIdentity(out string digest, out string sceneDigest)
        {
            digest = sceneDigest = "";
            return RecoveryPatches.NativeRescuePrefixReady && !EconomyOverhaulCompat.Present &&
                NativeSailwindBuild.TryRecoveryIdentity(out digest, out sceneDigest);
        }

        internal void BeginNativeRescue(RecoveryReason reason, Guid vessel, ushort boat, uint generation)
        {
            if (!NativeRescueCanProject || _rescueJournalBlocked) return;
            TryQueryPreviousNativeRescue();
            if (_nativeRescue != null || _rescueJournalBlocked) return;
            if (_needsExplicitRescueRetry && reason != RecoveryReason.requested) return;
            if (!RecoveryPatches.CanApplyNativeRescue || WalletSync.Instance == null || !WalletSync.Ready ||
                PlayerGold.currency.Length != 4)
            {
                CoopBehaviour.Instance?.ShowToast("Recovery is not ready in this scene.", 5f);
                return;
            }

            // Submit existing real purchases/expenses before the Confirm market barrier.
            WalletSync.Instance?.FlushDedicatedDelta();
            _nativeRescue = new NativeRescueClientAttempt(WorldEpoch, SessionId, PlayerId, Guid.NewGuid())
            { Phase = NativeRescueClientPhase.Preparing, Deadline = Time.realtimeSinceStartup + 6f,
              Vessel = vessel, Boat = boat, Generation = generation };
            _nativeRecoveryHeld = true;
            try
            {
                RecoveryPatches.HoldNativeRescueControls();
                if (SendNativeRescueControl(NativeRescueWire.Request(NativeRescueRequest.Prepare, WorldEpoch,
                    _nativeRescue.Nonce, vessel, boat, generation))) return;
            }
            catch (Exception ex) { Plugin.Logger?.LogWarning("[Native rescue] Prepare: " + ex.Message); }
            FinishNativeRescueClient(clearJournal: false, "Could not request recovery. Use Recover to try again.");
        }

        private bool SendNativeRescueControl(BubbleControlEnvelopeMsg msg)
        {
            if (!NativeRescueIsLive || !CanSendScopedMessage(msg)) return false;
            var w = Protocol.WriteShared(msg);
            _serverPeer.Send(w, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered);
            NetTrafficStats.RecordSend(msg.Type, w.Length);
            return true;
        }

        // Opted-in inputs are never sent untagged. Unrelated game/Classic streams are unchanged.
        private bool TrySendNativeRescueSample(INetMessage msg, DeliveryMethod method)
        {
            if (!SupportsNativeRescueV2 || !(msg is PlayerStateMsg) && !(msg is PlayerCharacterStateMsg)) return false;
            if (!NativeRescueCanProject || _nativeRecoveryHeld) return true;
            bool pose = msg is PlayerStateMsg;
            uint sequence = pose ? NextNativeRescueSequence(ref _nativePoseSequence) :
                StampNativeRescueCharacter((PlayerCharacterStateMsg)msg);
            var wire = NativeRescueWire.Sample(WorldEpoch, _appliedNativeRescueOperation, sequence, msg);
            PeerExt.Send(_serverPeer, wire, pose ? DeliveryMethod.Unreliable : DeliveryMethod.ReliableOrdered);
            return true;
        }

        private uint StampNativeRescueCharacter(PlayerCharacterStateMsg state)
        {
            state.RecoveryEpoch = WorldEpoch;
            state.RecoverySession = SessionId;
            state.RecoveryOperation = _appliedNativeRescueOperation;
            state.RecoverySequence = NextNativeRescueSequence(ref _nativeCharacterSequence);
            return state.RecoverySequence;
        }

        private static uint NextNativeRescueSequence(ref uint counter) { if (++counter == 0) ++counter; return counter; }

        private bool HandleNativeRescuePacket(INetMessage msg, NetPeer peer, byte channel, DeliveryMethod method)
        {
            if (!(msg is BubbleControlEnvelopeMsg envelope) || !NativeRescueWire.IsEnvelope(envelope.SubType)) return false;
            if (!NativeRescueIsLive || !IsServerPeer(peer) || method != DeliveryMethod.ReliableOrdered || channel != PeerExt.MarketChannel ||
                !NativeRescueWire.TryReply(envelope, out var reply) || _nativeRescue?.CanUse(reply, SessionId, PlayerId) != true) return true;

            var attempt = _nativeRescue;
            if (reply.Status == NativeRescueResult.Prepared)
            {
                try { SaveNativeRescueTicket(reply.Ticket); }
                catch (Exception ex)
                {
                    Plugin.Logger?.LogWarning("[Native rescue] Can't save status ticket: " + ex.Message);
                    FinishNativeRescueClient(clearJournal: false, "Recovery not started: its status could not be saved.");
                    return true;
                }
                attempt.Ticket = reply.Ticket;
                attempt.Phase = NativeRescueClientPhase.Confirming;
                attempt.Deadline = Time.realtimeSinceStartup + 6f;
                if (!SendNativeRescueControl(NativeRescueWire.Request(NativeRescueRequest.Confirm, WorldEpoch, attempt.Ticket)))
                    RequireNativeRescueRejoin("Recovery confirmation is unknown. Rejoin to check.");
            }
            else if (reply.Status == NativeRescueResult.Committed)
            {
                if (attempt.CanProject(reply, SessionId, PlayerId) && reply.Result != null &&
                    attempt.MatchesResult(reply.Result.Outcome, reply.Result.Vessel, reply.Result.Boat, reply.Result.Generation))
                {
                    try
                    {
                        if (!NativeRescueCanProject || reply.Wallet == null ||
                            WalletSync.Instance?.ApplyNativeRescueWallet(reply.Wallet) != true ||
                            !RecoveryPatches.TryProjectNativeRescue(reply.Result))
                        { RequireNativeRescueRejoin("Recovery was saved. Rejoin to apply it."); return true; }
                        _appliedNativeRescueOperation = reply.Operation;
                        if (!SendNativeRescueControl(NativeRescueWire.Request(NativeRescueRequest.Applied, WorldEpoch,
                            attempt.Ticket, appliedOperation: reply.Operation)))
                        { RequireNativeRescueRejoin("Recovery was saved. Rejoin to finish synchronization."); return true; }
                        FinishNativeRescueClient(clearJournal: true, reply.Result.Outcome == NativeRescueOutcome.ShoreOnlyOccupied
                            ? "Recovered ashore. The vessel stayed with its crew." :
                            reply.Result.Outcome == NativeRescueOutcome.ShoreOnly ? "Recovered ashore. No vessel moved." : "Recovered.",
                            projected: true);
                    }
                    catch (Exception ex)
                    {
                        Plugin.Logger?.LogWarning("[Native rescue] Committed projection: " + ex.Message);
                        RequireNativeRescueRejoin("Recovery was saved. Rejoin to apply it.");
                    }
                }
                else if (attempt.Phase == NativeRescueClientPhase.Historical)
                    FinishNativeRescueClient(clearJournal: true, "Previous recovery was saved. Current position was not changed.",
                        historicalReceiptFound: true);
                else RequireNativeRescueRejoin("Recovery was saved. Rejoin to load the current world.");
            }
            else if (reply.Status == NativeRescueResult.Uncertain)
                RequireNativeRescueRejoin("Recovery confirmation is unknown. Rejoin to check.");
            else if (reply.Status == NativeRescueResult.Unknown && attempt.Phase != NativeRescueClientPhase.Historical)
                RequireNativeRescueRejoin("No recovery result was confirmed. Rejoin before trying again.");
            else
                FinishNativeRescueClient(clearJournal: attempt.Ticket != Guid.Empty,
                    attempt.Phase == NativeRescueClientPhase.Historical ? "No previous recovery receipt was found. Use Recover to try again." :
                    "Recovery refused. No recovery charge was applied.");
            return true;
        }

        private bool HoldNativeRescueWalletState(INetMessage msg)
        {
            if (!(msg is WalletStateMsg wallet) || _nativeRescue == null || !_nativeRecoveryHeld ||
                _nativeRescue.Phase == NativeRescueClientPhase.Preparing) return false;
            _nativeRescue.Wallet = wallet;
            return true;
        }

        private void TickNativeRescue()
        {
            if (!NativeRescueIsLive) return;
            TryQueryPreviousNativeRescue();
            var active = _nativeRescue;
            if (active == null || Time.realtimeSinceStartup < active.Deadline) return;
            if (active.Phase == NativeRescueClientPhase.Confirming)
            {
                active.Phase = NativeRescueClientPhase.Checking;
                active.Deadline = Time.realtimeSinceStartup + 6f;
                if (SendNativeRescueControl(NativeRescueWire.Request(NativeRescueRequest.Status, WorldEpoch, active.Ticket))) return;
            }
            else if (active.Phase == NativeRescueClientPhase.Preparing)
            {
                FinishNativeRescueClient(clearJournal: false, "Recovery did not start. Use Recover to try again.");
                return;
            }
            else if (active.Phase == NativeRescueClientPhase.Historical)
            {
                // Don't disconnect an otherwise healthy rejoin just because old status is down.
                // Keep the journal and block a new rescue until another connection checks it.
                _rescueJournalBlocked = true;
                _nativeRescue = null;
                CoopBehaviour.Instance?.ShowToast("Previous recovery status unavailable. Rejoin before requesting another.", 6f);
                return;
            }
            RequireNativeRescueRejoin("Recovery confirmation is unknown. Rejoin to check.");
        }

        private void FinishNativeRescueClient(bool clearJournal, string notice, bool projected = false,
            bool historicalReceiptFound = false)
        {
            var wallet = _nativeRescue?.Wallet;
            if (_nativeRescue != null)
                _needsExplicitRescueRetry = _nativeRescue.RequireExplicitRetryAfter(projected, _needsExplicitRescueRetry, historicalReceiptFound);
            _nativeRescue = null; // Automatic native prompts never resend a declined/unknown action.
            if (_nativeRecoveryHeld)
            {
                _nativeRecoveryHeld = false;
                RecoveryPatches.ReleaseNativeRescueControls();
            }
            if (!projected && wallet != null) WalletSync.Instance?.OnWalletState(wallet);
            if (clearJournal && !string.IsNullOrEmpty(_nativeRescueJournal))
            {
                try { File.Delete(_nativeRescueJournal); }
                catch (Exception ex) { _rescueJournalBlocked = true; Plugin.Logger?.LogWarning("[Native rescue] Can't clear status ticket: " + ex.Message); }
            }
            CoopBehaviour.Instance?.ShowToast(notice, 5f);
        }

        private void RequireNativeRescueRejoin(string notice)
        {
            // Retain the operation ticket; the next world projection reads canonical state.
            CoopBehaviour.Instance?.InvalidateLoadedHostWorld();
            LastError = notice;
            EndLink("native-rescue-needs-rejoin", notice, DedicatedJoinOutcome.ReloadRequired, preserveHouseScene: false);
        }

        private void ResetNativeRescueClient()
        {
            SupportsNativeRescueV2 = _offeredNativeRescue = _checkedNativeRescueJournal = _rescueJournalBlocked = false;
            _appliedNativeRescueOperation = 0;
            _nativePoseSequence = _nativeCharacterSequence = 0;
            _nativeRescue = null;
            _needsExplicitRescueRetry = false;
            _nativeRescueJournal = null;
            if (_nativeRecoveryHeld)
            {
                _nativeRecoveryHeld = false;
                try { RecoveryPatches.ReleaseNativeRescueControls(); }
                catch (Exception ex) { Plugin.Logger?.LogWarning("[Native rescue] Cleanup: " + ex.Message); }
            }
        }

        private void TryQueryPreviousNativeRescue()
        {
            if (_checkedNativeRescueJournal || !NativeRescueCanProject) return;
            _checkedNativeRescueJournal = true;
            try
            {
                _nativeRescueJournal = NativeRescueJournalPath();
                if (!File.Exists(_nativeRescueJournal)) return;
                using var f = File.OpenRead(_nativeRescueJournal);
                using var r = new BinaryReader(f);
                if (f.Length != 17 || r.ReadByte() != NativeRescueWire.Version)
                    throw new InvalidDataException("Invalid recovery status ticket.");
                Guid ticket = new Guid(r.ReadBytes(16));
                if (ticket == Guid.Empty) throw new InvalidDataException("Missing recovery status ticket.");
                _nativeRescue = new NativeRescueClientAttempt(WorldEpoch, SessionId, PlayerId, Guid.Empty)
                { Ticket = ticket, Phase = NativeRescueClientPhase.Historical, Deadline = Time.realtimeSinceStartup + 6f };
                if (SendNativeRescueControl(NativeRescueWire.Request(NativeRescueRequest.Status, WorldEpoch, ticket))) return;
            }
            catch (Exception ex) { Plugin.Logger?.LogWarning("[Native rescue] Recovery status: " + ex.Message); }
            _rescueJournalBlocked = true;
            _nativeRescue = null;
            CoopBehaviour.Instance?.ShowToast("Could not check the previous recovery. No new rescue was sent.", 6f);
        }

        private string NativeRescueJournalPath()
        {
            string key = ResolveIdentityKeyPath(out _);
            // Do not store credentials/addresses, only a one-way scoped filename and opaque ticket.
            using var sha = SHA256.Create();
            string endpoint = OverSteam ? "steam:" + SteamHostId : Host.Trim().ToLowerInvariant() + ":" + Port;
            string scope = endpoint + "\n" + WorldId + "\n" + WorldEpoch + "\n" + PlayerId.ToString("N");
            return Path.Combine(Path.GetDirectoryName(key), "rescue-status-" + IdentityCrypto.ToHex(sha.ComputeHash(Encoding.UTF8.GetBytes(scope))) + ".bin");
        }

        private void SaveNativeRescueTicket(Guid ticket)
        {
            if (ticket == Guid.Empty || string.IsNullOrEmpty(_nativeRescueJournal) || File.Exists(_nativeRescueJournal))
                throw new InvalidDataException("Recovery status could not be safely stored.");
            AtomicSaveFile.Write(_nativeRescueJournal, stream =>
            {
                stream.WriteByte(NativeRescueWire.Version);
                byte[] bytes = ticket.ToByteArray();
                stream.Write(bytes, 0, bytes.Length);
            }, preserveBackup: true);
        }
    }
}
