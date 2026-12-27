using System.Reflection;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Winch cranks (both directions).
    ///
    /// A crank has no authoritative state of its own: the rope's <c>currentLength</c> is the state,
    /// and the crank angle is its integral. In the game the angle only moves while somebody holds the
    /// winch (<c>GPButtonRopeWinch.Update</c> -> <c>ApplyRotation</c>), and <c>DeltaToLength</c> turns
    /// it into the length: <c>currentLength -= deltaRotation / 360 / gearRatio</c>, that is
    /// <c>deltaRotation = -deltaLength * 360 * gearRatio</c>. Every machine already receives that
    /// length (host -> client in <see cref="ControlStateMsg"/>, client -> host as the length of a
    /// <see cref="ControlRequestMsg"/>), so every machine can derive the same crank pose from it:
    /// no extra wire data, no second authority, and the two directions are the same code.
    ///
    /// The arithmetic and the three rules live in <see cref="CrankState"/>; this file is the Unity
    /// side of it. One rule is not arithmetic and belongs here: <c>GPButtonRopeWinch.lastAngle</c> is
    /// written after every pose this code sets. The game's own <c>GetRotationDelta</c> measures the
    /// next frame's input against that field, and only while the winch is held, so a pose left there
    /// would be booked as player input on the next grab: a rope length jump of up to 0.5 / gearRatio.
    /// The host's old raw pose copy had exactly that defect. If that field ever leaves the game, the
    /// cranks stop being driven instead: a still handle is better than a rope that moves by itself.
    /// </summary>
    public sealed partial class ControlsSync
    {
        // Per winch: its derived state and the pose it was bound with, so that `Angle` is a turn
        // from that pose. Fixed local axis (Space.Self forward, as both the game's own ApplyRotation
        // and TouchRotateHandle turn a crank), so the pose is always rest * AngleAxis(angle).
        private CrankState[] _crank = new CrankState[0];
        private Quaternion[] _crankRest = System.Array.Empty<Quaternion>();
        private float[] _crankPhase = System.Array.Empty<float>();
        private bool[] _crankPhaseValid = System.Array.Empty<bool>();
        private AudioSource[] _winchRemoteAudio = System.Array.Empty<AudioSource>();
        private AudioLowPassFilter[] _winchRemoteFilter = System.Array.Empty<AudioLowPassFilter>();
        private WorldAudioOcclusion.Tracker[] _winchOcclusion = System.Array.Empty<WorldAudioOcclusion.Tracker>();

        // Non-public on the game class: the crank angle the next GetRotationDelta counts from.
        private static readonly FieldInfo WinchAngle = typeof(GPButtonRopeWinch).GetField("lastAngle",
            BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly HarmonyLib.AccessTools.FieldRef<GPButtonRopeWinch, float> WinchAngleRef =
            InitControlsFieldRef<GPButtonRopeWinch, float>("lastAngle");
        /// <summary>False once that field cannot be kept in step: then the cranks are left alone,
        /// because a pose written without it would be read as player input as soon as someone grabs
        /// the winch (a rope length jump). A missing handle is better than a moved rope.</summary>
        private static bool _winchAngleUsable = true;

        private static Quaternion NormalizeRotation(Quaternion q)
        {
            float n2 = q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w;
            if (float.IsNaN(n2) || float.IsInfinity(n2) || n2 < 1e-12f) return Quaternion.identity;
            float inv = 1f / Mathf.Sqrt(n2);
            return new Quaternion(q.x * inv, q.y * inv, q.z * inv, q.w * inv);
        }

        private static bool IsWinchLocallyActive(GPButtonRopeWinch winch)
            => winch != null && (winch.IsCliked() ||
                (StickyClickedByRef != null && StickyClickedByRef(winch) != null) ||
                WinchHeld(winch));

        private bool HasActiveWinchForRope(RopeController rope)
        {
            for (int i = 0; i < _winches.Length; i++)
            {
                var w = _winches[i];
                if (w != null && w.rope == rope && IsWinchLocallyActive(w)) return true;
            }
            return false;
        }

        /// <summary>Take the current crank poses as the reference (new boat, refit, connect).</summary>
        private void ResetCranks()
        {
            StopWinchAudio();
            int n = _winches.Length;
            _crank = new CrankState[n];
            _crankRest = new Quaternion[n];
            _crankPhase = new float[n];
            _crankPhaseValid = new bool[n];
            _winchRemoteAudio = new AudioSource[n];
            _winchRemoteFilter = new AudioLowPassFilter[n];
            _winchOcclusion = new WorldAudioOcclusion.Tracker[n];
            for (int i = 0; i < n; i++)
            {
                var winch = _winches[i];
                if (winch == null) continue;
                Quaternion rest = NormalizeRotation(winch.transform.localRotation);
                _crankRest[i] = rest;
                bool valid = WinchCrank.TryCanonicalPhase(rest.x, rest.y, rest.z, rest.w, out float phase);
                _crankPhaseValid[i] = valid;
                _crankPhase[i] = phase;
                float seen = valid ? phase : WinchCrank.Fold(winch.transform.localEulerAngles.z);
                _crank[i].Bind(winch.rope != null ? winch.rope.currentLength : 0f, seen);
            }
        }

        private void StopWinchAudio()
        {
            for (int i = 0; i < _winchRemoteAudio.Length; i++)
            {
                AudioSource src = _winchRemoteAudio[i];
                if (i < _winchRemoteFilter.Length) _winchRemoteFilter[i] = null;
                if (i < _winchOcclusion.Length) _winchOcclusion[i].Reset();
                if (src == null) continue;
                try
                {
                    if (src.isPlaying) src.Stop();
                    Object.Destroy(src.gameObject);
                }
                catch { }
                _winchRemoteAudio[i] = null;
            }
        }

        /// <summary>
        /// Drive every crank whose rope length somebody else changed. Host: from <see cref="Tick"/>,
        /// client: from <see cref="ApplyClient"/>; both fan out through the boat contexts.
        /// </summary>
        internal void DriveCranks(float dt, GoPointerButton held)
        {
            if (!_winchAngleUsable)
            {
                StopWinchAudio();
                return;
            }
            if (_crank.Length != _winches.Length || _crankRest.Length != _winches.Length ||
                _crankPhase.Length != _winches.Length || _crankPhaseValid.Length != _winches.Length)
                ResetCranks();
            if (_winches.Length == 0 || !SessionGateway.IsGameplayConnected()) return;

            var coop = Runtime.CoopBehaviour.Instance;
            bool paused = Time.timeScale == 0f ||
                (coop != null && (coop.WorldGameplayPaused || coop.Pause?.Active == true));

            bool anyGrabbed = false;
            bool anyLocalWinch = false;
            for (int i = 0; i < _winches.Length; i++)
            {
                var w = _winches[i];
                if (WinchHeld(w)) anyGrabbed = true;
                if (IsWinchLocallyActive(w)) anyLocalWinch = true;
            }
            for (int i = 0; i < _winches.Length; i++)
            {
                var winch = _winches[i];
                if (winch == null) continue;
                var rope = winch.rope;
                if (rope == null) continue;
                Transform tr = winch.transform;
                Quaternion localRot = tr.localRotation;
                float seen = WinchCrank.TryCanonicalPhase(localRot.x, localRot.y, localRot.z, localRot.w, out float curPhase)
                    ? curPhase
                    : WinchCrank.Fold(tr.localEulerAngles.z);

                // This winch itself first (the common case while the local player cranks), then the
                // rope: two winches may share one rope, and a crank in the hand must never be driven.
                // A carried anchor lengthens its rope as the player walks (Anchor.Update); the game does
                // not turn the winch for that, so the crank stands as if held and keeps its reference.
                bool heldHere = held == winch || IsWinchLocallyActive(winch) ||
                    IsLocalRopeHeld(rope, held, anyGrabbed) ||
                    (anyLocalWinch && HasActiveWinchForRope(rope)) ||
                    (rope is RopeControllerAnchor anchorRope && (AnchorSync.Instance?.AnchorCarried(anchorRope) ?? false));

                float prevSeen = _crank[i].Seen;
                CrankStep step = _crank[i].Advance(rope.currentLength, heldHere, seen, dt,
                    winch.gearRatio, out float poseAngle, paused);
                bool align = false;
                if (!paused && !heldHere && step == CrankStep.Idle && _crankPhaseValid[i] &&
                    winch.isActiveAndEnabled &&
                    (_hasRemoteControlsBaseline || SessionGateway.SimulatesBoat(_boatId)))
                {
                    align = _crank[i].AlignIdle(_crankPhase[i], winch.gearRatio, dt, out poseAngle, paused);
                }
                if (!paused && (step == CrankStep.Moved || align))
                {
                    Quaternion pose = NormalizeRotation(_crankRest[i] * Quaternion.AngleAxis(poseAngle, Vector3.forward));
                    float poseZ = WinchCrank.Fold(pose.eulerAngles.z);
                    // The game's delta reference first: a pose it does not know about would be read as
                    // player input on the next grab, so without the reference the pose is not written.
                    if (!SetWinchAngle(winch, poseZ)) { StopWinchAudio(); continue; }
                    tr.localRotation = pose;
                    float actualZ = WinchCrank.Fold(tr.localEulerAngles.z);
                    if (actualZ != poseZ) SetWinchAngle(winch, actualZ);
                    seen = _crankPhaseValid[i]
                        ? WinchCrank.Fold(_crankPhase[i] + poseAngle)
                        : actualZ;
                }
                UpdateRemoteWinchAudio(i, winch, rope, heldHere, step, prevSeen, seen, paused ? 0f : dt);
                _crank[i].Seen = seen;
            }
        }

        private void UpdateRemoteWinchAudio(
            int index, GPButtonRopeWinch winch, RopeController rope,
            bool heldHere, CrankStep step, float prevZ, float curZ, float dt)
        {
            if (index >= _winchRemoteAudio.Length) return;
            AudioSource src = _winchRemoteAudio[index];
            float crewVol = PlayerActionAudioCatalog.CrewVolume;
            bool shouldPlay = step == CrankStep.Moved && !heldHere &&
                              rope.currentLength > 0.05f && rope.currentLength < 0.95f &&
                              crewVol > 0.001f;

            if (shouldPlay)
            {
                if (Time.timeScale == 0f || Runtime.CoopBehaviour.Instance?.WorldGameplayPaused == true)
                {
                    if (src != null)
                    {
                        src.volume = 0f;
                        if (src.isPlaying) src.Stop();
                        if (index < _winchRemoteFilter.Length && _winchRemoteFilter[index] != null && _winchRemoteFilter[index].enabled)
                            WorldAudioOcclusion.ApplyFilterAndGetGain(src, ref _winchRemoteFilter[index], 0f);
                    }
                    return;
                }
                float deltaDeg = Mathf.DeltaAngle(prevZ, curZ);
                float speed = Mathf.Abs(deltaDeg) / Mathf.Max(dt, 0.001f);
                if (speed < 1f)
                {
                    shouldPlay = false;
                }
                else
                {
                    AudioClip clip = PlayerActionAudioCatalog.WinchClip;
                    if (clip == null) return;
                    if (src == null)
                    {
                        var go = new GameObject("CoopRemoteWinchAudio");
                        go.transform.SetParent(winch.transform, false);
                        src = go.AddComponent<AudioSource>();
                        src.playOnAwake = false;
                        src.loop = true;
                        src.spatialBlend = 1f;
                        src.rolloffMode = AudioRolloffMode.Linear;
                        src.minDistance = 1.2f;
                        src.maxDistance = 16f;
                        src.dopplerLevel = 0f;
                        src.clip = clip;
                        src.volume = 0f;
                        if (StepSounds.StepTemplate != null)
                            src.outputAudioMixerGroup = StepSounds.StepTemplate.outputAudioMixerGroup;
                        _winchRemoteAudio[index] = src;
                    }
                    float occ = index < _winchOcclusion.Length
                        ? _winchOcclusion[index].Update(
                            (uint)((_boatId << 8) ^ index ^ 0x5100),
                            winch.transform.position,
                            _boundBoat,
                            16.5f,
                            Mathf.Max(dt, Time.unscaledDeltaTime))
                        : 0f;
                    float occGain = index < _winchRemoteFilter.Length
                        ? WorldAudioOcclusion.ApplyFilterAndGetGain(src, ref _winchRemoteFilter[index], occ)
                        : 1f;
                    float targetVol = Mathf.Clamp01(speed / 140f) * 0.45f * crewVol * occGain;
                    src.pitch = deltaDeg >= 0f ? 2.5f : 1.5f;
                    src.volume = Mathf.Lerp(src.volume, targetVol, Mathf.Clamp01(dt * 8f));
                    if (src.volume > 0.01f && !src.isPlaying && src.isActiveAndEnabled)
                        src.Play();
                    return;
                }
            }

            if (src != null)
            {
                if (Time.timeScale == 0f || Runtime.CoopBehaviour.Instance?.WorldGameplayPaused == true)
                {
                    src.volume = 0f;
                    if (src.isPlaying) src.Stop();
                    if (index < _winchRemoteFilter.Length && _winchRemoteFilter[index] != null && _winchRemoteFilter[index].enabled)
                        WorldAudioOcclusion.ApplyFilterAndGetGain(src, ref _winchRemoteFilter[index], 0f);
                    return;
                }
                float fadeDt = dt > 0f ? dt : Time.unscaledDeltaTime;
                if (src.isPlaying && index < _winchOcclusion.Length && index < _winchRemoteFilter.Length)
                {
                    float occ = _winchOcclusion[index].Update(
                        (uint)((_boatId << 8) ^ index ^ 0x5100),
                        winch.transform.position,
                        _boundBoat,
                        16.5f,
                        fadeDt);
                    WorldAudioOcclusion.ApplyFilterAndGetGain(src, ref _winchRemoteFilter[index], occ);
                }
                src.volume = Mathf.Lerp(src.volume, 0f, Mathf.Clamp01(fadeDt * 8f));
                if (src.volume <= 0.01f)
                {
                    if (src.isPlaying) src.Stop();
                    if (index < _winchOcclusion.Length) _winchOcclusion[index].Reset();
                    if (index < _winchRemoteFilter.Length && _winchRemoteFilter[index] != null && _winchRemoteFilter[index].enabled)
                        WorldAudioOcclusion.ApplyFilterAndGetGain(src, ref _winchRemoteFilter[index], 0f);
                }
            }
        }

        /// <summary>Keep the game's delta reference on the pose we are about to set (see the class
        /// note). False once it cannot be kept: cranks are then left alone for the session.</summary>
        private static bool SetWinchAngle(GPButtonRopeWinch winch, float z)
        {
            if (!_winchAngleUsable) return false;
            if (WinchAngleRef != null) { WinchAngleRef(winch) = z; return true; }
            if (WinchAngle == null) { DisableCranks("field not found"); return false; }
            try { WinchAngle.SetValue(winch, z); return true; }
            catch (System.Exception e) { DisableCranks(e.Message); return false; }
        }

        /// <summary>Stop driving cranks for the session, once, with the reason in the log.</summary>
        private static void DisableCranks(string why)
        {
            if (!_winchAngleUsable) return;
            _winchAngleUsable = false;
            if (Plugin.Logger != null)
                Plugin.Logger.LogWarning("[ControlsSync] GPButtonRopeWinch.lastAngle: " + why +
                    " - remote crank turns are left alone, because a pose the game does not know about" +
                    " would be read as player input on the next grab");
        }
    }
}
