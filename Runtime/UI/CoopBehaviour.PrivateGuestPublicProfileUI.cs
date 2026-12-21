#if EMBEDDED_OWNER_UNITY_QA
using System;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    public sealed partial class CoopBehaviour
    {
        private string _privateGuestProfileMessage;
        private GUIStyle _privateGuestProfileLabel;

        // The shared title test does not check the owner role or access files.
        private bool ShowsPrivateGuestPublicProfile =>
            _overlayVisible && IsolatedUnityQa.HasVerifiedGuestRun && IsPrivateOwnerAtIdleTitle();

        private void DrawPrivateGuestPublicProfile()
        {
            if (!ShowsPrivateGuestPublicProfile || Dedicated?.CanInspectColdPrivateQaGuestProfile != true)
            {
                _privateGuestProfileMessage = null;
                return;
            }
            if (Screen.width < 260 || Screen.height < 210) return;

            const float margin = 12f;
            float width = Mathf.Min(424f, Screen.width - margin * 2f);
            var box = new Rect(Screen.width - width - margin, margin, width, 175f);
            GUI.Box(box, "Private Embedded QA · Guest B");
            bool inspect;
            GUILayout.BeginArea(new Rect(box.x + 10f, box.y + 24f, width - 20f, box.height - 30f));
            try
            {
                _privateGuestProfileLabel ??= new GUIStyle(GUI.skin.label) { wordWrap = true };
                GUILayout.Label("Check the existing profile in this disposable slot. This does not join a world.", _privateGuestProfileLabel);
                inspect = GUILayout.Button("Inspect Existing Guest Profile");
                if (_privateGuestProfileMessage != null)
                    GUILayout.Label(_privateGuestProfileMessage, _privateGuestProfileLabel);
            }
            finally { GUILayout.EndArea(); }

            if (!inspect || !ShowsPrivateGuestPublicProfile) return;
            var client = Dedicated;
            if (client != null && client.TryInspectPrivateQaGuestPublicProfile(out var snapshot) &&
                ReferenceEquals(client, Dedicated) && ShowsPrivateGuestPublicProfile)
                _privateGuestProfileMessage = "Inspected slot " + snapshot.Slot + " · Player ID " + snapshot.PlayerId.ToString("D") + ".";
            else
                _privateGuestProfileMessage = "Could not verify an existing primary. Check the staged profile for this B slot and try again.";
        }
    }
}
#endif
