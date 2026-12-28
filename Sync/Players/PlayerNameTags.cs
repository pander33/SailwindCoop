using System;
using System.Collections.Generic;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Optional names over other players (<c>Coop/ShowPlayerNames</c>, off by default, local only).
    /// The text stands in the world but is drawn over everything: the font material does not test
    /// depth. Each label is placed in <c>onPreCull</c>, after the boats, the avatars and the camera
    /// have all reached their final pose of the frame.
    /// </summary>
    internal sealed class PlayerNameTags
    {
        private const float AboveHead = 0.35f;
        private const float OutlineOffset = 0.05f;     // share of the text height
        private const int FontSize = 36;
        private const float NameRefreshSec = 1f;

        private static readonly Color FaceColor = new Color(0.97f, 0.93f, 0.83f, 1f);
        private static readonly Color OutlineColor = new Color(0.07f, 0.05f, 0.03f, 0.75f);

        private sealed class Tag
        {
            internal GameObject Go;
            internal readonly TextMesh[] Texts = new TextMesh[5];   // four outline copies, then the face
            internal readonly Renderer[] Renderers = new Renderer[5];
            internal string Name = "";
        }

        private readonly PlayerSync _players;
        private readonly Dictionary<uint, Tag> _tags = new Dictionary<uint, Tag>();
        private readonly List<uint> _present = new List<uint>();
        private readonly List<uint> _stale = new List<uint>();
        private readonly List<Renderer> _hidden = new List<Renderer>();
        private Camera _hiddenFor;
        private Camera _fadeCamera;
        private OVRScreenFade _fade;
        private bool _hooked;

        /// <summary>Fullscreen trade and currency books that labels must not draw over.</summary>
        internal static bool BlockingGameUiOpen =>
            (EconomyUI.instance != null && EconomyUI.instance.uiActive) ||
            (CurrencyExchangeUI.instance != null && CurrencyExchangeUI.instance.uiActive);
        private bool _broken;
        private float _namesAt;
        private CoopLog.Repeat _failures;

        internal PlayerNameTags(PlayerSync players)
        {
            _players = players;
        }

        internal void Tick(bool visible)
        {
            if (!visible || _broken)
            {
                if (_hooked || _tags.Count > 0) Clear();
                return;
            }

            _players.CollectRemoteIds(_present);
            _stale.Clear();
            foreach (uint id in _tags.Keys)
                if (!_present.Contains(id)) _stale.Add(id);
            foreach (uint id in _stale)
            {
                Destroy(_tags[id]);
                _tags.Remove(id);
            }

            bool refresh = Time.unscaledTime >= _namesAt;
            if (refresh) _namesAt = Time.unscaledTime + NameRefreshSec;
            foreach (uint id in _present)
            {
                if (!_tags.TryGetValue(id, out Tag tag) || tag.Go == null)
                    _tags[id] = tag = Create(id);
                else if (!refresh)
                    continue;
                string name = PlayerNameTagLogic.CleanName(SessionGateway.GetPlayerName(id));
                if (name == tag.Name) continue;
                tag.Name = name;
                foreach (TextMesh text in tag.Texts) text.text = name;
            }

            if (_hooked) return;
            Camera.onPreCull += Place;
            Camera.onPostRender += Restore;
            _hooked = true;
        }

        internal void Clear()
        {
            if (_hooked)
            {
                Camera.onPreCull -= Place;
                Camera.onPostRender -= Restore;
            }
            _hidden.Clear();
            _hiddenFor = null;
            _fadeCamera = null;
            _fade = null;
            _hooked = false;
            foreach (Tag tag in _tags.Values) Destroy(tag);
            _tags.Clear();
            _namesAt = 0f;
        }

        /// <summary>The session is over; a failure in it does not carry over to the next one.</summary>
        internal void Reset()
        {
            Clear();
            _broken = false;
        }

        private static void Destroy(Tag tag)
        {
            if (tag.Go != null) UnityEngine.Object.Destroy(tag.Go);
        }

        private static Tag Create(uint netId)
        {
            Font font = CoopBehaviour.Instance?.GameUiFont;
            if (font == null) font = Resources.GetBuiltinResource<Font>("Arial.ttf");
            var tag = new Tag { Go = new GameObject("coop name tag " + netId) };
            UnityEngine.Object.DontDestroyOnLoad(tag.Go);
            for (int i = 0; i < tag.Texts.Length; i++)
            {
                bool face = i == tag.Texts.Length - 1;
                var go = new GameObject(face ? "face" : "outline");
                go.transform.SetParent(tag.Go.transform, false);
                if (!face)
                    go.transform.localPosition = new Vector3((i & 1) == 0 ? -OutlineOffset : OutlineOffset,
                        (i & 2) == 0 ? -OutlineOffset : OutlineOffset, 0f);
                TextMesh text = go.AddComponent<TextMesh>();
                text.richText = false;   // a name is text, not markup
                text.font = font;
                text.fontSize = FontSize;
                text.characterSize = 10f / FontSize;   // one unit high at scale 1
                text.anchor = TextAnchor.LowerCenter;
                text.alignment = TextAlignment.Center;
                Renderer renderer = go.GetComponent<MeshRenderer>();
                renderer.sharedMaterial = font.material;
                renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                renderer.receiveShadows = false;
                renderer.sortingOrder = face ? 101 : 100;   // after the sea and other transparent surfaces
                renderer.enabled = false;
                tag.Texts[i] = text;
                tag.Renderers[i] = renderer;
            }
            return tag;
        }

        private void Place(Camera camera)
        {
            try
            {
                if (camera == null) return;
                // Portraits, charts, reflections and outlines must not contain names.
                bool screen = !camera.orthographic &&
                    (camera.targetTexture == null || camera == _players.PickRenderCamera());
                bool blocked = screen && BlockingGameUiOpen;
                float screenFade = screen && !blocked ? ScreenFade(camera) : 0f;
                foreach (KeyValuePair<uint, Tag> entry in _tags)
                {
                    Tag tag = entry.Value;
                    if (tag.Go == null) continue;
                    bool draws = _players.TryGetNameTagAnchor(entry.Key, out Vector3 head, out int layer);
                    if (draws)
                        for (int i = 0; i < tag.Texts.Length; i++) tag.Texts[i].gameObject.layer = layer;
                    else
                        layer = tag.Texts[0].gameObject.layer;
                    // A camera that cannot see the label leaves it as it is. The game renders such
                    // cameras in the middle of the main one, so a change here would reach the screen.
                    if ((camera.cullingMask & (1 << layer)) == 0) continue;
                    if (screen) PlaceTag(tag, camera, draws && !blocked, head, screenFade);
                    else Hide(tag, camera);
                }
            }
            catch (Exception e)
            {
                _broken = true;   // Tick removes the labels; the session itself goes on
                Plugin.Logger.ReportError("[NameTags] placing failed, names are off", e, ref _failures);
            }
        }

        /// <summary>Hidden for this camera only; <see cref="Restore"/> shows the label again.</summary>
        private void Hide(Tag tag, Camera camera)
        {
            foreach (Renderer renderer in tag.Renderers)
            {
                if (!renderer.enabled) continue;
                renderer.enabled = false;
                _hidden.Add(renderer);
                _hiddenFor = camera;
            }
        }

        private void Restore(Camera camera)
        {
            if (camera != _hiddenFor) return;
            foreach (Renderer renderer in _hidden)
                if (renderer != null) renderer.enabled = true;
            _hidden.Clear();
            _hiddenFor = null;
        }

        private float ScreenFade(Camera camera)
        {
            if (GameState.eyesFullyClosed) return 1f;
            if (camera != _fadeCamera)
            {
                _fadeCamera = camera;
                _fade = camera.GetComponent<OVRScreenFade>();
            }
            float fade = Blackout.currentAlpha;
            if (_fade != null && _fade.currentAlpha > fade) fade = _fade.currentAlpha;
            return fade;
        }

        private void PlaceTag(Tag tag, Camera camera, bool wanted, Vector3 head, float screenFade)
        {
            float alpha = 0f;
            if (wanted && screenFade < 1f)
            {
                Transform eye = camera.transform;
                Vector3 position = head + Vector3.up * AboveHead;
                Vector3 offset = position - eye.position;
                float depth = Vector3.Dot(offset, eye.forward);
                if (depth > camera.nearClipPlane)
                {
                    alpha = PlayerNameTagLogic.Opacity(offset.magnitude, screenFade);
                    if (alpha > 0.01f)
                    {
                        Transform root = tag.Go.transform;
                        root.position = position;
                        root.rotation = eye.rotation;
                        root.localScale = Vector3.one * PlayerNameTagLogic.TextHeight(depth, camera.fieldOfView);
                    }
                }
            }

            bool show = alpha > 0.01f;
            for (int i = 0; i < tag.Texts.Length; i++)
            {
                if (show)
                {
                    Color color = i == tag.Texts.Length - 1 ? FaceColor : OutlineColor;
                    color.a *= alpha;
                    if (tag.Texts[i].color != color) tag.Texts[i].color = color;
                }
                if (tag.Renderers[i].enabled != show) tag.Renderers[i].enabled = show;
            }
        }
    }
}
