using System.Collections.Generic;
using SailwindCoop.Avatar;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.Voice;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class PlayerSync
    {
        // Inbound: a player pose arrived

        private bool CanAcceptRemotePose(uint netId, LiteNetLib.NetPeer fromPeer)
        {
            // A datagram in flight can trail a roster change or a link replacement.
            // Identity and membership both come from the current WorldServer route.
            return netId != 0u && netId != SessionGateway.LocalNetId() && !_gone.Contains(netId) &&
                SessionGateway.IsFromServer(fromPeer) &&
                CoopBehaviour.Instance.Dedicated.Bubbles.HasMember(netId);
        }

        public void OnPlayerState(PlayerStateMsg msg, LiteNetLib.NetPeer fromPeer)
        {
            if (msg == null || !CanAcceptRemotePose(msg.NetId, fromPeer)) return;

            if (!_remotes.TryGetValue(msg.NetId, out var a))
            {
                if (_lastPoseSequences.TryGetValue(msg.NetId, out uint previous) &&
                    !PlayerPoseStream.Newer(msg.PoseSequence, previous)) return;
                a = CreateAvatar(msg.NetId);
                a.WaitingForFirstPose = true;
                if (a.Go != null) a.Go.SetActive(false);
                _remotes[msg.NetId] = a;
            }
            double localNow = _clock.LocalTimeMs;
            if (!TryBufferRemotePose(a, msg, localNow, localNow + _clock.OffsetMs)) return;
            _lastPoseSequences[msg.NetId] = msg.PoseSequence;
            if (SessionGateway.IsBubbleLeader() && !AdminBodyFlightWire.Projected(msg))
                BoatAuthority.Instance?.Record(msg, fromPeer);
            a.StateAt = Time.unscaledTime;

            if (a.WaitingForFirstPose && CoordSpace.Ready && GameState.playing && !GameState.currentlyLoading)
            {
                var sample = a.LastRecvSample;
                bool hasSeed = false;
                Vector3 seedReal = Vector3.zero;
                if (sample.Frame == CoordFrame.World)
                {
                    seedReal = sample.Pos;
                    hasSeed = true;
                }
                else if (sample.Frame == CoordFrame.Boat)
                {
                    Transform boat = BoatLocator.FindByIndex(sample.BoatIndex);
                    if (boat != null)
                    {
                        seedReal = CoordSpace.LocalToReal(boat.TransformPoint(sample.Pos));
                        hasSeed = true;
                    }
                }
                if (hasSeed)
                {
                    seedReal += Vector3.up * 0.75f;
                    _voiceOrigins[msg.NetId] = new CachedVoiceOrigin
                    {
                        LocalPos = CoordSpace.RealToLocal(seedReal),
                        RealPos = seedReal,
                    };
                }
            }

            var emote = (EmoteId)msg.Emote;
            if (emote == EmoteId.LandHo && msg.EmoteTick != a.EmoteVoicedTick)
                a.PendingEmoteVoiceTick = msg.EmoteTick;
            if (emote == EmoteId.Cheers && msg.EmoteTick != a.EmoteSoundTick)
            {
                a.CheersAt = Time.unscaledTime;
                a.EmoteSoundTick = msg.EmoteTick;
                TryTriggerCheersClink();
            }
            a.Emote = emote;
            a.EmoteTick = msg.EmoteTick;
        }

        private static bool TryBufferRemotePose(RemoteAvatar a, PlayerStateMsg msg, double localNow, double serverNow)
        {
            var sample = PlayerPoseSample.From(msg);
            if (a.HasLastRecvSample && !PlayerPoseStream.Newer(sample.PoseSequence, a.LastRecvSample.PoseSequence))
            {
                if (PlayerPoseStream.Newer(a.LastRecvSample.PoseSequence, sample.PoseSequence))
                    InsertReorderedPose(a, in sample);
                return false;
            }

            double offset = serverNow - localNow;
            double age = serverNow - msg.Tick;
            // A capture cannot be in our future. Limit the other end to the adaptive delay
            // budget as well, so an unsynchronised sender cannot force perpetual extrapolation.
            long now = (long)System.Math.Round(serverNow);
            sample.Tick = System.Math.Max(now - PlayerPlaybackClock.MaxSampleAgeMs, System.Math.Min(sample.Tick, now));
            if (a.HasLastRecvSample && (sample.PoseEpoch != a.LastRecvSample.PoseEpoch ||
                System.Math.Abs(offset - a.LastClockOffset) > 150 || sample.Tick < a.LastRecvSample.Tick - 150 ||
                (a.LastCaptureAge > PlayerPlaybackClock.MaxSampleAgeMs && a.LastCaptureAge - age > 1000)))
            {
                // Discard the old time base as one unit, including the carried-item frame cache.
                a.Playback.Reset();
                a.History.Clear();
                a.Poses.Clear();
                a.RenderedPose = null;
                a.PlaybackFrame = a.PoseAppliedFrame = -1;
                a.HasLastRecvSample = a.HasAnimSnapshot = false;
                a.PendingEmoteVoiceTick = null;
                a.UnsoldHeldPrefab = 0;
                a.UnsoldHeldPos = Vector3.zero;
                a.UnsoldHeldRot = Quaternion.identity;
            }
            if (a.HasLastRecvSample)
                sample.Tick = System.Math.Max(sample.Tick, a.LastRecvSample.Tick + 1);
            if (!a.History.Push(sample)) return false;
            bool stationaryKeepalive = a.HasLastRecvSample &&
                PlayerPoseSample.IsStationaryKeepalive(in a.LastRecvSample, (byte)a.Emote, a.EmoteTick, in sample, msg.Emote, msg.EmoteTick);
            if (stationaryKeepalive)
            {
                a.Playback.ObserveIdle(sample.Tick, serverNow, localNow);
            }
            else
            {
                bool stationaryTail = a.HasLastRecvSample &&
                    sample.Tick - a.LastRecvSample.Tick <= PlayerStreamPolicy.StationaryKeepaliveMinGapMs &&
                    PlayerPoseSample.IsStationaryPose(in a.LastRecvSample, (byte)a.Emote, a.EmoteTick, in sample, msg.Emote, msg.EmoteTick);
                a.Playback.Observe(sample.Tick, serverNow, localNow, stationaryTail);
            }
            a.LastClockOffset = offset;
            a.LastCaptureAge = age;
            a.LastRecvSample = sample;
            a.HasLastRecvSample = true;
            if (a.History.Restarted) a.Poses.Clear();
            if (a.Poses.Count == 0 || !a.Poses[a.Poses.Count - 1].Matches(in sample))
            {
                a.Poses.Add(new PoseSegment(in sample));
                if (a.Poses.Count > 32) a.Poses.RemoveAt(0);
            }
            a.LastPoseFrame = sample.Frame;
            a.LastPoseBoatIndex = sample.BoatIndex;
            a.HasPoseFrame = true;
            a.Poses[a.Poses.Count - 1].Push(in sample);
            return true;
        }

        private static void InsertReorderedPose(RemoteAvatar avatar, in PlayerPoseSample sample)
        {
            // Fill only an unplayed hole confirmed by BOTH clocks and sequence numbers.
            // A stale duplicate must never overwrite a buffered sample with a different Tick.
            if (sample.PoseEpoch != avatar.LastRecvSample.PoseEpoch || sample.Tick <= avatar.History.PlayedTick) return;
            int after = avatar.History.Count - 1;
            while (after > 0 && avatar.History[after - 1].Tick > sample.Tick) after--;
            if (after <= 0) return;
            var left = avatar.History[after - 1];
            var right = avatar.History[after];
            if (sample.Tick <= left.Tick || sample.Tick >= right.Tick ||
                !PlayerPoseStream.Newer(sample.PoseSequence, left.PoseSequence) ||
                !PlayerPoseStream.Newer(right.PoseSequence, sample.PoseSequence)) return;
            if (!avatar.History.Push(sample)) return;
            for (int i = avatar.Poses.Count - 1; i >= 0; i--)
            {
                var existing = avatar.Poses[i];
                if (sample.Tick < existing.Start) continue;
                if (existing.Matches(in sample) && sample.Tick >= existing.Net.OldestTick) { existing.Push(in sample); return; }
                break;
            }
            var old = avatar.Poses.ToArray();
            avatar.Poses.Clear();
            for (int start = 0; start < avatar.History.Count;)
            {
                int end = avatar.History.EndOfRun(start);
                var first = avatar.History[start]; var last = avatar.History[end];
                PoseSegment segment = null;
                foreach (var previous in old)
                    if (previous.Start == first.Tick && previous.LastTick == last.Tick && previous.Matches(in first) &&
                        (sample.Tick < first.Tick || sample.Tick > last.Tick)) { segment = previous; break; }
                if (segment == null)
                {
                    segment = new PoseSegment(in first);
                    for (int i = start; i <= end; i++)
                    {
                        var historySample = avatar.History[i];
                        segment.Push(in historySample);
                    }
                }
                avatar.Poses.Add(segment);
                start = end + 1;
            }
        }

        // Per-frame: drive remote avatars from their buffers

        public void ApplyRemotes()
        {
            if (!CoordSpace.Ready) return;
            double localNow = _clock.LocalTimeMs;
            double now = localNow + _clock.OffsetMs;
            Camera eye = CoopBehaviour.Instance?.AdminObservationActive == true ? null : PickRenderCamera();
            foreach (var a in _remotes.Values)
            {
                if (a.Go == null || a.Poses.Count == 0) continue;
                double renderTick = RenderTick(a, localNow, now);
                int index = 0;
                while (index + 1 < a.Poses.Count && a.Poses[index + 1].Start <= renderTick) index++;
                var pose = a.Poses[index];
                if (!pose.Resolve()) continue;
                if (index != 0) a.Poses.RemoveRange(0, index);
                var previous = a.RenderedPose;
                if (previous == null || previous.Frame != pose.Frame ||
                    (pose.Frame == CoordFrame.Boat && previous.BoatIndex != pose.BoatIndex)) a.HasAnimSnapshot = false;
                if (previous != null && previous != pose && previous.Resolve())
                    pose.Net.ContinueStalledRecovery(previous.Net, pose.Boat, renderTick);
                a.RenderedPose = pose;
                a.History.Prune((long)System.Math.Floor(renderTick));
                ApplyPoseDetails(a, pose, renderTick);
                // The two positions are in different supports. Bridge only nearby samples,
                // after projecting both through the decks already placed this frame.
                var next = a.Poses.Count > 1 ? a.Poses[1] : null;
                if (next == null || renderTick <= pose.LastTick || !next.Resolve() ||
                    !pose.Net.TryApplyTransition(a.Go.transform, next.Net, pose.LastTick, next.Start, renderTick))
                    pose.Net.ApplyAt(a.Go.transform, renderTick);
                a.PoseAppliedFrame = Time.frameCount;
                a.PoseAppliedAt = Time.unscaledTime;
                a.PlacedZeroLocal = CoordSpace.RealToLocal(Vector3.zero);
                if (a.WaitingForFirstPose)
                {
                    a.WaitingForFirstPose = false;
                    a.Go.SetActive(true);
                    if (a.NpcFitPending)
                        a.NpcFitReadyFrame = Mathf.Max(a.NpcFitReadyFrame, Time.frameCount + 1);
                }
                if (a.Go.activeInHierarchy && a.PendingEmoteVoiceTick is long voiceTick)
                {
                    a.PendingEmoteVoiceTick = null;
                    if (now - voiceTick < EmoteVoiceWindowMs)
                    {
                        Vector3 shoutPos = GetAvatarShiftedHeadLocal(a);
                        float shoutOcc = a.AudioOcclusion.EnsureFreshForImmediatePlay(a.NetId, shoutPos, a.RenderedPose?.Boat, 150f);
                        EmoteAudio.PlayLandHoAt(a.Go.transform, ref a.EmoteSource, ref a.EmoteFilter, shoutOcc);
                        a.EmoteVoicedTick = voiceTick;
                    }
                }
                ApplyAvatarPolish(a);
                HideAroundCamera(a, eye);
            }
            RetryPendingNpcSkins();
        }

        // The body keeps its shadow and everything it holds; only this machine stops drawing it.
        private static void HideAroundCamera(RemoteAvatar a, Camera eye)
        {
            bool inside = eye != null && CoopSettingsLogic.CameraInsideAvatar(a.InsideCamera,
                Vector3.Distance(eye.transform.position, GetAvatarShiftedHeadLocal(a)));
            if (inside == a.InsideCamera) return;
            a.InsideCamera = inside;
            a.Renderers?.SetShadowOnly(inside);
        }

        internal bool TryGetRenderTick(uint netId, double localNow, double serverNow, out double tick)
            => TryGetCarriedPlayback(netId, localNow, serverNow, out tick, out _);

        private double RenderTick(RemoteAvatar avatar, double localNow, double serverNow)
        {
            int frame = Time.frameCount;
            if (avatar.PlaybackFrame != frame)
            {
                avatar.PlaybackTick = avatar.Playback.AdvanceExact(serverNow, localNow, InterpDelayMs);
                avatar.PlaybackFrame = frame;
            }
            return avatar.PlaybackTick;
        }

        private bool TryGetCarriedPlayback(uint holder, double localNow, double serverNow, out double tick, out NetTransform carrier)
        {
            tick = 0;
            carrier = null;
            if (!_remotes.TryGetValue(holder, out var avatar) || !avatar.HasPoseFrame || avatar.Go == null)
                return false;
            tick = RenderTick(avatar, localNow, serverNow);
            if (avatar.PoseAppliedFrame == Time.frameCount) carrier = avatar.RenderedPose.Net;
            return true;
        }

        internal static void ApplyCarriedPose(NetTransform pose, Transform target, uint holder, double localNow, double serverNow,
                                              bool followCarrierPosition = true)
        {
            var players = CoopBehaviour.Instance?.Players;
            if (holder != 0 && players != null &&
                players.TryGetCarriedPlayback(holder, localNow, serverNow, out double tick, out var carrier))
                pose.ApplyAt(target, tick, followCarrierPosition ? carrier : null);
            else
                pose.Apply(target, serverNow);
        }

        internal static void ApplyCarriedPose(SupportPoseBuffer pose, Transform target, uint holder, double localNow, double serverNow)
        {
            var players = CoopBehaviour.Instance?.Players;
            if (holder != 0 && players != null &&
                players.TryGetCarriedPlayback(holder, localNow, serverNow, out double tick, out var carrier))
                pose.ApplyAt(target, tick, carrier);
            else pose.Apply(target, serverNow);
        }

        private void ApplyPoseDetails(RemoteAvatar avatar, PoseSegment pose, double tick)
        {
            var snapshots = pose.Details;
            if (snapshots.Count == 0) return;
            var from = snapshots[0];
            var to = from;
            for (int i = 1; i < snapshots.Count && tick > from.Tick; i++)
            {
                to = snapshots[i];
                if (tick < to.Tick) break;
                from = to;
            }
            bool sameSample = from.Tick == to.Tick;
            float fraction = sameSample ? 0f : Mathf.Clamp01((float)((tick - from.Tick) / (to.Tick - from.Tick)));
            if (!avatar.HasAnimSnapshot || from.Tick > avatar.LastAnimTick)
                UpdateAnimatorTargets(avatar, in from);
            bool hasAnim = sameSample ? from.HasLocalAnim : (from.HasLocalAnim && to.HasLocalAnim);
            if (!sameSample && hasAnim)
            {
                float blendedSpeed = Mathf.Lerp(from.MoveSpeed, to.MoveSpeed, fraction);
                float blendedTurn = Mathf.Lerp(from.TurnRate, to.TurnRate, fraction);
                if (avatar.AnimMoving)
                {
                    if (blendedSpeed < 0.08f) avatar.AnimMoving = false;
                }
                else if (blendedSpeed > 0.18f)
                {
                    avatar.AnimMoving = true;
                }
                avatar.NpcTargetSpeedMps = avatar.AnimMoving ? Mathf.Clamp(blendedSpeed, 0f, 6f) : 0f;
                avatar.AnimTargetTurn = Mathf.Abs(blendedTurn) < 15f ? 0f : Mathf.Clamp(blendedTurn / 180f, -1f, 1f);
            }
            Quaternion interpRot = Quaternion.Slerp(from.Rot, to.Rot, fraction);
            Vector3 interpVel = Vector3.Lerp(from.Vel, to.Vel, fraction);
            Vector3 localVel = Quaternion.Inverse(interpRot) * interpVel;
            AvatarPoseMath.ExtractPlanarVelocity(
                hasAnim,
                avatar.NpcTargetSpeedMps,
                localVel.x,
                localVel.z,
                pose.Frame == CoordFrame.Boat,
                out avatar.NpcTargetForwardMps,
                out avatar.NpcTargetStrafeMps);
            avatar.NpcTargetVertMps = localVel.y;
            var head = Quaternion.Slerp(from.HeadRot, to.HeadRot, fraction);
            avatar.HeadWorldRot = pose.Boat != null ? pose.Boat.rotation * head : head;
            avatar.Hands = from.Hands;
            avatar.Sitting = (from.Hands & PlayerStateMsg.Sitting) != 0;
            if (!avatar.Sitting)
            {
                avatar.SittingLedge = false;
                avatar.LeanMode = SitGeometry.LeanMode.None;
            }
            else if ((from.SitFlags & PlayerStateMsg.SitLeanBack) != 0)
            {
                avatar.SittingLedge = false;
                avatar.LeanMode = SitGeometry.LeanMode.Back;
            }
            else if ((from.SitFlags & PlayerStateMsg.SitLeanRail) != 0)
            {
                avatar.SittingLedge = false;
                avatar.LeanMode = SitGeometry.LeanMode.Rail;
            }
            else
            {
                avatar.SittingLedge = (from.SitFlags & PlayerStateMsg.SitLedge) != 0;
                avatar.LeanMode = SitGeometry.LeanMode.None;
            }
            avatar.Drunk = SitGeometry.NormalizeDrunkFactor(from.Alcohol);
            avatar.LastSampleVel = from.Vel;
            avatar.HandR = (from.Hands & to.Hands & PlayerStateMsg.HandRight) != 0
                ? Vector3.Lerp(from.HandR, to.HandR, fraction) : from.HandR;
            avatar.HandL = (from.Hands & to.Hands & PlayerStateMsg.HandLeft) != 0
                ? Vector3.Lerp(from.HandL, to.HandL, fraction) : from.HandL;
            avatar.UnsoldHeldPrefab = from.UnsoldHeldPrefab;
            if (from.UnsoldHeldPrefab > 0)
            {
                bool samePrefab = to.UnsoldHeldPrefab == from.UnsoldHeldPrefab;
                avatar.UnsoldHeldPos = samePrefab
                    ? Vector3.Lerp(from.UnsoldHeldPos, to.UnsoldHeldPos, fraction)
                    : from.UnsoldHeldPos;
                avatar.UnsoldHeldRot = samePrefab
                    ? Quaternion.Slerp(from.UnsoldHeldRot, to.UnsoldHeldRot, fraction)
                    : from.UnsoldHeldRot;
            }
            else
            {
                avatar.UnsoldHeldPos = Vector3.zero;
                avatar.UnsoldHeldRot = Quaternion.identity;
            }
            if ((from.Hands & PlayerStateMsg.Lying) != 0)
            {
                bool bothLying = (to.Hands & PlayerStateMsg.Lying) != 0;
                avatar.LieHead = bothLying ? Vector3.Lerp(from.LieHead, to.LieHead, fraction) : from.LieHead;
                if (bothLying)
                {
                    Vector3 lerpedDir = Vector3.Lerp(from.LieDir, to.LieDir, fraction);
                    avatar.LieDir = lerpedDir.sqrMagnitude > 1e-6f ? lerpedDir : from.LieDir;
                }
                else
                {
                    avatar.LieDir = from.LieDir;
                }
            }
        }

        /// <summary>
        /// Players whose chosen NPC skin could not be built at avatar-creation time (no template)
        /// are shown with the temporary primitive fallback avatar. Periodically re-scan for a
        /// template and, once one is available, tear the fallback down so the next PlayerState
        /// rebuilds it with the proper NPC skin.
        /// </summary>
        private void RetryPendingNpcSkins()
        {
            if (_npcRetryAt.Count == 0) return;
            float now = Time.realtimeSinceStartup;

            List<uint> ready = null;
            foreach (var kv in _npcRetryAt)
            {
                if (now < kv.Value) continue;
                if (ready == null) ready = new List<uint>();
                ready.Add(kv.Key);
            }
            if (ready == null) return;

            NpcSkinLibrary.Scan(force: false); // rate-limited inside
            foreach (uint netId in ready)
            {
                if (!NpcSkinLibrary.CanBuild)
                {
                    _npcRetryAt[netId] = now + NpcRetrySec;
                    continue;
                }
                _npcRetryAt.Remove(netId);
                if (_remotes.TryGetValue(netId, out var a))
                {
                    Plugin.Logger.LogInfo("[PlayerSync] NPC template captured — rebuilding avatar NetId=" + netId);
                    DestroyRemoteAvatarGo(a);
                    _remotes.Remove(netId);
                }
            }
        }

        private static void DestroyRemoteAvatarGo(RemoteAvatar a)
        {
            if (a == null) return;
            a.ActionAudio.StopAll();
            a.AudioOcclusion.Reset();
            a.EmoteSource = null;
            a.EmoteFilter = null;
            a.ActionOverlays.Clear();
            a.BodyEffects.Clear();
            ObserverRotaryHands.ClearAvatar(a.NetId);
            if (a.Rig != null)
            {
                a.Rig.BodyEffects = null;
                a.Rig.RotaryAnchor = default;
            }
            if (a.Go != null)
            {
                a.Go.SetActive(false);
                Object.Destroy(a.Go);
                a.Go = null;
            }
            a.UnsoldHeldGo = null;
            a.UnsoldHeldBuiltPrefab = 0;
            a.UnsoldHeldIsBig = false;
        }

        private readonly HashSet<uint> _gone = new HashSet<uint>();

        /// <summary>Client: the host no longer lists this player. Its avatar goes and stays gone; the
        /// host does not give the same NetId to anyone else.</summary>
        public void ForgetRemote(uint netId)
        {
            _gone.Add(netId);
            RemoveRemote(netId);
        }

        public void RemoveRemote(uint netId)
        {
            if (_remotes.TryGetValue(netId, out var a))
            {
                DestroyRemoteAvatarGo(a);
                _remotes.Remove(netId);
            }
            _remoteAvatarFile.Remove(netId);
            _npcRetryAt.Remove(netId);
            _voiceOrigins.Remove(netId);
            RefreshNpcCollisions();
        }

        internal float GetRemoteAudioOcclusion(uint netId)
            => _remotes.TryGetValue(netId, out var a) ? a.AudioOcclusion.Value : 0f;

        internal bool TryGetAvatarPlaybackTick(uint netId, out double renderTick)
        {
            renderTick = 0.0;
            if (!_remotes.TryGetValue(netId, out var a) || a.WaitingForFirstPose)
                return false;
            return a.Playback.TryPeekTick(_clock.LocalTimeMs, out renderTick);
        }

        private static void ObserveRemoteHeldProp(RemoteAvatar avatar, ShipItem held)
        {
            if (avatar.ActionOverlays.ObserveHeldItem(held != null && held.held == null ? held.GetInstanceID() : 0))
            {
                avatar.Rig?.CancelHeldItemShift();
                avatar.BodyEffects.ClearHeldPipe();
            }
        }

        public void PlayRemoteActionSound(PlayerSoundMsg msg)
        {
            if (msg == null || !_remotes.TryGetValue(msg.ActorNetId, out var a) || a.Go == null) return;
            if (msg.Kind == PlayerSoundKind.CheersClink && Time.unscaledTime - _lastCheersClinkAt < 1.2f) return;
            Transform headOrRoot = a.Head != null ? a.Head : a.Go.transform;
            float occ = !a.WaitingForFirstPose
                ? a.AudioOcclusion.EnsureFreshForImmediatePlay(a.NetId, GetAvatarShiftedHeadLocal(a), a.RenderedPose?.Boat, 25f)
                : 0f;
            a.ActionAudio.SetOcclusion(occ);
            a.ActionAudio.Play(headOrRoot, msg.Kind, msg.Flags, msg.Param, msg.ActorNetId);
            // Exhaled breath, like the audio, belongs to the actor even after putting the pipe away.
            if (msg.Kind == PlayerSoundKind.PipeExhale)
                a.BodyEffects.TriggerPipeExhale(a.Go.transform, Mathf.Clamp(msg.Param / 25f, 0.25f, 5.5f));
            ShipItem held = ItemSync.Instance?.HeldItemOf(a.NetId);
            ObserveRemoteHeldProp(a, held);
            // Audio can legitimately outlive a consumed/dropped prop. Never start or queue its
            // hand movement on a different kind of prop (or an as-yet invisible one).
            if (!AvatarActionOverlays.MatchesHeldAction((byte)msg.Kind, NativePropContact.Classify(held)))
                return;
            a.ActionOverlays.Notify((byte)msg.Kind, msg.Flags, msg.Param, Time.unscaledTime);
            if (msg.Kind == PlayerSoundKind.PipeInhale)
                a.BodyEffects.SetPipeInhale((msg.Flags & 1) != 0);
            else if (msg.Kind == PlayerSoundKind.OarRow)
                a.BodyEffects.TriggerOarStroke();
        }

        public void Clear()
        {
            BoatAuthority.Instance?.Clear();
            DestroyLocalAvatar();
            foreach (var a in _remotes.Values)
            {
                DestroyRemoteAvatarGo(a);
            }
            _gone.Clear();
            _remotes.Clear();
            _lastPoseSequences.Clear();
            ObserverRotaryHands.ClearAll();
            _remoteAvatarFile.Clear();
            _npcRetryAt.Clear();
            _voiceOrigins.Clear();
            _cachedEars = default;
            _hasCachedEars = false;
            _localPlayer = null;
            // The next session may run in a different world — drop the embarker too and let the very
            // next EnsureLocalPlayer re-resolve it immediately rather than after the retry interval.
            _emb = null;
            _embRetryAt = 0f;
            _embScanFrame = -1;
            // Re-arm the eager window: the next session starts by loading a world, which is exactly
            // when the embarker has to be found within a frame or two.
            _inWorldSince = -1f;
            _lastLocalBoat = null;
            _lastLocalBoatIndex = BoatLocator.NoBoat;
            _lastLocalBoatEpoch = -1;
            _lastLocalBoatSeenAt = 0f;
            _boatSurfaceValidUntil = 0f;
            _localCrouching = null;
            _renderCam = null;
            _renderCamAt = 0f;
            _audioListener = null;
            _audioListenerAt = 0f;
            _poseSender = default;
            _haveLast = false;
            _haveYaw = false;
            _lastSentPose = default;
            _lastSentEmote = 0;
            _lastSentEmoteTick = 0L;
            _handProbe.Clear();
            _emote = EmoteId.None;
        }

        // Helpers

        /// <summary>
        /// Resolves the local player, upgrading from the camera fallback as soon as the real one exists.
        ///
        /// This used to return immediately whenever <c>_localPlayer</c> was set, which meant a camera
        /// fallback taken once (the player object appears only after a world finishes loading) stuck for
        /// the entire session — and, worse, left <c>_emb</c> null forever. With <c>_emb</c> null,
        /// <see cref="CurrentBoat"/> and <see cref="LocalPlayerBody"/> are permanently null too, so every
        /// pose went out in world frame with <c>BoatIndex = NoBoat</c> and the boat-correction carry
        /// could never fire. Now we keep looking until the embarker is found.
        /// </summary>
        private void EnsureLocalPlayer()
        {
            // Sampled BEFORE the resolved-check on purpose. This method short-circuits for the entire
            // time a player is resolved, so tracking the transition below it would never see the world
            // go away: on the second world of a session (the host reloads a save, a shipyard scene) the
            // eager window would still be marked spent from the first one, and the re-resolve would fall
            // back to 0.5 s polling across exactly the frames BoatSync needs the body.
            bool inWorld = false;
            try { inWorld = GameState.playing; } catch { }
            if (!inWorld) _inWorldSince = -1f;
            else if (_inWorldSince < 0f) _inWorldSince = Time.unscaledTime;

            if (_localPlayer != null && _emb != null) return;

            // At most one scene scan per frame. This is now reached from three places in the same frame
            // (SendLocalPose, ResolveLocalBoatNow, ResolveLocalPlayerBodyNow) and FindObjectOfType walks every
            // loaded object — the same hot-path cost BoatLocator was rewritten to remove.
            if (_embScanFrame == Time.frameCount) return;
            _embScanFrame = Time.frameCount;

            // Inside a freshly loaded world, retry EVERY frame for a short while: the window between the
            // world coming up and the player object existing is a frame or two, and it is exactly when
            // BoatSync engages the boat — a 0.5 s backoff there meant up to half a second of broadcasting
            // the camera's pose as the player, with no deck latched.
            //
            // But only for a while. If the embarker still isn't there after EmbEagerSec of a loaded
            // world it isn't coming (a mod conflict, a scene we don't understand), and scanning forever
            // at frame rate is a permanent, invisible frame cost — worse than the problem it solved.
            // Fall back to polling then, and at the menu, where the object legitimately does not exist.
            bool eager = inWorld && Time.unscaledTime - _inWorldSince <= EmbEagerSec;
            if (!eager)
            {
                if (Time.unscaledTime < _embRetryAt) return;
                _embRetryAt = Time.unscaledTime + EmbRetrySec;
            }

            var emb = Object.FindObjectOfType<PlayerEmbarkerNew>();
            if (emb != null && emb.playerObserver != null)
            {
                _emb = emb;
                // playerObserver lives in the render frame (same space as the camera);
                // playerController is in a different frame and must NOT be used here.
                if (_localPlayer != emb.playerObserver)
                {
                    _localPlayer = emb.playerObserver;
                    // The pose source just moved to a different transform — drop the velocity baseline
                    // so the first snapshot after the swap doesn't report a bogus jump.
                    _haveLast = false;
                    DumpHierarchy();
                }
                return;
            }

            if (_localPlayer == null && Camera.main != null)
                _localPlayer = Camera.main.transform;   // fallback before the player exists
        }

        /// <summary>
        /// Resolve the local player's deck RIGHT NOW and return it (see <see cref="LocalBoat"/>).
        ///
        /// Exists because the deck latch is refreshed from <c>Tick</c>, which is step 19 of the frame
        /// pipeline, while <c>BoatSync.ApplyRemote</c> — the thing that most needs to know whether we
        /// are standing on a deck it is about to teleport — is step 3. On a fresh join the boat can
        /// engage before <c>Tick</c> has ever latched anything, so BoatSync asks for an on-demand
        /// resolve instead of depending on step order (or guessing by proximity, which was worse).
        /// </summary>
        public Transform ResolveLocalBoatNow()
        {
            EnsureLocalPlayer();
            if (_localPlayer == null) return null;
            CurrentBoat();
            return _lastLocalBoat;
        }

        /// <summary>The boat the local player is currently standing on, or null.</summary>
        internal void ForgetLocalBoatForAdminFlight()
        {
            _lastLocalBoat=null;_lastLocalBoatIndex=BoatLocator.NoBoat;_lastLocalBoatEpoch=-1;_boatSurfaceValidUntil=0f;
        }
        private Transform CurrentBoat()
        {
            if(CoopBehaviour.Instance?.AdminFreeBodyDetached==true){ForgetLocalBoatForAdminFlight();return null;}
            // Embarked: the observer is a child of that hull and moves rigidly with it, so the pose is
            // boat-local whatever a ray finds under the feet (rigging and a jump included) and
            // whatever debugOutCurrentBoat names. A world-frame pose from a moving deck lags the
            // swell by the interpolation delay on every viewer.
            Transform embarked = EmbarkedHull();
            if (embarked != null)
            {
                LatchBoat(embarked);
                _lastLocalBoatSeenAt = Time.unscaledTime;
                // The grace below masks a flickering ray; a disembark is not a flicker.
                _boatSurfaceValidUntil = 0f;
                ReportGroundUnderEmbarked(embarked);
                return embarked;
            }

            // Not embarked. debugOutCurrentBoat is the hull of the embark zone entered last (cleared
            // by PlayerEmbarkGuard once ashore); fall back to _lastLocalBoat so aloft/bowsprit checks
            // still recognize the deck below even when outside EmbarkColPlayer.
            Transform reported = _emb != null ? _emb.debugOutCurrentBoat : null;
            Transform boat = reported != null ? reported : _lastLocalBoat;
            int surface = 0;
            bool probed = false;
            if (boat != null)
            {
                surface = ProbeStandingSurface(boat, out _, out Transform deck);
                probed = true;
                if (surface > 0)
                {
                    // The deck under the feet can belong to another boat than the embark zone
                    // entered last: two boats side by side.
                    boat = deck;
                    LatchBoat(boat);
                    _lastLocalBoatSeenAt = Time.unscaledTime;
                    _boatSurfaceValidUntil = Time.unscaledTime + 1.0f;
                    return boat;
                }

                // From here on the question is about the deck confirmed last, which is not always
                // the hull the game reports (see above).
                Transform latched = _lastLocalBoat;
                if (latched != null && Time.unscaledTime < _boatSurfaceValidUntil)
                    return latched;

                // Nothing within reach under the feet, on the boat confirmed last: the shrouds or
                // a mast platform of a boat the game has disembarked the player from (it does so
                // on a touch of the pier). A longer ray finds that boat's deck below. It finds
                // none under a swimmer or under a player who jumped clear, and they must leave
                // the frame of a boat that sails on.
                if (latched != null && surface == 0 &&
                    ProbeStandingSurface(latched, out _, out Transform below, AloftRayM) > 0 && below == latched)
                {
                    _lastLocalBoatSeenAt = Time.unscaledTime;
                    return latched;
                }
            }

            // The latch (LocalBoat) outlives the boat frame: it is BoatSync's licence to carry the
            // player with a boat correction. Forget it on positive evidence of non-boat ground, or
            // when no deck has been confirmed for a while.
            if (_lastLocalBoat != null)
            {
                if (!probed) surface = ProbeStandingSurface(_lastLocalBoat);

                // Positive evidence of non-boat ground.
                bool ashore = surface < 0;

                // "No hit at all" reads as inconclusive: Sailwind's ocean has no walkable collider,
                // so a player who fell overboard and is swimming probes 0 forever.
                bool unconfirmedTooLong = Time.unscaledTime - _lastLocalBoatSeenAt > LatchStaleSec;

                if (ashore || unconfirmedTooLong)
                {
                    _lastLocalBoat = null;
                    _lastLocalBoatIndex = BoatLocator.NoBoat;
                    _lastLocalBoatEpoch = -1;
                }
            }
            _boatSurfaceValidUntil = 0f;

            return null;
        }

        /// <summary>
        /// The hull the game has embarked the local player on, or null. <c>PlayerEmbark</c> parents
        /// <c>playerObserver</c> to the hull and <c>PlayerDisembark</c> to the shifting world, so the
        /// observer's parent chain is the game's own answer.
        /// </summary>
        private Transform EmbarkedHull()
        {
            Transform body = _emb != null ? _emb.playerObserver : null;
            if (body == null) return null;
            // CurrentBoat runs several times a frame, and each locator lookup checks every boat.
            Transform parent = body.parent;
            if (_embarkedFrame == Time.frameCount && _embarkedParent == parent) return _embarkedHull;
            _embarkedFrame = Time.frameCount;
            _embarkedParent = parent;
            _embarkedHull = null;
            Transform reported = _emb.debugOutCurrentBoat;
            for (Transform cur = parent; cur != null; cur = cur.parent)
                if (cur == reported || BoatLocator.IndexOf(cur) != BoatLocator.NoBoat) { _embarkedHull = cur; break; }
            return _embarkedHull;
        }

        private int _embarkedFrame = -1;
        private Transform _embarkedParent, _embarkedHull;

        /// <summary>Taller than any mast in the game.</summary>
        private const float AloftRayM = 40f;

        private float _groundReportAt;
        private readonly HashSet<string> _groundReported = new HashSet<string>();

        /// <summary>
        /// Diagnostics only. The ray under an embarked player used to answer "not a boat" on a
        /// client's machine, and which collider it hit there was never found out. The frame no
        /// longer depends on it; this names the collider in the log, once for each.
        /// </summary>
        private void ReportGroundUnderEmbarked(Transform hull)
        {
            if (Time.unscaledTime < _groundReportAt) return;
            _groundReportAt = Time.unscaledTime + 5f;
            if (_groundReported.Count >= 16) return;
            if (ProbeStandingSurface(hull, out Collider ground, out _) >= 0 || ground == null) return;
            string path = BoatLocator.PathOf(ground.transform);
            if (!_groundReported.Add(path)) return;
            Plugin.Logger.LogInfo("[PlayerSync] embarked on '" + hull.name + "', but the ray under the feet says it is not a boat: '" +
                                  path + "' layer=" + ground.gameObject.layer + " tag=" + ground.tag);
        }

        /// <summary>
        /// Latch a confirmed deck. The cached index belongs to the boat it was read for: carried
        /// over to another hull, <see cref="ResolveBoatIndex"/> would send that hull's pose under
        /// the previous boat's index whenever the locator does not know the new one.
        /// </summary>
        private void LatchBoat(Transform boat)
        {
            if (_lastLocalBoat == boat) return;
            _lastLocalBoat = boat;
            _lastLocalBoatIndex = BoatLocator.NoBoat;
            _lastLocalBoatEpoch = -1;
        }

        private ushort ResolveBoatIndex(Transform boat)
        {
            if (boat == null) return BoatLocator.NoBoat;

            ushort index = BoatLocator.IndexOf(boat);
            if (index != BoatLocator.NoBoat)
            {
                _lastLocalBoat = boat;
                _lastLocalBoatIndex = index;
                _lastLocalBoatEpoch = BoatLocator.SetEpoch;
                return index;
            }

            // Avoid occasional NoBoat samples resetting the receiver's interpolation buffer while
            // the same confirmed deck is still active.
            //
            // Only while the boat set is unchanged (a change may mean a new scene).
            if (boat == _lastLocalBoat && _lastLocalBoatIndex != BoatLocator.NoBoat &&
                _lastLocalBoatEpoch == BoatLocator.SetEpoch)
                return _lastLocalBoatIndex;

            return BoatLocator.NoBoat;
        }

        private int ProbeStandingSurface(Transform boat) => ProbeStandingSurface(boat, out _, out _);

        /// <summary>
        /// What is under the feet: 1 a boat (<paramref name="deck"/> is its hull), -1 other
        /// ground, 0 nothing within <paramref name="range"/>.
        /// </summary>
        private int ProbeStandingSurface(Transform boat, out Collider ground, out Transform deck, float range = 3.0f)
        {
            ground = null;
            deck = null;
            if (boat == null || _localPlayer == null) return 0;
            try
            {
                Vector3 origin = _localPlayer.position + Vector3.up * 0.25f;
                int hitCount = Physics.RaycastNonAlloc(origin, Vector3.down, _surfaceHits, range, ~0, QueryTriggerInteraction.Ignore);
                RaycastHit[] hits = hitCount >= _surfaceHits.Length
                    ? Physics.RaycastAll(origin, Vector3.down, range, ~0, QueryTriggerInteraction.Ignore)
                    : _surfaceHits;
                if (hits != _surfaceHits) hitCount = hits != null ? hits.Length : 0;
                if (hitCount <= 0) return 0;

                float bestDist = float.MaxValue;
                Collider bestCol = null;
                for (int i = 0; i < hitCount; i++)
                {
                    var hit = hits[i];
                    var col = hit.collider;
                    if (col == null || col.isTrigger) continue;
                    if (hit.distance >= bestDist) continue;
                    if (col.transform == _localPlayer || col.transform.IsChildOf(_localPlayer)) continue;
                    if (col.GetComponentInParent<PickupableItem>() != null) continue;
                    bestDist = hit.distance;
                    bestCol = col;
                }
                if (bestCol != null)
                {
                    ground = bestCol;
                    if (bestCol.gameObject.layer == EmbarkStabilityPolicy.HullPlayerColliderLayer)
                    {
                        // Vanilla's detached hull mesh has no boat ancestors. A missing
                        // owner is inconclusive, never proof of land or of the last boat.
                        deck = PlayerEmbarkGuard.ResolvePlayerColliderHull(bestCol);
                        return deck != null ? 1 : 0;
                    }
                    deck = SurfaceHull(bestCol.transform, boat);
                    return deck != null ? 1 : -1;
                }
            }
            catch (System.Exception e)
            {
                Plugin.Logger.LogWarning("[PlayerSync] standing surface probe: " + e.Message);
            }
            return 0;
        }

        /// <summary>
        /// The hull a surface belongs to, or null for ground that is not a boat. A boat tag with no
        /// known hull above it (the static walk copy is not under the hull) counts as
        /// <paramref name="boat"/>, the one the caller asked about.
        /// </summary>
        private static Transform SurfaceHull(Transform t, Transform boat)
        {
            bool tagged = false;
            for (Transform cur = t; cur != null; cur = cur.parent)
            {
                if (cur == boat || BoatLocator.IndexOf(cur) != BoatLocator.NoBoat) return cur;
                if (cur.CompareTag("Boat") || cur.CompareTag("WalkColBoat")) tagged = true;
            }
            return tagged ? boat : null;
        }

        private void ApplyAvatarPolish(RemoteAvatar a)
        {
            if (a.Go == null) return;

            // Лежащий в койке лежит прямо: без шага, приседа, наклона взгляда и рук.
            bool lying = (a.Hands & PlayerStateMsg.Lying) != 0;
            AvatarVisualOffsetDriver offset = a.Rig != null ? a.Rig.Offset : null;
            if (offset != null)
            {
                var pose = a.RenderedPose;
                offset.Lying = lying && pose != null;
                offset.Sitting = a.Sitting && !lying;
                offset.LeanMode = (a.Sitting && !lying) ? a.LeanMode : SitGeometry.LeanMode.None;
                if (offset.Lying)
                {
                    // Койка задана в кадре лодки или мира; драйверу она нужна относительно корня
                    // аватара. Обе стороны берутся в одном кадре, поэтому задержка интерполяции
                    // корня в результат не попадает.
                    Transform root = a.Go.transform;
                    Quaternion inv = Quaternion.Inverse(root.rotation);
                    offset.LieHead = inv * (pose.Net.ToWorldPos(a.LieHead) - root.position);
                    offset.LieDir = inv * (pose.Net.ToWorldRot(Quaternion.identity) * a.LieDir);
                }
                offset.LieUp = pose?.Boat;
            }

            // A player whose packets stopped keeps its last speed; it must not keep on stepping.
            bool silent = lying || a.Sitting || Time.unscaledTime - a.StateAt > StepStateMaxAge;
            Vector3 navRightW = Vector3.zero, navLeftW = Vector3.zero, navLookW = Vector3.zero;
            bool chartNav = !lying && !a.Sitting && (silent ? 0f : a.NpcTargetSpeedMps) < 0.45f &&
                            ChartSync.Instance != null &&
                            ChartSync.Instance.TryGetNavigatorPose(a.NetId, a.Go.transform.position, out navRightW, out navLeftW, out navLookW, out _);
            Quaternion effectiveHeadRot = a.HeadWorldRot;
            float navPitch = 0f, navYaw = 0f;
            if (chartNav)
            {
                Vector3 eyeAnchor = a.Head != null ? a.Head.position : (a.Go.transform.position + a.Go.transform.up * 1.45f);
                Vector3 toChart = navLookW - eyeAnchor;
                if (toChart.sqrMagnitude > 1e-4f)
                {
                    Vector3 dir = toChart.normalized;
                    effectiveHeadRot = Quaternion.LookRotation(dir, a.Go.transform.up);
                    Vector3 localDir = Quaternion.Inverse(a.Go.transform.rotation) * dir;
                    navPitch = Mathf.Clamp(Mathf.Asin(Mathf.Clamp(localDir.y, -1f, 1f)) * Mathf.Rad2Deg, -42f, 45f);
                    navYaw = Mathf.Clamp(Mathf.Atan2(localDir.x, localDir.z) * Mathf.Rad2Deg, -55f, 55f);
                }
            }

            float rawVoiceLevel = 0f;
            bool voiceShout = false;
            bool voiceUnderwater = false;
            VoiceSync voice = CoopBehaviour.Instance?.Voice;
            bool voiceAllowed = !lying && voice != null && voice.IsPeerAudibleEnabled(a.NetId);
            bool hasVoice = voiceAllowed && voice.TryGetPeerVoiceVisual(a.NetId, out rawVoiceLevel, out voiceShout, out voiceUnderwater);
            float voiceDt = Mathf.Clamp(Time.unscaledDeltaTime, 1e-4f, 0.25f);
            VoiceAvatarVisuals.AdvanceState(
                ref a.VoiceVisual,
                voiceAllowed,
                hasVoice ? rawVoiceLevel : 0f,
                voiceShout,
                hasVoice && voiceUnderwater,
                voiceDt,
                out bool visualShout,
                out bool visualUnderwater);

            float voicePitch = 0f, voiceRoll = 0f, voiceYaw = 0f;
            if (!lying && a.VoiceVisual.Envelope > 0.015f)
            {
                VoiceAvatarVisuals.ComputeHeadMotion(
                    a.VoiceVisual.Envelope, visualShout, Time.unscaledTime, (a.NetId * 1.37f) % 6.283f,
                    out voicePitch, out voiceRoll, out voiceYaw);
            }

            if (!chartNav && a.SkeletalHead)
            {
                if (lying)
                {
                    effectiveHeadRot = a.Go.transform.rotation;
                }
                else
                {
                    float clampedHeadPitch = Mathf.Clamp(LookPitch(a), -38f, 48f);
                    float maxHeadYaw = a.Sitting ? 75f : 65f;
                    float clampedHeadYaw = Mathf.Clamp(LookYaw(a), -maxHeadYaw, maxHeadYaw);
                    effectiveHeadRot = a.Go.transform.rotation *
                        Quaternion.Euler(0f, clampedHeadYaw, 0f) *
                        Quaternion.Euler(-clampedHeadPitch + voicePitch, voiceYaw, voiceRoll);
                }
            }

            ApplyVisualOffset(a);
            Vector3 occAnchor = GetAvatarShiftedHeadLocal(a);
            float voiceOccRange = voice != null ? voice.GetPeerOcclusionRange(a.NetId) : 0f;
            float crewOccRange = Plugin.Cfg.CrewSoundsVolume.Value > 0.001f ? 25f : 0f;
            float emoteOccRange = (a.EmoteSource != null && a.EmoteSource.isPlaying && Plugin.Cfg.EmoteVoiceVolume.Value > 0.001f)
                ? 150f
                : 0f;
            float maxOccRange = Mathf.Max(Mathf.Max(voiceOccRange, crewOccRange), emoteOccRange);
            float avatarOcc = a.AudioOcclusion.Update(
                a.NetId,
                occAnchor,
                a.RenderedPose?.Boat,
                maxOccRange,
                Mathf.Max(Time.unscaledDeltaTime, 0.0001f));
            a.ActionAudio.SetOcclusion(avatarOcc);
            EmoteAudio.RefreshRemote(a.EmoteSource, ref a.EmoteFilter, avatarOcc);
            bool danceStep = a.PendingDanceStep;
            a.PendingDanceStep = false;
            bool? phaseStep = a.NpcLoco != null && a.NpcLoco.Ready
                ? (bool?)(a.NpcLoco.ConsumeStepTrigger() || danceStep)
                : (danceStep ? (bool?)true : null);
            a.Steps.Tick(a.Go.transform, a.Hands, silent ? 0f : a.NpcTargetSpeedMps, a.LastSampleVel.y, Time.deltaTime, a.ActionAudio, avatarOcc, phaseStep);
            a.ActionAudio.Tick(a.Go.transform);
            a.BodyEffects.SetWetFactor(a.Steps.WetFactor);
            a.BodyEffects.Tick(
                a.NetId,
                a.Go.transform,
                a.Body,
                a.Head,
                effectiveHeadRot,
                a.Rig != null && a.Rig.Ik != null ? a.Rig.Ik.RightHand : null,
                a.RenderedPose?.Boat,
                silent ? 0f : a.NpcTargetSpeedMps,
                lying,
                a.VoiceVisual.Envelope,
                visualShout,
                visualUnderwater,
                CoopSettingsLogic.ClampVoiceWavesMode(Plugin.Cfg.VoiceVisualMode.Value));

            ShipItem heldRemote = ItemSync.Instance?.HeldItemOf(a.NetId);
            ObserveRemoteHeldProp(a, heldRemote);
            UpdateUnsoldHeldVisual(a, heldRemote != null);
            if (a.NpcLoco != null)
            {
                bool pureSitNpc = !lying && a.Sitting && a.LeanMode == SitGeometry.LeanMode.None;
                bool inWater = StepSignal.Swims(a.Hands);
                bool grounded = StepSignal.Ground(a.Hands) != StepGround.None;
                ComputeDeckTilt(a.RenderedPose?.Boat, a.Go.transform, out float deckRoll, out float deckPitch);

                a.NpcLoco.SetPlanarVelocity(
                    (lying || a.Sitting || silent) ? 0f : a.NpcTargetForwardMps,
                    (lying || a.Sitting || silent) ? 0f : a.NpcTargetStrafeMps);
                a.NpcLoco.TargetVerticalMps = (lying || a.Sitting || silent) ? 0f : a.NpcTargetVertMps;
                a.NpcLoco.InWater = !lying && inWater;
                a.NpcLoco.Grounded = lying || a.Sitting || silent || !a.HasLastRecvSample || grounded;
                a.NpcLoco.Lying = lying;
                a.NpcLoco.KnockedDown = lying && StepSignal.IsKnockedDown(a.Hands);
                a.NpcLoco.DeckRollDeg = deckRoll;
                a.NpcLoco.DeckPitchDeg = deckPitch;
                a.NpcLoco.ChillFactor = lying ? 0f : a.BodyEffects.LastChillFactor;
                a.NpcLoco.StormBrace = lying ? 0f : a.BodyEffects.LastStormBraceFactor;
                a.NpcLoco.TargetCarryHeavy = (!lying && !a.Sitting &&
                    ((heldRemote != null && heldRemote.big) || (heldRemote == null && a.UnsoldHeldPrefab > 0 && a.UnsoldHeldIsBig))) ? 1f : 0f;
                a.NpcLoco.ActionOverlays = a.ActionOverlays;
                a.NpcLoco.TargetCrouch = (lying || a.Sitting) ? 0f : a.AnimTargetCrouch;
                a.NpcLoco.TargetSit = pureSitNpc ? 1f : 0f;
                a.NpcLoco.TargetSitLedge = (pureSitNpc && a.SittingLedge) ? 1f : 0f;
                a.NpcLoco.TargetLeanBack = (!lying && a.Sitting && a.LeanMode == SitGeometry.LeanMode.Back) ? 1f : 0f;
                a.NpcLoco.TargetLeanRail = (!lying && a.Sitting && a.LeanMode == SitGeometry.LeanMode.Rail) ? 1f : 0f;
                a.NpcLoco.TargetChartLean = chartNav ? 1f : 0f;
                a.NpcLoco.TargetDrunk = lying ? 0f : a.Drunk;
                a.NpcLoco.TargetTurn = (lying || a.Sitting || silent) ? 0f : a.AnimTargetTurn;
                if (chartNav)
                {
                    a.NpcLoco.TargetPitch = navPitch;
                    a.NpcLoco.TargetYaw = navYaw;
                }
                else
                {
                    float maxYaw = a.Sitting ? 75f : 65f;
                    a.NpcLoco.TargetPitch = lying ? 0f : Mathf.Clamp(LookPitch(a), -38f, 48f);
                    a.NpcLoco.TargetYaw = lying ? 0f : Mathf.Clamp(LookYaw(a), -maxYaw, maxYaw);
                }
                a.NpcLoco.VoicePitch = voicePitch;
                a.NpcLoco.VoiceRoll = voiceRoll;
                a.NpcLoco.VoiceYaw = voiceYaw;
            }

            if (a.NpcFitPending) FitNpcBody(a);

            bool suppressHandsForLie = lying || (offset != null && offset.LieBlend > 0.25f);
            bool emoteTookHand = false;
            bool showOfferCoin = false;
            AvatarArmIk ik = a.Rig != null ? a.Rig.Ik : null;
            if (ik != null)
            {
                a.Rig.Toast = 0f;
                bool right = !suppressHandsForLie && (a.Hands & PlayerStateMsg.HandRight) != 0;
                bool left = !suppressHandsForLie && (a.Hands & PlayerStateMsg.HandLeft) != 0;
                Vector3 rightTarget = a.HandR, leftTarget = a.HandL;
                bool rightEmote = false, leftEmote = false;
                bool rightHasWrist = false, leftHasWrist = false;
                AvatarPoseMath.BoneEuler rightWrist = default, leftWrist = default;

                // Жест берёт только те руки, которыми пользуется; вторая остаётся на предмете.
                EmotePose pose;
                long serverTickMs = _clock.ServerTick;
                long emoteAgeMs = serverTickMs - a.EmoteTick;
                // Absorb minor ±TimeSync clock jitter on fresh remote emotes without snapping to idle.
                float emoteElapsedSec = emoteAgeMs < 0L && emoteAgeMs >= -250L ? 0f : emoteAgeMs / 1000f;
                float thighLen = a.NpcLoco?.RigMap != null ? a.NpcLoco.RigMap.ThighLengthM : 0.42f;
                float shinLen = a.NpcLoco?.RigMap != null ? a.NpcLoco.RigMap.ShinLengthM : 0.42f;
                if (!suppressHandsForLie && a.Emote != EmoteId.None &&
                    EmoteCatalog.Evaluate(
                        a.Emote,
                        emoteElapsedSec,
                        serverTickMs,
                        LookPitch(a),
                        a.Drunk,
                        rightHandBusy: right || chartNav || (!left && (heldRemote != null || a.UnsoldHeldPrefab > 0)),
                        thighLen,
                        shinLen,
                        out pose))
                {
                    if (!chartNav) a.Rig.Toast = pose.Toast;
                    if (pose.Right)
                    {
                        right = rightEmote = true;
                        rightTarget = pose.RightArm;
                        rightHasWrist = pose.HasRightWrist;
                        rightWrist = pose.RightWrist;
                    }
                    if (pose.Left && !left && !chartNav)
                    {
                        left = leftEmote = true;
                        leftTarget = pose.LeftArm;
                        leftHasWrist = pose.HasLeftWrist;
                        leftWrist = pose.LeftWrist;
                    }
                    ik.SetBodyAccent(in pose.SpineAdd, in pose.HeadAdd, pose.ShrugLift);
                    if (a.Rig.Loco != null)
                    {
                        a.Rig.Loco.AnyEmoteActive = true;
                        a.Rig.Loco.SetEmoteLowerBody(in pose);
                    }

                    bool danceAudioAllowed = !silent && Time.timeScale > 0f &&
                                             CoopBehaviour.Instance?.WorldGameplayPaused != true &&
                                             !a.Sitting && !StepSignal.Swims(a.Hands) &&
                                             a.NpcTargetSpeedMps < 0.35f &&
                                             StepSignal.Ground(a.Hands) != StepGround.None;
                    if (EmoteCatalog.IsBeatSynced(a.Emote) && danceAudioAllowed)
                    {
                        float curPhase = AvatarEmoteMath.ComputeBeatPhase01(serverTickMs, EmoteCatalog.BeatPeriodMs(a.Emote));
                        if (a.LastDanceEmote == a.Emote && a.LastDancePhase01 >= 0f)
                        {
                            AvatarEmoteMath.DetectDanceRhythmPulses(a.Emote, a.LastDancePhase01, curPhase, out bool dStep, out bool dClap);
                            if (dStep) a.PendingDanceStep = true;
                            if (dClap)
                                a.ActionAudio.Play(a.Head != null ? a.Head : a.Go.transform, PlayerSoundKind.Clap, 0, 0, a.NetId);
                        }
                        a.LastDanceEmote = a.Emote;
                        a.LastDancePhase01 = curPhase;
                    }
                    else
                    {
                        a.LastDanceEmote = EmoteId.None;
                        a.LastDancePhase01 = -1f;
                    }
                }
                else
                {
                    ik.ClearBodyAccent();
                    if (a.Rig.Loco != null)
                    {
                        a.Rig.Loco.AnyEmoteActive = false;
                        a.Rig.Loco.ClearEmoteLowerBody();
                    }
                    a.LastDanceEmote = EmoteId.None;
                    a.LastDancePhase01 = -1f;
                }
                emoteTookHand = rightEmote || leftEmote;
                bool rightRelative = rightEmote, leftRelative = leftEmote;
                bool rightSmooth = rightEmote, leftSmooth = leftEmote;
                bool rotaryRight = false, rotaryLeft = false;
                RemoteRotaryAnchor rotaryAnchor = default;

                if (chartNav && !suppressHandsForLie)
                {
                    ObserverRotaryHands.ClearAvatar(a.NetId);
                    if (!rightEmote) { right = true; rightTarget = a.Go.transform.InverseTransformPoint(navRightW); rightSmooth = true; }
                    if (!leftEmote) { left = true; leftTarget = a.Go.transform.InverseTransformPoint(navLeftW); leftSmooth = true; }
                }
                else
                {
                    if (!suppressHandsForLie && !emoteTookHand && heldRemote == null &&
                        right && left && a.RenderedPose?.Boat != null &&
                        ObserverRotaryHands.TryResolve(
                            a.NetId,
                            a.RenderedPose.Boat,
                            a.Go.transform,
                            a.HandR,
                            a.HandL,
                            out Vector3 alignedR,
                            out Vector3 alignedL,
                            out rotaryAnchor))
                    {
                        rightTarget = alignedR;
                        leftTarget = alignedL;
                        rightSmooth = false;
                        leftSmooth = false;
                        rotaryRight = true;
                        rotaryLeft = true;
                    }
                    else
                    {
                        ObserverRotaryHands.ClearAvatar(a.NetId);
                    }

                    if (!suppressHandsForLie && a.VoiceVisual.ShoutCupHold > 0.001f)
                    {
                        float cupYaw = a.NpcLoco != null ? a.NpcLoco.TargetYaw : 0f;
                        if (VoiceAvatarVisuals.TryGetShoutCupHand(
                            true,
                            lying,
                            chartNav,
                            emoteTookHand,
                            AvatarBodyEffects.IsHoldingTwoHandedEyeItem(a.NetId),
                            right,
                            left,
                            LookPitch(a),
                            out bool cupRight,
                            out float cx,
                            out float cy,
                            out float cz,
                            cupYaw))
                        {
                            if (cupRight)
                            {
                                right = rightRelative = rightSmooth = true;
                                rightTarget = new Vector3(cx, cy, cz);
                                rightHasWrist = true;
                                rightWrist = new AvatarPoseMath.BoneEuler(-24f, -35f, -15f);
                                rotaryRight = false;
                                rotaryAnchor.AnchorRight = false;
                            }
                            else
                            {
                                left = leftRelative = leftSmooth = true;
                                leftTarget = new Vector3(cx, cy, cz);
                                leftHasWrist = true;
                                leftWrist = new AvatarPoseMath.BoneEuler(-24f, 35f, 15f);
                                rotaryLeft = false;
                                rotaryAnchor.AnchorLeft = false;
                            }
                        }
                    }
                }

                ik.SetTarget(true, right, rightTarget, rightRelative, rightSmooth, rightHasWrist, rightWrist, lockstep: rotaryRight);
                ik.SetTarget(false, left, leftTarget, leftRelative, leftSmooth, leftHasWrist, leftWrist, lockstep: rotaryLeft);
                if (a.Rig != null)
                    a.Rig.RotaryAnchor = (rotaryRight || rotaryLeft) ? rotaryAnchor : default;
                showOfferCoin = emoteTookHand && a.Emote == EmoteId.Offer;
            }

            if (a.Rig != null)
            {
                a.Rig.OwnerAvatar = a;
                a.Rig.NetId = a.NetId;
                a.Rig.BodyEffects = a.BodyEffects;
                a.Rig.HeadTransform = a.Head;
                a.Rig.HeadWorldRot = effectiveHeadRot;
                a.Rig.Lying = lying;
                a.Rig.EmoteActive = emoteTookHand;
                a.Rig.ShowOfferCoin = showOfferCoin;
            }
            else if (a.Coin != null)
            {
                ShowCoin(a, null, false);
            }

            if (a.Head != null && !a.SkeletalHead && !lying)
            {
                Quaternion localHead = Quaternion.Inverse(a.Go.transform.rotation) * effectiveHeadRot;
                if (Mathf.Abs(voicePitch) > 0.01f || Mathf.Abs(voiceYaw) > 0.01f || Mathf.Abs(voiceRoll) > 0.01f)
                    localHead = localHead * Quaternion.Euler(voicePitch, voiceYaw, voiceRoll);
                float headDt = Mathf.Max(Time.unscaledDeltaTime, 1e-4f);
                float headBlend = 1f - Mathf.Pow(0.65f, headDt * 60f);
                a.Head.localRotation = Quaternion.Slerp(a.Head.localRotation, localHead, headBlend);
            }

            if (a.NetId != 0u && !a.WaitingForFirstPose)
            {
                Vector3 headLocal = GetAvatarShiftedHeadLocal(a);
                _voiceOrigins[a.NetId] = new CachedVoiceOrigin
                {
                    LocalPos = headLocal,
                    RealPos = CoordSpace.LocalToReal(headLocal),
                };
            }

        }

        private static void UpdateUnsoldHeldVisual(RemoteAvatar a, bool hasSyncedHeld)
        {
            if (a == null || a.Go == null) return;
            int prefab = a.UnsoldHeldPrefab;
            if (prefab <= 0)
            {
                if (a.UnsoldHeldGo != null)
                {
                    a.UnsoldHeldGo.SetActive(false);
                    Object.Destroy(a.UnsoldHeldGo);
                    a.UnsoldHeldGo = null;
                }
                a.UnsoldHeldBuiltPrefab = 0;
                a.UnsoldHeldIsBig = false;
                return;
            }

            if (hasSyncedHeld || !a.Go.activeSelf || a.WaitingForFirstPose)
            {
                if (a.UnsoldHeldGo != null && a.UnsoldHeldGo.activeSelf)
                    a.UnsoldHeldGo.SetActive(false);
                return;
            }

            if (a.UnsoldHeldBuiltPrefab != prefab)
            {
                if (a.UnsoldHeldGo != null)
                {
                    a.UnsoldHeldGo.SetActive(false);
                    Object.Destroy(a.UnsoldHeldGo);
                    a.UnsoldHeldGo = null;
                }
                if (PrefabsDirectory.instance == null || PrefabsDirectory.instance.directory == null)
                    return;
                a.UnsoldHeldGo = PrefabVisualCopy.BuildHeldPreview(prefab, a.Go.layer, out a.UnsoldHeldBaseScale, out a.UnsoldHeldIsBig);
                a.UnsoldHeldBuiltPrefab = prefab;
                if (a.UnsoldHeldGo != null)
                    a.UnsoldHeldGo.transform.SetParent(a.Go.transform, false);
            }

            if (a.UnsoldHeldGo == null) return;
            if (!a.UnsoldHeldGo.activeSelf) a.UnsoldHeldGo.SetActive(true);
            Transform root = a.Go.transform;
            Transform t = a.UnsoldHeldGo.transform;
            t.position = root.position + root.rotation * a.UnsoldHeldPos;
            t.rotation = root.rotation * a.UnsoldHeldRot;
            Vector3 s = root.lossyScale;
            Vector3 bs = a.UnsoldHeldBaseScale;
            t.localScale = new Vector3(
                bs.x / Mathf.Max(0.01f, s.x),
                bs.y / Mathf.Max(0.01f, s.y),
                bs.z / Mathf.Max(0.01f, s.z));
        }

        /// <summary>Наклон взгляда удалённого игрока относительно его корпуса, градусы (вверх — плюс).</summary>
        private static float LookPitch(RemoteAvatar a)
        {
            Vector3 localLook = Quaternion.Inverse(a.Go.transform.rotation) * (a.HeadWorldRot * Vector3.forward);
            return Mathf.Asin(Mathf.Clamp(localLook.y, -1f, 1f)) * Mathf.Rad2Deg;
        }

        private static float LookYaw(RemoteAvatar a)
        {
            Vector3 localLook = Quaternion.Inverse(a.Go.transform.rotation) * (a.HeadWorldRot * Vector3.forward);
            Vector3 flat = new Vector3(localLook.x, 0f, localLook.z);
            if (flat.sqrMagnitude < 1e-4f) return 0f;
            return Mathf.Atan2(flat.x, flat.z) * Mathf.Rad2Deg;
        }

        private static void ComputeDeckTilt(Transform boat, Transform avatarRoot, out float deckRollDeg, out float deckPitchDeg)
        {
            if (boat == null || avatarRoot == null)
            {
                deckRollDeg = 0f;
                deckPitchDeg = 0f;
                return;
            }
            Vector3 localWorldUp = avatarRoot.InverseTransformDirection(Vector3.up);
            if (localWorldUp.y <= 0.1f)
            {
                deckRollDeg = 0f;
                deckPitchDeg = 0f;
                return;
            }
            deckRollDeg = Mathf.Clamp(Mathf.Atan2(localWorldUp.x, localWorldUp.y) * Mathf.Rad2Deg, -20f, 20f);
            deckPitchDeg = Mathf.Clamp(-Mathf.Atan2(localWorldUp.z, localWorldUp.y) * Mathf.Rad2Deg, -20f, 20f);
        }

        private void ApplyVisualOffset(RemoteAvatar a)
        {
            if (a.Rig != null && a.Rig.Offset != null) return;
            if (a.Body == null || a.Body == a.Go.transform) return;
            a.Body.localPosition = new Vector3(0f, a.VisualOffsetY, 0f);
            a.Body.localRotation = Quaternion.identity;
        }

        private void UpdateAnimatorTargets(RemoteAvatar a, in PlayerPoseSample msg)
        {
            // Предпочитаем скорость, снятую у отправителя относительно опоры. Вывод из Vel остаётся
            // запасным путём (мир у отправителя ещё не поднялся) и врёт на ходу под парусом: в кадре
            // движущегося корпуса ход лодки неотличим от шага человека — см. PlayerStateMsg.
            float speed;
            if (msg.HasLocalAnim)
            {
                speed = msg.MoveSpeed;
            }
            else
            {
                Vector3 planarVel = msg.Vel;
                planarVel.y = 0f; // ignore camera/head bob and small deck height corrections
                speed = planarVel.magnitude;
            }

            if (a.AnimMoving)
            {
                if (speed < 0.08f) a.AnimMoving = false;
            }
            else
            {
                if (speed > 0.18f) a.AnimMoving = true;
            }
            a.NpcTargetSpeedMps = a.AnimMoving ? Mathf.Clamp(speed, 0f, 6f) : 0f;
            Vector3 localVel = Quaternion.Inverse(msg.Rot) * msg.Vel;
            AvatarPoseMath.ExtractPlanarVelocity(
                msg.HasLocalAnim,
                a.NpcTargetSpeedMps,
                localVel.x,
                localVel.z,
                msg.Frame == CoordFrame.Boat,
                out a.NpcTargetForwardMps,
                out a.NpcTargetStrafeMps);
            a.NpcTargetVertMps = localVel.y;
            a.AnimTargetCrouch = msg.Crouch ? 1f : 0f;

            // Поворот — та же история, что и скорость: разность передаваемых Rot в кадре корпуса
            // считает рыскание судна поворотом человека. Есть замер у источника — берём его.
            if (msg.HasLocalAnim)
            {
                a.AnimTargetTurn = Mathf.Abs(msg.TurnRate) < 15f
                    ? 0f
                    : Mathf.Clamp(msg.TurnRate / 180f, -1f, 1f);
                a.LastAnimRot = msg.Rot;
                a.LastAnimTick = msg.Tick;
                a.LastAnimFrame = msg.Frame;
                a.HasAnimSnapshot = true;
                return;
            }

            if (!a.HasAnimSnapshot || a.LastAnimFrame != msg.Frame)
            {
                a.LastAnimRot = msg.Rot;
                a.LastAnimTick = msg.Tick;
                a.LastAnimFrame = msg.Frame;
                a.HasAnimSnapshot = true;
                a.AnimTargetTurn = 0f;
                return;
            }

            float secs = (msg.Tick - a.LastAnimTick) / 1000f;
            if (secs > 0.0001f)
            {
                Vector3 prevForward = a.LastAnimRot * Vector3.forward;
                Vector3 nextForward = msg.Rot * Vector3.forward;
                float yawPerSec = Vector3.SignedAngle(prevForward, nextForward, Vector3.up) / secs;
                a.AnimTargetTurn = Mathf.Abs(yawPerSec) < 15f ? 0f : Mathf.Clamp(yawPerSec / 180f, -1f, 1f);
            }

            a.LastAnimRot = msg.Rot;
            a.LastAnimTick = msg.Tick;
            a.LastAnimFrame = msg.Frame;
        }
    }
}
