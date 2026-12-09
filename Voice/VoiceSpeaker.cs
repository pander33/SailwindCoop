using System;
using System.Threading;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Voice
{
    /// <summary>
    /// Unity 3D <see cref="AudioSource"/> playback carrier for one remote speaker or local loopback test.
    /// Uses a constant 1.0f AudioClip so Unity computes 3D panning + distance curve BEFORE calling
    /// <see cref="OnAudioFilterRead"/>, where decoded mono voice multiplies the buffer lock-free.
    /// </summary>
    internal sealed class VoiceSpeaker : IDisposable
    {
        public const float NormalMaxDistance = 55f;
        public const float ShoutMaxDistance = 120f;
        public const float NormalNetworkCutoff = 70f;
        public const float ShoutNetworkCutoff = 135f;

        private static AudioClip _carrierClip;
        private static AnimationCurve _normalCurve;
        private static AnimationCurve _shoutCurve;

        private const int CarrierClipSamples = 2048;
        private static readonly float[] CarrierOnes = CreateCarrierOnes();

        private readonly GameObject _go;
        private readonly AudioSource _source;
        private readonly VoiceSpeakerFilter _filter;
        private bool _wasWantActive;
        private int _virtualFrames;

        public uint NetId { get; }
        public bool IsLoopback { get; }
        public VoicePeerAudio Peer { get; }
        public bool IsShoutActive { get; private set; }
        public bool IsVirtualized => _virtualFrames >= 2;
        public bool IsPlaying => _source != null && _source.isPlaying && !_source.isVirtual;

        private static float[] CreateCarrierOnes()
        {
            var ones = new float[CarrierClipSamples];
            for (int i = 0; i < CarrierClipSamples; i++) ones[i] = 1.0f;
            return ones;
        }

        public VoiceSpeaker(uint netId, VoicePeerAudio peer, bool isLoopback)
        {
            NetId = netId;
            Peer = peer;
            IsLoopback = isLoopback;

            EnsureSharedAssets();

            _go = new GameObject(isLoopback ? "SailwindVoice_Loopback" : ("SailwindVoice_" + netId));
            UnityEngine.Object.DontDestroyOnLoad(_go);

            _source = _go.AddComponent<AudioSource>();
            _source.clip = _carrierClip;
            _source.loop = true;
            _source.playOnAwake = false;
            _source.priority = 0;
            _source.dopplerLevel = 0f;
            _source.spread = 0f;
            _source.ignoreListenerPause = true;
            _source.volume = 1f;
            _source.minDistance = 0f;

            if (isLoopback)
            {
                _source.spatialBlend = 0f;
                _source.rolloffMode = AudioRolloffMode.Linear;
                _source.maxDistance = NormalMaxDistance;
            }
            else
            {
                _source.spatialBlend = 1f;
                _source.rolloffMode = AudioRolloffMode.Custom;
                _source.maxDistance = NormalMaxDistance;
                _source.SetCustomCurve(AudioSourceCurveType.CustomRolloff, _normalCurve);
            }

            _filter = _go.AddComponent<VoiceSpeakerFilter>();
            _filter.Bind(peer, AudioSettings.outputSampleRate);
        }

        public void UpdatePosition(Vector3 worldPos)
        {
            if (_go != null && !IsLoopback)
                _go.transform.position = worldPos;
        }

        public void ApplyState(
            Vector3 worldPos,
            bool hasPosition,
            bool audible,
            bool forceShoutCurve,
            float volume,
            bool listenerUnderwater,
            float occlusion = 0f)
        {
            if (_go == null || _source == null || _filter == null || Peer == null) return;

            if (hasPosition && !IsLoopback)
                _go.transform.position = worldPos;

            bool hasQueuedAudio = Peer.PlaybackRing.AvailableToRead > 0;
            bool shout = (Peer.LatestFlags & (byte)VoiceFlags.Shout) != 0 || forceShoutCurve || (IsShoutActive && !Peer.BurstActive && hasQueuedAudio);
            if (!IsLoopback && shout != IsShoutActive)
            {
                IsShoutActive = shout;
                _source.maxDistance = shout ? ShoutMaxDistance : NormalMaxDistance;
                _source.SetCustomCurve(AudioSourceCurveType.CustomRolloff, shout ? _shoutCurve : _normalCurve);
            }

            float clampedVol = (float.IsNaN(volume) || float.IsInfinity(volume)) ? 1f : (volume < 0f ? 0f : (volume > 4f ? 4f : volume));
            float voiceOcc = IsLoopback ? 0f : Sync.AudioOcclusionMath.AdjustForVoice(occlusion, shout);
            bool wantActive = audible && clampedVol > 0.001f && (IsLoopback || hasPosition);

            int sampleRate = AudioSettings.outputSampleRate;
            if (wantActive)
            {
                if (!_source.isPlaying)
                {
                    if (_source.clip != _carrierClip)
                        _source.clip = _carrierClip;
                    _filter.RequestReset();
                    _source.Play();
                    _virtualFrames = 0;
                }
                else
                {
                    _virtualFrames = _source.isVirtual ? (_virtualFrames + 1) : 0;
                }

                if (IsVirtualized)
                {
                    Peer.PlaybackEnabled = 0;
                    Peer.PlaybackRing.RequestClear();
                    _filter.SetState(clampedVol, muted: true, shout: shout, listenerUnderwater: listenerUnderwater, occlusion: 0f, outputRate: sampleRate);
                    _filter.RequestReset();
                }
                else
                {
                    Peer.PlaybackEnabled = 1;
                    _filter.SetState(clampedVol, muted: false, shout: shout, listenerUnderwater: listenerUnderwater, occlusion: voiceOcc, outputRate: sampleRate);
                }
            }
            else
            {
                _virtualFrames = 0;
                Peer.PlaybackEnabled = 0;
                _filter.SetState(clampedVol, muted: true, shout: shout, listenerUnderwater: listenerUnderwater, occlusion: 0f, outputRate: sampleRate);
                if (_wasWantActive || _source.isPlaying)
                {
                    _source.Stop();
                    Peer.PlaybackRing.RequestClear();
                    _filter.RequestReset();
                }
            }
            _wasWantActive = wantActive;
        }

        public void HandleAudioConfigReset(int outputSampleRate)
        {
            _virtualFrames = 0;
            if (_source != null)
            {
                if (_source.isPlaying) _source.Stop();
                _source.clip = _carrierClip;
            }
            if (Peer != null)
                Peer.PlaybackRing.RequestClear();
            if (_filter != null)
                _filter.HandleAudioReset(outputSampleRate);
            if (_source != null && _wasWantActive)
                _source.Play();
        }

        public void Dispose()
        {
            _wasWantActive = false;
            _virtualFrames = 0;
            if (_filter != null)
                _filter.SetState(0f, muted: true, shout: false, listenerUnderwater: false, occlusion: 0f, outputRate: 0);
            if (_source != null && _source.isPlaying)
                _source.Stop();
            if (Peer != null)
            {
                Peer.PlaybackEnabled = 0;
                Peer.PlaybackRing.RequestClear();
            }
            if (_go != null)
                UnityEngine.Object.Destroy(_go);
        }

        public static AudioClip RebuildCarrierClip(int sampleRate)
        {
            AudioClip oldClip = _carrierClip;
            int freq = sampleRate > 0 ? sampleRate : VoiceNative.SampleRate;
            _carrierClip = AudioClip.Create("SailwindVoiceCarrier", CarrierClipSamples, 1, freq, false);
            _carrierClip.hideFlags = HideFlags.HideAndDontSave;
            _carrierClip.SetData(CarrierOnes, 0);
            return oldClip;
        }

        private static void EnsureSharedAssets()
        {
            if (_carrierClip == null)
                RebuildCarrierClip(AudioSettings.outputSampleRate);

            if (_normalCurve == null)
            {
                _normalCurve = BuildPiecewiseLinearCurve(new[]
                {
                    new Vector2(0.00f, 1.00f),
                    new Vector2(5.5f / NormalMaxDistance, 1.00f),
                    new Vector2(14.0f / NormalMaxDistance, 0.78f),
                    new Vector2(26.0f / NormalMaxDistance, 0.44f),
                    new Vector2(40.0f / NormalMaxDistance, 0.15f),
                    new Vector2(1.00f, 0.00f),
                });
            }

            if (_shoutCurve == null)
            {
                _shoutCurve = BuildPiecewiseLinearCurve(new[]
                {
                    new Vector2(0.00f, 1.00f),
                    new Vector2(10.0f / ShoutMaxDistance, 1.00f),
                    new Vector2(30.0f / ShoutMaxDistance, 0.78f),
                    new Vector2(65.0f / ShoutMaxDistance, 0.42f),
                    new Vector2(95.0f / ShoutMaxDistance, 0.16f),
                    new Vector2(1.00f, 0.00f),
                });
            }
        }

        private static AnimationCurve BuildPiecewiseLinearCurve(Vector2[] pts)
        {
            var keys = new Keyframe[pts.Length];
            for (int i = 0; i < pts.Length; i++)
            {
                float inSlope = 0f;
                float outSlope = 0f;
                if (i > 0)
                {
                    float dt = pts[i].x - pts[i - 1].x;
                    if (dt > 1e-5f) inSlope = (pts[i].y - pts[i - 1].y) / dt;
                }
                if (i + 1 < pts.Length)
                {
                    float dt = pts[i + 1].x - pts[i].x;
                    if (dt > 1e-5f) outSlope = (pts[i + 1].y - pts[i].y) / dt;
                }
                keys[i] = new Keyframe(pts[i].x, pts[i].y, inSlope, outSlope);
            }
            return new AnimationCurve(keys);
        }

        private sealed class VoiceSpeakerFilter : MonoBehaviour
        {
            private const int ScratchSize = 4096;

            private VoicePeerAudio _peer;
            private readonly float[] _scratch = new float[ScratchSize];
            private readonly OnePoleHighPass _shoutHpf = new OnePoleHighPass(220f, VoiceNative.SampleRate);
            private readonly OnePoleLowPass _underwaterLpf = new OnePoleLowPass(550f, VoiceNative.SampleRate);

            private float _fracPos;
            private float _envGain;
            private float _lastSample;
            private float _smoothedVol;
            private float _lpfMix;
            private float _hpfMix;
            private bool _playoutPrimed;
            private int _configuredRate = VoiceNative.SampleRate;
            private bool _wasLoudActive;
            private bool _wasLpfActive;
            private float _lastLpfCutoffHz = -1f;

            private volatile float _volume = 1f;
            private volatile bool _muted;
            private volatile bool _shout;
            private volatile bool _listenerUnderwater;
            private volatile float _occlusion;
            private volatile int _outputRate = VoiceNative.SampleRate;
            private int _resetDspRequested;

            public void Bind(VoicePeerAudio peer, int sampleRate)
            {
                _peer = peer;
                int rate = sampleRate > 0 ? sampleRate : VoiceNative.SampleRate;
                _outputRate = rate;
                _configuredRate = rate;
                _shoutHpf.Configure(220f, rate);
                _underwaterLpf.Configure(550f, rate);
                _lastLpfCutoffHz = 550f;
            }

            public void SetState(float volume, bool muted, bool shout, bool listenerUnderwater, float occlusion, int outputRate)
            {
                _volume = volume;
                _muted = muted;
                _shout = shout;
                _listenerUnderwater = listenerUnderwater;
                _occlusion = Sync.AudioOcclusionMath.Clamp01(occlusion);
                if (outputRate > 0) _outputRate = outputRate;
            }

            public void RequestReset() => Volatile.Write(ref _resetDspRequested, 1);

            public void HandleAudioReset(int sampleRate)
            {
                if (sampleRate > 0) _outputRate = sampleRate;
                Volatile.Write(ref _resetDspRequested, 1);
            }

            private void OnAudioFilterRead(float[] data, int channels)
            {
                if (data == null || channels <= 0) return;
                int totalFrames = data.Length / channels;
                if (totalFrames <= 0) return;

                int rate = _outputRate > 0 ? _outputRate : VoiceNative.SampleRate;
                if (Interlocked.Exchange(ref _resetDspRequested, 0) != 0 || rate != _configuredRate)
                {
                    _configuredRate = rate;
                    _fracPos = 0f;
                    _envGain = 0f;
                    _lastSample = 0f;
                    _smoothedVol = 0f;
                    _lpfMix = 0f;
                    _hpfMix = 0f;
                    _playoutPrimed = false;
                    _shoutHpf.Configure(220f, rate);
                    _shoutHpf.Reset();
                    _underwaterLpf.Configure(550f, rate);
                    _underwaterLpf.Reset();
                    _wasLpfActive = false;
                    _wasLoudActive = false;
                    _lastLpfCutoffHz = 550f;
                }
                if (_peer != null && _peer.PlaybackRing.ConsumeClearIfRequested())
                {
                    _fracPos = 0f;
                    if (_peer.PlaybackRing.AvailableToRead == 0)
                        _playoutPrimed = false;
                }

                if (_muted || _peer == null || _volume <= 0.001f)
                {
                    Array.Clear(data, 0, data.Length);
                    _envGain = 0f;
                    _lastSample = 0f;
                    _smoothedVol = 0f;
                    _lpfMix = 0f;
                    _hpfMix = 0f;
                    _playoutPrimed = false;
                    _shoutHpf.Reset();
                    _underwaterLpf.Reset();
                    _wasLpfActive = false;
                    _wasLoudActive = false;
                    return;
                }

                bool shout = _shout;
                if (shout != _wasLoudActive)
                {
                    _wasLoudActive = shout;
                    if (shout && _hpfMix <= 0.001f)
                        _shoutHpf.Reset();
                }

                bool speakerUnderwater = (_peer.LatestFlags & (byte)VoiceFlags.SpeakerUnderwater) != 0;
                bool underwater = _listenerUnderwater || speakerUnderwater;
                float occ = _occlusion;
                bool needLpf = underwater || occ >= Sync.AudioOcclusionMath.BypassThreshold;
                if (needLpf)
                {
                    float cutoffHz = Sync.AudioOcclusionMath.ComputeCutoffHz(occ);
                    if (underwater && 550f < cutoffHz)
                        cutoffHz = 550f;
                    if (!_wasLpfActive)
                    {
                        _underwaterLpf.Configure(cutoffHz, rate);
                        if (_lpfMix <= 0.001f)
                            _underwaterLpf.Prime(_envGain > 0.0001f ? _lastSample : 0f);
                        _lastLpfCutoffHz = cutoffHz;
                        _wasLpfActive = true;
                    }
                    else if (Math.Abs(cutoffHz - _lastLpfCutoffHz) > 8f)
                    {
                        _underwaterLpf.Configure(cutoffHz, rate);
                        _lastLpfCutoffHz = cutoffHz;
                    }
                }

                int frameQuantum = Math.Max(160, (rate + 49) / 50);
                int maxLagSamples = Math.Max(totalFrames * 3 + frameQuantum, (int)(rate * 0.18f));
                if (_peer.PlaybackRing.TrimTo(maxLagSamples) > 0)
                    _fracPos = 0f;

                bool burstActive = _peer.BurstActive;
                int totalAvail = _peer.PlaybackRing.AvailableToRead;
                int primeSamples = Math.Max((int)(rate * 0.032f), totalFrames + (frameQuantum / 2));
                bool wasPrimed = _playoutPrimed;
                if (!_playoutPrimed)
                    _playoutPrimed = totalAvail >= primeSamples || (!burstActive && totalAvail > 0);

                if (!_playoutPrimed && _envGain <= 0.0001f)
                {
                    _envGain = 0f;
                    _lastSample = 0f;
                    _smoothedVol = 0f;
                    _lpfMix = 0f;
                    _hpfMix = 0f;
                    _shoutHpf.Reset();
                    _underwaterLpf.Reset();
                    _wasLpfActive = false;
                    _wasLoudActive = false;
                    Array.Clear(data, 0, data.Length);
                    return;
                }

                float targetVol = _volume * (underwater ? 0.70f : 1.0f) * Sync.AudioOcclusionMath.ComputeVolumeGain(occ);
                if (shout && !underwater) targetVol *= 1.15f;
                if (!wasPrimed && _playoutPrimed && _envGain <= 0.0001f)
                {
                    _smoothedVol = targetVol;
                    _lpfMix = needLpf ? 1f : 0f;
                    _hpfMix = shout ? 1f : 0f;
                }

                float envStep = 1.0f / (rate * 0.003f);
                if (envStep > 1f) envStep = 1f;
                float volStep = 1.0f / (rate * 0.004f);
                if (volStep > 1f) volStep = 1f;

                int frameOffset = 0;
                while (frameOffset < totalFrames)
                {
                    int chunk = totalFrames - frameOffset;
                    if (chunk > ScratchSize) chunk = ScratchSize;

                    int avail = _peer.PlaybackRing.AvailableToRead;
                    float targetSamples = primeSamples + frameQuantum * 0.75f;
                    float deadband = rate * 0.015f;
                    float error = avail - targetSamples;
                    float driftStep = 1.0f;
                    if (avail > 0 && Math.Abs(error) > deadband)
                    {
                        float adjust = error / (float)rate;
                        if (adjust > 0.005f) adjust = 0.005f;
                        else if (adjust < -0.005f) adjust = -0.005f;
                        driftStep = 1.0f + adjust;
                    }

                    int read = _playoutPrimed
                        ? _peer.PlaybackRing.ReadResampled(_scratch, 0, chunk, driftStep, ref _fracPos, drainTail: !burstActive)
                        : 0;
                    for (int f = 0; f < chunk; f++)
                    {
                        float s;
                        if (f < read)
                        {
                            s = _scratch[f];
                            _lastSample = s;
                            _envGain += envStep;
                            if (_envGain > 1f) _envGain = 1f;
                        }
                        else
                        {
                            _playoutPrimed = false;
                            _envGain -= envStep;
                            if (_envGain <= 0f)
                            {
                                _envGain = 0f;
                                _lastSample = 0f;
                                _lpfMix = 0f;
                                _hpfMix = 0f;
                                _wasLpfActive = false;
                                _wasLoudActive = false;
                                _underwaterLpf.Reset();
                                _shoutHpf.Reset();
                                s = 0f;
                            }
                            else
                            {
                                s = _lastSample;
                            }
                        }

                        int baseIdx = (frameOffset + f) * channels;
                        if (s == 0f && _envGain == 0f)
                        {
                            for (int c = 0; c < channels; c++)
                                data[baseIdx + c] = 0f;
                            continue;
                        }

                        float targetHpfMix = shout ? 1f : 0f;
                        _hpfMix += (targetHpfMix - _hpfMix) * envStep;
                        if (_hpfMix > 1f) _hpfMix = 1f;
                        else if (_hpfMix < 0f) _hpfMix = 0f;
                        if (shout || _hpfMix > 0.0005f)
                        {
                            float hpfSample = _shoutHpf.ProcessSample(s);
                            s += (hpfSample - s) * _hpfMix;
                        }
                        else
                        {
                            _hpfMix = 0f;
                        }

                        float targetLpfMix = needLpf ? 1f : 0f;
                        _lpfMix += (targetLpfMix - _lpfMix) * envStep;
                        if (_lpfMix > 1f) _lpfMix = 1f;
                        else if (_lpfMix < 0f) _lpfMix = 0f;
                        if (needLpf || _lpfMix > 0.0005f)
                        {
                            float lpfSample = _underwaterLpf.ProcessSample(s);
                            s += (lpfSample - s) * _lpfMix;
                        }
                        else
                        {
                            _lpfMix = 0f;
                            _wasLpfActive = false;
                        }

                        _smoothedVol += (targetVol - _smoothedVol) * volStep;
                        float mult = s * _envGain * _smoothedVol;
                        if (!(mult >= -16f && mult <= 16f))
                            mult = float.IsNaN(mult) ? 0f : (mult > 16f ? 16f : -16f);

                        float abs = mult < 0f ? -mult : mult;
                        if (abs > 0.85f)
                        {
                            float sign = mult < 0f ? -1f : 1f;
                            float excess = abs - 0.85f;
                            float clipped = 0.85f + excess / (1f + excess * 7.7f);
                            mult = sign * (clipped > 0.98f ? 0.98f : clipped);
                        }

                        for (int c = 0; c < channels; c++)
                        {
                            float v = data[baseIdx + c] * mult;
                            if (float.IsNaN(v) || float.IsInfinity(v)) v = 0f;
                            data[baseIdx + c] = v;
                        }
                    }

                    frameOffset += chunk;
                }
            }
        }
    }
}
