using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Crest;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.Voice;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Coordinates Unity Microphone capture, background RNNoise+Opus codec worker,
    /// distance-filtered host relay, 3D spatial speakers, underwater LPF, and peer mute/volume store.
    /// </summary>
    internal sealed class VoiceSync : IDisposable
    {
        private readonly CoopNet _net;
        private readonly PlayerSync _players;
        private readonly VoicePrefsStore _prefs;
        private readonly VoiceWorker _worker;
        private readonly Dictionary<uint, VoiceSpeaker> _speakers = new Dictionary<uint, VoiceSpeaker>();
        private struct PeerAudioSeqState
        {
            public ushort Seq;
            public float LastAt;
        }

        private readonly Dictionary<uint, float> _speakingHoldUntil = new Dictionary<uint, float>();
        private readonly Dictionary<uint, float> _peerShoutUntil = new Dictionary<uint, float>();
        private readonly Dictionary<uint, PeerAudioSeqState> _peerLatestAudioSeq = new Dictionary<uint, PeerAudioSeqState>();
        private readonly Dictionary<uint, VoicePrefsStore.Entry> _peerPrefsCache = new Dictionary<uint, VoicePrefsStore.Entry>();
        private readonly List<uint> _pruneScratch = new List<uint>();
        private readonly VoiceDataMsg _outMsg = new VoiceDataMsg { Buffer = new byte[VoiceDataMsg.MaxPayloadBytes] };
        private readonly SampleHeightHelper _mouthWaterProbe = new SampleHeightHelper();
        private readonly SampleHeightHelper _earWaterProbe = new SampleHeightHelper();
        private readonly Func<uint, bool> _relayFilterPredicate;

        private uint _relaySpeakerNetId;
        private bool _relayShout;
        private bool _relayIsEndMarker;

        private VoiceSpeaker _loopbackSpeaker;
        private string[] _cachedDevices = Array.Empty<string>();
        private float _nextDeviceRefreshAt = -10f;

        private AudioClip _micClip;
        private string _activeMicDevice;
        private string _requestedMicDevice;
        private int _activeMicRate = VoiceNative.SampleRate;
        private int _micChannels = 1;
        private int _clipSamples;
        private int _micReadPos;
        private bool _micStarted;
        private bool _wasAppFocused = true;
        private float _nextMicRetryAt;
        private int _micFailCount;
        private string _micError = "";

        // Preallocated read chunk buffers matching exact frame counts so AudioClip.GetData never wraps past writePos
        // and never allocates garbage on the main thread.
        private float[] _chunk512;
        private float[] _chunk128;
        private float[] _chunk32;
        private float[] _chunk8;
        private float[] _chunk1;
        private int _chunkChannels;

        private bool _speakerUnderwater;
        private bool _listenerUnderwater;
        private Transform _cachedDryBoat;
        private BoatDamage _cachedDryBoatDamage;
        private volatile bool _audioConfigChangedPending;
        private bool _disposed;

        public bool MicTestActive { get; private set; }
        public bool CodecReady => _worker.Ready;
        public bool NativeRnnoiseReady => VoiceNative.RnnoiseReady && !VoiceNative.ForceFallbackGate;
        public bool MicCapturing => _micStarted && _micClip != null;
        public string ActiveMicLabel => string.IsNullOrEmpty(_activeMicDevice) ? "Default" : _activeMicDevice;
        public string StatusError => !CodecReady ? _worker.EncoderError : _micError;
        public float LocalInputLevel => _worker.LastInputLevel;
        public float LocalVadProb => _worker.LastVadProb;
        public bool LocalTransmitting => _worker.IsTransmitting;
        public int ActiveSpeakersCount { get; private set; }
        public long TxFrames => Interlocked.Read(ref _worker.TxFrames);
        public long RxFrames => Interlocked.Read(ref _worker.RxFrames);
        public long FecRecovered => Interlocked.Read(ref _worker.FecRecovered);
        public long PlcFrames => Interlocked.Read(ref _worker.PlcFrames);
        public long RelayDroppedDistance { get; private set; }
        public long InboundDroppedDistance { get; private set; }

        public VoiceSync(CoopNet net, PlayerSync players)
        {
            _net = net;
            _players = players;
            _relayFilterPredicate = RelayDistanceFilter;

            string configDir = Path.Combine(BepInEx.Paths.ConfigPath, "SailwindCoop");
            _prefs = new VoicePrefsStore();
            _prefs.Load(Path.Combine(configDir, "voice_peers.txt"), msg => Plugin.Logger?.LogWarning(msg));

            string pluginDir = Plugin.Instance != null && Plugin.Instance.Info != null && !string.IsNullOrEmpty(Plugin.Instance.Info.Location)
                ? Path.GetDirectoryName(Plugin.Instance.Info.Location)
                : "";
            string nativeDir = string.IsNullOrEmpty(pluginDir) ? null : Path.Combine(pluginDir, "native");

            _worker = new VoiceWorker(nativeDir);
            _worker.SetOutputSampleRate(AudioSettings.outputSampleRate);
            _worker.Start();

            if (!_worker.Ready)
            {
                Plugin.Logger?.LogError("[Voice] Opus codec unavailable: " + _worker.EncoderError);
                PatchHealth.Set("VoiceChat", PatchHealthState.Failed, _worker.EncoderError);
            }
            else if (!NativeRnnoiseReady)
            {
                Plugin.Logger?.LogWarning("[Voice] RNNoise unavailable, using fallback gate: " + VoiceNative.RnnoiseError);
                PatchHealth.Set("VoiceChat", PatchHealthState.Ok, "Opus 1.5.2 + fallback gate (" + VoiceNative.RnnoiseError + ")");
            }
            else
            {
                PatchHealth.Set("VoiceChat", PatchHealthState.Ok, "Opus 1.5.2 + RNNoise");
            }

            if (_net != null)
                _net.OnRosterChanged += OnRosterChanged;
            AudioSettings.OnAudioConfigurationChanged += OnAudioConfigurationChanged;
        }

        internal void OnRosterChanged() => _peerPrefsCache.Clear();

        private void OnAudioConfigurationChanged(bool deviceWasChanged)
        {
            _audioConfigChangedPending = true;
        }

        public void SetMicTest(bool active)
        {
            if (_disposed || (active && !CodecReady)) return;
            if (MicTestActive == active) return;
            MicTestActive = active;
            if (active)
            {
                _micFailCount = 0;
                _nextMicRetryAt = 0f;
            }
            else
            {
                _worker.LoopbackEnabled = false;
                _worker.ResetTxCapture();
                if (_loopbackSpeaker != null)
                {
                    _loopbackSpeaker.Dispose();
                    _loopbackSpeaker = null;
                }
                _worker.RemovePeer(VoiceWorker.LoopbackNetId);
            }
        }

        public string[] GetInputDevices(bool forceRefresh = false)
        {
            float now = Time.unscaledTime;
            if (forceRefresh || now >= _nextDeviceRefreshAt)
            {
                _nextDeviceRefreshAt = now + 2.0f;
                try
                {
                    string[] raw = Microphone.devices;
                    _cachedDevices = raw ?? Array.Empty<string>();
                }
                catch
                {
                    _cachedDevices = Array.Empty<string>();
                }
            }
            return _cachedDevices;
        }

        public string ResolveVoiceKey(uint netId)
        {
            if (netId == 0) return VoiceKeyUtil.Derive("", 0);
            SessionMemberInfo[] roster = _net != null ? _net.RosterRaw : null;
            if (roster != null)
            {
                for (int i = 0; i < roster.Length; i++)
                {
                    if (roster[i].NetId == netId && !string.IsNullOrEmpty(roster[i].VoiceKey))
                        return roster[i].VoiceKey;
                }
            }

            CrewRosterStateMsg crewRoster = CoopBehaviour.Instance != null && CoopBehaviour.Instance.Dedicated != null
                ? CoopBehaviour.Instance.Dedicated.LatestCrewRoster
                : null;
            if (crewRoster != null)
            {
                CrewMemberDto[] members = crewRoster.Members;
                if (members != null)
                {
                    for (int i = 0; i < members.Length; i++)
                    {
                        CrewMemberDto m = members[i];
                        if (m != null && m.OnlineNetId == netId && m.PlayerId != Guid.Empty)
                            return VoiceKeyUtil.Derive(m.PlayerId.ToString("D"), netId);
                    }
                }
                OnlinePlayerEntryDto[] online = crewRoster.OnlinePlayers;
                if (online != null)
                {
                    for (int i = 0; i < online.Length; i++)
                    {
                        OnlinePlayerEntryDto o = online[i];
                        if (o != null && o.NetId == netId && o.PlayerId != Guid.Empty)
                            return VoiceKeyUtil.Derive(o.PlayerId.ToString("D"), netId);
                    }
                }
            }

            return VoiceKeyUtil.Derive("", netId);
        }

        private VoicePrefsStore.Entry GetPeerPrefsCached(uint netId)
        {
            if (netId == 0) return new VoicePrefsStore.Entry { Muted = false, Volume = 1f };
            if (_peerPrefsCache.TryGetValue(netId, out VoicePrefsStore.Entry cached))
                return cached;
            string key = ResolveVoiceKey(netId);
            VoicePrefsStore.Entry resolved = _prefs.Get(key);
            if (!VoicePrefsStore.IsTransientKey(key))
                _peerPrefsCache[netId] = resolved;
            return resolved;
        }

        public bool IsPeerMuted(uint netId) => GetPeerPrefsCached(netId).Muted;
        public float GetPeerVolume(uint netId) => GetPeerPrefsCached(netId).Volume;

        public void SetPeerMuted(uint netId, bool muted)
        {
            string key = ResolveVoiceKey(netId);
            VoicePrefsStore.Entry cur = _prefs.Get(key);
            _prefs.Set(key, muted, cur.Volume, msg => Plugin.Logger?.LogWarning(msg));
            _peerPrefsCache.Remove(netId);
            if (muted)
            {
                _speakingHoldUntil.Remove(netId);
                _peerShoutUntil.Remove(netId);
                _peerLatestAudioSeq.Remove(netId);
                if (_speakers.TryGetValue(netId, out VoiceSpeaker spk))
                {
                    spk.Peer.PlaybackEnabled = 0;
                    spk.Peer.PlaybackRing.RequestClear();
                }
            }
        }

        public void SetPeerVolume(uint netId, float volume)
        {
            string key = ResolveVoiceKey(netId);
            VoicePrefsStore.Entry cur = _prefs.Get(key);
            _prefs.Set(key, cur.Muted, volume, msg => Plugin.Logger?.LogWarning(msg));
            _peerPrefsCache.Remove(netId);
            if (volume <= 0.005f)
            {
                _speakingHoldUntil.Remove(netId);
                _peerShoutUntil.Remove(netId);
                _peerLatestAudioSeq.Remove(netId);
                if (_speakers.TryGetValue(netId, out VoiceSpeaker spk))
                {
                    spk.Peer.PlaybackEnabled = 0;
                    spk.Peer.PlaybackRing.RequestClear();
                }
            }
        }

        public bool IsPeerSpeaking(uint netId)
        {
            if (_speakingHoldUntil.TryGetValue(netId, out float until) && Time.unscaledTime < until)
                return true;
            return false;
        }

        public bool IsPeerAudibleEnabled(uint netId)
        {
            if (_disposed || netId == 0 || !CodecReady || !IsSessionWorldReady()) return false;
            CoopConfig cfg = Plugin.Cfg;
            if (cfg == null) return false;
            VoicePrefsStore.Entry prefs = GetPeerPrefsCached(netId);
            return !prefs.Muted && cfg.CrewVoiceVolume.Value * prefs.Volume > 0.005f;
        }

        internal float GetPeerOcclusionRange(uint netId)
        {
            if (!WorldAudioOcclusion.Enabled || !IsPeerAudibleEnabled(netId))
                return 0f;

            float now = Time.unscaledTime;
            if (_speakers.TryGetValue(netId, out VoiceSpeaker spk) && spk != null && spk.Peer != null)
            {
                bool workerShout = (spk.Peer.LatestFlags & (byte)VoiceFlags.Shout) != 0;
                bool activelyNormal = spk.Peer.BurstActive && !workerShout;
                bool shoutHold = !activelyNormal && _peerShoutUntil.TryGetValue(netId, out float su) && now < su;
                if (!activelyNormal && (spk.IsShoutActive || workerShout || shoutHold))
                    return VoiceSpeaker.ShoutMaxDistance;
            }
            else if (_peerShoutUntil.TryGetValue(netId, out float su2) && now < su2)
            {
                return VoiceSpeaker.ShoutMaxDistance;
            }

            return VoiceSpeaker.NormalMaxDistance;
        }

        public bool TryGetPeerVoiceVisual(uint netId, out float normalizedLevel, out bool shout, out bool underwater)
        {
            normalizedLevel = 0f;
            shout = false;
            underwater = false;
            if (!IsPeerAudibleEnabled(netId))
                return false;

            if (!_speakers.TryGetValue(netId, out VoiceSpeaker spk) || spk == null || spk.IsVirtualized || !spk.IsPlaying)
                return false;

            float now = Time.unscaledTime;
            byte flags = (byte)spk.Peer.LatestFlags;
            bool workerShout = (flags & (byte)VoiceFlags.Shout) != 0;
            bool activelyNormal = spk.Peer.BurstActive && !workerShout;
            bool shoutHold = !activelyNormal && _peerShoutUntil.TryGetValue(netId, out float su) && now < su;
            shout = !activelyNormal && (spk.IsShoutActive || workerShout || shoutHold);
            underwater = (flags & (byte)VoiceFlags.SpeakerUnderwater) != 0;
            normalizedLevel = VoiceAvatarVisuals.NormalizeSpeakingLevel(spk.Peer.SpeakingLevel);

            bool holdActive = _speakingHoldUntil.TryGetValue(netId, out float hu) && now < hu;
            return normalizedLevel > 0.005f || holdActive;
        }

        public void OnPeerRemoved(uint netId)
        {
            if (_disposed) return;
            if (_speakers.TryGetValue(netId, out VoiceSpeaker spk))
            {
                spk.Dispose();
                _speakers.Remove(netId);
            }
            _speakingHoldUntil.Remove(netId);
            _peerShoutUntil.Remove(netId);
            _peerLatestAudioSeq.Remove(netId);
            _peerPrefsCache.Remove(netId);
            _prefs.RemoveTransient(netId);
            _worker.RemovePeer(netId);
        }

        public void StopSession()
        {
            if (_disposed) return;
            _worker.TransmitNetwork = false;
            _worker.PushToTalkHeld = false;
            _worker.ShoutActive = false;

            foreach (var kv in _speakers)
                kv.Value.Dispose();
            _speakers.Clear();
            _speakingHoldUntil.Clear();
            _peerShoutUntil.Clear();
            _peerLatestAudioSeq.Clear();
            _peerPrefsCache.Clear();
            _prefs.ClearTransient();
            _speakerUnderwater = false;
            _listenerUnderwater = false;
            _cachedDryBoat = null;
            _cachedDryBoatDamage = null;
            ActiveSpeakersCount = 0;

            _worker.ClearRemotePeers(keepLoopback: MicTestActive);

            if (!MicTestActive)
            {
                StopMicrophone();
                _worker.ResetTxCapture();
            }
        }

        private bool IsSessionWorldReady()
        {
            if (_net == null || !SessionGateway.IsConnected(_net)) return false;
            if (!SessionGateway.IsDedicatedPlaying && _net.Role == Role.None) return false;
            bool playing = false;
            bool loading = true;
            try { playing = GameState.playing; loading = GameState.currentlyLoading; }
            catch { return false; }
            if (!playing || loading) return false;
            if (SessionGateway.IsDedicatedPlaying) return true;
            if (_net.Role == Role.Client)
            {
                CoopBehaviour cb = CoopBehaviour.Instance;
                if (cb != null) return cb.ClientJoined;
                return _net.IsMemberReady(SessionGateway.LocalNetId(_net));
            }
            return true;
        }

        /// <summary>Runs TX loopback & microphone preview while UI is open outside an active session.</summary>
        public void TickIdlePreview(bool allowPttInput = false)
        {
            if (_disposed) return;
            HandlePendingAudioReset();

            if (!MicTestActive || !CodecReady)
            {
                if (_micStarted)
                {
                    StopMicrophone();
                    _worker.ResetTxCapture();
                }
                DiscardOutbound();
                return;
            }

            CoopConfig cfg = Plugin.Cfg;
            ApplyWorkerConfig(cfg, inSession: false, allowPttInput: allowPttInput, speakerUnderwater: false);
            EnsureAndDrainMicrophone(cfg.VoiceInputDevice.Value);
            DiscardOutbound();
            UpdateLoopbackSpeaker(cfg.CrewVoiceVolume.Value, listenerUnderwater: false);
        }

        public void Tick(bool allowPttInput)
        {
            if (_disposed) return;
            HandlePendingAudioReset();

            CoopConfig cfg = Plugin.Cfg;
            bool inSession = IsSessionWorldReady();
            bool micEnabled = cfg.VoiceEnabled.Value;
            bool rxEnabled = CodecReady && cfg.CrewVoiceVolume.Value > 0.005f;
            bool speakerUnderwater = false;
            bool listenerUnderwater = false;
            if (inSession)
                UpdateUnderwaterStates(out speakerUnderwater, out listenerUnderwater);
            else
                _speakerUnderwater = _listenerUnderwater = false;

            ApplyWorkerConfig(cfg, inSession, allowPttInput, speakerUnderwater);

            bool wantCapture = CodecReady && (MicTestActive || (micEnabled && inSession));
            if (wantCapture)
            {
                EnsureAndDrainMicrophone(cfg.VoiceInputDevice.Value);
            }
            else if (_micStarted)
            {
                StopMicrophone();
                _worker.ResetTxCapture();
            }

            if (inSession)
                DrainOutboundToNetwork();
            else
                DiscardOutbound();

            UpdateLoopbackSpeaker(cfg.CrewVoiceVolume.Value, listenerUnderwater);
            UpdateRemoteSpeakers(rxEnabled, inSession, cfg.CrewVoiceVolume.Value, listenerUnderwater);
        }

        /// <summary>Updates remote speaker positions after LateUpdate camera/floating-origin/player settlement.</summary>
        public void LatePlaceSpeakers()
        {
            if (_disposed || _speakers.Count == 0 || _players == null) return;
            if (!IsSessionWorldReady()) return;

            foreach (var kv in _speakers)
            {
                if (_players.TryGetRemoteVoiceOrigin(kv.Key, out Vector3 worldPos))
                    kv.Value.UpdatePosition(worldPos);
            }
        }

        public void OnRemoteVoice(VoiceDataMsg msg, NetPeer fromPeer)
        {
            if (_disposed || msg == null || !IsSessionWorldReady()) return;

            bool shout = (msg.Flags & (byte)VoiceFlags.Shout) != 0;
            bool isEndMarker = (msg.Flags & (byte)VoiceFlags.EndOfBurst) != 0 && msg.Length == 0;

            uint myNetId = SessionGateway.LocalNetId(_net);
            if (SessionGateway.IsP2PHost(_net))
            {
                uint authNetId = _net.PlayerNetIdForPeer(fromPeer);
                if (authNetId == 0 || !_net.IsMemberReady(authNetId)) return;
                msg.SpeakerNetId = authNetId;

                _relaySpeakerNetId = authNetId;
                _relayShout = shout;
                _relayIsEndMarker = isEndMarker;
                _net.RelayVoiceToNearbyPeers(msg, fromPeer, _relayFilterPredicate);
            }
            else if (SessionGateway.IsDedicatedPlaying && !SessionGateway.IsFromServerOrHost(_net, fromPeer))
            {
                return;
            }

            CoopConfig cfg = Plugin.Cfg;
            if (!CodecReady) return;
            if (msg.SpeakerNetId == 0 || msg.SpeakerNetId == myNetId) return;
            VoicePrefsStore.Entry peerPrefs = GetPeerPrefsCached(msg.SpeakerNetId);
            if (peerPrefs.Muted || cfg.CrewVoiceVolume.Value * peerPrefs.Volume <= 0.005f) return;

            float now = Time.unscaledTime;
            if (isEndMarker)
            {
                if (!_speakers.TryGetValue(msg.SpeakerNetId, out VoiceSpeaker endSpk) || endSpk.Peer.PlaybackEnabled == 0)
                {
                    if (endSpk != null && endSpk.IsVirtualized)
                        return;
                    if (shout && IsWithinRange(msg.SpeakerNetId, myNetId, VoiceSpeaker.ShoutMaxDistance))
                    {
                        _peerShoutUntil[msg.SpeakerNetId] = now + 0.20f;
                        VoicePeerAudio preAudio = _worker.GetOrCreatePeerAudio(msg.SpeakerNetId);
                        if (SessionGateway.IsDedicatedPlaying && !_speakers.ContainsKey(msg.SpeakerNetId))
                            _speakers[msg.SpeakerNetId] = new VoiceSpeaker(msg.SpeakerNetId, preAudio, isLoopback: false);
                        if (preAudio.PlaybackEnabled == 0)
                            preAudio.PlaybackEnabled = 1;
                        _worker.EnqueueInbound(msg.SpeakerNetId, msg.Sequence, msg.Flags, msg.Buffer, msg.Length);
                    }
                    return;
                }

                bool hasEndSeq = _peerLatestAudioSeq.TryGetValue(msg.SpeakerNetId, out PeerAudioSeqState prevEndSeq);
                if (VoiceAvatarVisuals.IsAudioSeqNewest(hasEndSeq, prevEndSeq.Seq, prevEndSeq.LastAt, msg.Sequence, now))
                    _peerLatestAudioSeq[msg.SpeakerNetId] = new PeerAudioSeqState { Seq = msg.Sequence, LastAt = now };

                if (_peerShoutUntil.TryGetValue(msg.SpeakerNetId, out float eobSu) && eobSu > now + 0.14f)
                    _peerShoutUntil[msg.SpeakerNetId] = now + 0.14f;
                if (_speakingHoldUntil.TryGetValue(msg.SpeakerNetId, out float spkHu) && spkHu > now + 0.06f)
                    _speakingHoldUntil[msg.SpeakerNetId] = now + 0.06f;
            }
            else
            {
                if (!IsWithinCutoff(msg.SpeakerNetId, myNetId, shout, countDropOnRelay: false))
                    return;

                bool hasSeq = _peerLatestAudioSeq.TryGetValue(msg.SpeakerNetId, out PeerAudioSeqState prevSeq);
                bool isNewest = VoiceAvatarVisuals.IsAudioSeqNewest(hasSeq, prevSeq.Seq, prevSeq.LastAt, msg.Sequence, now);
                if (isNewest)
                {
                    _peerLatestAudioSeq[msg.SpeakerNetId] = new PeerAudioSeqState { Seq = msg.Sequence, LastAt = now };
                    if (shout)
                    {
                        _peerShoutUntil[msg.SpeakerNetId] = now + 0.32f;
                    }
                    else if (_peerShoutUntil.TryGetValue(msg.SpeakerNetId, out float curSu) && curSu > now + 0.12f)
                    {
                        _peerShoutUntil[msg.SpeakerNetId] = now + 0.12f;
                    }
                }

                bool hasExistingSpk = _speakers.TryGetValue(msg.SpeakerNetId, out VoiceSpeaker existingSpk);
                if (hasExistingSpk && existingSpk.IsVirtualized)
                    return;

                float maxRange = shout ? VoiceSpeaker.ShoutMaxDistance : VoiceSpeaker.NormalMaxDistance;
                float admitRange = (hasExistingSpk && existingSpk.IsPlaying) ? (maxRange + 3f) : maxRange;
                if (!IsWithinRange(msg.SpeakerNetId, myNetId, admitRange))
                    return;

                VoicePeerAudio peerAudio = _worker.GetOrCreatePeerAudio(msg.SpeakerNetId);
                if (SessionGateway.IsDedicatedPlaying && !_speakers.ContainsKey(msg.SpeakerNetId))
                    _speakers[msg.SpeakerNetId] = new VoiceSpeaker(msg.SpeakerNetId, peerAudio, isLoopback: false);
                if (peerAudio.PlaybackEnabled == 0)
                    peerAudio.PlaybackEnabled = 1;
            }

            _worker.EnqueueInbound(msg.SpeakerNetId, msg.Sequence, msg.Flags, msg.Buffer, msg.Length);
        }

        private void HandlePendingAudioReset()
        {
            if (!_audioConfigChangedPending) return;
            _audioConfigChangedPending = false;

            int rate = AudioSettings.outputSampleRate;
            if (rate <= 0) rate = VoiceNative.SampleRate;
            _worker.SetOutputSampleRate(rate);
            AudioClip oldClip = VoiceSpeaker.RebuildCarrierClip(rate);

            foreach (var kv in _speakers)
                kv.Value.HandleAudioConfigReset(rate);
            if (_loopbackSpeaker != null)
                _loopbackSpeaker.HandleAudioConfigReset(rate);

            if (oldClip != null)
            {
                try { UnityEngine.Object.Destroy(oldClip); } catch { }
            }

            if (_micStarted)
            {
                StopMicrophone();
                _worker.ResetTxCapture();
            }
            _micFailCount = 0;
            _nextMicRetryAt = 0f;
        }

        private void ApplyWorkerConfig(CoopConfig cfg, bool inSession, bool allowPttInput, bool speakerUnderwater)
        {
            bool appFocused = Application.isFocused;
            bool openMic = cfg.VoiceOpenMic.Value;
            bool keyInput = allowPttInput && appFocused;
            bool pttHeld = keyInput && cfg.PushToTalkKey.Value != KeyCode.None && Input.GetKey(cfg.PushToTalkKey.Value);
            bool shoutHeld = keyInput && cfg.VoiceShoutKey.Value != KeyCode.None && Input.GetKey(cfg.VoiceShoutKey.Value);

            _worker.TransmitNetwork = inSession && appFocused && cfg.VoiceEnabled.Value && !MicTestActive && CodecReady;
            _worker.LoopbackEnabled = MicTestActive && appFocused && CodecReady;
            _worker.PushToTalkMode = !openMic;
            _worker.PushToTalkHeld = pttHeld || shoutHeld;
            _worker.ShoutActive = shoutHeld;
            _worker.SpeakerUnderwater = speakerUnderwater;
            _worker.NoiseSuppressionEnabled = cfg.VoiceNoiseSuppression.Value;
            _worker.MicGain = cfg.VoiceMicGain.Value;
            _worker.VadThreshold = cfg.VoiceVadThreshold.Value;

            if (_wasAppFocused && !appFocused)
            {
                _worker.ResetTxCapture();
                _worker.Wake();
            }
            _wasAppFocused = appFocused;
        }

        private bool IsDryOnUprightBoat()
        {
            try
            {
                Transform boat = GameState.currentBoat;
                if (boat == null || Vector3.Angle(boat.up, Vector3.up) > 60f)
                    return false;
                if (boat != _cachedDryBoat)
                {
                    _cachedDryBoat = boat;
                    Transform body = boat.parent;
                    _cachedDryBoatDamage = body != null ? body.GetComponent<BoatDamage>() : null;
                }
                if (_cachedDryBoatDamage != null && _cachedDryBoatDamage.sunk)
                    return false;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void UpdateUnderwaterStates(out bool speakerUnderwater, out bool listenerUnderwater)
        {
            if (_players == null || OceanRenderer.Instance == null)
            {
                _speakerUnderwater = false;
                _listenerUnderwater = false;
                speakerUnderwater = false;
                listenerUnderwater = false;
                return;
            }

            bool dryOnBoat = IsDryOnUprightBoat();
            bool detachedCam = false;
            try { detachedCam = BoatCamera.on || FreeCamCompat.IsFreeCameraOn || FreeCamCompat.IsPhotoModeOpen; }
            catch { }

            bool hasMouth = false;
            Vector3 mouthPos = Vector3.zero;
            if (dryOnBoat)
            {
                _speakerUnderwater = false;
            }
            else
            {
                hasMouth = _players.TryGetLocalSpeakerOrigin(out mouthPos);
                if (hasMouth)
                    SampleProbe(_mouthWaterProbe, mouthPos, ref _speakerUnderwater);
                else
                    _speakerUnderwater = false;
            }

            if (dryOnBoat && !detachedCam)
            {
                _listenerUnderwater = false;
            }
            else if (_players.TryGetLocalListenerOrigin(out Vector3 earPos))
            {
                if (!dryOnBoat && hasMouth && (earPos - mouthPos).sqrMagnitude < 0.01f)
                    _listenerUnderwater = _speakerUnderwater;
                else
                    SampleProbe(_earWaterProbe, earPos, ref _listenerUnderwater);
            }
            else
            {
                _listenerUnderwater = _speakerUnderwater;
            }

            speakerUnderwater = _speakerUnderwater;
            listenerUnderwater = _listenerUnderwater;
        }

        private static void SampleProbe(SampleHeightHelper probe, Vector3 pos, ref bool state)
        {
            try
            {
                probe.Init(pos, 0.2f);
                // Async GPU readback returns false on the initial cold frame; retain prior state until resolved.
                if (probe.Sample(out float waterY))
                    state = pos.y < waterY - 0.18f;
            }
            catch { }
        }

        private void EnsureAndDrainMicrophone(string configuredDevice)
        {
            string wanted = string.IsNullOrEmpty(configuredDevice) ? null : configuredDevice;
            if (!string.Equals(_requestedMicDevice, wanted, StringComparison.Ordinal))
            {
                _requestedMicDevice = wanted;
                if (_micStarted)
                {
                    StopMicrophone();
                    _worker.ResetTxCapture();
                }
                _micFailCount = 0;
                _nextMicRetryAt = 0f;
            }

            if (_micStarted && (_micClip == null || !Microphone.IsRecording(_activeMicDevice)))
            {
                StopMicrophone();
                _worker.ResetTxCapture();
                ScheduleMicRetry();
            }

            if (!_micStarted)
            {
                if (Time.unscaledTime < _nextMicRetryAt) return;
                if (!TryStartMicrophone(wanted))
                {
                    ScheduleMicRetry();
                    return;
                }
                _micFailCount = 0;
                _nextMicRetryAt = 0f;
            }

            DrainMicrophone();
        }

        private void ScheduleMicRetry()
        {
            _micFailCount++;
            float delay = _micFailCount <= 3
                ? 1.5f
                : Math.Min(30f, 1.5f * (1 << Math.Min(5, _micFailCount - 3)));
            _nextMicRetryAt = Time.unscaledTime + delay;
        }

        private bool TryStartMicrophone(string requestedDevice)
        {
            try
            {
                _requestedMicDevice = requestedDevice;
                string[] devices = GetInputDevices(forceRefresh: true);
                if (devices.Length == 0)
                {
                    _micError = "No microphone detected";
                    return false;
                }

                string targetDevice = null;
                if (requestedDevice != null)
                {
                    for (int i = 0; i < devices.Length; i++)
                    {
                        if (string.Equals(devices[i], requestedDevice, StringComparison.Ordinal))
                        {
                            targetDevice = requestedDevice;
                            break;
                        }
                    }
                }

                Microphone.GetDeviceCaps(targetDevice, out int minFreq, out int maxFreq);
                int rate = VoiceNative.SampleRate;
                if (maxFreq > 0 && rate > maxFreq) rate = maxFreq;
                if (minFreq > 0 && rate < minFreq) rate = minFreq;
                if (rate <= 0) rate = VoiceNative.SampleRate;

                AudioClip clip = Microphone.Start(targetDevice, loop: true, lengthSec: 3, frequency: rate);
                if (clip == null)
                {
                    _micError = "Microphone unavailable";
                    return false;
                }

                _micClip = clip;
                _activeMicDevice = targetDevice;
                _activeMicRate = clip.frequency > 0 ? clip.frequency : rate;
                _micChannels = clip.channels > 0 ? clip.channels : 1;
                _clipSamples = clip.samples;
                _micReadPos = 0;
                _micStarted = true;
                _micError = "";

                EnsureChunkBuffers(_micChannels);
                _worker.SetCaptureFormat(_activeMicRate);
                return true;
            }
            catch (Exception ex)
            {
                _micError = ex.Message;
                StopMicrophone();
                return false;
            }
        }

        private void EnsureChunkBuffers(int channels)
        {
            if (_chunkChannels == channels && _chunk512 != null) return;
            _chunkChannels = channels;
            _chunk512 = new float[512 * channels];
            _chunk128 = new float[128 * channels];
            _chunk32 = new float[32 * channels];
            _chunk8 = new float[8 * channels];
            _chunk1 = new float[channels];
        }

        private void DrainMicrophone()
        {
            if (_micClip == null || _clipSamples <= 0) return;

            int writePos = Microphone.GetPosition(_activeMicDevice);
            if (writePos < 0) return;
            if (!Application.isFocused)
            {
                _micReadPos = writePos;
                return;
            }

            int avail = writePos - _micReadPos;
            if (avail < 0) avail += _clipSamples;
            if (avail <= 0) return;

            // Hitch protection (>250 ms backlog after scene/save hitch): jump to fresh 100 ms window.
            int maxBacklog = _activeMicRate / 4;
            if (avail > maxBacklog)
            {
                int keep = _activeMicRate / 10;
                _micReadPos = writePos - keep;
                if (_micReadPos < 0) _micReadPos += _clipSamples;
                avail = keep;
                _worker.NotifyCaptureDiscontinuity();
            }

            bool pushedAny = false;
            while (avail > 0)
            {
                int contig = _clipSamples - _micReadPos;
                if (contig > avail) contig = avail;

                int frames;
                float[] buf;
                if (contig >= 512) { frames = 512; buf = _chunk512; }
                else if (contig >= 128) { frames = 128; buf = _chunk128; }
                else if (contig >= 32) { frames = 32; buf = _chunk32; }
                else if (contig >= 8) { frames = 8; buf = _chunk8; }
                else { frames = 1; buf = _chunk1; }

                if (!_micClip.GetData(buf, _micReadPos))
                    break;

                _worker.PushMicrophoneSamples(buf, frames, _micChannels, wakeWorker: false);
                pushedAny = true;

                _micReadPos += frames;
                if (_micReadPos >= _clipSamples) _micReadPos -= _clipSamples;
                avail -= frames;
            }
            if (pushedAny)
                _worker.Wake();
        }

        private void StopMicrophone()
        {
            if (_micStarted)
            {
                try { Microphone.End(_activeMicDevice); } catch { }
            }
            if (_micClip != null)
            {
                try { UnityEngine.Object.Destroy(_micClip); } catch { }
                _micClip = null;
            }
            _micStarted = false;
            _activeMicDevice = null;
            _clipSamples = 0;
            _micReadPos = 0;
        }

        private void DrainOutboundToNetwork()
        {
            uint seq = 0;
            while (_worker.TryDequeueOutbound(ref seq, out byte flags, _outMsg.Buffer, out int length))
            {
                if (_net == null || !SessionGateway.IsConnected(_net)) continue;

                uint myNetId = SessionGateway.LocalNetId(_net);
                _outMsg.SpeakerNetId = myNetId;
                _outMsg.Sequence = (ushort)seq;
                _outMsg.Flags = flags;
                _outMsg.Length = length;

                bool shout = (flags & (byte)VoiceFlags.Shout) != 0;
                bool isEndMarker = (flags & (byte)VoiceFlags.EndOfBurst) != 0 && length == 0;
                if (SessionGateway.IsP2PHost(_net))
                {
                    _relaySpeakerNetId = myNetId;
                    _relayShout = shout;
                    _relayIsEndMarker = isEndMarker;
                    _net.RelayVoiceToNearbyPeers(_outMsg, null, _relayFilterPredicate);
                }
                else
                    SessionGateway.Send(_net, _outMsg, DeliveryMethod.Unreliable);
            }
        }

        private bool RelayDistanceFilter(uint targetId)
        {
            if (_relayIsEndMarker)
            {
                float eobCutoff = (_relayShout ? VoiceSpeaker.ShoutNetworkCutoff : VoiceSpeaker.NormalNetworkCutoff) + 15f;
                return IsWithinRange(_relaySpeakerNetId, targetId, eobCutoff);
            }
            return IsWithinCutoff(_relaySpeakerNetId, targetId, _relayShout, countDropOnRelay: true);
        }

        private void DiscardOutbound()
        {
            uint seq = 0;
            while (_worker.TryDequeueOutbound(ref seq, out _, _outMsg.Buffer, out _)) { }
        }

        private bool IsWithinRange(uint speakerNetId, uint listenerNetId, float maxRange)
        {
            if (_players == null) return false;
            if (!TryGetRealOrigin(speakerNetId, asListener: false, out Vector3 speakerReal) ||
                !TryGetRealOrigin(listenerNetId, asListener: true, out Vector3 listenerReal))
                return false;
            return (speakerReal - listenerReal).sqrMagnitude <= maxRange * maxRange;
        }

        private bool IsWithinCutoff(uint speakerNetId, uint listenerNetId, bool shout, bool countDropOnRelay)
        {
            if (_players == null) return false;
            if (!TryGetRealOrigin(speakerNetId, asListener: false, out Vector3 speakerReal) ||
                !TryGetRealOrigin(listenerNetId, asListener: true, out Vector3 listenerReal))
                return false;

            float cutoff = shout ? VoiceSpeaker.ShoutNetworkCutoff : VoiceSpeaker.NormalNetworkCutoff;
            bool inside = (speakerReal - listenerReal).sqrMagnitude <= cutoff * cutoff;
            if (!inside)
            {
                if (countDropOnRelay) RelayDroppedDistance++;
                else InboundDroppedDistance++;
            }
            return inside;
        }

        private bool TryGetRealOrigin(uint netId, bool asListener, out Vector3 realPos)
        {
            uint myNetId = SessionGateway.LocalNetId(_net);
            if (myNetId != 0 && netId == myNetId)
                return asListener ? _players.TryGetLocalListenerRealPos(out realPos) : _players.TryGetLocalSpeakerRealPos(out realPos);
            return _players.TryGetRemoteVoiceRealPos(netId, out realPos);
        }

        private void UpdateLoopbackSpeaker(float masterVolume, bool listenerUnderwater)
        {
            if (!MicTestActive)
            {
                if (_loopbackSpeaker != null)
                {
                    _loopbackSpeaker.Dispose();
                    _loopbackSpeaker = null;
                }
                return;
            }

            if (_loopbackSpeaker == null)
            {
                VoicePeerAudio loopPeer = _worker.GetOrCreatePeerAudio(VoiceWorker.LoopbackNetId);
                _loopbackSpeaker = new VoiceSpeaker(VoiceWorker.LoopbackNetId, loopPeer, isLoopback: true);
            }

            float loopVol = Mathf.Clamp(masterVolume, 0.25f, 2f);
            _loopbackSpeaker.ApplyState(Vector3.zero, hasPosition: true, audible: true, forceShoutCurve: false, volume: loopVol, listenerUnderwater: listenerUnderwater);
        }

        private void UpdateRemoteSpeakers(bool enabled, bool inSession, float masterVolume, bool listenerUnderwater)
        {
            if (!inSession)
            {
                if (_speakers.Count > 0) StopSession();
                ActiveSpeakersCount = 0;
                return;
            }

            if (!SessionGateway.IsDedicatedPlaying)
            {
                uint myNetId = SessionGateway.LocalNetId(_net);
                SessionMemberInfo[] roster = _net.RosterRaw;
                for (int i = 0; i < roster.Length; i++)
                {
                    SessionMemberInfo m = roster[i];
                    if (m.NetId == 0 || m.NetId == myNetId || m.State != MemberJoinState.Ready)
                        continue;
                    if (!_speakers.ContainsKey(m.NetId))
                    {
                        VoicePeerAudio peer = _worker.GetOrCreatePeerAudio(m.NetId);
                        _speakers[m.NetId] = new VoiceSpeaker(m.NetId, peer, isLoopback: false);
                    }
                }

                _pruneScratch.Clear();
                foreach (uint netId in _speakers.Keys)
                {
                    bool keep = false;
                    for (int i = 0; i < roster.Length; i++)
                    {
                        if (roster[i].NetId == netId)
                        {
                            keep = true;
                            break;
                        }
                    }
                    if (!keep) _pruneScratch.Add(netId);
                }
                for (int i = 0; i < _pruneScratch.Count; i++)
                    OnPeerRemoved(_pruneScratch[i]);
            }

            Vector3 localRealPos = Vector3.zero;
            bool hasLocal = _players != null && _players.TryGetLocalListenerRealPos(out localRealPos);
            float now = Time.unscaledTime;
            int activeCount = 0;

            foreach (var kv in _speakers)
            {
                uint netId = kv.Key;
                VoiceSpeaker spk = kv.Value;

                Vector3 worldPos = Vector3.zero;
                Vector3 remoteRealPos = Vector3.zero;
                bool hasPos = _players != null && _players.TryGetRemoteVoiceOrigin(netId, out worldPos);
                bool hasRemoteReal = _players != null && _players.TryGetRemoteVoiceRealPos(netId, out remoteRealPos);
                bool workerShout = (spk.Peer.LatestFlags & (byte)VoiceFlags.Shout) != 0;
                bool activelyNormal = spk.Peer.BurstActive && !workerShout;
                bool shoutHold = !activelyNormal && _peerShoutUntil.TryGetValue(netId, out float shoutUntil) && now < shoutUntil;
                bool shout = workerShout || shoutHold;
                float maxRange = shout ? VoiceSpeaker.ShoutMaxDistance : VoiceSpeaker.NormalMaxDistance;
                float effectiveRange = spk.IsPlaying ? (maxRange + 3f) : maxRange;
                bool inRange = hasPos && hasLocal && hasRemoteReal && (remoteRealPos - localRealPos).sqrMagnitude < effectiveRange * effectiveRange;

                VoicePrefsStore.Entry prefs = GetPeerPrefsCached(netId);
                float finalVol = enabled ? masterVolume * prefs.Volume : 0f;
                bool audible = enabled && !prefs.Muted && inRange && finalVol > 0.005f;
                float occ = (audible && WorldAudioOcclusion.Enabled && _players != null)
                    ? _players.GetRemoteAudioOcclusion(netId)
                    : 0f;

                spk.ApplyState(worldPos, hasPos, audible, forceShoutCurve: shout, volume: finalVol, listenerUnderwater: listenerUnderwater, occlusion: occ);

                if (!enabled || prefs.Muted || finalVol <= 0.005f)
                {
                    _peerShoutUntil.Remove(netId);
                    _peerLatestAudioSeq.Remove(netId);
                }

                if (!audible || spk.IsVirtualized)
                    _speakingHoldUntil.Remove(netId);

                if (audible && spk.IsPlaying && VoiceAvatarVisuals.NormalizeSpeakingLevel(spk.Peer.SpeakingLevel) > 0.04f)
                {
                    _speakingHoldUntil[netId] = now + 0.18f;
                    activeCount++;
                }
                else if (_speakingHoldUntil.TryGetValue(netId, out float until) && now < until && audible && !spk.IsVirtualized)
                {
                    activeCount++;
                }
            }

            ActiveSpeakersCount = activeCount;
        }

        public void Dispose()
        {
            if (_disposed) return;
            StopSession();
            _disposed = true;
            MicTestActive = false;

            if (_net != null)
                _net.OnRosterChanged -= OnRosterChanged;
            AudioSettings.OnAudioConfigurationChanged -= OnAudioConfigurationChanged;

            if (_loopbackSpeaker != null)
            {
                _loopbackSpeaker.Dispose();
                _loopbackSpeaker = null;
            }
            StopMicrophone();
            _worker.Dispose();
        }
    }
}
