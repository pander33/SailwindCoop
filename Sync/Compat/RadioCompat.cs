using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Bootstrap;
using HarmonyLib;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.Voice;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Shares Sailwind Radio device states, stacks, track metadata, guest control requests,
    /// and real-time 48 kHz stereo Opus playback from Host to Guests.
    /// </summary>
    internal static class RadioCompat
    {
        public const string Guid = "local.sailwind.radio";
        private const int ExpectedApiVersion = 1;
        private const float HostPollSeconds = 0.15f;
        private const float GuestRetrySeconds = 0.25f;
        private const float GuestKnobInterval = 0.033f;

        public static bool Ready { get; private set; }

        private delegate bool TryGetDeviceStateDel(int instanceId, out bool powered, out bool paused, out float volume,
            out float localVolume, out float bass, out bool speakerEnabled, out bool shuffle, out int[] stackedKinds);
        private delegate bool ApplyDeviceStateDel(int instanceId, bool powered, bool paused, float volume,
            float localVolume, float bass, bool speakerEnabled, bool shuffle);
        private delegate bool ApplyStackChainDel(int baseInstanceId, int[] stackedKinds);
        private delegate bool TryGetTrackInfoDel(int radioId, out string title, out string artist, out string album);
        private delegate bool ExecuteActionDel(int instanceId, string action);
        private delegate bool SetKnobLevelDel(int instanceId, string mode, float level);
        private delegate bool ExecuteStackDel(int baseInstanceId, int heldInstanceId);
        private delegate bool ExecuteUnstackDel(int baseInstanceId);
        private delegate void SetAudioTapDel(Action<int, float[], int, int, long> handler);
        private delegate void SetRemoteAudioActiveDel(bool active, int sampleRate);
        private delegate bool SubmitRemoteAudioDel(float[] pcm, int frameCount, int sampleRate, bool discontinuity);
        private delegate void SetRemoteTrackInfoDel(int radioId, string title, string artist, string album);

        private static Func<bool> _isReady;
        private static Func<int> _activeRadioId;
        private static Action<bool> _setRemoteSession;
        private static Action _resetSync;
        private static Func<int[]> _getDeviceIds;
        private static TryGetDeviceStateDel _tryGetDeviceState;
        private static ApplyDeviceStateDel _applyDeviceState;
        private static ApplyStackChainDel _applyStackChain;
        private static TryGetTrackInfoDel _tryGetTrackInfo;
        private static ExecuteActionDel _executeAction;
        private static SetKnobLevelDel _setKnobLevel;
        private static ExecuteStackDel _executeStack;
        private static ExecuteUnstackDel _executeUnstack;
        private static SetAudioTapDel _setAudioTap;
        private static SetRemoteAudioActiveDel _setRemoteAudioActive;
        private static SubmitRemoteAudioDel _submitRemoteAudio;
        private static SetRemoteTrackInfoDel _setRemoteTrackInfo;
        private static bool _eventsHooked;

        private static readonly Action<int, float[], int, int, long> TapDelegate = OnHostAudioTap;
        private static readonly RadioAudioMsg OutboundAudio = new RadioAudioMsg { Buffer = new byte[RadioAudioMsg.MaxPayloadBytes] };

        private static RadioAudioWorker _worker;
        private static bool _workerInitFailed;
        private static bool _tapAttached;
        private static bool _remoteSessionActive;
        private static volatile bool _remoteAudioActive;
        private static bool _stateDirty;
        private static float _nextHostPoll;
        private static float _nextGuestRetry;
        private static float _nextKnobFlush;

        private static RadioStateMsg _lastSentState;
        private static bool _wasHostPlaying;
        private static bool _hadRadioPeer;
        private static int _lastHostActiveRadioId;

        private static readonly List<RadioDeviceEntry> GuestDesired = new List<RadioDeviceEntry>();
        private static readonly HashSet<int> GuestDesiredIds = new HashSet<int>();
        private static readonly HashSet<int> GuestPendingApply = new HashSet<int>();
        private static readonly Dictionary<long, float> PendingGuestKnobs = new Dictionary<long, float>();
        private static readonly List<long> SentKnobKeys = new List<long>();
        private static readonly List<RadioDeviceEntry> HostDevicesScratch = new List<RadioDeviceEntry>();
        private static bool _guestHasState;
        private static int _guestActiveRadioId;
        private static bool _guestActivePlaying;
        private static string _guestTitle = "";
        private static string _guestArtist = "";
        private static string _guestAlbum = "";
        private static bool _guestMetaDirty;

        private static CoopLog.Repeat _faults;

        private static CoopNet Net => CoopBehaviour.Instance?.Net;
        private static bool Host => SessionGateway.IsHostOrBubbleLeader();
        private static bool Active => Ready && CoopBehaviour.Instance?.PlayingCoop == true &&
            (CoopNet.IsP2PHost(Net) || SessionGateway.HasRemoteModFeature(ModFeatures.SailwindRadio));
        private static bool CanReceiveGuest => Ready && !Host && SessionGateway.CanReceiveModState() &&
            SessionGateway.HasRemoteModFeature(ModFeatures.SailwindRadio);

        public static void OnAuthorityChanged()
        {
            DetachHostTap();
            DisableGuestSession();
            _worker?.ResetStreams();
            _lastSentState = null;
            _stateDirty = true;
            _wasHostPlaying = false;
            _lastHostActiveRadioId = 0;
            _guestHasState = false;
            _guestActiveRadioId = 0;
            _guestActivePlaying = false;
            _guestTitle = "";
            _guestArtist = "";
            _guestAlbum = "";
            _guestMetaDirty = false;
            HostDevicesScratch.Clear();
            GuestDesired.Clear();
            GuestDesiredIds.Clear();
            GuestPendingApply.Clear();
            PendingGuestKnobs.Clear();
        }

        public static void Install(Harmony harmony)
        {
            Ready = false;
            if (!Chainloader.PluginInfos.TryGetValue(Guid, out var info) || info?.Instance == null)
                return;

            var pluginType = info.Instance.GetType();
            var asm = pluginType.Assembly;
            var syncType = asm.GetType("SailwindRadio.RadioSync", true);
            var apiField = AccessTools.Field(syncType, "ApiVersion");
            object rawVer = apiField != null ? apiField.GetRawConstantValue() : null;
            if (!(rawVer is int ver) || ver != ExpectedApiVersion)
                throw new MissingMemberException("Sailwind Radio RadioSync ApiVersion mismatch.");

            _isReady = BindStatic<Func<bool>>(AccessTools.Property(syncType, "IsReady")?.GetGetMethod());
            _activeRadioId = BindStatic<Func<int>>(AccessTools.Property(syncType, "ActiveRadioId")?.GetGetMethod());
            _setRemoteSession = BindStatic<Action<bool>>(AccessTools.Method(syncType, "SetRemoteSession", new[] { typeof(bool) }));
            _resetSync = BindStatic<Action>(AccessTools.Method(syncType, "Reset", Type.EmptyTypes));
            _getDeviceIds = BindStatic<Func<int[]>>(AccessTools.Method(syncType, "GetDeviceIds", Type.EmptyTypes));
            _tryGetDeviceState = BindStatic<TryGetDeviceStateDel>(AccessTools.Method(syncType, "TryGetDeviceState"));
            _applyDeviceState = BindStatic<ApplyDeviceStateDel>(AccessTools.Method(syncType, "ApplyDeviceState"));
            _applyStackChain = BindStatic<ApplyStackChainDel>(AccessTools.Method(syncType, "ApplyStackChain"));
            _tryGetTrackInfo = BindStatic<TryGetTrackInfoDel>(AccessTools.Method(syncType, "TryGetTrackInfo"));
            _executeAction = BindStatic<ExecuteActionDel>(AccessTools.Method(syncType, "ExecuteAction", new[] { typeof(int), typeof(string) }));
            _setKnobLevel = BindStatic<SetKnobLevelDel>(AccessTools.Method(syncType, "SetKnobLevel", new[] { typeof(int), typeof(string), typeof(float) }));
            _executeStack = BindStatic<ExecuteStackDel>(AccessTools.Method(syncType, "ExecuteStack", new[] { typeof(int), typeof(int) }));
            _executeUnstack = BindStatic<ExecuteUnstackDel>(AccessTools.Method(syncType, "ExecuteUnstack", new[] { typeof(int) }));
            _setAudioTap = BindStatic<SetAudioTapDel>(AccessTools.Method(syncType, "SetAudioTap"));
            _setRemoteAudioActive = BindStatic<SetRemoteAudioActiveDel>(AccessTools.Method(syncType, "SetRemoteAudioActive", new[] { typeof(bool), typeof(int) }));
            _submitRemoteAudio = BindStatic<SubmitRemoteAudioDel>(AccessTools.Method(syncType, "SubmitRemoteAudio"));
            _setRemoteTrackInfo = BindStatic<SetRemoteTrackInfoDel>(AccessTools.Method(syncType, "SetRemoteTrackInfo"));

            if (_isReady == null || _activeRadioId == null || _setRemoteSession == null || _resetSync == null ||
                _getDeviceIds == null || _tryGetDeviceState == null || _applyDeviceState == null || _applyStackChain == null ||
                _tryGetTrackInfo == null || _executeAction == null || _setKnobLevel == null ||
                _executeStack == null || _executeUnstack == null || _setAudioTap == null ||
                _setRemoteAudioActive == null || _submitRemoteAudio == null || _setRemoteTrackInfo == null)
                throw new MissingMemberException("Sailwind Radio RadioSync contract is incomplete.");

            if (!_eventsHooked)
            {
                syncType.GetEvent("GuestActionRequested").AddEventHandler(null, new Action<int, string>(OnGuestAction));
                syncType.GetEvent("GuestKnobChanged").AddEventHandler(null, new Action<int, string, float>(OnGuestKnob));
                syncType.GetEvent("GuestStackRequested").AddEventHandler(null, new Action<int, int>(OnGuestStack));
                syncType.GetEvent("GuestUnstackRequested").AddEventHandler(null, new Action<int>(OnGuestUnstack));
                _eventsHooked = true;
            }

            var handleAction = AccessTools.DeclaredMethod(pluginType, "HandleAction");
            var selectCollections = AccessTools.DeclaredMethod(pluginType, "SelectCollections");
            var chooseApplication = AccessTools.DeclaredMethod(pluginType, "ChooseApplication");
            if (handleAction == null || selectCollections == null || chooseApplication == null)
                throw new MissingMemberException("Sailwind Radio host playback action hooks could not be found.");

            var self = typeof(RadioCompat);
            harmony.Patch(handleAction, postfix: new HarmonyMethod(self, nameof(AfterHostAction)));
            harmony.Patch(selectCollections, postfix: new HarmonyMethod(self, nameof(AfterHostSourceChange)));
            harmony.Patch(chooseApplication, postfix: new HarmonyMethod(self, nameof(AfterHostSourceChange)));

            Ready = true;
            Plugin.Logger.LogInfo("[RadioCompat] Ready for Sailwind Radio " + info.Metadata.Version);
        }

        private static T BindStatic<T>(MethodInfo mi) where T : class
            => mi != null ? Delegate.CreateDelegate(typeof(T), mi) as T : null;

        private static void AfterHostAction(object __1)
        {
            try
            {
                if (!Host || !Active) return;
                _stateDirty = true;
                string name = __1 != null ? __1.ToString() : "";
                if (name == "Power" || name == "PlayPause" || name == "Previous" || name == "Next")
                    _worker?.FlushHostTap(sendEndMarker: false);
            }
            catch (Exception e) { Warn("handle host action", e); }
        }

        private static void AfterHostSourceChange()
        {
            try
            {
                if (!Host || !Active) return;
                _stateDirty = true;
                _worker?.FlushHostTap(sendEndMarker: false);
            }
            catch (Exception e) { Warn("handle host source change", e); }
        }

        private static void EnsureWorker()
        {
            if (_worker != null || _workerInitFailed) return;
            VoiceNative.EnsureLoaded();
            if (!VoiceNative.OpusReady)
            {
                _workerInitFailed = true;
                Plugin.Logger.LogWarning("[RadioCompat] Stereo Opus unavailable (" + VoiceNative.OpusError + "); radio state will sync without audio");
                return;
            }
            var worker = new RadioAudioWorker(OnWorkerDecodedAudio);
            if (!worker.Ready)
            {
                _workerInitFailed = true;
                Plugin.Logger.LogWarning("[RadioCompat] Radio audio codec init failed (" + worker.CodecError + "); radio state will sync without audio");
                worker.Dispose();
                return;
            }
            worker.Start();
            _worker = worker;
        }

        private static void OnHostAudioTap(int radioId, float[] stereoPcm, int frameCount, int sampleRate, long sampleClock)
        {
            if (!Host || !Active) return;
            _worker?.SubmitHostTap(radioId, stereoPcm, frameCount, sampleRate, sampleClock);
        }

        // Invoked on the RadioAudioWorker background thread (SailwindRadio.RadioSync.SubmitRemoteAudio is thread-safe, zero Unity calls).
        private static void OnWorkerDecodedAudio(int radioId, float[] pcm1920, int frames, bool discontinuity, bool endOfStream)
        {
            _ = radioId;
            try
            {
                if (!Ready || endOfStream || pcm1920 == null || frames <= 0) return;
                if (Host || !_remoteAudioActive || !Active) return;
                _submitRemoteAudio(pcm1920, frames, VoiceNative.SampleRate, discontinuity);
            }
            catch { }
        }

        public static void Tick(float dt)
        {
            _ = dt;
            if (!Active || !_isReady())
            {
                DetachHostTap();
                DisableGuestSession();
                return;
            }

            if (Host)
                TickHost();
            else
                TickGuest();
        }

        private static void TickHost()
        {
            DisableGuestSession();
            bool hasRadioPeer = SessionGateway.HasAnyModPeer(ModFeatures.SailwindRadio) &&
                (!SessionGateway.IsDedicatedPlaying || CoopBehaviour.Instance?.Dedicated?.Bubbles?.OtherMemberCount > 0);
            if (!_hadRadioPeer && hasRadioPeer)
            {
                _lastSentState = null;
                _stateDirty = true;
            }
            _hadRadioPeer = hasRadioPeer;
            if (hasRadioPeer)
            {
                EnsureWorker();
                if (!_tapAttached && _worker != null)
                {
                    _setAudioTap(TapDelegate);
                    _tapAttached = true;
                }
            }
            else
            {
                DetachHostTap();
            }

            if (_worker != null)
            {
                while (_worker.TryDequeueTx(out RadioAudioWorker.TxPacket pkt))
                {
                    try
                    {
                        if (hasRadioPeer && pkt.Length <= RadioAudioMsg.MaxPayloadBytes)
                        {
                            OutboundAudio.RadioId = pkt.RadioId;
                            OutboundAudio.Sequence = pkt.Sequence;
                            OutboundAudio.Flags = (RadioAudioFlags)pkt.Flags;
                            OutboundAudio.Length = pkt.Length;
                            if (pkt.Length > 0)
                                Buffer.BlockCopy(pkt.Buffer, 0, OutboundAudio.Buffer, 0, pkt.Length);
                            SessionGateway.SendMod(OutboundAudio, ModFeatures.SailwindRadio, DeliveryMethod.Unreliable);
                        }
                    }
                    finally
                    {
                        _worker.RecycleTxPacket(pkt);
                    }
                }
            }

            float now = Time.unscaledTime;
            if (!_stateDirty && now < _nextHostPoll) return;
            _stateDirty = false;
            _nextHostPoll = now + HostPollSeconds;

            CaptureHostDevices(out int activeId, out string title, out string artist, out string album);
            bool nowPlaying = IsPlayingInList(activeId, HostDevicesScratch);
            if (_wasHostPlaying && !nowPlaying)
                _worker?.FlushHostTap(sendEndMarker: true);
            else if (nowPlaying && activeId != _lastHostActiveRadioId && _lastHostActiveRadioId != 0)
                _worker?.FlushHostTap(sendEndMarker: false);

            _wasHostPlaying = nowPlaying;
            _lastHostActiveRadioId = activeId;

            if (_lastSentState == null || !MatchesLastSent(activeId, title, artist, album, HostDevicesScratch))
            {
                var snapshot = new RadioStateMsg
                {
                    ActiveRadioId = activeId,
                    Title = title,
                    Artist = artist,
                    Album = album,
                    Devices = HostDevicesScratch.ToArray(),
                };
                _lastSentState = snapshot;
                if (hasRadioPeer)
                    SessionGateway.SendMod(snapshot, ModFeatures.SailwindRadio, DeliveryMethod.ReliableOrdered);
            }
        }

        private static void TickGuest()
        {
            DetachHostTap();
            if (!_remoteSessionActive)
            {
                _setRemoteSession(true);
                _remoteSessionActive = true;
            }
            if (_guestMetaDirty)
            {
                _setRemoteTrackInfo(_guestActiveRadioId, _guestTitle, _guestArtist, _guestAlbum);
                _guestMetaDirty = false;
                SetGuestRemoteAudio(_guestActivePlaying);
            }
            EnsureWorker();
            FlushGuestKnobs(force: false);

            if (GuestPendingApply.Count == 0 || Time.unscaledTime < _nextGuestRetry) return;
            _nextGuestRetry = Time.unscaledTime + GuestRetrySeconds;
            ApplyDesiredDevices(retryOnly: true);
        }

        public static void OnRequest(RadioRequestMsg msg, NetPeer fromPeer)
        {
            try
            {
                if (!Host || !Active || !_isReady()) return;
                if (!SessionGateway.HasPeerModFeature(ModFeatures.SailwindRadio)) return;

                bool changed = false;
                switch (msg.Kind)
                {
                    case RadioRequestKind.Action:
                        string actionName = ActionName(msg.Code);
                        if (actionName != null)
                        {
                            changed = _executeAction(msg.DeviceId, actionName);
                            if (changed && msg.Code <= 3)
                                _worker?.FlushHostTap(sendEndMarker: msg.Code == 0 || msg.Code == 1);
                        }
                        break;

                    case RadioRequestKind.Knob:
                        string modeName = KnobName(msg.Code);
                        if (modeName != null)
                            changed = _setKnobLevel(msg.DeviceId, modeName, msg.Level);
                        break;

                    case RadioRequestKind.Stack:
                        changed = _executeStack(msg.DeviceId, msg.OtherDeviceId);
                        if (changed) ItemSync.Instance?.RefreshNow();
                        break;

                    case RadioRequestKind.Unstack:
                        changed = _executeUnstack(msg.DeviceId);
                        if (changed) ItemSync.Instance?.RefreshNow();
                        break;
                }

                if (changed)
                    _stateDirty = true;
            }
            catch (Exception e) { Warn("handle radio request", e); }
        }

        public static void OnState(RadioStateMsg msg, NetPeer fromPeer)
        {
            _ = fromPeer;
            try
            {
                if (!CanReceiveGuest) return;
                _guestTitle = msg.Title ?? "";
                _guestArtist = msg.Artist ?? "";
                _guestAlbum = msg.Album ?? "";
                _guestMetaDirty = true;

                bool shouldPlayRemote = IsActiveRadioPlaying(msg);
                int prevActive = _guestActiveRadioId;
                _guestHasState = true;
                _guestActiveRadioId = msg.ActiveRadioId;
                _guestActivePlaying = shouldPlayRemote;

                GuestDesired.Clear();
                GuestDesiredIds.Clear();
                GuestPendingApply.Clear();
                if (msg.Devices != null)
                {
                    for (int i = 0; i < msg.Devices.Length; i++)
                    {
                        GuestDesired.Add(msg.Devices[i]);
                        GuestDesiredIds.Add(msg.Devices[i].InstanceId);
                        GuestPendingApply.Add(msg.Devices[i].InstanceId);
                    }
                }

                bool readyNow = _isReady();
                if (!shouldPlayRemote)
                {
                    _worker?.ResetStreams();
                    if (readyNow) SetGuestRemoteAudio(false);
                    else _remoteAudioActive = false;
                }
                else if (prevActive != 0 && prevActive != msg.ActiveRadioId)
                {
                    _worker?.ResetStreams();
                    if (readyNow)
                    {
                        SetGuestRemoteAudio(false);
                        SetGuestRemoteAudio(true);
                    }
                }

                if (!readyNow) return;

                if (!_remoteSessionActive)
                {
                    _setRemoteSession(true);
                    _remoteSessionActive = true;
                }

                _setRemoteTrackInfo(_guestActiveRadioId, _guestTitle, _guestArtist, _guestAlbum);
                _guestMetaDirty = false;
                SetGuestRemoteAudio(shouldPlayRemote);

                // Clear any stale powered local records not present in host state (never clears arbiter.states).
                int[] localIds = _getDeviceIds() ?? Array.Empty<int>();
                for (int i = 0; i < localIds.Length; i++)
                {
                    int localId = localIds[i];
                    if (!GuestDesiredIds.Contains(localId))
                        _applyDeviceState(localId, false, true, 0.5f, 1f, 0.5f, false, false);
                }

                ApplyDesiredDevices(retryOnly: false);
            }
            catch (Exception e) { Warn("apply radio state", e); }
        }

        public static void OnAudio(RadioAudioMsg msg, NetPeer fromPeer)
        {
            _ = fromPeer;
            try
            {
                if (!CanReceiveGuest || !_isReady()) return;
                bool eos = (msg.Flags & RadioAudioFlags.EndOfStream) != 0;
                if (eos)
                {
                    if (_guestHasState && _guestActiveRadioId != 0 && msg.RadioId != _guestActiveRadioId)
                        return;
                    _guestActivePlaying = false;
                    SetGuestRemoteAudio(false);
                    _worker?.ResetStreams();
                    return;
                }

                bool discont = (msg.Flags & RadioAudioFlags.Discontinuity) != 0;
                if (_guestHasState)
                {
                    if (msg.RadioId != _guestActiveRadioId && !discont)
                        return;
                    if (!_guestActivePlaying && !discont)
                        return;
                    if (discont)
                    {
                        _guestActiveRadioId = msg.RadioId;
                        _guestActivePlaying = true;
                    }
                }

                EnsureWorker();
                SetGuestRemoteAudio(true);
                _worker?.EnqueueRx(msg.RadioId, msg.Sequence, (byte)msg.Flags, msg.Buffer, msg.Length);
            }
            catch (Exception e) { Warn("receive radio audio", e); }
        }

        public static void ResyncTo(NetPeer peer)
        {
            try
            {
                if (!CoopNet.IsP2PHost(Net) || !Active || !_isReady() || peer == null) return;
                if (!SessionGateway.HasPeerModFeature(ModFeatures.SailwindRadio)) return;
                var msg = BuildHostSnapshot();
                peer.Send(msg, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception e) { Warn("send radio baseline", e); }
        }

        public static void Reset()
        {
            DetachHostTap();
            DisableGuestSession();
            _worker?.ResetStreams();
            _stateDirty = false;
            _hadRadioPeer = false;
            _nextHostPoll = 0f;
            _nextGuestRetry = 0f;
            _nextKnobFlush = 0f;
            _lastSentState = null;
            _wasHostPlaying = false;
            _lastHostActiveRadioId = 0;
            _guestHasState = false;
            _guestActiveRadioId = 0;
            _guestActivePlaying = false;
            _guestTitle = "";
            _guestArtist = "";
            _guestAlbum = "";
            _guestMetaDirty = false;
            HostDevicesScratch.Clear();
            GuestDesired.Clear();
            GuestDesiredIds.Clear();
            GuestPendingApply.Clear();
            PendingGuestKnobs.Clear();
            if (Ready)
            {
                try { _resetSync?.Invoke(); } catch { }
            }
        }

        public static void Shutdown()
        {
            Reset();
            var w = _worker;
            _worker = null;
            _workerInitFailed = false;
            if (w != null)
            {
                try { w.Dispose(); } catch { }
            }
        }

        private static void ApplyDesiredDevices(bool retryOnly)
        {
            // Pass 1: positive base devices first — ApplyStackChain registers negative -baseId in arbiter before Pass 2.
            for (int i = 0; i < GuestDesired.Count; i++)
            {
                var d = GuestDesired[i];
                if (d.InstanceId <= 0) continue;
                if (retryOnly && !GuestPendingApply.Contains(d.InstanceId)) continue;

                byte[] kinds = d.StackedKinds ?? Array.Empty<byte>();
                int[] intKinds = kinds.Length == 0 ? Array.Empty<int>() : new int[kinds.Length];
                for (int k = 0; k < kinds.Length; k++) intKinds[k] = kinds[k];
                bool stackOk = _applyStackChain(d.InstanceId, intKinds);

                bool stateOk = ApplyEntryState(d);
                if (stackOk && stateOk) GuestPendingApply.Remove(d.InstanceId);
                else GuestPendingApply.Add(d.InstanceId);
            }

            // Pass 2: negative stacked Radio IDs after Pass 1 ensured their base stack chain exists.
            for (int i = 0; i < GuestDesired.Count; i++)
            {
                var d = GuestDesired[i];
                if (d.InstanceId >= 0) continue;
                if (retryOnly && !GuestPendingApply.Contains(d.InstanceId)) continue;

                bool stateOk = ApplyEntryState(d);
                if (stateOk) GuestPendingApply.Remove(d.InstanceId);
                else GuestPendingApply.Add(d.InstanceId);
            }
        }

        private static bool ApplyEntryState(RadioDeviceEntry d)
        {
            bool powered = (d.Flags & RadioDeviceFlags.Powered) != 0;
            bool paused = (d.Flags & RadioDeviceFlags.Paused) != 0;
            bool speakerEnabled = (d.Flags & RadioDeviceFlags.SpeakerEnabled) != 0;
            bool shuffle = (d.Flags & RadioDeviceFlags.Shuffle) != 0;
            return _applyDeviceState(d.InstanceId, powered, paused, d.Volume, d.LocalVolume, d.Bass, speakerEnabled, shuffle);
        }

        private static void CaptureHostDevices(out int activeId, out string title, out string artist, out string album)
        {
            activeId = _activeRadioId();
            string rawTitle = "", rawArtist = "", rawAlbum = "";
            if (activeId != 0 && _tryGetTrackInfo(activeId, out string t, out string a, out string al))
            {
                rawTitle = t ?? "";
                rawArtist = a ?? "";
                rawAlbum = al ?? "";
            }
            title = Clip(rawTitle, RadioStateMsg.MaxTextChars);
            artist = Clip(rawArtist, RadioStateMsg.MaxTextChars);
            album = Clip(rawAlbum, RadioStateMsg.MaxTextChars);

            HostDevicesScratch.Clear();
            int[] ids = _getDeviceIds() ?? Array.Empty<int>();
            if (ids.Length > 1) Array.Sort(ids);

            for (int i = 0; i < ids.Length && HostDevicesScratch.Count < RadioStateMsg.MaxDevices; i++)
            {
                int id = ids[i];
                if (!_tryGetDeviceState(id, out bool powered, out bool paused, out float vol,
                    out float localVol, out float bass, out bool speakerEnabled, out bool shuffle, out int[] stacked))
                    continue;

                RadioDeviceFlags flags = RadioDeviceFlags.None;
                if (powered) flags |= RadioDeviceFlags.Powered;
                if (paused) flags |= RadioDeviceFlags.Paused;
                if (speakerEnabled) flags |= RadioDeviceFlags.SpeakerEnabled;
                if (shuffle) flags |= RadioDeviceFlags.Shuffle;

                int stackLen = stacked == null ? 0 : Math.Min(stacked.Length, RadioStateMsg.MaxStackDepth);
                byte[] stackedBytes = stackLen == 0 ? Array.Empty<byte>() : new byte[stackLen];
                for (int s = 0; s < stackLen; s++)
                    stackedBytes[s] = (byte)Mathf.Clamp(stacked[s], 0, 255);

                HostDevicesScratch.Add(new RadioDeviceEntry
                {
                    InstanceId = id,
                    Flags = flags,
                    Volume = Mathf.Clamp01(vol),
                    LocalVolume = Mathf.Clamp01(localVol),
                    Bass = Mathf.Clamp01(bass),
                    StackedKinds = stackedBytes,
                });
            }
        }

        private static RadioStateMsg BuildHostSnapshot()
        {
            CaptureHostDevices(out int activeId, out string title, out string artist, out string album);
            return new RadioStateMsg
            {
                ActiveRadioId = activeId,
                Title = title,
                Artist = artist,
                Album = album,
                Devices = HostDevicesScratch.ToArray(),
            };
        }

        private static bool IsPlayingInList(int activeId, List<RadioDeviceEntry> devices)
        {
            if (activeId == 0 || devices == null) return false;
            for (int i = 0; i < devices.Count; i++)
            {
                var d = devices[i];
                if (d.InstanceId == activeId)
                    return (d.Flags & RadioDeviceFlags.Powered) != 0 && (d.Flags & RadioDeviceFlags.Paused) == 0;
            }
            return false;
        }

        private static bool IsActiveRadioPlaying(RadioStateMsg msg)
        {
            if (msg == null || msg.ActiveRadioId == 0 || msg.Devices == null) return false;
            for (int i = 0; i < msg.Devices.Length; i++)
            {
                var d = msg.Devices[i];
                if (d.InstanceId == msg.ActiveRadioId)
                    return (d.Flags & RadioDeviceFlags.Powered) != 0 && (d.Flags & RadioDeviceFlags.Paused) == 0;
            }
            return false;
        }

        private static bool MatchesLastSent(int activeId, string title, string artist, string album, List<RadioDeviceEntry> devices)
        {
            if (_lastSentState == null) return false;
            if (_lastSentState.ActiveRadioId != activeId) return false;
            if (!string.Equals(_lastSentState.Title, title, StringComparison.Ordinal)) return false;
            if (!string.Equals(_lastSentState.Artist, artist, StringComparison.Ordinal)) return false;
            if (!string.Equals(_lastSentState.Album, album, StringComparison.Ordinal)) return false;
            if (_lastSentState.Devices.Length != devices.Count) return false;
            for (int i = 0; i < devices.Count; i++)
            {
                var da = _lastSentState.Devices[i];
                var db = devices[i];
                if (da.InstanceId != db.InstanceId || da.Flags != db.Flags) return false;
                if (Mathf.Abs(da.Volume - db.Volume) > 0.0005f ||
                    Mathf.Abs(da.LocalVolume - db.LocalVolume) > 0.0005f ||
                    Mathf.Abs(da.Bass - db.Bass) > 0.0005f)
                    return false;
                if (!BytesEqual(da.StackedKinds, db.StackedKinds)) return false;
            }
            return true;
        }

        private static bool BytesEqual(byte[] a, byte[] b)
        {
            int la = a != null ? a.Length : 0;
            int lb = b != null ? b.Length : 0;
            if (la != lb) return false;
            for (int i = 0; i < la; i++)
                if (a[i] != b[i]) return false;
            return true;
        }

        private static void SetGuestRemoteAudio(bool active)
        {
            if (_remoteAudioActive == active) return;
            _remoteAudioActive = active;
            _setRemoteAudioActive?.Invoke(active, VoiceNative.SampleRate);
        }

        private static void DetachHostTap()
        {
            if (!_tapAttached) return;
            _tapAttached = false;
            try { _setAudioTap?.Invoke(null); } catch { }
        }

        private static void DisableGuestSession()
        {
            if (_remoteAudioActive)
            {
                _remoteAudioActive = false;
                try { _setRemoteAudioActive?.Invoke(false, VoiceNative.SampleRate); } catch { }
            }
            if (_remoteSessionActive)
            {
                _remoteSessionActive = false;
                try { _setRemoteSession?.Invoke(false); } catch { }
            }
        }

        private static void OnGuestAction(int instanceId, string action)
        {
            try
            {
                if (Host || !Active) return;
                if (!TryActionCode(action, out byte code)) return;
                SessionGateway.SendMod(new RadioRequestMsg
                {
                    Kind = RadioRequestKind.Action,
                    DeviceId = instanceId,
                    Code = code,
                }, ModFeatures.SailwindRadio, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception e) { Warn("send guest radio action", e); }
        }

        private static void OnGuestKnob(int instanceId, string mode, float level)
        {
            try
            {
                if (Host || !Active) return;
                if (!TryKnobCode(mode, out byte code)) return;
                if (float.IsNaN(level) || float.IsInfinity(level)) return;
                long key = ((long)instanceId << 8) | code;
                PendingGuestKnobs[key] = Mathf.Clamp01(level);
                FlushGuestKnobs(force: false);
            }
            catch (Exception e) { Warn("send guest radio knob", e); }
        }

        private static void FlushGuestKnobs(bool force)
        {
            if (PendingGuestKnobs.Count == 0) return;
            float now = Time.unscaledTime;
            if (!force && now < _nextKnobFlush) return;
            _nextKnobFlush = now + GuestKnobInterval;

            SentKnobKeys.Clear();
            foreach (var kv in PendingGuestKnobs)
            {
                int deviceId = unchecked((int)(kv.Key >> 8));
                byte code = (byte)(kv.Key & 0xFF);
                SessionGateway.SendMod(new RadioRequestMsg
                {
                    Kind = RadioRequestKind.Knob,
                    DeviceId = deviceId,
                    Code = code,
                    Level = kv.Value,
                }, ModFeatures.SailwindRadio, DeliveryMethod.ReliableOrdered);
                SentKnobKeys.Add(kv.Key);
            }
            for (int i = 0; i < SentKnobKeys.Count; i++)
                PendingGuestKnobs.Remove(SentKnobKeys[i]);
        }

        private static void OnGuestStack(int baseInstanceId, int heldInstanceId)
        {
            try
            {
                if (Host || !Active) return;
                SessionGateway.SendMod(new RadioRequestMsg
                {
                    Kind = RadioRequestKind.Stack,
                    DeviceId = baseInstanceId,
                    OtherDeviceId = heldInstanceId,
                }, ModFeatures.SailwindRadio, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception e) { Warn("send guest stack request", e); }
        }

        private static void OnGuestUnstack(int baseInstanceId)
        {
            try
            {
                if (Host || !Active) return;
                SessionGateway.SendMod(new RadioRequestMsg
                {
                    Kind = RadioRequestKind.Unstack,
                    DeviceId = baseInstanceId,
                }, ModFeatures.SailwindRadio, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception e) { Warn("send guest unstack request", e); }
        }

        private static bool TryActionCode(string action, out byte code)
        {
            if (string.Equals(action, "Power", StringComparison.OrdinalIgnoreCase)) { code = 0; return true; }
            if (string.Equals(action, "PlayPause", StringComparison.OrdinalIgnoreCase)) { code = 1; return true; }
            if (string.Equals(action, "Previous", StringComparison.OrdinalIgnoreCase)) { code = 2; return true; }
            if (string.Equals(action, "Next", StringComparison.OrdinalIgnoreCase)) { code = 3; return true; }
            if (string.Equals(action, "Shuffle", StringComparison.OrdinalIgnoreCase)) { code = 4; return true; }
            code = 0;
            return false;
        }

        private static string ActionName(byte code)
        {
            switch (code)
            {
                case 0: return "Power";
                case 1: return "PlayPause";
                case 2: return "Previous";
                case 3: return "Next";
                case 4: return "Shuffle";
                default: return null;
            }
        }

        private static bool TryKnobCode(string mode, out byte code)
        {
            if (string.Equals(mode, "Volume", StringComparison.OrdinalIgnoreCase)) { code = 0; return true; }
            if (string.Equals(mode, "Master", StringComparison.OrdinalIgnoreCase)) { code = 1; return true; }
            if (string.Equals(mode, "Local", StringComparison.OrdinalIgnoreCase)) { code = 2; return true; }
            if (string.Equals(mode, "Bass", StringComparison.OrdinalIgnoreCase)) { code = 3; return true; }
            code = 0;
            return false;
        }

        private static string KnobName(byte code)
        {
            switch (code)
            {
                case 0: return "Volume";
                case 1: return "Master";
                case 2: return "Local";
                case 3: return "Bass";
                default: return null;
            }
        }

        private static string Clip(string value, int maxChars)
        {
            if (string.IsNullOrEmpty(value)) return "";
            return value.Length <= maxChars ? value : value.Substring(0, maxChars);
        }

        private static void Warn(string action, Exception e)
            => Plugin.Logger.ReportError("[RadioCompat] Could not " + action, e.InnerException ?? e, ref _faults);
    }
}
