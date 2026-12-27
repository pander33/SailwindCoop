using System;
using System.Collections.Generic;
using SailwindCoop.Avatar;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    public sealed partial class CoopMenuUI
    {
        private readonly Dictionary<Guid, RenderTexture> _portraits = new Dictionary<Guid, RenderTexture>();
        private NpcPreviewStudio _portraitStudio;
        private float _nextPortrait;
        private bool _portraitFailed;

        internal void ClearCrewPortraits()
        {
            _portraitStudio?.Dispose();
            _portraitStudio = null;
            foreach (var face in _portraits.Values)
            {
                if (face == null) continue;
                face.Release();
                UnityEngine.Object.Destroy(face);
            }
            _portraits.Clear();
            _portraitFailed = false;
            _nextPortrait = 0f;
        }

        // Share the character studio's preview layer only while the editor is closed.
        // Snapshot at most one head per frame, then release the camera and rig.
        internal void TickCrewPortraits()
        {
            var members = _viewCrewRoster?.Members;
            if (!_visible || _panel != Panel.Crew || _teamsOpen || _viewAvatarOpen || members == null)
            {
                if (_portraitStudio != null || _portraits.Count != 0 || _portraitFailed) ClearCrewPortraits();
                return;
            }
            if (_portraitFailed || Time.unscaledTime < _nextPortrait) return;
            try
            {
                foreach (var member in members)
                {
                    if (member == null || !member.Online || member.OnlineNetId == 0 ||
                        _portraits.ContainsKey(member.PlayerId)) continue;
                    if (_portraitStudio == null)
                    {
                        _portraitStudio = new NpcPreviewStudio { Framing = NpcPreviewStudio.FramingMode.HeadAndHat };
                        _portraitStudio.SetViewportSize(96, 96);
                    }
                    if (!_coop.Players.ShowCrewPortrait(member.OnlineNetId, _portraitStudio)) continue;
                    _portraitStudio.RenderNow(Time.unscaledTime);
                    if (_portraitStudio.Texture == null) continue;
                    var face = new RenderTexture(96, 96, 0, RenderTextureFormat.ARGB32);
                    _portraits.Add(member.PlayerId, face);
                    var previous = RenderTexture.active;
                    try { Graphics.Blit(_portraitStudio.Texture, face); }
                    finally { RenderTexture.active = previous; }
                    return;
                }
                _portraitStudio?.Dispose();
                _portraitStudio = null;
                _nextPortrait = Time.unscaledTime + 2f;
            }
            catch (Exception ex)
            {
                ClearCrewPortraits();
                _portraitFailed = true;
                Plugin.Logger.LogWarning("[Crew] Portrait preview unavailable: " + ex.Message);
            }
        }
    }
}
