#if EMBEDDED_OWNER_UNITY_QA
using System;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    public sealed partial class CoopBehaviour
    {
        private string _privateOwnerWorldText = "", _privateOwnerActionMessage;
        private EmbeddedPrivateOwnerActionProof _privateOwnerView;
        private float _nextPrivateOwnerProofAt;
        private const string PrivateOwnerWorldField = "CoopPrivateOwnerWorldId";
        private bool _privateOwnerWorldTyping;
        private GUIStyle _privateOwnerActionLabel;
        private bool PrivateOwnerActionsTyping => ShowsPrivateOwnerActions && _privateOwnerWorldTyping;

        private void DrawPrivateOwnerActions()
        {
            if (!ShowsPrivateOwnerActions || Screen.width < 220 || Screen.height < 270)
            {
                _privateOwnerWorldTyping = false;
                return;
            }

            // Do not hash the pinned witness on every Unity GUI event.
            // Every actual click independently rechecks it through TryDispatch.
            if (Event.current.type == EventType.Layout && Time.realtimeSinceStartup >= _nextPrivateOwnerProofAt)
            {
                _nextPrivateOwnerProofAt = Time.realtimeSinceStartup + 1f;
                _privateOwnerView = ReadPrivateOwnerActionProof();
            }
            var displayed = _privateOwnerView;
            ForgetStalePrivateOwnerWorldPick(displayed);
            string blocked = ReadPrivateOwnerActionBlock() ?? displayed.Block;
            bool ready = blocked == null && displayed.Ready;

            const float margin = 12f;
            float width = Mathf.Min(424f, Screen.width - margin * 2f);
            bool showWorldBrowser = Screen.height >= 410;
            var box = new Rect(Screen.width - width - margin, margin, width, showWorldBrowser ? 370f : 213f);
            GUI.Box(box, "Private Embedded QA");
            bool wasEnabled = GUI.enabled;
            EmbeddedPrivateOwnerAction action = default;
            Guid requested = Guid.Empty, chosen = Guid.Empty;
            bool refresh = false;
            GUILayout.BeginArea(new Rect(box.x + 10f, box.y + 24f, width - 20f, box.height - 30f));
            try
            {
                if (displayed.Pin != null) GUILayout.Label("Local slot " + displayed.Pin.Slot + " · Loopback only");
                GUILayout.Label("World ID for Continue");
                GUI.SetNextControlName(PrivateOwnerWorldField);
                _privateOwnerWorldText = GUILayout.TextField(_privateOwnerWorldText, 36);
                bool hasWorldId = EmbeddedPrivateOwnerActions.TryParseWorldId(_privateOwnerWorldText, out var typed);
                _privateOwnerWorldTyping = GUIUtility.keyboardControl != 0 &&
                    string.Equals(GUI.GetNameOfFocusedControl(), PrivateOwnerWorldField, StringComparison.Ordinal);

                GUILayout.BeginHorizontal();
                try
                {
                    GUI.enabled = wasEnabled && ready;
                    if (GUILayout.Button("Host New World")) action = EmbeddedPrivateOwnerAction.HostNew;
                    GUI.enabled = wasEnabled && ready && hasWorldId;
                    if (GUILayout.Button("Continue Hosted World"))
                    {
                        action = EmbeddedPrivateOwnerAction.Continue;
                        requested = typed;
                    }
                }
                finally
                {
                    GUI.enabled = wasEnabled;
                    GUILayout.EndHorizontal();
                }
                _privateOwnerActionLabel ??= new GUIStyle(GUI.skin.label) { wordWrap = true };
                if (!ready) GUILayout.Label(blocked ?? "Checking the private owner controls.", _privateOwnerActionLabel);
                else if (!hasWorldId) GUILayout.Label("Enter the ID of an existing stopped world to continue.", _privateOwnerActionLabel);
                if (!string.IsNullOrEmpty(_privateOwnerActionMessage)) GUILayout.Label(_privateOwnerActionMessage, _privateOwnerActionLabel);
                if (showWorldBrowser) DrawPrivateOwnerSavedWorlds(ready, displayed, out refresh, out chosen);
            }
            finally
            {
                GUI.enabled = wasEnabled;
                GUILayout.EndArea();
            }

            if (refresh) { RefreshPrivateOwnerWorldList(displayed); return; }
            if (chosen != Guid.Empty) { ChoosePrivateOwnerSavedWorld(displayed, chosen); return; }
            if (action == default) return;
            // Do not change the world while a GUI layout group is open.
            Guid attempted = Guid.Empty;
            try { TryInvokePrivateOwnerHostAction(action, requested, displayed, out attempted, out _privateOwnerActionMessage); }
            catch (Exception e) when (EmbeddedUnityQaOwnerPin.IsIdentityReadFailure(e) || e is InvalidOperationException)
            {
                _privateOwnerActionMessage = EmbeddedHost?.RecoveryRequired == true
                    ? "Recovery required. See the game log."
                    : "The owner start could not be confirmed. See the game log.";
                Plugin.Logger?.LogWarning("[Embedded QA] Private owner start: " + e.Message);
            }
            if (attempted != Guid.Empty) _privateOwnerWorldText = attempted.ToString("N");
            _nextPrivateOwnerProofAt = 0f;
            GUI.FocusControl("");
            _privateOwnerWorldTyping = false;
        }
    }
}
#endif
