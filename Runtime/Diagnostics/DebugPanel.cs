using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    /// <summary>
    /// Dev-only test harness. Creates hard-to-reach co-op scenarios on demand (gold,
    /// item spawn, reputation, player needs, time/storm/teleport) without grinding to the right place/items.
    ///
    /// Pure setup tool — it changes NO wire format. A host item spawn goes through the vanilla
    /// path (<c>Instantiate(PrefabsDirectory.directory[i])</c> + <c>SaveablePrefab.RegisterToSave</c>),
    /// which <see cref="Sync.ItemSync"/> picks up via its periodic diff and broadcasts as a normal
    /// SpawnObject — exactly like <c>ShipItemCrate.UnsealCrate</c>. Time/storm ride
    /// <see cref="Sync.EnvironmentSync"/>. Gold and reputation are per-machine statics, so each side
    /// sets its own (matching the separate-money model): give gold on the client to test "client buys
    /// with own wallet", raise reputation on the client to unlock mission offers there, etc.
    ///
    /// Every engine call is wrapped in try/catch with a Russian log, like the rest of the mod.
    /// </summary>
    public sealed class DebugPanel
    {
        private readonly CoopNet _net;
        public bool Visible;

        private GUIStyle _box;
        private GUIStyle _label;

        private string _goldAmount = "10000";
        private string _itemFilter = "";
        private string _drawItemFilter = "";
        private bool _refreshPortsPending;
        private bool _typingText;
        public bool IsTypingText => Visible && _typingText;
        private Vector2 _panelScroll;
        private Vector2 _scroll;
        private string _status = "—";
        private string _trafficSummary = "tx 0 pkts (0 B) | rx 0 pkts (0 B)";
        private float _nextTrafficSampleAt;
        private bool _viewVisible;
        private string _viewHeaderRole = "offline";
        private bool _viewNeedsReady;
        private string _viewGoldText = "gold=0";
        private string _viewRepAlankh = "Al'Ankh +100 (lvl -1)";
        private string _viewRepEmerald = "Emerald +100 (lvl -1)";
        private string _viewRepAestrin = "Aestrin +100 (lvl -1)";
        private string _viewLinkSimState = "off";
        private bool _viewShowBoatBodies;
        private string _viewBoatBodiesHeader = "- Boat bodies (client) -";
        private string _viewBoatBodiesFooter = "";
        private bool _viewShowBoatDamageFooter;
        private readonly List<string> _viewBoatLines = new List<string>();

        private struct PortButtonEntry
        {
            public RecoveryPort Recovery;
            public Port Bare;
            public string Label;
        }
        private readonly List<PortButtonEntry> _viewPorts = new List<PortButtonEntry>();

        private struct PrefabEntry
        {
            public int Key;
            public string Name;
            public string LowerName;
        }
        // Cached (prefabIndex, name, lowerName) of every spawnable ShipItem prefab.
        private List<PrefabEntry> _prefabs;
        private readonly List<PrefabEntry> _viewSpawnItems = new List<PrefabEntry>(61);
        private bool _viewSpawnOverflow;

        // Reflection / lookup caches.
        private PlayerEmbarkerNew _emb;
        private FieldInfo _fStorms;

        public DebugPanel(CoopNet net) { _net = net; }

        public void Draw()
        {
            if (CoopBehaviour.Instance?.CanUseDebugTools != true)
            {
                Visible = false;
                _viewVisible = false;
                _typingText = false;
                return;
            }

            if (Event.current.type == EventType.Layout)
            {
                _viewVisible = Visible;
                if (_viewVisible)
                {
                    _drawItemFilter = _itemFilter != null ? _itemFilter.ToLowerInvariant() : "";
                    if (_refreshPortsPending || _recoveryPorts == null || (_recoveryPorts.Count > 0 && _recoveryPorts[0] == null))
                    {
                        _refreshPortsPending = false;
                        RefreshRecoveryPorts();
                    }
                    EnsurePrefabs();
                    SnapshotPanelState();
                }
            }

            if (!_viewVisible)
            {
                _typingText = false;
                return;
            }
            EnsureStyles();

            const float w = 380f;
            float h = Mathf.Min(900f, Screen.height - 24f);
            var rect = new Rect(12, 12, w, h);
            GUI.Box(rect, "Debug Panel - Test Scenarios", _box);

            GUILayout.BeginArea(new Rect(rect.x + 10, rect.y + 28, w - 20, h - 36));

            GUILayout.Label("Role: " + _viewHeaderRole + "   ·   " + _status, _label);
            GUILayout.Space(4);

            _panelScroll = GUILayout.BeginScrollView(_panelScroll);
            DrawNeeds();
            GUILayout.Space(6);
            DrawGold();
            GUILayout.Space(6);
            DrawReputation();
            GUILayout.Space(6);
            DrawWorld();
            GUILayout.Space(6);
            DrawIslandTeleport();
            GUILayout.Space(6);
            DrawLinkSimulation();
            GUILayout.Space(6);
            DrawNetworkTraffic();
            GUILayout.Space(6);
            DrawBoatBodies();
            DrawItemSpawn();
            GUILayout.EndScrollView();

            string focused = GUI.GetNameOfFocusedControl();
            _typingText = GUIUtility.keyboardControl != 0
                && !string.IsNullOrEmpty(focused)
                && focused.StartsWith("CoopDebugField_", StringComparison.Ordinal);

            GUILayout.EndArea();
        }

        private void SnapshotPanelState()
        {
            var coop = CoopBehaviour.Instance;
            var auth = coop != null ? coop.Authority : null;
            var ded = coop != null ? coop.Dedicated : null;

            if (coop != null && coop.IsBubbleHosting)
            {
                _viewHeaderRole = auth != null && auth.HasBubbleAssignment
                    ? "Bubble Host (" + (auth.IsBubbleLeader ? "Leader B#" : "Member B#") + auth.ActiveBubbleId + ")"
                    : "Bubble Host";
            }
            else if (coop != null && (coop.IsDedicatedActive || (ded != null && ded.State == DedicatedClientState.Failed)))
            {
                if (coop.IsDedicatedPlaying)
                {
                    _viewHeaderRole = auth != null && auth.HasBubbleAssignment
                        ? "Dedicated (" + (auth.IsBubbleLeader ? "Leader B#" : "Member B#") + auth.ActiveBubbleId + ")"
                        : "Dedicated (Playing)";
                }
                else
                {
                    _viewHeaderRole = "Dedicated (" + (ded != null ? ded.State.ToString() : "Idle") + ")";
                }
            }
            else if (_net.State == LinkState.Connected)
            {
                _viewHeaderRole = _net.Role.ToString();
            }
            else
            {
                _viewHeaderRole = "offline";
            }

            _viewNeedsReady = GameState.playing && !GameState.currentlyLoading && PlayerNeeds.instance != null;

            if (_net.LinkSimulated)
            {
                _viewLinkSimState = "active: " + LinkSimulation.Forwarded + " passed, " + LinkSimulation.Dropped +
                                    " lost, RTT " + _net.RttMs.ToString("F0") + " ms";
            }
            else if (coop != null && coop.IsBubbleHosting)
            {
                _viewLinkSimState = "not on bubble host: enable it on a joining client";
            }
            else if (coop != null && coop.IsDedicatedActive)
            {
                _viewLinkSimState = "dedicated UDP does not use LagRelay; RTT " +
                                    (_net.Clock.HasSample ? _net.Clock.RttMs.ToString("0") + " ms" : "—");
            }
            else if (_net.State == LinkState.Connected)
            {
                _viewLinkSimState = _net.Role == Role.Host
                    ? "not on a host: enable it on the joining copy"
                    : "this session joined without it: rejoin to apply";
            }
            else
            {
                _viewLinkSimState = LinkSimulation.Enabled ? "starts with the next LAN Join" : "off";
            }

            var boats = coop != null ? coop.Boats : null;
            bool connected = Sync.SessionGateway.IsConnected(_net);
            bool hasBubble = auth != null && auth.HasBubbleAssignment;
            _viewShowBoatBodies = boats != null && connected &&
                                  (Sync.SessionGateway.IsP2PClientOrDedicated(_net) ||
                                   (coop != null && coop.IsBubbleHosting) ||
                                   _net.Role == Role.Client);
            _viewBoatLines.Clear();
            _viewBoatBodiesFooter = "";
            _viewShowBoatDamageFooter = false;
            if (_viewShowBoatBodies)
            {
                if (hasBubble)
                {
                    _viewBoatBodiesHeader = auth.IsBubbleLeader
                        ? "- Boat bodies (bubble leader) -"
                        : "- Boat bodies (bubble member) -";
                    try { boats.DescribeClientBoats(_viewBoatLines); }
                    catch (Exception e) { _viewBoatLines.Add("unavailable: " + e.Message); }

                    if (auth.IsBubbleLeader && GameState.playing)
                    {
                        var all = Sync.BoatLocator.FindAllBoats();
                        for (int i = 0; i < all.Count; i++)
                        {
                            Transform b = all[i];
                            if (b == null) continue;
                            ushort idx = Sync.BoatLocator.IndexOf(b);
                            if (idx != Sync.BoatLocator.NoBoat && auth.SimulatesBoat(idx))
                                _viewBoatLines.Add("sim #" + idx + " " + b.name + (b.gameObject.activeInHierarchy ? " (active)" : " (hidden)"));
                        }
                    }

                    int farCount = ded?.FarBoats != null ? ded.FarBoats.ActiveCount : 0;
                    _viewBoatBodiesFooter = "far-ghost proxies: " + farCount;
                    _viewShowBoatDamageFooter = !auth.IsBubbleLeader;
                }
                else
                {
                    _viewBoatBodiesHeader = "- Boat bodies (client) -";
                    try { boats.DescribeClientBoats(_viewBoatLines); }
                    catch (Exception e) { _viewBoatLines.Add("unavailable: " + e.Message); }
                    _viewShowBoatDamageFooter = true;
                }
                if (_viewBoatLines.Count == 0)
                    _viewBoatLines.Add(hasBubble ? "no active boats in bubble" : "no boat placed yet");
            }

            _viewGoldText = CurrentGoldText();
            _viewRepAlankh = RepButtonLabel("Al'Ankh", PortRegion.alankh);
            _viewRepEmerald = RepButtonLabel("Emerald", PortRegion.emerald);
            _viewRepAestrin = RepButtonLabel("Aestrin", PortRegion.medi);

            _viewPorts.Clear();
            if (_recoveryPorts != null)
            {
                for (int i = 0; i < _recoveryPorts.Count; i++)
                {
                    var rp = _recoveryPorts[i];
                    if (rp == null) continue;
                    string off = rp.gameObject.activeInHierarchy ? "" : " (off in game)";
                    _viewPorts.Add(new PortButtonEntry { Recovery = rp, Label = RecoveryPortName(rp) + off });
                }
            }
            if (_barePorts != null)
            {
                for (int i = 0; i < _barePorts.Count; i++)
                {
                    var port = _barePorts[i];
                    if (port == null) continue;
                    _viewPorts.Add(new PortButtonEntry { Bare = port, Label = SafePortName(port) + " (player only)" });
                }
            }

            if (_prefabs != null)
            {
                _viewSpawnItems.Clear();
                _viewSpawnOverflow = false;
                string flt = _drawItemFilter;
                for (int i = 0; i < _prefabs.Count; i++)
                {
                    var entry = _prefabs[i];
                    if (flt.Length > 0 && entry.LowerName.IndexOf(flt, StringComparison.Ordinal) < 0) continue;
                    if (_viewSpawnItems.Count >= 60) { _viewSpawnOverflow = true; break; }
                    _viewSpawnItems.Add(entry);
                }
            }

            float nowTraffic = Time.unscaledTime;
            if (nowTraffic >= _nextTrafficSampleAt)
            {
                _nextTrafficSampleAt = nowTraffic + 1f;
                string summary = "TX " + NetTrafficStats.TotalSentPackets + " pkts (" + FormatBytes(NetTrafficStats.TotalSentBytes) + "): " +
                                 TopTraffic(NetTrafficStats.SentPackets, NetTrafficStats.SentBytes) +
                                 "\nRX " + NetTrafficStats.TotalRecvPackets + " pkts (" + FormatBytes(NetTrafficStats.TotalRecvBytes) + "): " +
                                 TopTraffic(NetTrafficStats.RecvPackets, NetTrafficStats.RecvBytes);

                if (coop != null && (coop.IsDedicatedActive || coop.IsBubbleHosting))
                {
                    if (ded?.Bubbles != null)
                    {
                        int farCount = ded.FarBoats != null ? ded.FarBoats.ActiveCount : 0;
                        summary += "\nBubble: env " + ded.Bubbles.EnvelopesAccepted + " ok/" + ded.Bubbles.EnvelopesRejected +
                                   " rej, cp " + ded.Bubbles.CheckpointsSent + ", far " + ded.Bubbles.FarBoatsSent +
                                   " (active " + farCount + ")";
                    }
                    if (coop.IsBubbleHosting && !string.IsNullOrEmpty(coop.BubbleHostSummary))
                        summary += "\nHost: " + coop.BubbleHostSummary;
                }
                _trafficSummary = summary;
            }
        }

        private void DrawNeeds()
        {
            GUILayout.Label("- Player needs (local) -", _label);
            if (!_viewNeedsReady)
            {
                GUILayout.Label("Load a game to change player needs.", _label);
                return;
            }

            DrawNeedSlider("Food", ref PlayerNeeds.food);
            DrawNeedSlider("Sleep", ref PlayerNeeds.sleep);
            DrawNeedSlider("Water", ref PlayerNeeds.water);
        }

        private void DrawNeedSlider(string name, ref float value)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(name, _label, GUILayout.Width(50));
            float shown = Mathf.Clamp(value, 0f, 100f);
            float selected = GUILayout.HorizontalSlider(shown, 0f, 100f, GUILayout.Width(190));
            if (selected != shown && !float.IsNaN(selected))
                value = Mathf.Round(selected);
            GUILayout.Label(value.ToString("0") + "%", _label);
            GUILayout.EndHorizontal();
        }

        // 1. Gold — local (each machine sets its own wallet)

        private void DrawGold()
        {
            GUILayout.Label("- Gold (local) -", _label);
            GUILayout.Label("Current: " + _viewGoldText, _label);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("+1000")) GiveGold(1000);
            if (GUILayout.Button("+10000")) GiveGold(10000);
            GUI.SetNextControlName("CoopDebugField_Gold");
            _goldAmount = GUILayout.TextField(_goldAmount, GUILayout.Width(80));
            if (GUILayout.Button("Give") && int.TryParse(_goldAmount, out int amt)) GiveGold(amt);
            GUILayout.EndHorizontal();
        }

        private static string CurrentGoldText()
        {
            try
            {
                if (PlayerGold.currency != null && PlayerGold.currency.Length > 0)
                {
                    var parts = new string[PlayerGold.currency.Length];
                    for (int i = 0; i < PlayerGold.currency.Length; i++)
                        parts[i] = PlayerGold.GetCurrencySymbol(i) + PlayerGold.currency[i];
                    return string.Join(" ", parts);
                }
                return "gold=" + PlayerGold.gold;
            }
            catch (Exception e) { return "?(" + e.Message + ")"; }
        }

        private void GiveGold(int amount)
        {
            try
            {
                PlayerGold.gold += amount;
                if (PlayerGold.currency != null)
                    for (int i = 0; i < PlayerGold.currency.Length; i++)
                        PlayerGold.currency[i] += amount;
                _status = "given " + amount + " gold";
                Plugin.Logger.LogInfo("[DebugPanel] +" + amount + " gold (local)");
            }
            catch (Exception e) { _status = "gold: " + e.Message; Plugin.Logger.LogWarning("[DebugPanel] gold: " + e); }
        }

        // 2. Reputation — local (unlocks mission offers in the office)

        private void DrawReputation()
        {
            GUILayout.Label("- Reputation (local) -", _label);
            GUILayout.BeginHorizontal();
            GiveRepButton("Al'Ankh", _viewRepAlankh, PortRegion.alankh);
            GiveRepButton("Emerald", _viewRepEmerald, PortRegion.emerald);
            GiveRepButton("Aestrin", _viewRepAestrin, PortRegion.medi);
            GUILayout.EndHorizontal();
        }

        private static string RepButtonLabel(string title, PortRegion region)
        {
            int lvl;
            try { lvl = PlayerReputation.GetRepLevel(region); } catch { lvl = -1; }
            return title + " +100 (lvl " + lvl + ")";
        }

        private void GiveRepButton(string title, string label, PortRegion region)
        {
            if (GUILayout.Button(label))
            {
                try
                {
                    PlayerReputation.ChangeReputation(100, region);
                    _status = "+100 rep " + title;
                    Plugin.Logger.LogInfo("[DebugPanel] +100 reputation " + region + " (local)");
                }
                catch (Exception e) { _status = "rep: " + e.Message; Plugin.Logger.LogWarning("[DebugPanel] rep: " + e); }
            }
        }

        // 3. World — host-only (replicates via EnvironmentSync / BoatSync)

        private void DrawWorld()
        {
            GUILayout.Label("- World: time / storm / teleport (admin / host) -", _label);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("+1 hour")) AdvanceTime(1f);
            if (GUILayout.Button("+1 day")) AdvanceTime(24f);
            if (GUILayout.Button("Storm here")) ForceStorm();
            GUILayout.EndHorizontal();
            if (GUILayout.Button("Teleport to nearest port (experimental)")) TeleportNearestPort();
        }

        private bool HostGateFail()
        {
            var coop = CoopBehaviour.Instance;
            if (coop != null && coop.IsDedicatedActive && !coop.IsDedicatedPlaying)
            {
                _status = "dedicated session still connecting";
                return true;
            }
            if (Sync.SessionGateway.IsConnected(_net) && !Sync.SessionGateway.IsBubbleLeader(_net))
            {
                // Dedicated admins may run admin debug operations from any bubble position:
                // the server validates the operation and replicates it to the bubble.
                if (coop != null && coop.IsDedicatedPlaying && coop.CanUseDebugTools)
                    return false;
                _status = "admin or host / bubble leader only (this is replicated)";
                return true;
            }
            return false;
        }

        private static bool SendAdminDebug(CoopBehaviour coop, string command)
        {
            if (coop == null) return false;
            string token = coop.Dedicated != null ? coop.Dedicated.EnteredAdminToken ?? "" : "";
            return coop.TrySendDedicatedAdminCommand(WorldAdminSubType.None, command, token);
        }

        private uint _nextTeleportId = 0x80000000u;
        private uint _pendingTeleportId;
        private ushort _pendingTeleportBoat;
        private float _pendingTeleportDeadline;
        private RecoveryPort _pendingRecoveryPort;
        private Port _pendingFootPort;

        private void RequestAdminTeleport(CoopBehaviour coop, RecoveryPort recovery, Port footPort)
        {
            Port port = recovery != null ? recovery.parentPort : footPort;
            if (port == null || port.portIndex < 0 || port.portIndex > ushort.MaxValue)
            {
                _status = "teleport: missing port";
                return;
            }
            Transform hull = Sync.LocalEmbark.Hull();
            ushort boat = 0;
            if (hull != null)
            {
                if (recovery == null || !Sync.BoatLocator.TryGetVesselRoot(Sync.BoatLocator.IndexOf(hull), out boat, out _))
                {
                    _status = "teleport: cannot resolve the occupied vessel";
                    return;
                }
            }
            else if (IsEmbarked())
            {
                _status = "teleport: cannot resolve the occupied vessel";
                return;
            }
            if (GameState.recovering || coop.Teleport?.JoiningCrewVessel == true)
            {
                _status = "teleport: wait for the current transfer";
                return;
            }
            uint id = _nextTeleportId++;
            if (_nextTeleportId == 0u) _nextTeleportId = 0x80000000u;
            if (!SendAdminDebug(coop, "debug tp-confirm " + port.portIndex + " " + boat + " " + id))
            {
                _status = "teleport: admin command pending";
                return;
            }
            _pendingTeleportId = id;
            _pendingTeleportBoat = boat;
            _pendingTeleportDeadline = Time.realtimeSinceStartup + 15f;
            _pendingRecoveryPort = recovery;
            _pendingFootPort = footPort;
            _status = "teleport requested for port #" + port.portIndex;
        }

        internal void CompleteAdminTeleport(VesselLifecycleStateMsg result)
        {
            if (_pendingTeleportId == 0u || result.RequestId != _pendingTeleportId) return;
            var recovery = _pendingRecoveryPort;
            var footPort = _pendingFootPort;
            ushort pendingBoat = _pendingTeleportBoat;
            float deadline = _pendingTeleportDeadline;
            ClearPendingAdminTeleport();
            if (!result.Succeeded || pendingBoat != result.BoatIndex ||
                Time.realtimeSinceStartup > deadline || GameState.recovering ||
                !GameState.playing || GameState.currentlyLoading)
            {
                _status = "teleport: denied or expired";
                return;
            }
            if (recovery != null)
                Sync.RecoveryPatches.DebugPrepareTeleport(recovery);
            else if (footPort != null)
                MovePlayerTo(footPort.transform, turn: false);
            else
            {
                _status = "teleport: port no longer loaded";
                return;
            }
            _status = "teleport confirmed";
        }

        internal void ClearPendingAdminTeleport()
        {
            _pendingTeleportId = 0u;
            _pendingTeleportBoat = 0;
            _pendingTeleportDeadline = 0f;
            _pendingRecoveryPort = null;
            _pendingFootPort = null;
        }

        private void AdvanceTime(float hours)
        {
            if (HostGateFail()) return;
            var coop = CoopBehaviour.Instance;
            if (coop != null && coop.IsDedicatedPlaying)
            {
                bool sent = SendAdminDebug(coop,
                    "debug time " + hours.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
                _status = sent ? "+" + hours + " h requested" : "time: admin command pending";
                if (sent) Plugin.Logger.LogInfo("[DebugPanel] time +" + hours + " h requested via server");
                return;
            }
            try
            {
                var sun = Sun.sun;
                if (sun != null)
                {
                    sun.globalTime += hours;
                    sun.localTime += hours;
                    while (sun.localTime >= 24f) sun.localTime -= 24f;
                }
                if (hours >= 24f) GameState.day += Mathf.RoundToInt(hours / 24f);
                _status = "+" + hours + " h";
                Plugin.Logger.LogInfo("[DebugPanel] time +" + hours + " h");
            }
            catch (Exception e) { _status = "time: " + e.Message; Plugin.Logger.LogWarning("[DebugPanel] time: " + e); }
        }

        private void ForceStorm()
        {
            if (HostGateFail()) return;
            var coop = CoopBehaviour.Instance;
            if (coop != null && coop.IsDedicatedPlaying)
            {
                bool sent = SendAdminDebug(coop, "debug storm");
                _status = sent ? "storm requested" : "storm: admin command pending";
                if (sent) Plugin.Logger.LogInfo("[DebugPanel] storm requested via server");
                return;
            }
            try
            {
                var ws = WeatherStorms.instance;
                if (ws == null) { _status = "WeatherStorms missing"; return; }
                if (_fStorms == null)
                    _fStorms = typeof(WeatherStorms).GetField("storms", BindingFlags.NonPublic | BindingFlags.Instance);
                var storms = _fStorms != null ? _fStorms.GetValue(ws) as WanderingStorm[] : null;
                if (storms == null || storms.Length == 0) { _status = "no storms in scene"; return; }

                Vector3 player = Camera.main != null ? Camera.main.transform.position : Vector3.zero;
                WanderingStorm nearest = null;
                float best = float.MaxValue;
                foreach (var s in storms)
                {
                    if (s == null) continue;
                    float d = Vector3.Distance(s.transform.position, player);
                    if (d < best) { best = d; nearest = s; }
                }
                if (nearest == null) { _status = "storms list is empty"; return; }
                nearest.active = true;
                nearest.transform.position = player;
                _status = "storm moved to player";
                Plugin.Logger.LogInfo("[DebugPanel] storm '" + nearest.name + "' moved to player");
            }
            catch (Exception e) { _status = "storm: " + e.Message; Plugin.Logger.LogWarning("[DebugPanel] storm: " + e); }
        }

        private void TeleportNearestPort()
        {
            if (HostGateFail()) return;
            var coop = CoopBehaviour.Instance;
            if (coop != null && coop.IsDedicatedPlaying)
            {
                if (_boatTeleport || GameState.recovering)
                {
                    _status = "teleport: a recovery or a teleport is still going on";
                    return;
                }
                if (_recoveryPorts == null || _recoveryPorts.Count == 0)
                {
                    _refreshPortsPending = false;
                    RefreshRecoveryPorts();
                }
                var dedEmb = Embarker();

                Vector3 dedPlayer = Camera.main != null ? Camera.main.transform.position
                                    : (dedEmb != null && dedEmb.playerObserver != null ? dedEmb.playerObserver.position : Vector3.zero);
                RecoveryPort nearestRecovery = null;
                float bestRecovery = float.MaxValue;
                if (_recoveryPorts != null)
                {
                    for (int i = 0; i < _recoveryPorts.Count; i++)
                    {
                        var rp = _recoveryPorts[i];
                        if (rp == null) continue;
                        float d = Vector3.Distance(rp.transform.position, dedPlayer);
                        if (d < bestRecovery) { bestRecovery = d; nearestRecovery = rp; }
                    }
                }
                if (nearestRecovery == null) { _status = "port not found (far ports not loaded)"; return; }
                RequestAdminTeleport(coop, nearestRecovery, null);
                return;
            }
            try
            {
                var emb = Embarker();
                // debugOutCurrentBoat is the hull; the rigidbody and the saved position belong to its
                // parent, and moving the hull alone leaves them behind.
                // Embarked hull first: debugOutCurrentBoat goes stale when another boat sails past.
                Transform hull = Sync.LocalEmbark.Hull();
                if (hull == null) hull = emb != null ? emb.debugOutCurrentBoat : null;
                if (hull != null && Sync.SessionGateway.IsConnected(_net) &&
                    CoopBehaviour.Instance?.Authority?.HasBubbleAssignment == true)
                {
                    ushort hullIdx = Sync.BoatLocator.IndexOf(hull);
                    if (hullIdx != Sync.BoatLocator.NoBoat && !Sync.SessionGateway.SimulatesBoat(_net, hullIdx))
                    {
                        _status = "boat is not simulated by this bubble";
                        return;
                    }
                }
                Transform boat = BoatRoot(hull);
                Vector3 player = Camera.main != null ? Camera.main.transform.position
                                : (emb != null && emb.playerObserver != null ? emb.playerObserver.position : Vector3.zero);

                var markets = UnityEngine.Object.FindObjectsOfType<IslandMarket>();
                IslandMarket nearest = null;
                float best = float.MaxValue;
                foreach (var m in markets)
                {
                    if (m == null) continue;
                    float d = Vector3.Distance(m.transform.position, player);
                    if (d < best) { best = d; nearest = m; }
                }
                if (nearest == null) { _status = "port not found (far ports not loaded)"; return; }
                if (boat == null) { _status = "no boat to teleport"; return; }

                // Move the whole boat so the player (its child) ends up next to the port. Far islands
                // aren't streamed in under the floating origin, so this only reaches a loaded port.
                Vector3 target = nearest.transform.position + Vector3.up * 2f;
                ReleaseBoat(boat);
                boat.position += (target - player);
                _status = "boat -> port " + SafePortName(nearest) + " (" + best.ToString("0") + " m)";
                Plugin.Logger.LogInfo("[DebugPanel] boat teleported to port " + SafePortName(nearest));
            }
            catch (Exception e) { _status = "teleport: " + e.Message; Plugin.Logger.LogWarning("[DebugPanel] teleport: " + e); }
        }

        /// <summary>The object that carries the boat's rigidbody: the hull's parent when
        /// <paramref name="boat"/> is the hull (<c>GameState.currentBoat</c>,
        /// <c>debugOutCurrentBoat</c>).</summary>
        private static Transform BoatRoot(Transform boat)
        {
            Rigidbody body = boat != null ? boat.GetComponentInParent<Rigidbody>() : null;
            return body != null ? body.transform : boat;
        }

        /// <summary>The game's recovery recipe before a boat is moved: cast off, raise the anchor,
        /// stop. <paramref name="boat"/> is the boat root, the object with the rigidbody.</summary>
        private static void ReleaseBoat(Transform boat)
        {
            var ropes = boat.GetComponent<BoatMooringRopes>();
            if (ropes != null)
            {
                ropes.UnmoorAllRopes();
                var anchor = ropes.GetAnchorController();
                if (anchor != null) anchor.ResetAnchor();
            }
            var rb = boat.GetComponent<Rigidbody>();
            if (rb != null) { rb.velocity = Vector3.zero; rb.angularVelocity = Vector3.zero; }
        }

        private static string SafePortName(IslandMarket m)
        {
            try { return m.GetPortName(); } catch { return m.name; }
        }

        // 3.5 Телепорт по островам — через ванильные RecoveryPort (точка спавна игрока на причале +
        // выверенная позиция лодки GetBoatPos, всё в shifting-пространстве). Хост двигает ЛОДКУ
        // (рецепт ванильного Recovery: отшвартовать, поднять якорь, обнулить скорость, поставить в
        // boatPos); игрок на палубе едет вместе с ней — он ходит по статичной walk-копии, которую
        // телепорт визуальной лодки не трогает. Пеший игрок переносится на причал (любая роль —
        // PlayerSync стримит real-space позу). Клиент на лодке сам телепортироваться не может —
        // лодка хост-авторитетна.
        // Лодка переносится так же, как это делает сама игра (Recovery.RecoverBoat,
        // DebugBoatTeleporter): под GameState.recovering, по этапам с ожиданием шагов физики,
        // в конце швартуется к причалу. Перенос одним вызовом вне recovering опрокидывал лодку
        // у хоста после остановки мира.

        private List<RecoveryPort> _recoveryPorts;
        private Vector2 _islandScroll;
        private FieldInfo _fEmbarked;

        private void DrawIslandTeleport()
        {
            GUILayout.Label("- Island teleport (admin / host moves the boat) -", _label);
            int count = _viewPorts.Count;
            if (GUILayout.Button("Refresh port list (" + count + ")"))
                _refreshPortsPending = true;

            if (count == 0)
            {
                GUILayout.Label("Recovery ports not found (world still loading?)", _label);
                return;
            }

            _islandScroll = GUILayout.BeginScrollView(_islandScroll, GUILayout.Height(140));
            for (int i = 0; i < _viewPorts.Count; i++)
            {
                var entry = _viewPorts[i];
                if (GUILayout.Button(entry.Label))
                {
                    if (entry.Recovery != null) TeleportToIsland(entry.Recovery);
                    else if (entry.Bare != null) TeleportPlayerToPort(entry.Bare);
                }
            }
            GUILayout.EndScrollView();
        }

        // Ports the game gives no recovery point: there is no place to put a boat at.
        private List<Port> _barePorts = new List<Port>();

        /// <summary>
        /// One entry per port of the game. A recovery point that the game has switched off is
        /// listed too, so inactive objects are searched; a <c>RecoveryPort</c> without its port or
        /// its boat place (the game has such leftovers on the port objects) is not a place to go.
        /// </summary>
        private void RefreshRecoveryPorts()
        {
            _recoveryPorts = new List<RecoveryPort>();
            _barePorts = new List<Port>();
            try
            {
                var byPort = new Dictionary<Port, RecoveryPort>();
                foreach (var rp in Resources.FindObjectsOfTypeAll<RecoveryPort>())
                {
                    // Not an asset: an object of a loaded scene.
                    if (rp == null || !rp.gameObject.scene.IsValid() || rp.parentPort == null || rp.boatPos == null) continue;
                    if (byPort.TryGetValue(rp.parentPort, out var known) && (known.gameObject.activeInHierarchy || !rp.gameObject.activeInHierarchy))
                        continue;
                    byPort[rp.parentPort] = rp;
                }
                _recoveryPorts.AddRange(byPort.Values);
                _recoveryPorts.Sort((a, b) => string.CompareOrdinal(RecoveryPortName(a), RecoveryPortName(b)));

                if (Port.ports != null)
                    foreach (var port in Port.ports)
                        if (port != null && !byPort.ContainsKey(port)) _barePorts.Add(port);
                _barePorts.Sort((a, b) => string.CompareOrdinal(SafePortName(a), SafePortName(b)));
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[DebugPanel] recovery port list: " + e.Message);
            }
        }

        private static string SafePortName(Port port)
        {
            try
            {
                string n = port.GetPortName();
                if (!string.IsNullOrEmpty(n)) return n;
            }
            catch { }
            return port != null ? port.name : "?";
        }

        private static FieldInfo _fHorizonHeight;

        /// <summary>
        /// How far below its place the game holds the island of <paramref name="t"/> right now.
        /// A far island is sunk under the horizon (<c>IslandHorizon.ApplyNewHorizon</c>) with
        /// everything parented to it and comes up when the player is near. A recovery point
        /// usually leaves the island on Start, one that never started and the ports do not.
        /// </summary>
        private static float HorizonLift(Transform t)
        {
            try
            {
                var horizon = t != null ? t.GetComponentInParent<IslandHorizon>() : null;
                if (horizon == null) return 0f;
                if (_fHorizonHeight == null)
                    _fHorizonHeight = typeof(IslandHorizon).GetField("initialHeight", BindingFlags.NonPublic | BindingFlags.Instance);
                if (_fHorizonHeight == null) return 0f;
                return (float)_fHorizonHeight.GetValue(horizon) - horizon.transform.localPosition.y;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[DebugPanel] island height: " + e.Message);
                return 0f;
            }
        }

        /// <summary>A port without a recovery point: only a player on foot can be taken there.</summary>
        private void TeleportPlayerToPort(Port port)
        {
            try
            {
                if (IsEmbarked())
                {
                    _status = SafePortName(port) + ": no boat place in the game, go ashore first";
                    return;
                }
                var coop = CoopBehaviour.Instance;
                if (coop != null && coop.IsDedicatedActive && !coop.IsDedicatedPlaying)
                {
                    _status = "dedicated session still connecting";
                    return;
                }
                if (_boatTeleport || GameState.recovering)
                {
                    _status = "teleport: a recovery or a teleport is still going on";
                    return;
                }
                if (coop != null && coop.IsDedicatedPlaying)
                {
                    RequestAdminTeleport(coop, null, port);
                    return;
                }
                MovePlayerTo(port.transform, turn: false);
                _status = "teleport -> " + SafePortName(port) + " (on foot)";
                Plugin.Logger.LogInfo("[DebugPanel] teleport -> " + SafePortName(port) + " (port without a recovery point, on foot)");
            }
            catch (Exception e)
            {
                _status = "teleport: " + e.Message;
                Plugin.Logger.LogWarning("[DebugPanel] teleport to port: " + e);
            }
        }

        private static string RecoveryPortName(RecoveryPort rp)
        {
            try
            {
                if (rp != null && rp.parentPort != null)
                {
                    string n = rp.parentPort.GetPortName();
                    if (!string.IsNullOrEmpty(n)) return n;
                }
            }
            catch { }
            return rp != null ? rp.name : "?";
        }

        private void TeleportToIsland(RecoveryPort rp)
        {
            try
            {
                if (rp == null) return;
                var coop = CoopBehaviour.Instance;
                if (coop != null && coop.IsDedicatedActive && !coop.IsDedicatedPlaying)
                {
                    _status = "dedicated session still connecting";
                    return;
                }
                bool connected = Sync.SessionGateway.IsConnected(_net);
                bool hostAuthority = !connected || Sync.SessionGateway.IsBubbleLeader(_net);
                bool dedicatedAdmin = coop != null && coop.IsDedicatedPlaying && coop.CanUseDebugTools;
                bool embarked = IsEmbarked();

                if (!hostAuthority && !dedicatedAdmin && embarked)
                {
                    _status = "client / bubble member on boat: leader teleports";
                    return;
                }

                // lastOwnedBoat is the boat root already, currentBoat is the hull under it.
                Transform boat = hostAuthority && !dedicatedAdmin
                    ? BoatRoot(GameState.lastOwnedBoat != null ? GameState.lastOwnedBoat : GameState.currentBoat)
                    : null;
                if (dedicatedAdmin)
                {
                    if (_boatTeleport || GameState.recovering)
                    {
                        _status = "teleport: a recovery or a teleport is still going on";
                        return;
                    }
                    RequestAdminTeleport(coop, rp, null);
                    return;
                }
                if (boat != null && connected && coop?.Authority?.HasBubbleAssignment == true)
                {
                    ushort boatIdx = ResolveBoatIndexUnderRoot(boat);
                    if (boatIdx != Sync.BoatLocator.NoBoat && !Sync.SessionGateway.SimulatesBoat(_net, boatIdx))
                    {
                        if (embarked)
                        {
                            _status = "boat is simulated by another bubble";
                            return;
                        }
                        boat = null;
                    }
                }
                if (boat != null && coop != null)
                {
                    if (_boatTeleport || GameState.recovering)
                    {
                        _status = "teleport: a recovery or a teleport is still going on";
                        return;
                    }
                    coop.StartCoroutine(TeleportBoatLikeRecovery(coop, rp, boat, embarked));
                }
                else if (!embarked) MovePlayerToPort(rp);

                _status = "teleport -> " + RecoveryPortName(rp) + (embarked ? " (on boat)" : " (on foot)");
                Plugin.Logger.LogInfo("[DebugPanel] teleport -> " + RecoveryPortName(rp) +
                                      " embarked=" + embarked + " hostAuthority=" + hostAuthority);
            }
            catch (Exception e)
            {
                _status = "teleport: " + e.Message;
                Plugin.Logger.LogWarning("[DebugPanel] teleport to island: " + e);
            }
        }

        private static ushort ResolveBoatIndexUnderRoot(Transform boatRoot)
        {
            if (boatRoot == null) return Sync.BoatLocator.NoBoat;
            ushort direct = Sync.BoatLocator.IndexOf(boatRoot);
            if (direct != Sync.BoatLocator.NoBoat) return direct;
            var all = Sync.BoatLocator.FindAllBoats();
            for (int i = 0; i < all.Count; i++)
            {
                Transform b = all[i];
                if (b != null && (b == boatRoot || b.IsChildOf(boatRoot)))
                    return Sync.BoatLocator.IndexOf(b);
            }
            return Sync.BoatLocator.NoBoat;
        }

        /// <summary>A player on foot goes to the port's spawn point. charController, like the
        /// game's own debug teleport <c>Port.teleportPlayer</c> (ovrController is an Oculus.VR
        /// type, and that assembly is not referenced).</summary>
        private static void MovePlayerToPort(RecoveryPort rp) => MovePlayerTo(rp.transform, turn: true);

        private static void MovePlayerTo(Transform place, bool turn)
        {
            Vector3 pos = place.position + Vector3.up * (HorizonLift(place) + 1f);
            if (Refs.charController != null)
                Refs.charController.transform.position = pos;
            if (Refs.observerMirror != null)
            {
                Refs.observerMirror.transform.position = pos;
                if (turn) Refs.observerMirror.transform.rotation = place.rotation;
            }
        }

        private bool _boatTeleport;

        // Longer than any island takes to load; the wait must not hold the recovery mode for ever.
        private const float SceneWaitSec = 30f;

        /// <summary>
        /// The game's own way to move a boat to a port (<c>Recovery.RecoverBoat</c>,
        /// <c>DebugBoatTeleporter.TeleportBoat</c>): under <c>GameState.recovering</c>, in stages
        /// with physics steps between them, moored at the end. Under that flag the game shifts
        /// the origin instantly by itself and <c>BoatPhysicsSwitcher</c> stays out of a stopped
        /// world. The end is what <c>RecoveryPatches</c> does after the game's recovery: the
        /// host's origin, the boats' state, the 1.5 s hold. The flag is dropped only after the
        /// hold, as the game drops it seconds after the boat has arrived.
        /// </summary>
        private IEnumerator TeleportBoatLikeRecovery(CoopBehaviour coop, RecoveryPort rp, Transform boat, bool embarked)
        {
            if (!coop.CanUseDebugTools) yield break;
            _boatTeleport = true;
            GameState.recovering = true;
            // A recovery of the game started meanwhile takes the flag over: it is then the game's
            // to clear, and this teleport must leave the boat to it.
            int recovery = Sync.RecoveryPatches.Generation;
            try
            {
                var ropes = boat.GetComponent<BoatMooringRopes>();
                ReleaseBoat(boat);
                yield return new WaitForFixedUpdate();
                yield return new WaitForFixedUpdate();
                yield return new WaitForEndOfFrame();
                yield return new WaitForEndOfFrame();
                // The recovery watchdog, or a session torn down, has ended the mode: leave the boat.
                if (!coop.CanUseDebugTools || !GameState.recovering || recovery != Sync.RecoveryPatches.Generation || boat == null || rp == null) yield break;

                if (!embarked) MovePlayerToPort(rp);
                boat.position = rp.GetBoatPos() + Vector3.up * HorizonLift(rp.boatPos);
                yield return new WaitForFixedUpdate();
                yield return new WaitForFixedUpdate();
                yield return new WaitForEndOfFrame();
                yield return new WaitForEndOfFrame();
                if (!coop.CanUseDebugTools || !GameState.recovering || recovery != Sync.RecoveryPatches.Generation || boat == null || rp == null) yield break;

                if (rp.boatPos != null) boat.rotation = rp.boatPos.rotation;
                // A port without its moorings must not end the teleport half way: the rest
                // (the origin, the resend, the hold) is still owed.
                try
                {
                    if (ropes != null && rp.mooringFront != null) ropes.MoorClosestRope(rp.mooringFront);
                    if (ropes != null && rp.mooringBack != null) ropes.MoorClosestRope(rp.mooringBack);
                }
                catch (Exception e) { Plugin.Logger.LogWarning("[DebugPanel] boat teleport, mooring: " + e.Message); }
                yield return new WaitForFixedUpdate();
                yield return new WaitForFixedUpdate();
                yield return new WaitForEndOfFrame();
                yield return new WaitForEndOfFrame();

                // The island under the boat, as the game's recovery waits for it.
                float until = Time.realtimeSinceStartup + SceneWaitSec;
                while (GameState.loadingScenes > 0 && Time.realtimeSinceStartup < until)
                    yield return new WaitForEndOfFrame();
                if (!coop.CanUseDebugTools || !GameState.recovering || recovery != Sync.RecoveryPatches.Generation) yield break;

                Sync.RecoveryPatches.SettleMovedBoat();
                while (coop.Pause != null && coop.Pause.Settling) yield return null;
                yield return new WaitForFixedUpdate();
                yield return new WaitForFixedUpdate();
                Plugin.Logger.LogInfo("[DebugPanel] boat teleport done: " + RecoveryPortName(rp));
            }
            finally
            {
                _boatTeleport = false;
                if (recovery == Sync.RecoveryPatches.Generation) GameState.recovering = false;
            }
        }

        private bool IsEmbarked()
        {
            try
            {
                var emb = Embarker();
                if (emb == null) return false;
                if (_fEmbarked == null)
                    _fEmbarked = typeof(PlayerEmbarkerNew).GetField("embarked", BindingFlags.NonPublic | BindingFlags.Instance);
                return _fEmbarked != null && (bool)_fEmbarked.GetValue(emb);
            }
            catch { return false; }
        }

        // Link simulation — this machine as a LAN client (delay, jitter and loss below LiteNetLib)

        private void DrawLinkSimulation()
        {
            GUILayout.Label("- Bad link (LAN client) -", _label);
            bool on = GUILayout.Toggle(LinkSimulation.Enabled, " Simulate on the next Join");
            if (on != LinkSimulation.Enabled) LinkSimulation.Enabled = on;
            LinkSimulation.DelayMs = SimSlider("delay", LinkSimulation.DelayMs, 500, " ms each way");
            LinkSimulation.JitterMs = SimSlider("jitter", LinkSimulation.JitterMs, 200, " ms");
            LinkSimulation.LossPercent = SimSlider("loss", LinkSimulation.LossPercent, 30, " %");
            GUILayout.Label(_viewLinkSimState, _label);
        }

        // Boat bodies — slaved (client/member) & simulated (bubble leader)

        private void DrawBoatBodies()
        {
            if (!_viewShowBoatBodies) return;
            GUILayout.Label(_viewBoatBodiesHeader, _label);
            for (int i = 0; i < _viewBoatLines.Count; i++)
                GUILayout.Label(_viewBoatLines[i], _label);
            if (_viewBoatBodiesFooter.Length > 0)
                GUILayout.Label(_viewBoatBodiesFooter, _label);
            if (_viewShowBoatDamageFooter)
                GUILayout.Label("own damage ignored: " + Sync.BoatSync.IgnoredImpacts + " hits, " +
                                Sync.BoatSync.IgnoredOverflows + " water", _label);
            GUILayout.Space(6);
        }

        private void DrawNetworkTraffic()
        {
            GUILayout.Label("- Network traffic (1 Hz top 5) -", _label);
            GUILayout.Label(_trafficSummary, _label);
        }

        private static string TopTraffic(long[] pkts, long[] bytes)
        {
            var top = new List<KeyValuePair<byte, long>>(5);
            for (int i = 0; i < 256; i++)
            {
                long b = bytes[i];
                if (b <= 0) continue;
                int insertAt = top.Count;
                for (int j = 0; j < top.Count; j++)
                {
                    if (b > top[j].Value) { insertAt = j; break; }
                }
                if (insertAt < 5)
                {
                    top.Insert(insertAt, new KeyValuePair<byte, long>((byte)i, b));
                    if (top.Count > 5) top.RemoveAt(5);
                }
            }
            if (top.Count == 0) return "none";
            var sb = new System.Text.StringBuilder(128);
            for (int i = 0; i < top.Count; i++)
            {
                if (i > 0) sb.Append(", ");
                byte code = top[i].Key;
                sb.Append((MsgType)code).Append(' ').Append(pkts[code]).Append('/').Append(FormatBytes(top[i].Value));
            }
            return sb.ToString();
        }

        private static string FormatBytes(long bytes)
            => bytes >= 1024 * 1024 ? (bytes / (1024.0 * 1024.0)).ToString("F2") + " MB"
             : bytes >= 1024 ? (bytes / 1024.0).ToString("F1") + " KB"
             : bytes + " B";

        private int SimSlider(string name, int value, int max, string unit)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(name, _label, GUILayout.Width(50));
            int result = Mathf.RoundToInt(GUILayout.HorizontalSlider(value, 0f, max, GUILayout.Width(190)));
            GUILayout.Label(result + unit, _label);
            GUILayout.EndHorizontal();
            return result;
        }

        // 4. Item spawn — host (the new saveable auto-replicates via ItemSync)

        private void DrawItemSpawn()
        {
            GUILayout.Label("- Item Spawn (admin / host) -", _label);
            GUILayout.BeginHorizontal();
            GUILayout.Label("filter:", _label, GUILayout.Width(50));
            GUI.SetNextControlName("CoopDebugField_ItemFilter");
            _itemFilter = GUILayout.TextField(_itemFilter, GUILayout.Width(180));
            if (GUILayout.Button("Reset", GUILayout.Width(60))) _itemFilter = "";
            GUILayout.EndHorizontal();

            _scroll = GUILayout.BeginScrollView(_scroll, GUILayout.Height(200));
            for (int i = 0; i < _viewSpawnItems.Count; i++)
            {
                var entry = _viewSpawnItems[i];
                GUILayout.BeginHorizontal();
                GUILayout.Label(entry.Name, _label);
                if (GUILayout.Button("Spawn", GUILayout.Width(70))) SpawnItem(entry.Key);
                GUILayout.EndHorizontal();
            }
            if (_viewSpawnOverflow)
                GUILayout.Label("... narrow the filter (>60 matches)", _label);
            if (_viewSpawnItems.Count == 0 && !_viewSpawnOverflow)
                GUILayout.Label("no matches", _label);
            GUILayout.EndScrollView();
        }

        private void EnsurePrefabs()
        {
            if (_prefabs != null) return;
            _prefabs = new List<PrefabEntry>();
            try
            {
                var dir = PrefabsDirectory.instance;
                if (dir != null && dir.shipItems != null)
                {
                    for (int i = 0; i < dir.shipItems.Length; i++)
                    {
                        var si = dir.shipItems[i];
                        if (si != null)
                        {
                            string itemName = si.name ?? "";
                            _prefabs.Add(new PrefabEntry
                            {
                                Key = i,
                                Name = itemName,
                                LowerName = itemName.ToLowerInvariant(),
                            });
                        }
                    }
                }
                Plugin.Logger.LogInfo("[DebugPanel] item catalog: " + _prefabs.Count);
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[DebugPanel] catalog: " + e.Message); }
        }

        private void SpawnItem(int prefabIndex)
        {
            if (HostGateFail()) return;
            try
            {
                var dir = PrefabsDirectory.instance;
                if (dir == null || dir.directory == null || prefabIndex < 0 || prefabIndex >= dir.directory.Length)
                { _status = "missing prefab #" + prefabIndex; return; }
                var prefab = dir.directory[prefabIndex];
                if (prefab == null) { _status = "prefab #" + prefabIndex + " is empty"; return; }

                var emb = Embarker();
                Vector3 pos; Quaternion rot;
                if (emb != null && emb.playerObserver != null)
                {
                    var t = emb.playerObserver;
                    pos = t.position + t.forward * 1.5f + Vector3.up * 0.5f;
                    rot = t.rotation;
                }
                else { pos = Vector3.zero; rot = Quaternion.identity; }

                var go = UnityEngine.Object.Instantiate(prefab, pos, rot);
                // A Good prefab carries missionIndex 0: without this the crate belongs to mission slot 0
                // (delivery text, cannot be sold). IslandMarket.SpawnGood does the same for a bought good.
                var good = go.GetComponent<Good>();
                if (good != null) good.RegisterAsMissionless();
                var sp = go.GetComponent<SaveablePrefab>();
                if (sp != null) sp.RegisterToSave();
                var item = go.GetComponent<ShipItem>();
                if (item != null)
                {
                    SailwindCoop.Sync.ItemSync.DisableTemplateMeshCollider(item);
                    item.sold = true;                 // a fresh-spawned item is "owned", like crate contents
                    try { item.OnLoad(); }            // run the vanilla post-load init (crate inventory, value, …)
                    catch (Exception le) { Plugin.Logger.LogWarning("[DebugPanel] OnLoad '" + prefab.name + "': " + le.Message); }
                    var coop = CoopBehaviour.Instance;
                    if (coop != null && coop.Items != null) coop.Items.NotifyLocalDebugSpawn(item);
                }
                _status = "spawned " + prefab.name;
                Plugin.Logger.LogInfo("[DebugPanel] spawned '" + prefab.name + "' idx=" + prefabIndex);
            }
            catch (Exception e) { _status = "spawn: " + e.Message; Plugin.Logger.LogWarning("[DebugPanel] spawn: " + e); }
        }

        private PlayerEmbarkerNew Embarker()
        {
            if (_emb == null) _emb = UnityEngine.Object.FindObjectOfType<PlayerEmbarkerNew>();
            return _emb;
        }


        private void EnsureStyles()
        {
            if (_box == null)
            {
                _box = new GUIStyle(GUI.skin.box)
                {
                    alignment = TextAnchor.UpperLeft,
                    fontStyle = FontStyle.Bold,
                    fontSize = 13,
                };
                _box.normal.textColor = Color.white;
            }
            if (_label == null)
            {
                _label = new GUIStyle(GUI.skin.label) { fontSize = 12, wordWrap = true };
                _label.normal.textColor = Color.white;
            }
        }
    }
}
