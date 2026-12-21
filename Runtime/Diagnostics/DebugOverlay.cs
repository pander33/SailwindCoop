using System.Reflection;
using System.Text;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    /// <summary>
    /// Shows connection and world diagnostics in the co-op menu: link state, authority, round-trip time,
    /// clock offset, peer and boat counts, registry size, and the most recent error.
    /// </summary>
    public sealed class DebugOverlay
    {
        private const float SampleIntervalSec = 0.2f;
        private static readonly string TitleText = "Sailwind Co-op " + Plugin.Version + " (" + Plugin.Edition + ")";

        private readonly NetClock _clock;
        private readonly NetRegistry _registry;
        private readonly StringBuilder _sb = new StringBuilder(128);
        private GUIStyle _box;
        private GUIStyle _label;

        // Snapshotted on EventType.Layout so Layout and Repaint always match and Repaint allocates nothing.
        private float _nextSampleAt;
        private int _lastModeKey = -1;
        private string _viewMode = "Offline";
        private string _viewState = "idle";
        private bool _viewShowClientSlot;
        private string _viewClientSlot = "";
        private bool _viewShowLatency;
        private string _viewRtt = "—";
        private string _viewClockOffset = "—";
        private bool _viewShowClients;
        private string _viewClientsLabel = "Clients:";
        private string _viewClientsVal = "0";
        private bool _viewShowBubble;
        private string _viewBubble = "—";
        private string _viewAuthority = "—";
        private string _viewBoats = "—";
        private string _viewObjects = "0";
        private string _viewCoords = "—";
        private string _viewPatchHealth = "";
        private bool _viewConnectedDetails;
        private bool _viewShowAvatarDist;
        private string _viewAvatarDist = "";
        private string _viewAiBoats = "—";
        private string _viewEnv = "—";
        private bool _viewShowControlReq;
        private string _viewControlReq = "";
        private bool _viewShowError;
        private string _viewError = "";
#if EMBEDDED_OWNER_UNITY_QA
        private string _viewPrivateEmbeddedStatus = "";
#endif

        public DebugOverlay(NetClock clock, NetRegistry registry)
        {
            _clock = clock ?? throw new System.ArgumentNullException(nameof(clock));
            _registry = registry ?? throw new System.ArgumentNullException(nameof(registry));
        }

        public void Draw()
        {
            EnsureStyles();

            if (Event.current.type == EventType.Layout)
                RefreshSnapshot();

            const float w = 360f, h = 800f;
            var rect = new Rect(12, 12, w, h);
            GUI.Box(rect, TitleText, _box);

            GUILayout.BeginArea(new Rect(rect.x + 10, rect.y + 26, w - 20, h - 34));

            Line("Mode:", _viewMode);
            Line("State:", _viewState);
#if EMBEDDED_OWNER_UNITY_QA
            if (_viewPrivateEmbeddedStatus.Length != 0)
                GUILayout.Label(_viewPrivateEmbeddedStatus, _label);
#endif
            if (_viewShowClientSlot)
                Line("Client:", _viewClientSlot);

            if (_viewShowBubble)
            {
                Line("Bubble:", _viewBubble);
                Line("Authority:", _viewAuthority);
                Line("Boats:", _viewBoats);
            }

            if (_viewShowLatency)
            {
                Line("RTT:", _viewRtt);
                Line("Clock offset:", _viewClockOffset);
            }

            if (_viewShowClients)
                Line(_viewClientsLabel, _viewClientsVal);

            Line("Objects (NetId):", _viewObjects);
            Line("Coordinates:", _viewCoords);
            Line("Patch health:", _viewPatchHealth);

            if (_viewConnectedDetails)
            {
                if (_viewShowAvatarDist)
                    Line("Avatar distance:", _viewAvatarDist);

                Line("AI boats:", _viewAiBoats);
                Line("Environment:", _viewEnv);

                if (_viewShowControlReq)
                    Line("ControlRequest:", _viewControlReq);
            }

            if (_viewShowError)
                Line("Error:", _viewError);

            GUILayout.EndArea();
        }

        private void RefreshSnapshot()
        {
            var coop = CoopBehaviour.Instance;
            var auth = coop != null ? coop.Authority : null;
            var ded = coop != null ? coop.Dedicated : null;

            bool isBubbleHost = coop != null && coop.IsBubbleHosting;
            bool isDed = coop != null && coop.IsDedicatedActive;
            bool connected = SessionGateway.IsConnected();
            bool hasBubble = auth != null && auth.HasBubbleAssignment;
            int clientSlot = LocalInstanceSlot.CurrentSlot;

            int modeKey = (isBubbleHost ? 1 : 0)
                        | (isDed ? 2 : 0)
                        | (ded != null ? ((int)ded.State << 8) : 0)
                        | (hasBubble ? (1 << 12) : 0)
                        | (connected ? (1 << 13) : 0)
                        | ((clientSlot & 0x3F) << 14);
#if EMBEDDED_OWNER_UNITY_QA
            bool showPrivateHost = coop != null && IsolatedUnityQa.HasVerifiedOwnerRun;
            if (showPrivateHost) modeKey |= 1 << 20;
#endif
            float now = Time.unscaledTime;
            if (modeKey == _lastModeKey && now < _nextSampleAt)
                return;
            _lastModeKey = modeKey;
            _nextSampleAt = now + SampleIntervalSec;
#if EMBEDDED_OWNER_UNITY_QA
            // The read-only status overlay is usable without admin privileges.
            if (showPrivateHost)
            {
                var status = coop.ReadEmbeddedHostStatus();
                _viewPrivateEmbeddedStatus = status.SummaryText + EmbeddedQaSecondClientReadiness.StatusNote(status);
            }
            else _viewPrivateEmbeddedStatus = "";
#endif
            _viewShowClientSlot = clientSlot > 0;
            if (_viewShowClientSlot)
                _viewClientSlot = "#" + (clientSlot + 1) + " (slot " + clientSlot + ")";

            if (isBubbleHost)
                _viewMode = "Embedded Bubble Host";
            else if (isDed)
                _viewMode = "Dedicated Client";
            else
                _viewMode = "Offline";

            if (isBubbleHost)
            {
                int hostPort = coop.BubbleHostPort;
                if (ded != null && ded.IsActive)
                {
                    _viewState = ded.State == DedicatedClientState.Playing && hostPort > 0
                        ? FormatWithPort("playing", hostPort)
                        : DedicatedStateText(ded.State);
                }
                else
                {
                    _viewState = hostPort > 0 ? FormatWithPort("hosting", hostPort) : "hosting";
                }
            }
            else if (isDed && ded != null)
            {
                _viewState = DedicatedStateText(ded.State);
            }
            else
            {
                _viewState = DedicatedStateText(ded?.State ?? DedicatedClientState.Idle);
            }

            _viewShowBubble = connected || isBubbleHost || isDed || hasBubble;
            if (_viewShowBubble)
            {
                if (hasBubble)
                {
                    _sb.Length = 0;
                    _sb.Append('#').Append(auth.ActiveBubbleId).Append(" (epoch ").Append(auth.ActiveBubbleEpoch).Append(')');
                    _viewBubble = _sb.ToString();

                    _sb.Length = 0;
                    _sb.Append(auth.IsBubbleLeader ? "Leader" : "Member")
                       .Append(" (NetId ").Append(auth.LocalNetId)
                       .Append(", leader ").Append(auth.LeaderNetId).Append(')');
                    _viewAuthority = _sb.ToString();
                }
                else
                {
                    _viewBubble = "pending";
                    _viewAuthority = "—";
                }

                _viewBoats = BoatsText(coop, hasBubble);
            }

            _viewShowLatency = connected || isDed;
            if (_viewShowLatency)
            {
                _viewRtt = _clock.HasSample ? _clock.RttMs.ToString("0") + " ms" : "—";
                _viewClockOffset = _clock.HasSample ? _clock.OffsetMs.ToString("0") + " ms" : "—";
            }

            if (isBubbleHost)
            {
                _viewShowClients = true;
                _viewClientsLabel = "Server / Bubble:";
                int totalPlaying = coop.EmbeddedHost != null ? coop.EmbeddedHost.PlayingCount : 0;
                int bubblePeers = ded?.Bubbles != null ? ded.Bubbles.OtherMemberCount : 0;
                _viewClientsVal = totalPlaying + " / " + bubblePeers;
            }
            else if (ded != null && ded.State == DedicatedClientState.Playing && ded.Bubbles != null)
            {
                _viewShowClients = true;
                _viewClientsLabel = "Bubble peers:";
                _viewClientsVal = ded.Bubbles.OtherMemberCount.ToString();
            }
            else
            {
                _viewShowClients = false;
            }

            _viewObjects = CountAll().ToString();
            _viewCoords = CoordText();
            _viewPatchHealth = PatchHealth.Summary;

            _viewConnectedDetails = connected && coop != null && coop.Players != null;
            if (_viewConnectedDetails)
            {
                float d = coop.Players.NearestRemoteDistance;
                _viewShowAvatarDist = d >= 0f;
                if (_viewShowAvatarDist)
                    _viewAvatarDist = d.ToString("0.0") + " m";

                _viewAiBoats = NpcBoatText(coop);
                _viewEnv = EnvText();
                _viewShowControlReq = coop.Controls != null;
                if (_viewShowControlReq)
                    _viewControlReq = coop.Controls.LastControlRequestText ?? "";
            }
            else
            {
                _viewShowAvatarDist = false;
                _viewShowControlReq = false;
            }

            string err = ded != null && ded.State == DedicatedClientState.Failed ? ded.LastError : null;
            _viewShowError = !string.IsNullOrEmpty(err);
            _viewError = err ?? "";
        }

        private string FormatWithPort(string prefix, int port)
        {
            _sb.Length = 0;
            _sb.Append(prefix).Append(" (:").Append(port).Append(')');
            return _sb.ToString();
        }

        private string BoatsText(CoopBehaviour coop, bool hasBubble)
        {
            int sim = 0;
            int slaved = 0;
            if (GameState.playing)
            {
                if (hasBubble)
                {
                    var all = BoatLocator.FindAllBoats();
                    for (int i = 0; i < all.Count; i++)
                    {
                        Transform b = all[i];
                        if (b == null) continue;
                        ushort idx = BoatLocator.IndexOf(b);
                        if (idx == BoatLocator.NoBoat) continue;
                        if (SessionGateway.SimulatesBoat(idx)) sim++;
                        else if (SessionGateway.DrivesRemoteBoat(idx)) slaved++;
                    }
                }
            }

            int far = coop?.Dedicated?.FarBoats != null ? coop.Dedicated.FarBoats.ActiveCount : 0;
            _sb.Length = 0;
            _sb.Append("sim ").Append(sim).Append(", slave ").Append(slaved);
            if (far > 0 || (coop != null && (coop.IsDedicatedActive || coop.IsBubbleHosting)))
                _sb.Append(", far ").Append(far);
            return _sb.ToString();
        }

        private static string DedicatedStateText(DedicatedClientState s)
        {
            switch (s)
            {
                case DedicatedClientState.Idle: return "idle";
                case DedicatedClientState.Connecting: return "connecting...";
                case DedicatedClientState.Handshaking: return "handshaking...";
                case DedicatedClientState.CheckingMods: return "checking mods...";
                case DedicatedClientState.FetchingTemplate: return "fetching template...";
                case DedicatedClientState.WaitingSpawnSelection: return "choosing spawn...";
                case DedicatedClientState.LoadingBootstrap: return "loading world...";
                case DedicatedClientState.WaitingCatchUp: return "syncing catch-up...";
                case DedicatedClientState.Playing: return "playing";
                case DedicatedClientState.Failed: return "failed";
                default: return s.ToString();
            }
        }

        // interaction diagnostics (Stage 2 debug)
        private static GoPointer _gp;
        private static FieldInfo _fPointed, _fHit, _fSticky;
        private static PlayerEmbarkerNew _emb;
        private static FieldInfo _fEmbarked;

        /// <summary>
        /// What the local player's GoPointer currently sees: the button it's targeting and
        /// the collider its ray hit. Aim at the same winch on host vs client and compare:
        /// a different/empty hit on the client points at a raycast/coordinate problem; a hit
        /// with no button points at button gating; a button that won't activate points at us.
        /// </summary>
        private static string InteractText()
        {
            try
            {
                if (_gp == null) _gp = Object.FindObjectOfType<GoPointer>();
                if (_gp == null) return "GoPointer not found";

                var tp = typeof(GoPointer);
                if (_fPointed == null) _fPointed = tp.GetField("pointedAtButton", BindingFlags.NonPublic | BindingFlags.Instance);
                if (_fHit == null) _fHit = tp.GetField("hit", BindingFlags.NonPublic | BindingFlags.Instance);

                var btn = _fPointed != null ? _fPointed.GetValue(_gp) as GoPointerButton : null;
                string btnTxt = btn != null
                    ? (string.IsNullOrEmpty(btn.lookText) ? btn.name : btn.lookText)
                    : "—";

                string hitName = "—";
                if (_fHit != null && _fHit.GetValue(_gp) is RaycastHit rh && rh.collider != null)
                    hitName = rh.collider.name;

                if (_fSticky == null) _fSticky = tp.GetField("stickyClickedButton", BindingFlags.NonPublic | BindingFlags.Instance);
                var held = _fSticky != null ? _fSticky.GetValue(_gp) as GoPointerButton : null;
                string heldTxt = held != null ? "YES" : "—";

                if (_emb == null) _emb = Object.FindObjectOfType<PlayerEmbarkerNew>();
                string emb = "?";
                if (_emb != null)
                {
                    if (_fEmbarked == null) _fEmbarked = typeof(PlayerEmbarkerNew).GetField("embarked", BindingFlags.NonPublic | BindingFlags.Instance);
                    if (_fEmbarked != null) emb = ((bool)_fEmbarked.GetValue(_emb)).ToString();
                }

                return "btn:" + btnTxt + " holding:" + heldTxt + " emb:" + emb;
            }
            catch (System.Exception e)
            {
                return "err " + e.Message;
            }
        }

        /// <summary>
        /// Широта/долгота локального игрока в градусах глобуса игры. Ваниль сама считает их через
        /// FloatingOriginManager.GetGlobeCoords (1° = 9000 юнитов реального пространства): x = долгота
        /// (E/W), z = широта (N/S) — тот же формат, что в описании миссий («36 N, 4 E»).
        /// </summary>
        private static string CoordText()
        {
            try
            {
                var fom = FloatingOriginManager.instance;
                var obs = Refs.observerMirror;
                if (fom == null || obs == null) return "—";
                Vector3 g = fom.GetGlobeCoords(obs.transform);
                string ns = g.z < 0f ? "S" : "N";
                string ew = g.x < 0f ? "W" : "E";
                return Mathf.Abs(g.z).ToString("0.00") + "° " + ns + ", " + Mathf.Abs(g.x).ToString("0.00") + "° " + ew;
            }
            catch (System.Exception e)
            {
                return "err " + e.Message;
            }
        }

        /// <summary>Native NPC slot and follower binding counts for diagnosing visibility.</summary>
        private static string NpcBoatText(CoopBehaviour coop)
        {
            try
            {
                string s = Sync.NpcBoatLocator.TryNetworkBoats(out var boats)
                    ? boats.Length.ToString()
                    : "native slots unavailable";
                if (coop.NpcBoats != null && SessionGateway.IsBubbleMember())
                    s += ", slaved " + coop.NpcBoats.SlavedCount;
                return s;
            }
            catch (System.Exception e)
            {
                return "err " + e.Message;
            }
        }

        /// <summary>Live env readout (wind speed + time of day) — compare both windows to verify parity.</summary>
        private static string EnvText()
        {
            float windMag = Wind.currentWind.magnitude;
            string t = Sun.sun != null ? Sun.sun.localTime.ToString("0.00") : "—";
            return "wind " + windMag.ToString("0.0") + ", t " + t;
        }

        private int CountAll()
        {
            int n = 0;
            foreach (var _ in _registry.All) n++;
            return n;
        }

        private void Line(string label, string val)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(label, _label, GUILayout.Width(130));
            GUILayout.Label(val, _label);
            GUILayout.EndHorizontal();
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
