#if EMBEDDED_OWNER_UNITY_QA
using System;
using System.Globalization;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    public sealed partial class CoopBehaviour
    {
        private EmbeddedSavedWorldListing _privateOwnerWorldListing;
        private EmbeddedPrivateOwnerActionProof _privateOwnerWorldListProof;
        private string _privateOwnerWorldListMessage, _privateOwnerBrowsedWorldText;
        private EmbeddedPrivateOwnerActionProof _privateOwnerBrowsedWorldProof;
        private Vector2 _privateOwnerWorldScroll;

        private void DrawPrivateOwnerSavedWorlds(bool ready, EmbeddedPrivateOwnerActionProof displayed,
            out bool refresh, out Guid chosen)
        {
            chosen = Guid.Empty;
            bool available = ready && displayed.Pin?.Slot == LocalInstanceSlot.CurrentSlot;
            bool wasEnabled = GUI.enabled;
            GUI.enabled = wasEnabled && available;
            try { refresh = GUILayout.Button("Refresh Saved Worlds"); }
            finally { GUI.enabled = wasEnabled; }
            if (!available) return;

            var listing = _privateOwnerWorldListing;
            if (listing == null || !_privateOwnerWorldListProof.Matches(displayed))
            {
                GUILayout.Label(_privateOwnerWorldListMessage ?? "Refresh to see saved worlds for this slot.", _privateOwnerActionLabel);
                return;
            }

            if (listing.Unavailable)
                GUILayout.Label("Could not read the saved-world folder. No files were changed.", _privateOwnerActionLabel);
            else if (listing.Worlds.Count == 0 && !listing.Skipped && !listing.Limited)
                GUILayout.Label("No stopped worlds saved by this local slot.", _privateOwnerActionLabel);
            if (listing.Skipped)
                GUILayout.Label("Busy or unverifiable worlds were skipped. Stop any running host and refresh.", _privateOwnerActionLabel);
            if (listing.Limited)
                GUILayout.Label("Showing a limited scan. If your world is absent, enter its ID above.", _privateOwnerActionLabel);
            if (listing.Worlds.Count == 0) return;

            GUILayout.Label("Choose an available world. Continue checks its checkpoint again.", _privateOwnerActionLabel);
            _privateOwnerWorldScroll = GUILayout.BeginScrollView(_privateOwnerWorldScroll, GUILayout.Height(82f));
            try
            {
                foreach (var world in listing.Worlds)
                {
                    string label = world.WorldId.ToString("D") + "  ·  #" +
                        world.Generation.ToString(CultureInfo.InvariantCulture);
                    if (world.RequiresStandaloneForServerPlugins)
                    {
                        GUILayout.Label(label + "\nRequires standalone Dedicated: this world uses server plugins.",
                            _privateOwnerActionLabel);
                    }
                    else if (GUILayout.Button(label)) chosen = world.WorldId;
                }
            }
            finally { GUILayout.EndScrollView(); }
        }

        private void RefreshPrivateOwnerWorldList(EmbeddedPrivateOwnerActionProof displayed)
        {
            TryReadPrivateOwnerWorldList(displayed, out _privateOwnerWorldListing,
                out _privateOwnerWorldListProof, out _privateOwnerWorldListMessage);
            _privateOwnerWorldScroll = Vector2.zero;
        }

        private void ForgetStalePrivateOwnerWorldPick(EmbeddedPrivateOwnerActionProof displayed)
        {
            if (_privateOwnerBrowsedWorldText == null) return;
            bool fromBrowser = string.Equals(_privateOwnerWorldText, _privateOwnerBrowsedWorldText, StringComparison.Ordinal);
            if (fromBrowser && _privateOwnerBrowsedWorldProof.Matches(displayed) &&
                displayed.Pin.Slot == LocalInstanceSlot.CurrentSlot &&
                _privateOwnerWorldListProof.Matches(displayed) &&
                EmbeddedPrivateOwnerActions.TryParseWorldId(_privateOwnerBrowsedWorldText, out var chosen) &&
                _privateOwnerWorldListing?.HasEmbeddedCandidate(chosen) == true) return;
            if (fromBrowser) _privateOwnerWorldText = "";
            _privateOwnerBrowsedWorldText = null;
            _privateOwnerBrowsedWorldProof = default;
        }

        private void ChoosePrivateOwnerSavedWorld(EmbeddedPrivateOwnerActionProof displayed, Guid chosen)
        {
            var current = ReadPrivateOwnerActionProof();
            if (!EmbeddedPrivateOwnerWorldBrowser.AllowsDisplayedChoice(_privateOwnerWorldListing,
                _privateOwnerWorldListProof, displayed, current, chosen)) return;
            _privateOwnerWorldText = _privateOwnerBrowsedWorldText = chosen.ToString("D");
            _privateOwnerBrowsedWorldProof = current;
            GUI.FocusControl("");
            _privateOwnerWorldTyping = false;
        }
    }
}
#endif
