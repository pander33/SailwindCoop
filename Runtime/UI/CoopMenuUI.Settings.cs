using System;
using SailwindCoop.Avatar;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    public sealed partial class CoopMenuUI
    {
        private const float StatusColumn = 76f, PingColumn = 58f, BoatColumn = 62f, KickColumn = 56f;

        private void DrawCrew()
        {
            if (_viewIsDedicated && _viewDedicatedPlaying && _viewCrewRoster != null)
            {
                if (GUILayout.Button(_teamsOpen ? "Back from Teams" : "Teams", _tab))
                {
                    _teamsOpen = !_teamsOpen;
                    _teamMenu.Cancel();
                }
                if (_teamsOpen) DrawDedicatedCrewSection(_viewCrewRoster);
                return;
            }

            GUILayout.BeginVertical(_card);
            GUILayout.BeginHorizontal();
            GUILayout.Label("CREW", _caption);
            GUILayout.FlexibleSpace();
            GUILayout.Label(_drawRoster.Length == 0 ? "" : _drawRoster.Length + (_drawRoster.Length == 1 ? " player" : " players"), _muted);
            GUILayout.EndHorizontal();

            if (_drawRoster.Length == 0)
            {
                GUILayout.Label(_viewCrewEmptyText, _muted);
                GUILayout.EndVertical();
                return;
            }

            GUILayout.BeginHorizontal(_row);
            GUILayout.Label("Player", _cellHead, GUILayout.MinWidth(40f), GUILayout.ExpandWidth(true));
            GUILayout.Label("Status", _cellHead, GUILayout.Width(StatusColumn));
            GUILayout.Label("Ping", _cellHead, GUILayout.Width(PingColumn));
            GUILayout.Label("Location", _cellHead, GUILayout.Width(BoatColumn));
            GUILayout.Label("", _cellHead, GUILayout.Width(KickColumn));
            GUILayout.EndHorizontal();

            for (int i = 0; i < _drawRoster.Length; i++)
            {
                SessionMemberInfo member = _drawRoster[i];
                GUILayout.BeginVertical(i % 2 == 0 ? _rowAlt : _row);
                GUILayout.BeginHorizontal();
                string tag = member.IsHost ? " (host)" : member.NetId == _viewMyNetId ? " (you)" : "";
                bool speaking = i < _drawVoiceSpeaking.Length && _drawVoiceSpeaking[i];
                string prefix = speaking ? "* " : "";
                GUILayout.Label(prefix + member.Name + tag, speaking ? _cellGood : _cell, GUILayout.MinWidth(40f), GUILayout.ExpandWidth(true));
                GUILayout.Label(MemberStateText(member.State), _cell, GUILayout.Width(StatusColumn));
                GUILayout.Label(PingText(member), PingStyle(member), GUILayout.Width(PingColumn));
                GUILayout.Label(BoatText(member.BoatIndex), _cell, GUILayout.Width(BoatColumn));

                bool canKick = _viewIsHost && !member.IsHost;
                if (canKick)
                {
                    bool confirming = _viewKickConfirmNetId == member.NetId;
                    if (GUILayout.Button(confirming ? "Sure?" : "Kick", confirming ? _dangerButton : _smallButton,
                                         GUILayout.Width(KickColumn - 4f), GUILayout.Height(20f)))
                    {
                        if (!confirming)
                        {
                            _kickConfirmNetId = member.NetId;
                            _kickConfirmUntil = Time.realtimeSinceStartup + 4f;
                        }
                        else
                        {
                            _net.DisconnectPlayer(member.NetId, "You were removed by the host");
                            _kickConfirmNetId = 0;
                            _status = member.Name + " removed";
                        }
                    }
                }
                else GUILayout.Label("", _cell, GUILayout.Width(KickColumn));
                GUILayout.EndHorizontal();

                if (member.NetId != 0 && member.NetId != _viewMyNetId)
                {
                    bool peerMuted = i < _drawVoiceMuted.Length && _drawVoiceMuted[i];
                    float peerVol = i < _drawVoicePeerVol.Length ? _drawVoicePeerVol[i] : 1f;
                    GUILayout.BeginHorizontal();
                    GUILayout.Space(8f);
                    GUILayout.Label("Voice", _muted, GUILayout.Width(42f));
                    if (GUILayout.Button(peerMuted ? "Muted" : "Mute", peerMuted ? _dangerButton : _smallButton,
                        GUILayout.Width(52f), GUILayout.Height(18f)))
                    {
                        _coop.Voice?.SetPeerMuted(member.NetId, !peerMuted);
                    }
                    GUILayout.Space(6f);
                    GUI.enabled = !peerMuted;
                    if (GUILayout.Button("-", _smallButton, GUILayout.Width(22f), GUILayout.Height(18f)))
                        _coop.Voice?.SetPeerVolume(member.NetId, CoopSettingsLogic.StepVolume(peerVol, -1, 2f));
                    GUILayout.Label(CoopSettingsLogic.FormatVolume(peerVol, 2f), _muted, GUILayout.Width(46f));
                    if (GUILayout.Button("+", _smallButton, GUILayout.Width(22f), GUILayout.Height(18f)))
                        _coop.Voice?.SetPeerVolume(member.NetId, CoopSettingsLogic.StepVolume(peerVol, +1, 2f));
                    GUI.enabled = true;
                    if (speaking)
                    {
                        GUILayout.Space(6f);
                        GUILayout.Label("speaking", _cellGood);
                    }
                    GUILayout.FlexibleSpace();
                    GUILayout.EndHorizontal();
                }
                GUILayout.EndVertical();
            }
            if (_viewUpdate.Length > 0) GUILayout.Label(_viewUpdate, _muted);
            GUILayout.EndVertical();
        }

        private GUIStyle PingStyle(SessionMemberInfo member)
        {
            if (member.IsHost || member.PingMs < 0) return _cell;
            return member.PingMs < 90 ? _cellGood : member.PingMs < 200 ? _cellWarn : _cellBad;
        }

        private static string PingText(SessionMemberInfo member)
        {
            if (member.IsHost) return "host";
            return member.PingMs < 0 ? "—" : member.PingMs + " ms";
        }

        private static string MemberStateText(MemberJoinState state)
        {
            switch (state)
            {
                case MemberJoinState.Handshaking: return "Handshake";
                case MemberJoinState.Queued: return "Waiting";
                case MemberJoinState.WaitingForResume: return "World paused";
                case MemberJoinState.ReceivingWorld: return "Receiving";
                case MemberJoinState.LoadingWorld: return "Loading";
                case MemberJoinState.Ready: return "Ready";
                case MemberJoinState.Failed: return "Failed";
                case MemberJoinState.CheckingMods: return "Mods";
                default: return "—";
            }
        }

        private static string BoatText(int boatIndex)
        {
            if (boatIndex < 0 || boatIndex == ushort.MaxValue) return "No boat";
            return "Boat " + boatIndex;
        }

        private void DrawTeleport()
        {
            GUI.enabled = _viewTeleportAvailable;
            if (GUILayout.Button("Teleport to boat", _button, GUILayout.Height(ButtonHeight + 2f)))
            {
                _coop.Teleport.Request();
                _status = "Teleporting to the boat";
            }
            GUI.enabled = true;
            if (_viewEmoteKeyLabel.Length > 0)
            {
                GUILayout.Space(4f);
                GUILayout.Label("Hold " + _viewEmoteKeyLabel + " in a session to open the gesture wheel.", _muted);
            }
            GUILayout.Space(6f);
        }

        private bool _modApiDetailsOpen;
        private string _modApiDetails;

        private void DrawSettings()
        {
            if (GUILayout.Button(_viewSettings ? "Settings   (hide)" : "Settings   (show)", _ghostButton, GUILayout.Height(26f)))
            {
                _settingsOpen = !_settingsOpen;
                if (!_settingsOpen)
                {
                    _coop.Voice?.SetMicTest(false);
                    CoopKeybinds.CancelCapture(KeyCaptureSource.CoopWindow, playSound: false);
                }
            }
            if (!_viewSettings) return;

            GUILayout.Space(4f);
            float half = Split(2);

            GUILayout.BeginVertical(_card);
            GUILayout.Label("PLAYER", _caption);
            GUILayout.BeginHorizontal();
            GUILayout.Label("Model: " + AvatarCatalog.DisplayNameFor(AvatarCatalog.CurrentSelection), _text);
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("Avatar", _button, GUILayout.Width(ButtonWidth), GUILayout.Height(FieldHeight)))
            {
                if (_mode == Mode.Offline) CommitEditedPlayerNameIfDirty();
                _coop.Voice?.SetMicTest(false);
                _coop.ToggleAvatarMenu();
            }
            GUILayout.EndHorizontal();
            GUILayout.EndVertical();

            GUILayout.BeginVertical(_card);
            GUILayout.Label("AUDIO & CONNECTION", _caption);
            DrawVolumeSlider("Crew sounds", _viewCrewVolume, Plugin.Cfg.CrewSoundsVolume);
            GUILayout.Space(2f);
            DrawVolumeSlider("Emote shouts", _viewEmoteVolume, Plugin.Cfg.EmoteVoiceVolume);
            GUILayout.Space(2f);
            DrawVolumeSlider("Crew music", _viewMusicVolume, Plugin.Cfg.CrewMusicVolume);
            GUILayout.Space(3f);
            GUILayout.BeginHorizontal();
            GUILayout.Label("Sound occlusion", _text, GUILayout.Width(104f));
            if (GUILayout.Button(_viewSoundOcclusion ? "ON" : "off", _viewSoundOcclusion ? _tabOn : _tab,
                                 GUILayout.Width(72f), GUILayout.Height(24f)))
                Plugin.Cfg.SoundOcclusion.Value = !_viewSoundOcclusion;
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
            GUILayout.Space(3f);
            GUILayout.BeginHorizontal();
            GUILayout.Label("Guest save slot", _text, GUILayout.Width(104f));
            GUI.enabled = _viewCanChangeSaveSlot;
            if (GUILayout.Button("<", _smallButton, GUILayout.Width(28f), GUILayout.Height(24f)))
                Plugin.Cfg.CoopSaveSlot.Value = CoopSettingsLogic.CycleSaveSlot(_viewSaveSlot, -1);
            GUILayout.Label(CoopSettingsLogic.FormatSaveSlot(_viewSaveSlot), _cell, GUILayout.Width(116f), GUILayout.Height(24f));
            if (GUILayout.Button(">", _smallButton, GUILayout.Width(28f), GUILayout.Height(24f)))
                Plugin.Cfg.CoopSaveSlot.Value = CoopSettingsLogic.CycleSaveSlot(_viewSaveSlot, +1);
            GUI.enabled = true;
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
            GUILayout.Space(3f);
            GUILayout.BeginHorizontal();
            GUILayout.Label("Auto-reconnect", _text, GUILayout.Width(104f));
            if (GUILayout.Button(_viewAutoReconnect ? "ON" : "off", _viewAutoReconnect ? _tabOn : _tab,
                                 GUILayout.Width(72f), GUILayout.Height(24f)))
                Plugin.Cfg.AutoReconnect.Value = !_viewAutoReconnect;
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
            GUILayout.Space(3f);
            GUILayout.BeginHorizontal();
            GUILayout.Label("Link warnings", _text, GUILayout.Width(104f));
            if (GUILayout.Button(_viewConnIndicator ? "ON" : "off", _viewConnIndicator ? _tabOn : _tab,
                                 GUILayout.Width(72f), GUILayout.Height(24f)))
                Plugin.Cfg.ConnectionIndicator.Value = !_viewConnIndicator;
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
            GUILayout.Space(3f);
            GUILayout.BeginHorizontal();
            GUILayout.Label("Host mode", _text, GUILayout.Width(104f));
            bool classicP2P = Plugin.Cfg.IsClassicP2PHostMode;
            GUI.enabled = _mode == Mode.Offline;
            if (GUILayout.Button(classicP2P ? "Classic P2P" : "Multi-ship", classicP2P ? _tab : _tabOn,
                                 GUILayout.Width(116f), GUILayout.Height(24f)))
                Plugin.Cfg.HostMode.Value = classicP2P ? CoopConfig.HostModeMultiShip : CoopConfig.HostModeClassicP2P;
            GUI.enabled = true;
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
            GUILayout.Space(3f);
            GUILayout.BeginHorizontal();
            GUILayout.Label("Auto-sync save", _text, GUILayout.Width(104f));
            bool autoSync = Plugin.Cfg.AutoSyncEmbeddedWorldOnStop.Value;
            if (GUILayout.Button(autoSync ? "ON" : "off", autoSync ? _tabOn : _tab,
                                 GUILayout.Width(72f), GUILayout.Height(24f)))
                Plugin.Cfg.AutoSyncEmbeddedWorldOnStop.Value = !autoSync;
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
            GUILayout.EndVertical();

            DrawVoiceSettings();
            DrawControlsSettings();

            GUILayout.BeginVertical(_card);
            GUILayout.BeginHorizontal();
            GUILayout.Label("MODS", _caption);
            GUILayout.FlexibleSpace();
#if !THUNDERSTORE
            GUI.enabled = _viewAllowModHosting;
            if (GUILayout.Button(_modSharing ? "Sharing: ON" : "Sharing: off", _modSharing ? _tabOn : _tab,
                                 GUILayout.Width(ButtonWidth), GUILayout.Height(22f)))
            {
                Plugin.Cfg.ShareMods.Value = !_modSharing;
                _status = !_modSharing
                    ? "Joining players can now download your mods"
                    : "Joining players can no longer download your mods";
            }
            GUI.enabled = true;
#endif
            GUILayout.EndHorizontal();
            GUILayout.Label(string.IsNullOrEmpty(_modView.Text) ? "Mods are compared with the host when you join." : _modView.Text, _muted);
            if (Event.current.type == EventType.Layout)
                _modApiDetails = _modApiDetailsOpen ? ModApi.ModApiRuntime.DescribeSession() : null;
            if (GUILayout.Button(_modApiDetails != null ? "Hide Mod API" : "Show Mod API", _ghostButton, GUILayout.Height(24f)))
                _modApiDetailsOpen = !_modApiDetailsOpen;
            if (_modApiDetails != null) GUILayout.Label(_modApiDetails, _muted);
            GUILayout.EndVertical();

            GUILayout.BeginVertical(_card);
            GUILayout.Label("DIAGNOSTICS", _caption);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(_viewOverlayVisible ? "Hide Status" : "Show Status", _button,
                                 GUILayout.Width(half), GUILayout.Height(ButtonHeight)))
                _coop.OverlayVisible = !_coop.OverlayVisible;
            if (GUILayout.Button(_logging ? "Logging: ON" : "Logging: off", _logging ? _primaryButton : _button,
                                 GUILayout.Width(half), GUILayout.Height(ButtonHeight)))
            {
                bool next = !_logging;
                Plugin.Logger.Enabled = next;
                Plugin.Cfg.EnableLogging.Value = next;   // persists to the config file
                _status = next
                    ? "Logging ON - reproduce the problem, then send BepInEx/LogOutput.log"
                    : "Logging off";
            }
            GUILayout.EndHorizontal();

            // Water dump: press on BOTH machines within a second or two, then diff the two files.
            // Deliberately not gated behind debug tools - it only reads state and writes one text
            // file, and it is the thing we ask a player to do when a boat looks wrong in the water.
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Export report", _button, GUILayout.Width(half), GUILayout.Height(ButtonHeight)))
                _status = CoopReport.Write(_coop);
            if (GUILayout.Button("Dump water state", _button, GUILayout.Width(half), GUILayout.Height(ButtonHeight)))
                _status = WaterDump.Write(_coop);
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUI.enabled = _debugTools;
            if (GUILayout.Button("Debug", _button, GUILayout.Width(half), GUILayout.Height(ButtonHeight)))
                _coop.ToggleDebugPanel();
            GUI.enabled = _viewCanExportWorld;
            if (GUILayout.Button("Export World Pack", _button, GUILayout.Width(half), GUILayout.Height(ButtonHeight)))
            {
                try
                {
                    byte[] raw = SaveTransferSync.ReadHostSaveBytes();
                    if (raw == null || raw.Length == 0)
                    {
                        _status = "No loaded world save to export";
                    }
                    else
                    {
                        string outDir = System.IO.Path.Combine(BepInEx.Paths.BepInExRootPath, "WorldServerPack");
                        string published = WorldPackExporter.PublishNewWorldPack(raw, outDir, "Sailwind Co-op World");
                        _status = "Exported world pack to BepInEx/" + System.IO.Path.GetFileName(published);
                    }
                }
                catch (System.Exception ex)
                {
                    _status = "World pack export failed: " + ex.Message;
                }
            }
            GUI.enabled = true;
            GUILayout.EndHorizontal();

            DrawWorldTransfer();

            GUILayout.Label(_logging
                ? "Logging is ON. Reproduce the problem, then send BepInEx/LogOutput.log."
                : "Logging is off. Turn it on BEFORE reproducing a problem - nothing is written to the log until you do.",
                _muted);
            GUILayout.Label(_debugTools ? "Debug tools are enabled." : "Debug tools require local opt-in and host or server operator access.", _muted);
            GUILayout.EndVertical();
        }

        private string _transferDigest;
        private string _transferSummary;
        private float _transferUntil;
        private bool _viewTransferLocal, _viewTransferConfirm, _transferOwnerCopy;

        private Guid ExistingTransferIdentity()
        {
            return _coop.Dedicated != null && _coop.Dedicated.TryGetCurrentSlotPlayerId(out Guid current)
                ? current : Guid.Empty;
        }

        private void DrawWorldTransfer()
        {
            bool local = _net.Role == Role.None && !_coop.IsDedicatedActive && !_coop.IsBubbleHosting &&
                !_coop.LeavingWorld && !_coop.SavingBeforeJoin && GameState.playing && !GameState.currentlyLoading &&
                !CoopSettingsLogic.IsDedicatedCoopSlot(SaveSlots.currentSlot);
            if (!local || Time.realtimeSinceStartup >= _transferUntil) _transferDigest = null;
            if (Event.current.type == EventType.Layout)
            {
                _viewTransferLocal = local;
                _viewTransferConfirm = _transferDigest != null;
            }
            if (!_viewTransferLocal) return;
            bool confirm = _viewTransferConfirm;
            if (confirm)
            {
                GUILayout.Label(_transferSummary, _muted);
                GUILayout.Label(_transferOwnerCopy
                    ? "Private copy: your personal balance, belt, needs, houses and supported missions. No other profiles or shared accounts."
                    : "New pilot at Neverdin, empty wallet. No profiles, missions, houses or item extras.", _muted);
                GUILayout.Label("Ships become owned. No mods, contracts, fixtures, drawings, scene state, weather, logs or dock tension. " +
                    "Experimental: no slot is replaced.", _muted);
            }
            if (!GUILayout.Button(confirm ? (_transferOwnerCopy ? "Create private .save copy" : "Create partial .save copy") : "Preview BepInEx/WorldTransfer.json",
                _button, GUILayout.Height(ButtonHeight))) return;
            if (!local || confirm != (_transferDigest != null)) return;
            try
            {
                if (!confirm)
                {
                    _transferSummary = PortableTransferAuthoring.Preview(ExistingTransferIdentity, out _transferDigest, out _transferOwnerCopy);
                    _transferUntil = Time.realtimeSinceStartup + 45f;
                    _status = "Review the transfer and omissions before creating a copy.";
                }
                else
                {
                    string approved = _transferDigest;
                    _transferDigest = null;
                    _status = PortableTransferAuthoring.Publish(approved, ExistingTransferIdentity);
                }
            }
            catch (Exception ex)
            {
                _transferDigest = null;
                _status = "Transfer refused: " + ex.Message;
            }
        }

        private void DrawVolumeSlider(string label, float current, BepInEx.Configuration.ConfigEntry<float> entry,
            float min = 0f, float max = 1f)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(label, _text, GUILayout.Width(104f));
            float clamped = Mathf.Clamp(current, min, max);
            float nextVol = GUILayout.HorizontalSlider(clamped, min, max, GUILayout.ExpandWidth(true));
            if (Mathf.Abs(nextVol - clamped) > 1e-4f)
            {
                float stepped;
                if (nextVol <= min + 0.0125f) stepped = min;
                else if (nextVol >= max - 0.0125f) stepped = max;
                else stepped = Mathf.Clamp(Mathf.Round(nextVol * 20f) / 20f, min, max);
                if (Mathf.Abs(stepped - current) > 1e-4f)
                    entry.Value = stepped;
            }
            string text = min <= 0.001f && clamped <= 0.005f ? "Muted" : Mathf.RoundToInt(clamped * 100f) + "%";
            GUILayout.Label(text, _muted, GUILayout.Width(46f));
            GUILayout.EndHorizontal();
        }

        private void DrawVoiceSettings()
        {
            GUILayout.BeginVertical(_card);
            GUILayout.BeginHorizontal();
            GUILayout.Label("VOICE CHAT", _caption);
            GUILayout.FlexibleSpace();
            string stateNote = !_viewVoiceCodecReady ? "codec error"
                : (!_viewVoiceEnabled && !_viewMicTestActive) ? "mic off"
                : _viewVoiceTransmitting ? "transmitting"
                : !_viewVoiceMicCapturing ? "idle"
                : (_viewVoiceRnnoise && _viewVoiceNativeRnnoise) ? "Opus + RNNoise"
                : "Opus + gate";
            GUILayout.Label(stateNote, _muted);
            GUILayout.EndHorizontal();

            GUILayout.Space(2f);
            GUILayout.BeginHorizontal();
            GUILayout.Label("Mic mode", _text, GUILayout.Width(104f));
            if (GUILayout.Button("Push-to-Talk", _viewVoiceEnabled && !_viewVoiceOpenMic ? _tabOn : _tab, GUILayout.Height(22f)))
            {
                GUIUtility.keyboardControl = 0;
                Plugin.Cfg.VoiceEnabled.Value = true;
                Plugin.Cfg.VoiceOpenMic.Value = false;
            }
            if (GUILayout.Button("Open Mic", _viewVoiceEnabled && _viewVoiceOpenMic ? _tabOn : _tab, GUILayout.Height(22f)))
            {
                GUIUtility.keyboardControl = 0;
                Plugin.Cfg.VoiceEnabled.Value = true;
                Plugin.Cfg.VoiceOpenMic.Value = true;
            }
            if (GUILayout.Button("Mic Off", !_viewVoiceEnabled ? _tabOn : _tab, GUILayout.Width(64f), GUILayout.Height(22f)))
            {
                GUIUtility.keyboardControl = 0;
                Plugin.Cfg.VoiceEnabled.Value = false;
            }
            GUILayout.EndHorizontal();

            GUILayout.Label("Keys: PTT [" + _viewPttKeyLabel + "]   Shout [" + _viewShoutKeyLabel + "]", _muted);
            GUILayout.Space(2f);
            DrawVolumeSlider("Crew voice", _viewVoiceVolume, Plugin.Cfg.CrewVoiceVolume, 0f, 2f);

            GUILayout.Space(2f);
            GUILayout.BeginHorizontal();
            GUILayout.Label("Microphone", _text, GUILayout.Width(104f));
            string devLabel = string.IsNullOrEmpty(_viewVoiceDevice) ? "Default" : _viewVoiceDevice;
            if (devLabel.Length > 22) devLabel = devLabel.Substring(0, 19) + "...";
            if (GUILayout.Button("<", _smallButton, GUILayout.Width(26f), GUILayout.Height(22f)))
            {
                GUIUtility.keyboardControl = 0;
                CycleMicDevice(-1);
            }
            GUILayout.Label(devLabel, _cell, GUILayout.ExpandWidth(true), GUILayout.Height(22f));
            if (GUILayout.Button(">", _smallButton, GUILayout.Width(26f), GUILayout.Height(22f)))
            {
                GUIUtility.keyboardControl = 0;
                CycleMicDevice(+1);
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(2f);
            GUILayout.BeginHorizontal();
            GUILayout.Label("Noise filter", _text, GUILayout.Width(104f));
            string rnLabel = !_viewVoiceRnnoise ? "off" : _viewVoiceNativeRnnoise ? "ON (RNNoise)" : "ON (Gate)";
            if (GUILayout.Button(rnLabel, _viewVoiceRnnoise ? _tabOn : _tab, GUILayout.Width(118f), GUILayout.Height(22f)))
            {
                GUIUtility.keyboardControl = 0;
                Plugin.Cfg.VoiceNoiseSuppression.Value = !_viewVoiceRnnoise;
            }
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();

            GUILayout.Space(2f);
            GUILayout.BeginHorizontal();
            GUILayout.Label("Avatar waves", _text, GUILayout.Width(104f));
            if (GUILayout.Button("Always", _viewVoiceVisualMode == CoopSettingsLogic.VoiceWavesAlways ? _tabOn : _tab, GUILayout.Height(22f)))
            {
                GUIUtility.keyboardControl = 0;
                Plugin.Cfg.VoiceVisualMode.Value = CoopSettingsLogic.VoiceWavesAlways;
            }
            if (GUILayout.Button("Shout only", _viewVoiceVisualMode == CoopSettingsLogic.VoiceWavesShoutOnly ? _tabOn : _tab, GUILayout.Height(22f)))
            {
                GUIUtility.keyboardControl = 0;
                Plugin.Cfg.VoiceVisualMode.Value = CoopSettingsLogic.VoiceWavesShoutOnly;
            }
            if (GUILayout.Button("Off", _viewVoiceVisualMode == CoopSettingsLogic.VoiceWavesOff ? _tabOn : _tab, GUILayout.Width(48f), GUILayout.Height(22f)))
            {
                GUIUtility.keyboardControl = 0;
                Plugin.Cfg.VoiceVisualMode.Value = CoopSettingsLogic.VoiceWavesOff;
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(2f);
            DrawVolumeSlider("Mic gain", _viewVoiceMicGain, Plugin.Cfg.VoiceMicGain, 0.2f, 3.0f);
            GUILayout.Space(2f);
            DrawVolumeSlider("Open-mic gate", _viewVoiceVad, Plugin.Cfg.VoiceVadThreshold, 0.05f, 0.9f);

            GUILayout.Space(3f);
            GUILayout.BeginHorizontal();
            GUILayout.Label(_viewVoiceOpenMic ? "Voice / gate" : "Input level", _text, GUILayout.Width(104f));
            Rect meterBg = GUILayoutUtility.GetRect(80f, 14f, GUILayout.ExpandWidth(true));
            if (Event.current.type == EventType.Repaint)
            {
                Color prev = GUI.color;
                GUI.color = new Color(0.12f, 0.16f, 0.22f, 0.9f);
                GUI.DrawTexture(meterBg, _lineTex, ScaleMode.StretchToFill);
                float fill = Mathf.Clamp01(_viewVoiceOpenMic ? _viewVoiceVadProb : _viewVoiceLevel);
                if (fill > 0.005f)
                {
                    GUI.color = _viewVoiceTransmitting
                        ? new Color(0.30f, 0.85f, 0.45f, 1f)
                        : new Color(0.75f, 0.78f, 0.45f, 1f);
                    GUI.DrawTexture(new Rect(meterBg.x + 1f, meterBg.y + 1f, (meterBg.width - 2f) * fill, meterBg.height - 2f),
                        _lineTex, ScaleMode.StretchToFill);
                }
                if (_viewVoiceOpenMic)
                {
                    float tx = meterBg.x + (meterBg.width - 2f) * Mathf.Clamp01(_viewVoiceVad);
                    GUI.color = new Color(1f, 0.92f, 0.35f, 0.9f);
                    GUI.DrawTexture(new Rect(tx, meterBg.y, 2f, meterBg.height), _lineTex, ScaleMode.StretchToFill);
                }
                GUI.color = prev;
            }
            GUILayout.Space(6f);
            GUI.enabled = _viewVoiceCodecReady || _viewMicTestActive;
            if (GUILayout.Button(_viewMicTestActive ? "Stop Test" : "Test Mic", _viewMicTestActive ? _dangerButton : _smallButton,
                GUILayout.Width(76f), GUILayout.Height(22f)))
            {
                GUIUtility.keyboardControl = 0;
                _coop.Voice?.SetMicTest(!_viewMicTestActive);
            }
            GUI.enabled = true;
            GUILayout.EndHorizontal();

            if (_viewVoiceError.Length > 0)
                GUILayout.Label("Voice: " + _viewVoiceError, _error);

            GUILayout.EndVertical();
        }

        private void CycleMicDevice(int delta)
        {
            string[] devices = _viewVoiceDevices;
            int total = 1 + (devices != null ? devices.Length : 0);
            int curIdx = 0;
            if (!string.IsNullOrEmpty(_viewVoiceDevice) && devices != null)
            {
                for (int i = 0; i < devices.Length; i++)
                {
                    if (string.Equals(devices[i], _viewVoiceDevice, StringComparison.Ordinal))
                    {
                        curIdx = i + 1;
                        break;
                    }
                }
            }
            int nextIdx = (curIdx + delta) % total;
            if (nextIdx < 0) nextIdx += total;
            Plugin.Cfg.VoiceInputDevice.Value = nextIdx == 0 ? "" : devices[nextIdx - 1];
        }

        private void DrawControlsSettings()
        {
            GUILayout.BeginVertical(_card);
            if (GUILayout.Button(_viewControlsOpen ? "Controls   (hide)" : "Controls   (show)", _ghostButton, GUILayout.Height(24f)))
            {
                _controlsOpen = !_controlsOpen;
                if (!_controlsOpen) CoopKeybinds.CancelCapture(KeyCaptureSource.CoopWindow);
            }
            if (!_viewControlsOpen || _viewKeyLabels == null)
            {
                GUILayout.EndVertical();
                return;
            }

            CoopKeybindEntry[] entries = CoopKeybinds.Entries;
            GUILayout.Space(4f);
            string lastModGuid = null;
            for (int i = 0; i < entries.Length && i < _viewKeyLabels.Length; i++)
            {
                if (entries[i].IsModEntry && !string.Equals(entries[i].ModGuid, lastModGuid, StringComparison.OrdinalIgnoreCase))
                {
                    lastModGuid = entries[i].ModGuid;
                    GUILayout.Space(4f);
                    GUILayout.Label(entries[i].ModDisplayName.ToUpperInvariant(), _caption);
                }
                int index = i;
                bool active = _viewKeyCaptureIndex == i;
                string conflict = _viewKeyConflicts[i];
                GUILayout.BeginHorizontal();
                GUILayout.Label(entries[i].Label, _text, GUILayout.Width(148f));
                string btnText = active ? "Press key..." : _viewKeyLabels[i];
                if (GUILayout.Button(btnText, active ? _primaryButton : _button, GUILayout.ExpandWidth(true), GUILayout.Height(24f)))
                {
                    GUIUtility.keyboardControl = 0;
                    if (active) CoopKeybinds.CancelCapture(KeyCaptureSource.CoopWindow);
                    else CoopKeybinds.BeginCapture(index, KeyCaptureSource.CoopWindow);
                }
                GUI.enabled = entries[i].AllowNone && _viewKeyLabels[i] != "---";
                if (GUILayout.Button("x", _smallButton, GUILayout.Width(28f), GUILayout.Height(24f)))
                {
                    GUIUtility.keyboardControl = 0;
                    CoopKeybinds.ClearKey(index);
                }
                GUI.enabled = true;
                GUILayout.EndHorizontal();
                if (!active && !string.IsNullOrEmpty(conflict))
                    GUILayout.Label("   " + conflict, _notice);
                GUILayout.Space(2f);
            }

            GUILayout.Space(3f);
            GUILayout.BeginHorizontal();
            GUILayout.Label("Esc: cancel | Backspace/Del: clear", _muted);
            if (GUILayout.Button("Reset defaults", _smallButton, GUILayout.Width(116f), GUILayout.Height(24f)))
            {
                GUIUtility.keyboardControl = 0;
                CoopKeybinds.ResetAllToDefaults();
            }
            GUILayout.EndHorizontal();
            GUILayout.EndVertical();
        }

        private readonly TeamMenu _teamMenu = new TeamMenu();
        private bool _teamsOpen;

        private float _nextOnlineRosterRefreshAt;

        private static string RosterPing(ushort pingMs)
            => pingMs == OnlinePlayerEntryDto.UnknownPing ? "Ping: —" : pingMs + " ms";

        private void DrawDedicatedCrewSection(CrewRosterStateMsg roster)
        {
            if (Time.unscaledTime >= _nextOnlineRosterRefreshAt)
            {
                _nextOnlineRosterRefreshAt = Time.unscaledTime + 10f;
                _coop.Dedicated?.SendCrewAction(new CrewActionRequestMsg { Action = CrewActionKind.RefreshOnlineRoster });
            }
            CrewMemberDto[] members = roster.Members ?? Array.Empty<CrewMemberDto>();
            CrewInviteDto[] invites = roster.PendingInvites ?? Array.Empty<CrewInviteDto>();
            OnlinePlayerEntryDto[] onlinePlayers = roster.OnlinePlayers ?? Array.Empty<OnlinePlayerEntryDto>();
            bool isSingleMode = roster.CrewMode == 1;
            bool isLeader = roster.LeaderPlayerId == Guid.Empty || roster.LeaderPlayerId == roster.LocalPlayerId;
            bool sharedTreasuryActive = roster.UseSharedTreasury && (isSingleMode || !roster.IsSoloCrew || members.Length > 1);

            GUILayout.BeginVertical(_card);
            GUILayout.BeginHorizontal();
            GUILayout.Label("CREW", _caption);
            GUILayout.FlexibleSpace();
            GUILayout.Label(isSingleMode ? "Single Server Crew" : (roster.IsSoloCrew ? "Solo" : roster.CrewName), _muted);
            GUILayout.EndHorizontal();
            _teamMenu.Sync(roster);
            bool confirming = _teamMenu.Confirming;
            if (confirming) GUILayout.Label(_teamMenu.Prompt(roster), _text);
            foreach (var choice in _teamMenu.Options(roster))
            {
                if (choice.Request == null && !confirming) GUILayout.Label(choice.Label, _muted);
                else if (GUILayout.Button(choice.Label, _smallButton))
                    _teamMenu.Choose(_coop.Dedicated, roster, choice);
            }
            if (confirming)
            {
                GUILayout.EndVertical();
                return;
            }

            GUILayout.Label(
                isSingleMode
                    ? "Mode: Single Server Crew  |  Fleet & Treasury shared"
                    : "Mode: Solo / Dynamic Teams" + (roster.IsSoloCrew ? "  |  Status: Independent Sailor" : "  |  Team: " + roster.CrewName),
                _muted);

            if (sharedTreasuryActive)
            {
                GUILayout.Label("Shared Treasury: " + FormatCurrencySummary(roster.Treasury), _cellGood);
            }
            else
            {
                GUILayout.Label("Personal Wallet: " + FormatCurrencySummary(roster.PersonalCurrencies), _text);
            }

            if (HasAnyPositiveCurrency(roster.PersonalReserve))
            {
                GUILayout.Space(2f);
                GUILayout.Label("Protected Personal Reserve: " + FormatCurrencySummary(roster.PersonalReserve), _text);
                if (sharedTreasuryActive)
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.Label("Deposit to Treasury:", _muted, GUILayout.Width(132f));
                    for (int c = 0; c < 4; c++)
                    {
                        int reserveAmt = roster.PersonalReserve != null && c < roster.PersonalReserve.Length ? roster.PersonalReserve[c] : 0;
                        if (reserveAmt <= 0) continue;
                        string sym = SafeCurrencyLabel(c);
                        int regIdx = c;
                        if (GUILayout.Button("+" + reserveAmt + " " + sym, _smallButton, GUILayout.Height(20f)))
                        {
                            _coop.Dedicated?.SendCrewAction(new CrewActionRequestMsg
                            {
                                Action = CrewActionKind.DepositToTreasury,
                                CurrencyRegion = (byte)regIdx,
                                Amount = reserveAmt,
                            });
                            _status = "Deposited reserve to crew treasury";
                        }
                    }
                    GUILayout.FlexibleSpace();
                    GUILayout.EndHorizontal();
                }
            }

            if (!isSingleMode && sharedTreasuryActive && isLeader && HasAnyPositiveCurrency(roster.Treasury))
            {
                GUILayout.Space(2f);
                GUILayout.BeginHorizontal();
                GUILayout.Label("Withdraw to Reserve:", _muted, GUILayout.Width(132f));
                for (int c = 0; c < 4; c++)
                {
                    int treasAmt = roster.Treasury != null && c < roster.Treasury.Length ? roster.Treasury[c] : 0;
                    if (treasAmt <= 0) continue;
                    string sym = SafeCurrencyLabel(c);
                    int regIdx = c;
                    if (GUILayout.Button("-" + treasAmt + " " + sym, _smallButton, GUILayout.Height(20f)))
                    {
                        _coop.Dedicated?.SendCrewAction(new CrewActionRequestMsg
                        {
                            Action = CrewActionKind.WithdrawFromTreasury,
                            CurrencyRegion = (byte)regIdx,
                            Amount = treasAmt,
                        });
                        _status = "Withdrew treasury currency to reserve";
                    }
                }
                GUILayout.FlexibleSpace();
                GUILayout.EndHorizontal();
            }

            // Members table with per-peer Voice controls
            GUILayout.Space(4f);
            for (int i = 0; i < members.Length; i++)
            {
                CrewMemberDto m = members[i];
                if (m == null) continue;
                bool isSelf = m.PlayerId == roster.LocalPlayerId;
                bool speaking = i < _viewDedMemberSpeaking.Length && _viewDedMemberSpeaking[i];
                GUILayout.BeginVertical(i % 2 == 0 ? _rowAlt : _row);
                GUILayout.BeginHorizontal();
                string tags = (m.IsLeader && !roster.IsSoloCrew ? " [Leader]" : "") + (isSelf ? " (you)" : "");
                string prefix = speaking ? "* " : "";
                GUILayout.Label(prefix + m.Name + tags, speaking ? _cellGood : _cell, GUILayout.MinWidth(40f), GUILayout.ExpandWidth(true));
                ushort ping = OnlinePlayerEntryDto.UnknownPing;
                if (m.Online)
                    for (int j = 0; j < onlinePlayers.Length; j++)
                        if (onlinePlayers[j]?.PlayerId == m.PlayerId) { ping = onlinePlayers[j].PingMs; break; }
                GUILayout.Label(m.Online ? RosterPing(ping) : "Offline", m.Online ? _cellGood : _muted, GUILayout.Width(65f));
                GUILayout.Label(m.AboardBoatIndex > 0 ? "Boat #" + m.AboardBoatIndex : "Shore", _cell, GUILayout.Width(68f));

                if (!isSingleMode && !roster.IsSoloCrew && isLeader && !isSelf)
                {
                    if (GUILayout.Button("Promote", _smallButton, GUILayout.Width(60f), GUILayout.Height(20f)))
                    {
                        _coop.Dedicated?.SendCrewAction(new CrewActionRequestMsg
                        {
                            Action = CrewActionKind.PromoteLeader,
                            TargetPlayerId = m.PlayerId,
                        });
                    }
                    if (GUILayout.Button("Kick", _dangerButton, GUILayout.Width(44f), GUILayout.Height(20f)))
                    {
                        _coop.Dedicated?.SendCrewAction(new CrewActionRequestMsg
                        {
                            Action = CrewActionKind.KickMember,
                            TargetPlayerId = m.PlayerId,
                        });
                    }
                }
                GUILayout.EndHorizontal();

                if (!string.IsNullOrEmpty(m.LocationHint))
                    GUILayout.Label("  " + m.LocationHint, _muted);

                if (m.Online && m.OnlineNetId != 0u && !isSelf &&
                    i < _viewDedMemberMuted.Length && i < _viewDedMemberVol.Length)
                {
                    DrawPeerVoiceControls(m.OnlineNetId, _viewDedMemberMuted[i], _viewDedMemberVol[i], speaking);
                }
                GUILayout.EndVertical();
            }

            // Solo / Team management actions
            if (!isSingleMode)
            {
                GUILayout.Space(4f);
                if (roster.IsSoloCrew)
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.Label("Team Name", _muted, GUILayout.Width(74f));
                    GUI.SetNextControlName("CoopMenuField_CrewName");
                    _crewNameInput = GUILayout.TextField(_crewNameInput ?? "", 40, _textField, GUILayout.Height(FieldHeight));
                    GUILayout.EndHorizontal();
                    GUILayout.BeginHorizontal();
                    if (GUILayout.Button(_crewSharedWanted ? "Shared Treasury: ON" : "Shared Treasury: off",
                        _crewSharedWanted ? _tabOn : _tab, GUILayout.Width(160f), GUILayout.Height(24f)))
                    {
                        _crewSharedWanted = !_crewSharedWanted;
                    }
                    GUILayout.FlexibleSpace();
                    if (GUILayout.Button("Form Crew", _primaryButton, GUILayout.Width(104f), GUILayout.Height(24f)))
                    {
                        _coop.Dedicated?.SendCrewAction(new CrewActionRequestMsg
                        {
                            Action = CrewActionKind.CreateOrRename,
                            TextArg = _crewNameInput ?? "",
                            BoolArg = _crewSharedWanted,
                        });
                        _status = "Crew formed";
                    }
                    GUILayout.EndHorizontal();
                }
                else
                {
                    if (isLeader)
                    {
                        GUILayout.BeginHorizontal();
                        GUILayout.Label("Rename", _muted, GUILayout.Width(58f));
                        GUI.SetNextControlName("CoopMenuField_CrewName");
                        _crewNameInput = GUILayout.TextField(_crewNameInput ?? "", 40, _textField, GUILayout.Height(FieldHeight));
                        if (GUILayout.Button("Save", _smallButton, GUILayout.Width(54f), GUILayout.Height(FieldHeight)))
                        {
                            _coop.Dedicated?.SendCrewAction(new CrewActionRequestMsg
                            {
                                Action = CrewActionKind.CreateOrRename,
                                TextArg = _crewNameInput ?? "",
                                BoolArg = roster.UseSharedTreasury,
                            });
                        }
                        GUILayout.EndHorizontal();
                    }
                    GUILayout.BeginHorizontal();
                    if (isLeader && GUILayout.Button(roster.UseSharedTreasury ? "Shared Treasury: ON" : "Shared Treasury: off",
                        roster.UseSharedTreasury ? _tabOn : _tab, GUILayout.Width(166f), GUILayout.Height(24f)))
                    {
                        _coop.Dedicated?.SendCrewAction(new CrewActionRequestMsg
                        {
                            Action = CrewActionKind.SetSharedTreasury,
                            BoolArg = !roster.UseSharedTreasury,
                        });
                    }
                    GUILayout.FlexibleSpace();
                    if (GUILayout.Button("Leave Crew", _dangerButton, GUILayout.Width(104f), GUILayout.Height(24f)))
                    {
                        _teamMenu.Choose(_coop.Dedicated, roster, new TeamMenu.Choice("Leave team",
                            new CrewActionRequestMsg { Action = CrewActionKind.LeaveToSolo }));
                    }
                    GUILayout.EndHorizontal();
                }
            }

            // Pending invites
            if (!isSingleMode && roster.IsSoloCrew && invites.Length > 0)
            {
                GUILayout.Space(6f);
                GUILayout.Label("PENDING INVITES", _caption);
                for (int i = 0; i < invites.Length; i++)
                {
                    CrewInviteDto inv = invites[i];
                    if (inv == null) continue;
                    GUILayout.BeginHorizontal(_row);
                    GUILayout.Label(inv.FromPlayerName + " -> " + inv.CrewName +
                        (inv.UseSharedTreasury ? " [Shared]" : " [Split]"), _text, GUILayout.ExpandWidth(true));
                    if (GUILayout.Button("Accept", _primaryButton, GUILayout.Width(60f), GUILayout.Height(22f)))
                    {
                        _teamMenu.Choose(_coop.Dedicated, roster, new TeamMenu.Choice("Join " + inv.CrewName,
                            new CrewActionRequestMsg { Action = CrewActionKind.AcceptInvite, InviteId = inv.InviteId }));
                    }
                    if (GUILayout.Button("Decline", _smallButton, GUILayout.Width(60f), GUILayout.Height(22f)))
                    {
                        _coop.Dedicated?.SendCrewAction(new CrewActionRequestMsg
                        {
                            Action = CrewActionKind.DeclineInvite,
                            InviteId = inv.InviteId,
                        });
                    }
                    GUILayout.EndHorizontal();
                }
            }

            if (roster.CanClaimStarterBoat)
            {
                GUILayout.Space(6f);
                GUILayout.Label("STARTER BOAT", _caption);
                GUILayout.BeginVertical(_rowAlt);
                GUILayout.BeginHorizontal();
                GUILayout.Label("Free starter boat available at Neverdin, Crab Beach, or Siren Song", _muted, GUILayout.ExpandWidth(true));
                if (GUILayout.Button("Claim Starter Boat", _primaryButton, GUILayout.Width(134f), GUILayout.Height(24f)))
                {
                    _coop.Dedicated?.SendCrewAction(new CrewActionRequestMsg
                    {
                        Action = CrewActionKind.ClaimStarterBoat,
                    });
                    _status = "Requesting starter boat at nearby starter port...";
                }
                GUILayout.EndHorizontal();
                GUILayout.EndVertical();
            }

            // Crew Fleet + Cross-Bubble Join Vessel + Rename / Transfer / Sell
            if (_viewOwnedBoats.Length > 0)
            {
                bool canManageFleet = isSingleMode || isLeader;
                bool canMutateMultiBoat = canManageFleet && _viewOwnedBoats.Length >= 2;
                GUILayout.Space(6f);
                GUILayout.Label("CREW FLEET", _caption);
                for (int i = 0; i < _viewOwnedBoats.Length; i++)
                {
                    BoatCrewOwnerDto boat = _viewOwnedBoats[i];
                    if (boat == null) continue;
                    GUILayout.BeginVertical(i % 2 == 0 ? _rowAlt : _row);
                    GUILayout.BeginHorizontal();
                    string boatTitle = !string.IsNullOrEmpty(boat.VesselName)
                        ? boat.VesselName
                        : WorldServer.WorldServerHost.DescribeBoatSceneIndex(boat.PrefabIndex);
                    GUILayout.Label(boatTitle + " (#" + boat.BoatIndex + ")", _text, GUILayout.ExpandWidth(true));
                    if (roster.AllowCrewVesselTeleport && (isSingleMode || !boat.PrivateControls || boat.IsPersonalOwner) &&
                        GUILayout.Button("Join", _smallButton, GUILayout.Width(44f), GUILayout.Height(22f)))
                    {
                        _coop.Dedicated?.SendCrewAction(new CrewActionRequestMsg
                        {
                            Action = CrewActionKind.TeleportToCrewVessel,
                            TargetVesselId = boat.VesselId,
                        });
                        _status = "Requested join to vessel #" + boat.BoatIndex;
                    }
                    if (canManageFleet &&
                        GUILayout.Button("Rename", _smallButton, GUILayout.Width(58f), GUILayout.Height(22f)))
                    {
                        if (_renameBoatIndex == boat.BoatIndex)
                        {
                            _renameBoatIndex = 0;
                        }
                        else
                        {
                            _renameBoatIndex = boat.BoatIndex;
                            _renameBoatInput = boat.VesselName ?? "";
                            _transferBoatIndex = 0;
                        }
                    }
                    if (canMutateMultiBoat && !isSingleMode &&
                        GUILayout.Button("Transfer", _smallButton, GUILayout.Width(64f), GUILayout.Height(22f)))
                    {
                        _transferBoatIndex = _transferBoatIndex == boat.BoatIndex ? (ushort)0 : boat.BoatIndex;
                        if (_transferBoatIndex != 0) _renameBoatIndex = 0;
                    }
                    if (canMutateMultiBoat && boat.SellRefundGold > 0)
                    {
                        bool confirmingSell = _viewSellConfirmBoatIndex == boat.BoatIndex;
                        if (confirmingSell)
                        {
                            if (GUILayout.Button("Confirm +" + boat.SellRefundGold + "G", _dangerButton, GUILayout.Width(104f), GUILayout.Height(22f)))
                            {
                                _coop.Dedicated?.SendCrewAction(new CrewActionRequestMsg
                                {
                                    Action = CrewActionKind.SellVessel,
                                    TargetVesselId = boat.VesselId,
                                    TargetBoatIndex = boat.BoatIndex,
                                });
                                _sellConfirmBoatIndex = 0;
                                _status = "Selling vessel #" + boat.BoatIndex;
                            }
                        }
                        else if (GUILayout.Button("Sell", _smallButton, GUILayout.Width(44f), GUILayout.Height(22f)))
                        {
                            _sellConfirmBoatIndex = boat.BoatIndex;
                            _sellConfirmUntil = Time.realtimeSinceStartup + 5f;
                            _status = "Click Confirm +" + boat.SellRefundGold + "G within 5s (vessel must be near port, stopped, empty, no mission cargo)";
                        }
                    }
                    GUILayout.EndHorizontal();

                    if (!string.IsNullOrEmpty(boat.LocationHint))
                        GUILayout.Label("  " + boat.LocationHint, _muted);

                    if (_viewRenameBoatIndex == boat.BoatIndex)
                    {
                        GUILayout.BeginHorizontal();
                        GUILayout.Space(8f);
                        GUI.SetNextControlName("CoopMenuField_BoatRename");
                        _renameBoatInput = GUILayout.TextField(_renameBoatInput ?? "", VesselManifestDto.MaxCustomNameChars, _textField, GUILayout.Height(FieldHeight));
                        if (GUILayout.Button("Save", _primaryButton, GUILayout.Width(52f), GUILayout.Height(FieldHeight)))
                        {
                            _coop.Dedicated?.SendCrewAction(new CrewActionRequestMsg
                            {
                                Action = CrewActionKind.RenameVessel,
                                TargetVesselId = boat.VesselId,
                                TargetBoatIndex = boat.BoatIndex,
                                TextArg = _renameBoatInput ?? "",
                            });
                            _renameBoatIndex = 0;
                            _status = "Renamed vessel #" + boat.BoatIndex;
                        }
                        if (GUILayout.Button("Cancel", _smallButton, GUILayout.Width(56f), GUILayout.Height(FieldHeight)))
                            _renameBoatIndex = 0;
                        GUILayout.EndHorizontal();
                    }

                    if (_viewTransferBoatIndex == boat.BoatIndex && !isSingleMode)
                    {
                        GUILayout.BeginVertical();
                        bool anyTransferTarget = false;
                        for (int j = 0; j < onlinePlayers.Length; j++)
                        {
                            OnlinePlayerEntryDto tp = onlinePlayers[j];
                            if (tp == null || tp.CrewId == roster.CrewId || tp.CrewId == Guid.Empty) continue;
                            anyTransferTarget = true;
                            GUILayout.BeginHorizontal();
                            GUILayout.Space(8f);
                            string label = "To " + tp.Name + " [" + (tp.IsSolo ? "Solo" : tp.CrewName) + "]";
                            if (GUILayout.Button(label, _smallButton, GUILayout.Height(20f)))
                            {
                                _coop.Dedicated?.SendCrewAction(new CrewActionRequestMsg
                                {
                                    Action = CrewActionKind.TransferVesselToCrew,
                                    TargetVesselId = boat.VesselId,
                                    TargetBoatIndex = boat.BoatIndex,
                                    TargetPlayerId = tp.PlayerId,
                                    TextArg = tp.CrewId.ToString("N"),
                                });
                                _transferBoatIndex = 0;
                                _status = "Transferred vessel #" + boat.BoatIndex + " to " + tp.Name;
                            }
                            GUILayout.EndHorizontal();
                        }
                        if (!anyTransferTarget)
                            GUILayout.Label("  No other online crews to transfer to.", _muted);
                        GUILayout.BeginHorizontal();
                        GUILayout.Space(8f);
                        if (GUILayout.Button("Cancel transfer", _smallButton, GUILayout.Width(110f), GUILayout.Height(20f)))
                            _transferBoatIndex = 0;
                        GUILayout.EndHorizontal();
                        GUILayout.EndVertical();
                    }
                    GUILayout.EndVertical();
                }
            }

            // Other Online Players (Voice Mute/Volume + Invite)
            bool canInvite = !isSingleMode && (roster.IsSoloCrew || isLeader);
            bool hasOtherOnline = false;
            for (int i = 0; i < onlinePlayers.Length; i++)
            {
                if (onlinePlayers[i] != null && onlinePlayers[i].PlayerId != roster.LocalPlayerId &&
                    onlinePlayers[i].CrewId != roster.CrewId)
                {
                    hasOtherOnline = true;
                    break;
                }
            }
            if (hasOtherOnline)
            {
                GUILayout.Space(6f);
                GUILayout.Label("ONLINE PLAYERS", _caption);
                for (int i = 0; i < onlinePlayers.Length; i++)
                {
                    OnlinePlayerEntryDto p = onlinePlayers[i];
                    if (p == null || p.PlayerId == roster.LocalPlayerId || p.CrewId == roster.CrewId)
                        continue;
                    bool speaking = i < _viewDedOnlineSpeaking.Length && _viewDedOnlineSpeaking[i];
                    GUILayout.BeginVertical(i % 2 == 0 ? _rowAlt : _row);
                    GUILayout.BeginHorizontal();
                    GUILayout.Label((speaking ? "* " : "") + p.Name + " [" + (p.IsSolo ? "Solo" : p.CrewName) + "]",
                        speaking ? _cellGood : _cell, GUILayout.ExpandWidth(true));
                    GUILayout.Label(RosterPing(p.PingMs), _muted, GUILayout.Width(65f));
                    if (canInvite && p.IsSolo && GUILayout.Button("Invite", _smallButton, GUILayout.Width(58f), GUILayout.Height(20f)))
                    {
                        _coop.Dedicated?.SendCrewAction(new CrewActionRequestMsg
                        {
                            Action = CrewActionKind.InvitePlayer,
                            TargetPlayerId = p.PlayerId,
                        });
                    }
                    GUILayout.EndHorizontal();
                    if (p.NetId != 0u && i < _viewDedOnlineMuted.Length && i < _viewDedOnlineVol.Length)
                        DrawPeerVoiceControls(p.NetId, _viewDedOnlineMuted[i], _viewDedOnlineVol[i], speaking);
                    GUILayout.EndVertical();
                }
            }

            GUILayout.EndVertical();
        }

        private void DrawPeerVoiceControls(uint peerNetId, bool peerMuted, float peerVol, bool speaking)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Space(8f);
            GUILayout.Label("Voice", _muted, GUILayout.Width(42f));
            if (GUILayout.Button(peerMuted ? "Muted" : "Mute", peerMuted ? _dangerButton : _smallButton,
                GUILayout.Width(52f), GUILayout.Height(18f)))
            {
                _coop.Voice?.SetPeerMuted(peerNetId, !peerMuted);
            }
            GUILayout.Space(6f);
            GUI.enabled = !peerMuted;
            if (GUILayout.Button("-", _smallButton, GUILayout.Width(22f), GUILayout.Height(18f)))
                _coop.Voice?.SetPeerVolume(peerNetId, CoopSettingsLogic.StepVolume(peerVol, -1, 2f));
            GUILayout.Label(CoopSettingsLogic.FormatVolume(peerVol, 2f), _muted, GUILayout.Width(46f));
            if (GUILayout.Button("+", _smallButton, GUILayout.Width(22f), GUILayout.Height(18f)))
                _coop.Voice?.SetPeerVolume(peerNetId, CoopSettingsLogic.StepVolume(peerVol, +1, 2f));
            GUI.enabled = true;
            if (speaking)
            {
                GUILayout.Space(6f);
                GUILayout.Label("speaking", _cellGood);
            }
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
        }

        private static bool HasAnyPositiveCurrency(int[] values)
        {
            if (values == null) return false;
            for (int i = 0; i < values.Length; i++)
                if (values[i] > 0) return true;
            return false;
        }

        private static string SafeCurrencyLabel(int index)
        {
            try { return PlayerGold.GetCurrencySymbol(index); }
            catch { return new[] { "AL", "EM", "AE", "FF" }[Math.Max(0, Math.Min(3, index))]; }
        }

        private static string FormatCurrencySummary(int[] values)
        {
            if (values == null || values.Length == 0) return "0";
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < Math.Min(4, values.Length); i++)
            {
                if (i > 0) sb.Append("  ");
                sb.Append(SafeCurrencyLabel(i)).Append(':').Append(values[i]);
            }
            return sb.ToString();
        }
    }
}
