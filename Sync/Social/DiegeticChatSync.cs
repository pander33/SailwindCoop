using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Diegetic Herald chat coordinator attached to <see cref="ShipItemScroll"/> items.
    /// Supports Dedicated WorldServer, Embedded Bubble Host, and P2P sessions without HUD chat windows:
    /// reading/scrolling via held <see cref="ShipItemScroll"/>, writing via Enter or <see cref="ShipItemInkSet"/>,
    /// and optional range/ink enforcement dictated by server policy.
    /// </summary>
    public sealed class DiegeticChatSync
    {
        private const float ProximityPollSeconds = 0.25f;
        private const float BadgePollSeconds = 0.50f;
        private const float SoundAlertCooldownSec = 2.0f;
        private const float DeskMaxDistanceSq = 3.2f * 3.2f;
        private const float InkNearbyRadiusSq = 8.0f * 8.0f;
        private const float TotemNearbyRadiusSq = 12.0f * 12.0f;

        /// <summary>Lock-free hot-path flag checked by Harmony prefixes on GameInput.</summary>
        public static volatile bool IsComposingFast;

        private readonly CoopNet _net;
        private readonly HeraldChatModel _model = new HeraldChatModel();
        private readonly HashSet<int> _heraldScrollIds = new HashSet<int>();
        private readonly Dictionary<int, HeraldScrollSurface> _surfaces = new Dictionary<int, HeraldScrollSurface>();
        private readonly Dictionary<int, GameObject> _unreadBadges = new Dictionary<int, GameObject>();
        private readonly List<ShipItem> _itemScratch = new List<ShipItem>(128);
        private readonly List<int> _deadIdsScratch = new List<int>(16);

        private ShipItemScroll _heldScroll;
        private ShipItemScroll _deskScroll;
        private bool _hasInkNearby;
        private bool _hasTotemNearby;
        private float _nextProximityAt;
        private float _nextBadgeAt;
        private float _lastAlertSoundAt = -99f;
        private bool _heraldHintShown;
        private uint _clientNonce;
        private int _composeStartFrame = -1;
        private int _escapeConsumedFrame = -1;
        private bool _wheelHandledThisFrame;
        private int _deskClosedAtFrame = -1;
        private GoPointer _cachedPointer;
        private ServerChatEngine _p2pHostEngine;

        public HeraldChatModel Model => _model;
        public bool IsComposing => _model.IsComposing;
        public bool ConsumedEscapeThisFrame => _escapeConsumedFrame == Time.frameCount;

        public DiegeticChatSync(CoopNet net)
        {
            _net = net;
        }

        public bool IsReadingHeraldActive
        {
            get
            {
                ShipItemScroll active = ResolveActiveHeraldScroll();
                return active != null && _heraldScrollIds.Contains(active.GetInstanceID());
            }
        }

        public bool IsHeraldScroll(ShipItemScroll scroll)
            => scroll != null && _heraldScrollIds.Contains(scroll.GetInstanceID());

        public void OnScrollPickup(ShipItemScroll scroll)
        {
            if (scroll == null || !scroll.sold || scroll.held == null) return;
            if (_deskScroll != null && _deskScroll != scroll)
            {
                CancelComposeInternal();
                CloseDeskScroll();
            }
            _heldScroll = scroll;
            if (_deskScroll == scroll)
                _deskScroll = null;

            if (!IsSessionMultiplayerReady()) return;

            if (IsHeraldScroll(scroll))
            {
                _model.MarkAllRead();
                _model.SnapToLatest();
                RefreshBadges(Time.unscaledTime);
                RenderActiveSurface();
            }
            else if (!_heraldHintShown && _model.ChatEnabled)
            {
                _heraldHintShown = true;
                if (Plugin.Cfg == null || Plugin.Cfg.HeraldChatToast.Value)
                    ShowDiegeticHint("Right-click scroll for Herald chat", 3.5f);
            }
        }

        public void OnScrollDrop(ShipItemScroll scroll)
        {
            if (scroll == null) return;
            if (_heldScroll == scroll)
            {
                CancelComposeInternal();
                _heldScroll = null;
            }
            if (_deskScroll == scroll)
            {
                CancelComposeInternal();
                _deskScroll = null;
            }
            if (_surfaces.TryGetValue(scroll.GetInstanceID(), out HeraldScrollSurface surface))
                surface.Hide(restoreManualPageIfHeld: false);
            RefreshBadges(Time.unscaledTime);
        }

        public bool TryHandleScrollAltActivate(ShipItemScroll scroll)
        {
            if (scroll == null || !scroll.sold || !IsSessionMultiplayerReady())
                return false;

            int id = scroll.GetInstanceID();
            bool isDeskClose = scroll.held == null && _deskScroll == scroll && _heraldScrollIds.Contains(id);
            if (scroll.held == null && !isDeskClose)
                return false;

            if (!IsHeraldScroll(scroll) && !_model.ChatEnabled && _model.EntryCount == 0)
                return false;

            if (isDeskClose || _heraldScrollIds.Contains(id))
            {
                _heraldScrollIds.Remove(id);
                if (ActiveComposeScroll() == scroll)
                    CancelComposeInternal();
                if (_deskScroll == scroll)
                {
                    _deskScroll = null;
                    _deskClosedAtFrame = Time.frameCount;
                }
                if (_surfaces.TryGetValue(id, out HeraldScrollSurface surface))
                    surface.Hide(restoreManualPageIfHeld: scroll.held != null);
                PlayParchmentLocalAndRemote();
                RefreshBadges(Time.unscaledTime);
                return true;
            }

            // Entering Herald mode on a held scroll.
            if (_deskScroll != null && _deskScroll != scroll)
                CloseDeskScroll();

            _heldScroll = scroll;
            _heraldScrollIds.Add(id);
            _model.MarkAllRead();
            _model.SnapToLatest();
            ProbeNearbyItems();
            RenderActiveSurface();
            RefreshBadges(Time.unscaledTime);
            PlayParchmentLocalAndRemote();
            return true;
        }

        public bool TryHandleInkAltActivate()
        {
            if (_deskScroll == null || !IsSessionMultiplayerReady())
                return false;
            int id = _deskScroll.GetInstanceID();
            if (!_heraldScrollIds.Contains(id))
                return false;
            CloseDeskScroll();
            _deskClosedAtFrame = Time.frameCount;
            PlayParchmentLocalAndRemote();
            RefreshBadges(Time.unscaledTime);
            return true;
        }

        public bool TryHandleInkClickOnScroll(ShipItemScroll scroll, ShipItemInkSet ink)
        {
            if (scroll == null || ink == null || !scroll.sold || !IsSessionMultiplayerReady())
                return false;
            if (!_model.ChatEnabled && _model.EntryCount == 0)
                return false;

            if (_heldScroll != null && _heldScroll != scroll)
                CancelComposeInternal();

            if (_deskScroll != null && _deskScroll != scroll)
                CloseDeskScroll();

            int id = scroll.GetInstanceID();
            _heraldScrollIds.Add(id);
            if (scroll.held == null)
                _deskScroll = scroll;
            else
                _heldScroll = scroll;

            _model.MarkAllRead();
            _model.SnapToLatest();
            ProbeNearbyItems();
            if (_model.ChatEnabled)
                BeginComposeInternal();
            else
                _model.SetNotice("Herald disabled by server.", Time.unscaledTime, 4f);
            RenderActiveSurface();
            RefreshBadges(Time.unscaledTime);
            PlayParchmentLocalAndRemote();
            return true;
        }

        public bool TryHandleScrollWheel(ShipItemScroll scroll, float input)
        {
            if (scroll == null || !scroll.sold || !IsSessionMultiplayerReady())
                return false;
            if (CoopBehaviour.Instance?.IsMoneyHandOffering == true)
                return false;
            if (!IsHeraldScroll(scroll))
                return false;
            if (scroll != _heldScroll && scroll != _deskScroll)
                return false;

            _wheelHandledThisFrame = true;
            HeraldScrollSurface surface = GetOrCreateSurface(scroll);
            if (surface != null)
                surface.EnsureCalibrated();
            int cols = surface != null ? surface.MaxCols : 32;
            int lines = surface != null ? surface.MaxLines : 9;

            if (input > 0.001f)
            {
                if (_model.ScrollPages(+1, cols, lines))
                {
                    PlayParchmentLocalAndRemote();
                    surface?.BounceArrow(up: true);
                    RenderActiveSurface();
                }
            }
            else if (input < -0.001f)
            {
                if (_model.ScrollPages(-1, cols, lines))
                {
                    PlayParchmentLocalAndRemote();
                    surface?.BounceArrow(up: false);
                    RenderActiveSurface();
                }
            }

            return true;
        }

        public void OnMessage(MsgType type, INetMessage msg, NetPeer fromPeer)
        {
            switch (type)
            {
                case MsgType.ChatHistory:
                    if (msg is ChatHistoryMsg hist && SessionGateway.IsFromServerOrHost(_net, fromPeer))
                    {
                        _model.ApplyHistory(
                            hist.ChatEnabled,
                            hist.PolicyFlags,
                            hist.LatestMessageId,
                            hist.MaxMessageChars,
                            hist.Entries,
                            IsReadingHeraldActive);
                        if (IsReadingHeraldActive)
                            RenderActiveSurface();
                        RefreshBadges(Time.unscaledTime);
                    }
                    break;

                case MsgType.ChatDeliver:
                    if (msg is ChatDeliverMsg deliver && SessionGateway.IsFromServerOrHost(_net, fromPeer))
                        ApplyIncomingClientMessage(deliver);
                    break;

                case MsgType.ChatSend:
                    if (msg is ChatSendMsg send && SessionGateway.IsP2PHost(_net))
                    {
                        uint senderNetId = _net.PlayerNetIdForPeer(fromPeer);
                        if (senderNetId == 0u || !_net.IsMemberReady(senderNetId)) return;
                        HandleP2PHostSubmit(send, senderNetId, fromPeer);
                    }
                    break;
            }
        }

        public void SendP2PBaseline(NetPeer targetPeer)
        {
            if (!SessionGateway.IsP2PHost(_net) || targetPeer == null) return;
            EnsureP2PEngine();
            uint viewerNetId = _net.PlayerNetIdForPeer(targetPeer);
            Vector3 viewerPos = Vector3.zero;
            bool hasViewerPos = viewerNetId != 0u && TryResolveP2PSenderRealPos(viewerNetId, out viewerPos);
            ChatHistoryMsg hist = _p2pHostEngine.BuildHistoryForViewer(
                Guid.Empty,
                viewerPos,
                hasViewerPos: hasViewerPos,
                limit: ChatHistoryMsg.MaxEntries);
            targetPeer.Send(hist, DeliveryMethod.ReliableOrdered);
        }

        public void Tick(float dt)
        {
            _ = dt;
            _wheelHandledThisFrame = false;
            IsComposingFast = _model.IsComposing;

            if (!IsSessionMultiplayerReady())
            {
                if (_model.IsComposing) CancelComposeInternal();
                if (_heldScroll != null || _deskScroll != null) HideAllSurfaces();
                return;
            }

            // Reconcile held / desk scroll lifecycles before reading input.
            if (_heldScroll != null && _heldScroll.held == null)
            {
                if (_surfaces.TryGetValue(_heldScroll.GetInstanceID(), out HeraldScrollSurface hs))
                    hs.Hide(restoreManualPageIfHeld: false);
                if (_model.IsComposing && _deskScroll == null)
                    CancelComposeInternal();
                _heldScroll = null;
            }

            if (_deskScroll != null)
            {
                Transform obs = GetLocalObserverTransform();
                bool validDesk = _deskScroll.sold && _deskScroll.held == null && _heraldScrollIds.Contains(_deskScroll.GetInstanceID()) &&
                                 obs != null && (_deskScroll.transform.position - obs.position).sqrMagnitude <= DeskMaxDistanceSq;
                if (!validDesk)
                    CloseDeskScroll();
            }

            ShipItemScroll active = ResolveActiveHeraldScroll();
            bool readingHerald = active != null && _heraldScrollIds.Contains(active.GetInstanceID());

            if (_model.IsComposing && (!readingHerald || !CanContinueComposing()))
                CancelComposeInternal();

            float now = Time.unscaledTime;
            if (readingHerald && now >= _nextProximityAt)
            {
                _nextProximityAt = now + ProximityPollSeconds;
                ProbeNearbyItems();
            }

            if (_model.IsComposing)
            {
                ReadComposeInput();
            }
            else if (readingHerald && CanStartComposing())
            {
                bool shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
                if (Input.GetKeyDown(KeyCode.Tab))
                {
                    if (shift) _model.ToggleViewFilter();
                    else _model.CycleChannel(_hasTotemNearby);
                }
                else if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter))
                {
                    ProbeNearbyItems();
                    if (!_model.ChatEnabled)
                    {
                        _model.SetNotice("Herald disabled by server.", now, 4f);
                    }
                    else if (_model.RequireInkSet && !_hasInkNearby)
                    {
                        _model.SetNotice("Need Ink Set nearby to write.", now, 4f);
                    }
                    else
                    {
                        BeginComposeInternal();
                    }
                }
            }

            if (readingHerald && active == _deskScroll && _heldScroll == null &&
                !GameState.inCursorMenu && !GameState.sleeping && GameState.inBed == null && !BoatCamera.on &&
                !CoopKeybinds.SuppressGameplayInput)
            {
                CoopBehaviour coop = CoopBehaviour.Instance;
                bool allowDeskInput = coop != null && !coop.ModalOverlayOpen && !coop.MenuTypingText && !coop.WorldGameplayPaused &&
                                      (coop.GameMenu == null || !coop.GameMenu.WorldMenuOpen) && !coop.IsMoneyHandOffering;
                if (allowDeskInput && _deskClosedAtFrame != Time.frameCount && !IsLocalPointerHoldingNonInkItem() && Input.GetMouseButtonDown(1))
                {
                    CloseDeskScroll();
                    _deskClosedAtFrame = Time.frameCount;
                    PlayParchmentLocalAndRemote();
                    RefreshBadges(now);
                    IsComposingFast = _model.IsComposing;
                    return;
                }
                if (allowDeskInput && !_wheelHandledThisFrame && !IsLocalPointerHoldingNonInkItem())
                {
                    float wheel = Input.GetAxis("Mouse ScrollWheel");
                    if (Mathf.Abs(wheel) > 0.001f)
                        TryHandleScrollWheel(_deskScroll, wheel);
                }
            }

            if (readingHerald)
            {
                _model.MarkAllRead();
                RenderActiveSurface();
            }

            if (now >= _nextBadgeAt)
            {
                _nextBadgeAt = now + BadgePollSeconds;
                RefreshBadges(now);
            }

            IsComposingFast = _model.IsComposing;
        }

        public void Clear()
        {
            CancelComposeInternal();
            _heraldScrollIds.Clear();
            HideAllSurfaces();
            DestroyAllSurfaces();
            DestroyAllBadges();
            _heldScroll = null;
            _deskScroll = null;
            _hasInkNearby = false;
            _hasTotemNearby = false;
            _heraldHintShown = false;
            _p2pHostEngine = null;
            _cachedPointer = null;
            _wheelHandledThisFrame = false;
            _model.Reset();
            IsComposingFast = false;
        }

        public void Dispose()
        {
            Clear();
            HeraldScrollAssets.DisposeStatic();
        }

        private void ApplyIncomingClientMessage(ChatDeliverMsg deliver)
        {
            if (deliver == null) return;
            uint localNetId = SessionGateway.LocalNetId(_net);
            bool reading = IsReadingHeraldActive;
            HeraldChatModel.IncomingOutcome outcome = _model.ApplyIncoming(
                deliver.IsNotice, deliver.Entry, localNetId, reading, Time.unscaledTime);

            if (reading)
                RenderActiveSurface();

            if (outcome == HeraldChatModel.IncomingOutcome.NewRemoteMessage)
            {
                bool isSelf = localNetId != 0u && deliver.Entry.SenderNetId == localNetId;
                if (!isSelf)
                    NotifyIncomingDispatch(deliver.Entry, reading);
            }
            RefreshBadges(Time.unscaledTime);
        }

        private void NotifyIncomingDispatch(ChatEntryDto entry, bool currentlyReading)
        {
            float now = Time.unscaledTime;
            bool soundAllowed = Plugin.Cfg == null || Plugin.Cfg.HeraldChatSound.Value;
            if (soundAllowed && now - _lastAlertSoundAt >= SoundAlertCooldownSec && HasOwnedScrollAvailable())
            {
                _lastAlertSoundAt = now;
                try { if (UISoundPlayer.instance != null) UISoundPlayer.instance.PlayParchmentSound(); } catch { }
            }

            bool toastAllowed = Plugin.Cfg == null || Plugin.Cfg.HeraldChatToast.Value;
            bool isServerAnnouncement = entry.Channel == (byte)ChatChannel.System && entry.SenderNetId == 0u;
            if (isServerAnnouncement && !currentlyReading)
            {
                CoopBehaviour.Instance?.ShowToast("Harbormaster: " + (entry.Text ?? ""), 8f);
                return;
            }

            if (toastAllowed && !currentlyReading)
            {
                string sender = string.IsNullOrEmpty(entry.SenderName) ? "Sailor" : entry.SenderName;
                if (entry.Channel == (byte)ChatChannel.System)
                    sender = "Harbormaster";
                ShowDiegeticHint("Herald: " + sender + " sent a dispatch", 3f);
            }
        }

        private void HandleP2PHostSubmit(ChatSendMsg req, uint senderNetId, NetPeer fromPeer)
        {
            EnsureP2PEngine();
            string senderName = ResolveP2PSenderName(senderNetId, fromPeer);
            bool hasSenderPos = TryResolveP2PSenderRealPos(senderNetId, out Vector3 realPos);
            Vector3 stampedPos = hasSenderPos ? realPos : new Vector3(float.NaN, 0f, float.NaN);
            int day = GameState.day;
            float tod = Sun.sun != null ? Sun.sun.globalTime : 10f;
            long utcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            Guid senderGuid = senderNetId == 0u
                ? Guid.Empty
                : new Guid(senderNetId, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

            if (!_p2pHostEngine.TrySubmitPlayerMessage(
                    senderGuid,
                    senderNetId,
                    senderName,
                    Guid.Empty,
                    stampedPos,
                    day,
                    tod,
                    req,
                    utcMs,
                    out ChatEntryDto entry,
                    out _,
                    out string rejectNotice))
            {
                var noticeMsg = new ChatDeliverMsg
                {
                    IsNotice = true,
                    Entry = new ChatEntryDto
                    {
                        GameDay = Math.Max(0, day),
                        GameTimeOfDay = ServerChatEngine.NormalizeTimeOfDay(tod),
                        SenderName = "Herald",
                        Channel = (byte)ChatChannel.System,
                        MediumKind = (byte)ChatMediumKind.ServerConsole,
                        Text = rejectNotice ?? "Message rejected.",
                    },
                };
                if (fromPeer == null)
                    ApplyIncomingClientMessage(noticeMsg);
                else
                    fromPeer.Send(noticeMsg, DeliveryMethod.ReliableOrdered);
                return;
            }

            var deliver = new ChatDeliverMsg { IsNotice = false, Entry = entry };
            if (entry.Channel == (byte)ChatChannel.Region)
            {
                ChatRegionKind senderRegion = (ChatRegionKind)entry.SenderRegion;
                uint[] readyIds = _net.ReadyClientIds();
                for (int i = 0; i < readyIds.Length; i++)
                {
                    uint targetId = readyIds[i];
                    if (targetId == senderNetId ||
                        (TryResolveP2PSenderRealPos(targetId, out Vector3 targetPos) &&
                         ServerChatEngine.IsRegionMessageVisibleTo(realPos, hasSenderPos, senderRegion, targetPos)))
                    {
                        _net.SendToPlayer(targetId, deliver, DeliveryMethod.ReliableOrdered);
                    }
                }
                uint hostId = SessionGateway.LocalNetId(_net);
                if (senderNetId == hostId ||
                    (TryResolveP2PSenderRealPos(hostId, out Vector3 hostPos) &&
                     ServerChatEngine.IsRegionMessageVisibleTo(realPos, hasSenderPos, senderRegion, hostPos)))
                {
                    ApplyIncomingClientMessage(deliver);
                }
            }
            else
            {
                _net.Broadcast(deliver, DeliveryMethod.ReliableOrdered);
                ApplyIncomingClientMessage(deliver);
            }
        }

        private void EnsureP2PEngine()
        {
            if (_p2pHostEngine != null) return;
            var p2pConfig = new ServerConfig
            {
                ChatEnabled = true,
                ChatPolicy = ServerConfig.ChatPolicyRelaxed,
                ChatShowSenderRegion = true,
                CrewMode = ServerConfig.CrewModeSingleCrew,
            };
            _p2pHostEngine = new ServerChatEngine(p2pConfig);
            _model.ConfigureLocalFallback(true, _p2pHostEngine.GetPolicyFlags());
        }

        private string ResolveP2PSenderName(uint netId, NetPeer fromPeer)
        {
            if (fromPeer == null)
                return Plugin.Cfg != null ? (Plugin.Cfg.PlayerName.Value ?? "Host") : "Host";
            if (_net != null)
            {
                foreach (SessionMemberInfo m in _net.RosterRaw)
                {
                    if (m.NetId == netId && !string.IsNullOrWhiteSpace(m.Name))
                        return m.Name;
                }
            }
            return "Crew";
        }

        private bool TryResolveP2PSenderRealPos(uint netId, out Vector3 realPos)
        {
            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop != null && coop.Players != null && coop.Players.TryGetPlacedPlayerRealPos(netId, out realPos))
                return true;
            realPos = Vector3.zero;
            return false;
        }

        private void ReadComposeInput()
        {
            if (Input.GetKeyDown(KeyCode.Escape))
            {
                CancelComposeInternal();
                _escapeConsumedFrame = Time.frameCount;
                RenderActiveSurface();
                return;
            }

            if (Input.GetKeyDown(KeyCode.Tab))
            {
                bool shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
                if (shift) _model.ToggleViewFilter();
                else _model.CycleChannel(_hasTotemNearby);
                RenderActiveSurface();
                return;
            }

            bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
            if (ctrl && Input.GetKeyDown(KeyCode.V))
                _model.Paste(GUIUtility.systemCopyBuffer);

            string typed = Input.inputString;
            if (string.IsNullOrEmpty(typed)) return;

            for (int i = 0; i < typed.Length; i++)
            {
                char c = typed[i];
                if (c == '\b')
                {
                    _model.Backspace();
                }
                else if (c == '\r' || c == '\n')
                {
                    if (_composeStartFrame == Time.frameCount)
                        continue;
                    SubmitDraft();
                    return;
                }
                else if (!char.IsControl(c))
                {
                    _model.AppendChar(c);
                }
            }
        }

        private void SubmitDraft()
        {
            if (!_model.TakeSubmitDraft(out string text))
            {
                IsComposingFast = false;
                RenderActiveSurface();
                return;
            }
            IsComposingFast = false;

            ProbeNearbyItems();
            ChatMediumKind medium = (_hasInkNearby && _hasTotemNearby) ? ChatMediumKind.ScrollWithInkAndTotem
                : _hasTotemNearby ? ChatMediumKind.ScrollWithTotem
                : _hasInkNearby ? ChatMediumKind.ScrollWithInk
                : ChatMediumKind.Scroll;
            ChatChannel channel = _model.EffectiveSendChannel(_hasTotemNearby);
            var req = new ChatSendMsg
            {
                Channel = (byte)channel,
                MediumKind = (byte)medium,
                ClientNonce = ++_clientNonce,
                Text = text,
            };

            if (SessionGateway.IsDedicatedPlaying)
            {
                CoopBehaviour.Instance.Dedicated.Send(req, DeliveryMethod.ReliableOrdered);
            }
            else if (SessionGateway.IsP2PHost(_net))
            {
                HandleP2PHostSubmit(req, SessionGateway.LocalNetId(_net), null);
            }
            else if (SessionGateway.IsConnected(_net))
            {
                _net.Broadcast(req, DeliveryMethod.ReliableOrdered);
            }

            _model.SnapToLatest();
            try { if (UISoundPlayer.instance != null) UISoundPlayer.instance.PlayWritingSound(); } catch { }
            PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.ChartWrite);
            RenderActiveSurface();
        }

        private void BeginComposeInternal()
        {
            _composeStartFrame = Time.frameCount;
            _model.BeginCompose();
            IsComposingFast = true;
        }

        private void CancelComposeInternal()
        {
            _model.CancelCompose();
            IsComposingFast = false;
        }

        private void CloseDeskScroll()
        {
            if (_deskScroll != null)
            {
                int id = _deskScroll.GetInstanceID();
                _heraldScrollIds.Remove(id);
                if (_surfaces.TryGetValue(id, out HeraldScrollSurface ds))
                    ds.Hide(restoreManualPageIfHeld: false);
            }
            if (_heldScroll == null)
                CancelComposeInternal();
            _deskScroll = null;
        }

        private ShipItemScroll ResolveActiveHeraldScroll()
        {
            if (_heldScroll != null && _heldScroll.held != null && _heraldScrollIds.Contains(_heldScroll.GetInstanceID()))
                return _heldScroll;
            if (_deskScroll != null && _deskScroll.held == null && _heraldScrollIds.Contains(_deskScroll.GetInstanceID()))
                return _deskScroll;
            return null;
        }

        private ShipItemScroll ActiveComposeScroll()
        {
            if (_heldScroll != null && _heldScroll.held != null) return _heldScroll;
            return _deskScroll;
        }

        private bool IsSessionMultiplayerReady()
        {
            CoopBehaviour coop = CoopBehaviour.Instance;
            return coop != null && coop.PlayingCoop;
        }

        private static bool CanStartComposing()
        {
            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop == null || !coop.PlayingCoop) return false;
            if (GameState.inBed != null || GameState.inCursorMenu) return false;
            if (coop.ModalOverlayOpen || coop.MenuTypingText || coop.IsMoneyHandOffering) return false;
            if (coop.GameMenu != null && coop.GameMenu.WorldMenuOpen) return false;
            if (CoopKeybinds.SuppressGameplayInput) return false;
            return true;
        }

        private static bool CanContinueComposing()
        {
            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop == null || !coop.PlayingCoop) return false;
            if (GameState.inBed != null || GameState.inCursorMenu) return false;
            if (coop.ModalOverlayOpen || coop.InternalMenuTypingText || ModApi.ModApiRuntime.AnyModTypingText ||
                coop.IsMoneyHandOffering || CoopKeybinds.SuppressGameplayInput) return false;
            if (coop.GameMenu != null && (coop.GameMenu.WorldMenuOpen || coop.GameMenu.Typing)) return false;
            return true;
        }

        private void RenderActiveSurface()
        {
            ShipItemScroll active = ResolveActiveHeraldScroll();
            if (active == null) return;
            HeraldScrollSurface surface = GetOrCreateSurface(active);
            if (surface == null) return;

            surface.EnsureCalibrated();
            float now = Time.unscaledTime;
            bool hasNotice = !string.IsNullOrEmpty(_model.NoticeText) && now <= _model.NoticeUntilSec;
            HeraldChatModel.FormattedHeraldPage formatted = _model.FormatPage(
                surface.MaxCols,
                surface.MaxLines,
                now,
                _hasInkNearby,
                _hasTotemNearby);
            surface.Show(deskMode: active == _deskScroll, formatted, _model.IsComposing, hasNotice);
        }

        private HeraldScrollSurface GetOrCreateSurface(ShipItemScroll scroll)
        {
            if (scroll == null) return null;
            int id = scroll.GetInstanceID();
            if (_surfaces.TryGetValue(id, out HeraldScrollSurface existing))
            {
                if (existing.IsValid)
                    return existing;
                existing.Destroy();
                _surfaces.Remove(id);
            }

            if (!HeraldScrollAssets.TryGetScrollParts(
                    scroll,
                    out Renderer pageRenderer,
                    out GameObject arrowUp,
                    out GameObject arrowDown,
                    out MeshFilter filter,
                    out Mesh openMesh,
                    out Mesh closedMesh))
            {
                return null;
            }

            var created = new HeraldScrollSurface(scroll, pageRenderer, arrowUp, arrowDown, filter, openMesh, closedMesh);
            _surfaces[id] = created;
            return created;
        }

        private void HideAllSurfaces()
        {
            foreach (HeraldScrollSurface surface in _surfaces.Values)
                surface.Hide(restoreManualPageIfHeld: true);
        }

        private void DestroyAllSurfaces()
        {
            foreach (HeraldScrollSurface surface in _surfaces.Values)
                surface.Destroy();
            _surfaces.Clear();
        }

        private void DestroyAllBadges()
        {
            foreach (GameObject go in _unreadBadges.Values)
            {
                if (go != null) UnityEngine.Object.Destroy(go);
            }
            _unreadBadges.Clear();
        }

        private void ProbeNearbyItems()
        {
            bool foundInk = false;
            bool foundTotem = false;

            GPButtonInventorySlot[] slots = GPButtonInventorySlot.inventorySlots;
            if (slots != null)
            {
                for (int i = 0; i < slots.Length; i++)
                {
                    GPButtonInventorySlot slot = slots[i];
                    if (slot == null || slot.currentItem == null) continue;
                    ShipItem item = slot.currentItem;
                    if (!item.sold) continue;
                    if (item is ShipItemInkSet) foundInk = true;
                    else if (item is ShipItemTotem && item.health > -1f) foundTotem = true;
                }
            }

            Transform observer = GetLocalObserverTransform();
            Transform localBoat = CoopBehaviour.Instance != null && CoopBehaviour.Instance.Players != null
                ? CoopBehaviour.Instance.Players.LocalBoat
                : null;

            ShipItemRegistry.Snapshot(_itemScratch);
            for (int i = 0; i < _itemScratch.Count; i++)
            {
                ShipItem item = _itemScratch[i];
                if (item == null || !item.sold) continue;

                bool isInk = item is ShipItemInkSet;
                bool isTotem = item is ShipItemTotem && item.health > -1f;
                if (!isInk && !isTotem) continue;

                bool sameBoat = localBoat != null && item.currentActualBoat == localBoat;
                bool nearPlayer = observer != null &&
                    (item.transform.position - observer.position).sqrMagnitude <= (isTotem ? TotemNearbyRadiusSq : InkNearbyRadiusSq);
                if (sameBoat || nearPlayer || (item.held != null && observer != null &&
                    (item.transform.position - observer.position).sqrMagnitude <= InkNearbyRadiusSq))
                {
                    if (isInk) foundInk = true;
                    if (isTotem) foundTotem = true;
                }
                if (foundInk && foundTotem) break;
            }

            _hasInkNearby = foundInk;
            _hasTotemNearby = foundTotem;
        }

        private bool HasOwnedScrollAvailable()
        {
            GPButtonInventorySlot[] slots = GPButtonInventorySlot.inventorySlots;
            if (slots != null)
            {
                for (int i = 0; i < slots.Length; i++)
                {
                    if (slots[i] != null && slots[i].currentItem is ShipItemScroll sc && sc.sold)
                        return true;
                }
            }

            Transform observer = GetLocalObserverTransform();
            Transform localBoat = CoopBehaviour.Instance != null && CoopBehaviour.Instance.Players != null
                ? CoopBehaviour.Instance.Players.LocalBoat
                : null;

            ShipItemRegistry.Snapshot(_itemScratch);
            for (int i = 0; i < _itemScratch.Count; i++)
            {
                if (!(_itemScratch[i] is ShipItemScroll scroll) || !scroll.sold) continue;
                if (scroll.held != null) return true;
                if (localBoat != null && scroll.currentActualBoat == localBoat) return true;
                if (observer != null && (scroll.transform.position - observer.position).sqrMagnitude <= 18f * 18f)
                    return true;
            }
            return false;
        }

        private GoPointer[] _cachedPointers;
        private float _nextPointerScanAt;

        private bool IsLocalPointerHoldingNonInkItem()
        {
            if (HelmVRCompat.TryGetHands(out GoPointer vrLeft, out GoPointer vrRight))
            {
                PickupableItem leftHeld = vrLeft != null ? vrLeft.GetHeldItem() : null;
                PickupableItem rightHeld = vrRight != null ? vrRight.GetHeldItem() : null;
                if ((leftHeld != null && !(leftHeld is ShipItemInkSet)) ||
                    (rightHeld != null && !(rightHeld is ShipItemInkSet)))
                    return true;
            }

            float now = Time.unscaledTime;
            bool needScan = _cachedPointers == null || _cachedPointers.Length == 0;
            if (!needScan)
            {
                for (int i = 0; i < _cachedPointers.Length; i++)
                {
                    if (_cachedPointers[i] == null) { needScan = true; break; }
                }
            }
            if (needScan && now >= _nextPointerScanAt)
            {
                _nextPointerScanAt = now + 2f;
                _cachedPointers = UnityEngine.Object.FindObjectsOfType<GoPointer>();
            }
            if (_cachedPointers != null)
            {
                for (int i = 0; i < _cachedPointers.Length; i++)
                {
                    GoPointer ptr = _cachedPointers[i];
                    if (ptr == null) continue;
                    PickupableItem held = ptr.GetHeldItem();
                    if (held != null && !(held is ShipItemInkSet))
                        return true;
                }
            }
            if (_cachedPointer == null)
                _cachedPointer = UnityEngine.Object.FindObjectOfType<GoPointer>();
            PickupableItem singleHeld = _cachedPointer != null ? _cachedPointer.GetHeldItem() : null;
            return singleHeld != null && !(singleHeld is ShipItemInkSet);
        }

        private void PruneDeadSurfaces()
        {
            if (_surfaces.Count == 0) return;
            _deadIdsScratch.Clear();
            foreach (var kv in _surfaces)
            {
                if (!kv.Value.IsValid)
                    _deadIdsScratch.Add(kv.Key);
            }
            for (int i = 0; i < _deadIdsScratch.Count; i++)
            {
                int id = _deadIdsScratch[i];
                _surfaces[id].Destroy();
                _surfaces.Remove(id);
                _heraldScrollIds.Remove(id);
            }
        }

        private void RefreshBadges(float now)
        {
            PruneDeadSurfaces();

            bool wantBadges = IsSessionMultiplayerReady() && _model.UnreadCount > 0;
            if (!wantBadges && _unreadBadges.Count == 0)
                return;

            var aliveScrolls = new HashSet<int>();
            Transform observer = GetLocalObserverTransform();
            Transform localBoat = CoopBehaviour.Instance != null && CoopBehaviour.Instance.Players != null
                ? CoopBehaviour.Instance.Players.LocalBoat
                : null;

            ShipItemRegistry.Snapshot(_itemScratch);
            Material badgeMat = wantBadges ? HeraldScrollAssets.EnsureBadgeMaterial() : null;

            for (int i = 0; i < _itemScratch.Count; i++)
            {
                if (!(_itemScratch[i] is ShipItemScroll scroll)) continue;
                int id = scroll.GetInstanceID();
                aliveScrolls.Add(id);

                bool inBeltOrCarrier = scroll.itemRigidbodyC != null && scroll.GetCurrentInventorySlot() >= 0;
                bool inContainer = scroll.itemRigidbodyC != null &&
                    (scroll.itemRigidbodyC.GetCurrentBox() != null || scroll.itemRigidbodyC.inStove);
                MeshRenderer baseRenderer = scroll.GetComponent<MeshRenderer>();
                bool hiddenVisual = !scroll.gameObject.activeInHierarchy ||
                    (baseRenderer != null && !baseRenderer.enabled);

                bool showOnThisScroll = wantBadges && scroll.sold && scroll.held == null && scroll != _deskScroll &&
                    !inBeltOrCarrier && !inContainer && !hiddenVisual;
                if (showOnThisScroll && localBoat != null && scroll.currentActualBoat != localBoat && observer != null)
                    showOnThisScroll = (scroll.transform.position - observer.position).sqrMagnitude <= 18f * 18f;

                if (!showOnThisScroll)
                {
                    if (_unreadBadges.TryGetValue(id, out GameObject existing) && existing != null && existing.activeSelf)
                        existing.SetActive(false);
                    continue;
                }

                if (!_unreadBadges.TryGetValue(id, out GameObject badge) || badge == null)
                {
                    badge = GameObject.CreatePrimitive(PrimitiveType.Cube);
                    badge.name = "SailwindCoop_HeraldUnreadSeal";
                    badge.layer = scroll.gameObject.layer;
                    Collider col = badge.GetComponent<Collider>();
                    if (col != null)
                    {
                        col.enabled = false;
                        UnityEngine.Object.Destroy(col);
                    }
                    badge.transform.SetParent(scroll.transform, false);
                    MeshFilter mf = scroll.GetComponent<MeshFilter>();
                    Vector3 pos = (mf != null && mf.sharedMesh != null)
                        ? mf.sharedMesh.bounds.center + new Vector3(0f, mf.sharedMesh.bounds.extents.y + 0.010f, 0f)
                        : new Vector3(0f, 0.035f, 0f);
                    badge.transform.localPosition = pos;
                    badge.transform.localScale = new Vector3(0.020f, 0.012f, 0.020f);
                    MeshRenderer mr = badge.GetComponent<MeshRenderer>();
                    if (mr != null && badgeMat != null)
                        mr.sharedMaterial = badgeMat;
                    _unreadBadges[id] = badge;
                }

                if (!badge.activeSelf)
                    badge.SetActive(true);
                float pulse = 1f + 0.14f * Mathf.Sin(now * 4.5f);
                badge.transform.localScale = new Vector3(0.020f * pulse, 0.012f * pulse, 0.020f * pulse);
            }

            _deadIdsScratch.Clear();
            foreach (int id in _unreadBadges.Keys)
            {
                if (!aliveScrolls.Contains(id) || _unreadBadges[id] == null)
                    _deadIdsScratch.Add(id);
            }
            for (int i = 0; i < _deadIdsScratch.Count; i++)
            {
                int id = _deadIdsScratch[i];
                if (_unreadBadges[id] != null) UnityEngine.Object.Destroy(_unreadBadges[id]);
                _unreadBadges.Remove(id);
            }
        }

        private static Transform GetLocalObserverTransform()
        {
            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop != null && coop.Players != null)
            {
                Transform body = coop.Players.ResolveLocalPlayerBodyNow();
                if (body != null) return body;
            }
            Camera cam = Camera.main;
            return cam != null ? cam.transform : null;
        }

        private static void PlayParchmentLocalAndRemote()
        {
            try { if (UISoundPlayer.instance != null) UISoundPlayer.instance.PlayParchmentSound(); } catch { }
            PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.ParchmentRustle);
        }

        private static void ShowDiegeticHint(string text, float durationSec)
        {
            if (string.IsNullOrEmpty(text)) return;
            try
            {
                if (NotificationUi.instance != null)
                {
                    NotificationUi.instance.ShowNotification(text, durationSec);
                    return;
                }
            }
            catch { }
            if (CoopBehaviour.Instance != null)
                CoopBehaviour.Instance.ShowToast(text, durationSec);
        }
    }
}
