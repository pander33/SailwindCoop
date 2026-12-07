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
            GUILayout.BeginVertical(_card);
            GUILayout.BeginHorizontal();
            GUILayout.Label("CREW", _caption);
            GUILayout.FlexibleSpace();
            GUILayout.Label(_drawRoster.Length == 0 ? "" : _drawRoster.Length + (_drawRoster.Length == 1 ? " player" : " players"), _muted);
            GUILayout.EndHorizontal();

            if (_drawRoster.Length == 0)
            {
                GUILayout.Label(_mode == Mode.Offline ? "No active session." : "Waiting for crew state...", _muted);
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
                    bool confirming = _kickConfirmNetId == member.NetId && Time.realtimeSinceStartup < _kickConfirmUntil;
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
            GUI.enabled = _coop.Teleport.Available;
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
                if (_mode == Mode.Offline) ApplyPlayerName(_playerName);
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
            GUI.enabled = _mode == Mode.Offline && !_coop.LeavingWorld && !_coop.SavingBeforeJoin;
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
            GUILayout.EndVertical();

            DrawVoiceSettings();
            DrawControlsSettings();

            GUILayout.BeginVertical(_card);
            GUILayout.BeginHorizontal();
            GUILayout.Label("MODS", _caption);
            GUILayout.FlexibleSpace();
#if !THUNDERSTORE
            GUI.enabled = _net.Role != Role.Client;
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
            GUILayout.EndVertical();

            GUILayout.BeginVertical(_card);
            GUILayout.Label("DIAGNOSTICS", _caption);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(_coop.OverlayVisible ? "Hide Status" : "Show Status", _button,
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
                        WorldPackExporter.ExportSaveToWorldDirectory(raw, outDir, "Sailwind Co-op World");
                        _status = "Exported world pack to BepInEx/WorldServerPack";
                    }
                }
                catch (System.Exception ex)
                {
                    _status = "World pack export failed: " + ex.Message;
                }
            }
            GUI.enabled = true;
            GUILayout.EndHorizontal();

            GUILayout.Label(_logging
                ? "Logging is ON. Reproduce the problem, then send BepInEx/LogOutput.log."
                : "Logging is off. Turn it on BEFORE reproducing a problem - nothing is written to the log until you do.",
                _muted);
            GUILayout.Label(_debugTools ? "Debug tools are enabled." : "Debug tools are disabled in public mode.", _muted);
            GUILayout.EndVertical();
        }

        private void DrawVolumeSlider(string label, float current, BepInEx.Configuration.ConfigEntry<float> entry,
            float min = 0f, float max = 1f)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(label, _text, GUILayout.Width(104f));
            float nextVol = GUILayout.HorizontalSlider(current, min, max, GUILayout.ExpandWidth(true));
            float stepped = Mathf.Round(nextVol * 20f) / 20f;
            if (stepped < min) stepped = min;
            else if (stepped > max) stepped = max;
            if (Mathf.Abs(stepped - current) >= 0.025f)
                entry.Value = stepped;
            float clamped = Mathf.Clamp(current, min, max);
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
            DrawVolumeSlider("Open-mic gate", _viewVoiceVad, Plugin.Cfg.VoiceVadThreshold, 0.1f, 0.9f);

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
            for (int i = 0; i < entries.Length && i < _viewKeyLabels.Length; i++)
            {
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
    }
}
