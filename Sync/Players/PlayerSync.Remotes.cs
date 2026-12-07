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
        // -----------------------------------------------------------------
        // Inbound: a player pose arrived
        // -----------------------------------------------------------------

        public void OnPlayerState(PlayerStateMsg msg, LiteNetLib.NetPeer fromPeer)
        {
            // Host relays a client's pose to the other clients (skip the sender).
            if (_net.Role == Role.Host)
            {
                if (_net.PlayerNetIdForPeer(fromPeer) != msg.NetId) return;
                _net.RelayExcept(msg, fromPeer, LiteNetLib.DeliveryMethod.Unreliable);
            }

            // Never render ourselves.
            if (msg.NetId == _net.MyNetId) return;
            // A pose relayed just before the player left may arrive after the roster that dropped them.
            if (_gone.Contains(msg.NetId)) return;

            if (!_remotes.TryGetValue(msg.NetId, out var a))
            {
                a = CreateAvatar(msg.NetId);
                a.WaitingForFirstPose = true;
                if (a.Go != null) a.Go.SetActive(false);
                _remotes[msg.NetId] = a;
            }
            if (a.HasPoseFrame && msg.Tick <= a.LastPoseTick)
            {
                if (msg.Tick < a.LastPoseTick) InsertReorderedPose(a, msg);
                return;
            }
            if (_net.Role == Role.Host)
            {
                BoatAuthority.Instance?.Record(msg, fromPeer);
                _net.SetMemberBoat(msg.NetId, msg.Frame == CoordFrame.Boat ? msg.BoatIndex : BoatLocator.NoBoat);
            }
            double localNow = _net.Clock.LocalTimeMs;
            a.Playback.Observe(msg.Tick, localNow + _net.Clock.OffsetMs, localNow);
            if (!a.History.Push(msg)) return;
            if (a.History.Restarted) a.Poses.Clear();
            if (a.Poses.Count == 0 || !a.Poses[a.Poses.Count - 1].Matches(msg))
            {
                a.Poses.Add(new PoseSegment(msg));
                if (a.Poses.Count > 32) a.Poses.RemoveAt(0);
            }
            a.LastPoseTick = msg.Tick;
            a.LastPoseFrame = msg.Frame;
            a.LastPoseBoatIndex = msg.BoatIndex;
            a.HasPoseFrame = true;

            a.Poses[a.Poses.Count - 1].Push(msg);
            a.StateAt = Time.unscaledTime;

            if (a.WaitingForFirstPose && CoordSpace.Ready && GameState.playing && !GameState.currentlyLoading)
            {
                bool hasSeed = false;
                Vector3 seedReal = Vector3.zero;
                if (msg.Frame == CoordFrame.World)
                {
                    seedReal = msg.Pos;
                    hasSeed = true;
                }
                else if (msg.Frame == CoordFrame.Boat)
                {
                    Transform boat = BoatLocator.FindByIndex(msg.BoatIndex);
                    if (boat != null)
                    {
                        seedReal = CoordSpace.LocalToReal(boat.TransformPoint(msg.Pos));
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

        private static void InsertReorderedPose(RemoteAvatar avatar, PlayerStateMsg msg)
        {
            if (!avatar.History.Push(msg)) return;
            for (int i = avatar.Poses.Count - 1; i >= 0; i--)
            {
                var existing = avatar.Poses[i];
                if (msg.Tick < existing.Start) continue;
                if (existing.Matches(msg) && msg.Tick >= existing.Net.OldestTick) { existing.Push(msg); return; }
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
                    if (previous.Start == first.Tick && previous.LastTick == last.Tick && previous.Matches(first) &&
                        (msg.Tick < first.Tick || msg.Tick > last.Tick)) { segment = previous; break; }
                if (segment == null)
                {
                    segment = new PoseSegment(first);
                    for (int i = start; i <= end; i++) segment.Push(avatar.History[i]);
                }
                avatar.Poses.Add(segment);
                start = end + 1;
            }
        }

        // -----------------------------------------------------------------
        // Per-frame: drive remote avatars from their buffers
        // -----------------------------------------------------------------

        public void ApplyRemotes()
        {
            if (!CoordSpace.Ready) return;
            double localNow = _net.Clock.LocalTimeMs;
            double now = localNow + _net.Clock.OffsetMs;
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
                a.PlacedZeroLocal = CoordSpace.RealToLocal(Vector3.zero);
                if (a.WaitingForFirstPose)
                {
                    a.WaitingForFirstPose = false;
                    a.Go.SetActive(true);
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
            }
            RetryPendingNpcSkins();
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
            float fraction = from == to ? 0f : Mathf.Clamp01((float)((tick - from.Tick) / (to.Tick - from.Tick)));
            if (!avatar.HasAnimSnapshot || from.Tick > avatar.LastAnimTick)
                UpdateAnimatorTargets(avatar, from);
            if (from != to && from.HasLocalAnim && to.HasLocalAnim)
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
                avatar.AnimTargetSpeed = avatar.AnimMoving ? 3f : 0f;
                avatar.NpcTargetSpeedMps = avatar.AnimMoving ? Mathf.Clamp(blendedSpeed, 0f, 6f) : 0f;
                avatar.AnimTargetTurn = Mathf.Abs(blendedTurn) < 15f ? 0f : Mathf.Clamp(blendedTurn / 180f, -1f, 1f);
            }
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
            if ((from.Hands & PlayerStateMsg.Lying) != 0)
            {
                avatar.LieHead = from.LieHead;
                avatar.LieDir = from.LieDir;
            }
        }

        /// <summary>
        /// Players whose chosen NPC skin could not be built at avatar-creation time (no template)
        /// are shown with the fallback bundle avatar. Periodically re-scan for a template and,
        /// once one is available, tear the fallback down so the next PlayerState rebuilds it
        /// with the proper NPC skin.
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
            a.BodyEffects.Clear();
            if (a.Rig != null) a.Rig.BodyEffects = null;
            if (a.Go != null)
            {
                a.Go.SetActive(false);
                Object.Destroy(a.Go);
                a.Go = null;
            }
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
            if (msg.Kind == PlayerSoundKind.PipeInhale)
                a.BodyEffects.SetPipeInhale((msg.Flags & 1) != 0);
            else if (msg.Kind == PlayerSoundKind.PipeExhale)
                a.BodyEffects.TriggerPipeExhale(a.Go.transform, Mathf.Clamp(msg.Param / 25f, 0.25f, 5.5f));
            else if (msg.Kind == PlayerSoundKind.OarRow)
                a.BodyEffects.TriggerOarStroke();
        }

        private void ApplyAvatarPolish(RemoteAvatar a)
        {
            if (a.Go == null) return;
            if (a.Head == null && a.PoseDriver != null && a.PoseDriver.Head != null)
                a.Head = a.PoseDriver.Head;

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

            if (!chartNav && a.HeadDrivenByAnimator)
            {
                if (lying)
                {
                    effectiveHeadRot = a.Go.transform.rotation;
                }
                else
                {
                    float clampedHeadPitch = Mathf.Clamp(LookPitch(a), -35f, 45f);
                    float maxHeadYaw = a.NpcLoco != null ? (a.Sitting ? 75f : 60f) : (a.Sitting ? 75f : 0f);
                    float clampedHeadYaw = maxHeadYaw > 0f ? Mathf.Clamp(LookYaw(a), -maxHeadYaw, maxHeadYaw) : 0f;
                    effectiveHeadRot = a.Go.transform.rotation *
                        Quaternion.Euler(0f, clampedHeadYaw, 0f) *
                        Quaternion.Euler(-clampedHeadPitch + voicePitch, voiceYaw, voiceRoll);
                }
            }

            ApplyAnimatorParams(a);
            ApplyLookPitch(a);
            if (a.PoseDriver != null)
            {
                if (lying)
                {
                    a.PoseDriver.TargetPitch = 0f;
                    a.PoseDriver.TargetYaw = 0f;
                }
                else if (chartNav)
                {
                    a.PoseDriver.TargetPitch = navPitch;
                    a.PoseDriver.TargetYaw = navYaw;
                }
                a.PoseDriver.TargetChartLean = chartNav ? 1f : 0f;
                a.PoseDriver.TargetDrunk = lying ? 0f : a.Drunk;
                a.PoseDriver.VoicePitch = voicePitch;
                a.PoseDriver.VoiceRoll = voiceRoll;
                a.PoseDriver.VoiceYaw = voiceYaw;
            }
            ApplyVisualOffset(a);
            if (a.SitDriver != null)
            {
                bool pureSit = a.Sitting && a.LeanMode == SitGeometry.LeanMode.None && !lying;
                a.SitDriver.TargetSit = pureSit;
                a.SitDriver.TargetLedge = pureSit && a.SittingLedge;
                a.SitDriver.TargetLean = (a.Sitting && !lying) ? a.LeanMode : SitGeometry.LeanMode.None;
            }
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
            a.Steps.Tick(a.Go.transform, a.Hands, silent ? 0f : a.NpcTargetSpeedMps, a.LastSampleVel.y, Time.deltaTime, a.ActionAudio, avatarOcc);
            a.ActionAudio.Tick(a.Go.transform);
            a.BodyEffects.SetWetFactor(a.Steps.WetFactor);
            if (a.NpcFitPending) FitNpcBody(a);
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

            if (a.NpcLoco != null)
            {
                bool pureSitNpc = !lying && a.Sitting && a.LeanMode == SitGeometry.LeanMode.None;
                a.NpcLoco.TargetSpeedMps = (lying || a.Sitting) ? 0f : a.NpcTargetSpeedMps;
                a.NpcLoco.TargetCrouch = (lying || a.Sitting) ? 0f : a.AnimTargetCrouch;
                a.NpcLoco.TargetSit = pureSitNpc ? 1f : 0f;
                a.NpcLoco.TargetSitLedge = (pureSitNpc && a.SittingLedge) ? 1f : 0f;
                a.NpcLoco.TargetLeanBack = (!lying && a.Sitting && a.LeanMode == SitGeometry.LeanMode.Back) ? 1f : 0f;
                a.NpcLoco.TargetLeanRail = (!lying && a.Sitting && a.LeanMode == SitGeometry.LeanMode.Rail) ? 1f : 0f;
                a.NpcLoco.TargetChartLean = chartNav ? 1f : 0f;
                a.NpcLoco.TargetDrunk = lying ? 0f : a.Drunk;
                a.NpcLoco.TargetTurn = (lying || a.Sitting) ? 0f : a.AnimTargetTurn;
                if (chartNav)
                {
                    a.NpcLoco.TargetPitch = navPitch;
                    a.NpcLoco.TargetYaw = navYaw;
                }
                else
                {
                    float maxYaw = a.Sitting ? 75f : 60f;
                    a.NpcLoco.TargetPitch = lying ? 0f : Mathf.Clamp(LookPitch(a), -35f, 45f);
                    a.NpcLoco.TargetYaw = lying ? 0f : Mathf.Clamp(LookYaw(a), -maxYaw, maxYaw);
                }
                a.NpcLoco.VoicePitch = voicePitch;
                a.NpcLoco.VoiceRoll = voiceRoll;
                a.NpcLoco.VoiceYaw = voiceYaw;
            }

            bool emoteTookHand = false;
            AvatarArmIk ik = a.Rig != null ? a.Rig.Ik : null;
            if (ik != null)
            {
                bool right = !lying && (a.Hands & PlayerStateMsg.HandRight) != 0;
                bool left = !lying && (a.Hands & PlayerStateMsg.HandLeft) != 0;
                Vector3 rightTarget = a.HandR, leftTarget = a.HandL;
                bool rightEmote = false, leftEmote = false;

                // Жест берёт только те руки, которыми пользуется; вторая остаётся на предмете.
                EmotePose pose;
                if (!lying && a.Emote != EmoteId.None &&
                    EmoteCatalog.Evaluate(a.Emote, (_net.Clock.ServerTick - a.EmoteTick) / 1000f, LookPitch(a), out pose))
                {
                    if (pose.Right) { right = rightEmote = true; rightTarget = pose.RightArm; }
                    if (pose.Left) { left = leftEmote = true; leftTarget = pose.LeftArm; }
                }
                emoteTookHand = rightEmote || leftEmote;
                bool rightRelative = rightEmote, leftRelative = leftEmote;

                if (chartNav)
                {
                    if (!rightEmote) { right = true; rightTarget = a.Go.transform.InverseTransformPoint(navRightW); }
                    if (!leftEmote) { left = true; leftTarget = a.Go.transform.InverseTransformPoint(navLeftW); }
                }
                else
                {
                    float cupYaw = a.NpcLoco != null
                        ? a.NpcLoco.TargetYaw
                        : (a.PoseDriver != null ? a.PoseDriver.TargetYaw : Mathf.Clamp(LookYaw(a), -75f, 75f));
                    if (VoiceAvatarVisuals.TryGetShoutCupHand(
                        a.VoiceVisual.ShoutCupHold > 0.001f,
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
                            right = rightRelative = true;
                            rightTarget = new Vector3(cx, cy, cz);
                        }
                        else
                        {
                            left = leftRelative = true;
                            leftTarget = new Vector3(cx, cy, cz);
                        }
                    }
                }

                ik.SetTarget(true, right, rightTarget, rightRelative);
                ik.SetTarget(false, left, leftTarget, leftRelative);
                ShowCoin(a, ik, rightEmote && a.Emote == EmoteId.Offer);
            }

            if (a.Rig != null)
            {
                a.Rig.NetId = a.NetId;
                a.Rig.BodyEffects = a.BodyEffects;
                a.Rig.HeadTransform = a.Head;
                a.Rig.HeadWorldRot = effectiveHeadRot;
                a.Rig.Lying = lying;
                a.Rig.EmoteActive = emoteTookHand;
            }

            if (a.Head != null && !a.HeadDrivenByAnimator && !lying)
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

        private void ApplyLookPitch(RemoteAvatar a)
        {
            if (a.PoseDriver == null) return;
            a.PoseDriver.TargetPitch = Mathf.Clamp(LookPitch(a), -35f, 45f);
            a.PoseDriver.TargetYaw = a.Sitting ? Mathf.Clamp(LookYaw(a), -75f, 75f) : 0f;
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

        private void ApplyVisualOffset(RemoteAvatar a)
        {
            if (a.Rig != null && a.Rig.Offset != null) return;
            if (a.Body == null || a.Body == a.Go.transform) return;
            a.Body.localPosition = new Vector3(0f, a.VisualOffsetY, 0f);
            a.Body.localRotation = Quaternion.identity;
        }

        private void ApplyAnimatorParams(RemoteAvatar a)
        {
            if (a.Animator == null) return;

            float dt = Mathf.Max(Time.deltaTime, 0.0001f);
            float targetSpeed = a.Sitting ? 0f : a.AnimTargetSpeed;
            float targetCrouch = a.Sitting ? 0f : a.AnimTargetCrouch;
            a.AnimSpeed = Mathf.Lerp(a.AnimSpeed, targetSpeed, 1f - Mathf.Exp(-12f * dt));
            a.AnimTurn = Mathf.Lerp(a.AnimTurn, a.Sitting ? 0f : a.AnimTargetTurn, 1f - Mathf.Exp(-10f * dt));
            a.AnimCrouch = Mathf.Lerp(a.AnimCrouch, targetCrouch, 1f - Mathf.Exp(-12f * dt));

            if (a.HasSpeedParam) a.Animator.SetFloat(AnimSpeedHash, a.AnimSpeed);
            if (a.HasTurnParam) a.Animator.SetFloat(AnimTurnHash, a.AnimTurn);
            if (a.HasCrouchFloatParam) a.Animator.SetFloat(AnimCrouchHash, a.AnimCrouch);
            if (a.HasCrouchBoolParam) a.Animator.SetBool(AnimCrouchHash, targetCrouch > 0.5f);
            if (a.HasIsCrouchingParam) a.Animator.SetBool(AnimIsCrouchingHash, targetCrouch > 0.5f);
        }

        private void UpdateAnimatorTargets(RemoteAvatar a, PlayerStateMsg msg)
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

            // Feed the animator an intent value, not raw metres/sec. This matches simple
            // controllers where Speed=0 is idle and Speed around 3 is run, and avoids
            // half-blends after the walk clip was removed.
            if (a.AnimMoving)
            {
                if (speed < 0.08f) a.AnimMoving = false;
            }
            else
            {
                if (speed > 0.18f) a.AnimMoving = true;
            }
            a.AnimTargetSpeed = a.AnimMoving ? 3f : 0f;
            a.NpcTargetSpeedMps = a.AnimMoving ? Mathf.Clamp(speed, 0f, 6f) : 0f;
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
