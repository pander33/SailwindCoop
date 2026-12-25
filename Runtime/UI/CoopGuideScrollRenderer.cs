using System;
using System.Text;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    /// <summary>
    /// Renders the 5 Co-op Guide pages into 1:1 square parchment Texture2Ds matching Sailwind's
    /// native ShipItemScroll.page UV layout, and refreshes all tracked guide scrolls when keys change.
    /// </summary>
    internal static class CoopGuideScrollRenderer
    {
        // Sailwind's native ShipItemScroll.page quad is 1:1 square (UV [0,1]x[0,1]).
        private const int TexSize = 768;
        private const int RenderLayer = 31;
        private const int WrapColumns = 38;

        private static Font _font;
        private static bool _ownsFont;
        private static Texture2D _parchment;
        private static Texture2D[] _pages;
        private static string _renderedSignature;
        private static volatile bool _dirty;

        internal static CoopGuideContent.GuideKeys CurrentKeys()
        {
            var cfg = Plugin.Cfg;
            if (cfg == null)
                return new CoopGuideContent.GuideKeys("V", "G", "H");

            string voice = cfg.VoiceOpenMic.Value
                ? "Open mic"
                : CoopKeybinds.FormatKey(cfg.PushToTalkKey.Value);
            string emote = CoopKeybinds.FormatKey(cfg.EmoteKey.Value);
            string give = CoopKeybinds.FormatKey(cfg.GiveKey.Value);
            return new CoopGuideContent.GuideKeys(voice, emote, give);
        }

        internal static void MarkDirty() => _dirty = true;

        internal static void FlushIfDirty()
        {
            if (!_dirty) return;
            _dirty = false;
            if (_pages == null) return;
            EnsurePages(forceRebuild: false);
        }

        internal static Texture[] GetPages()
        {
            EnsurePages(forceRebuild: false);
            return _pages ?? Array.Empty<Texture>();
        }

        internal static void EnsurePages(bool forceRebuild)
        {
            var keys = CurrentKeys();
            string signature = keys.Voice + "|" + keys.Emote + "|" + keys.Give;
            if (!forceRebuild && _pages != null && _pages.Length == 5 &&
                string.Equals(_renderedSignature, signature, StringComparison.Ordinal))
                return;

            CoopGuideContent.GuidePage[] model = CoopGuideContent.BuildPages(keys);
            Texture2D[] next = RenderAllPages(model);
            if (next == null || next.Length != model.Length) return;

            Texture2D[] old = _pages;
            _pages = next;
            _renderedSignature = signature;

            CoopGuideScrollPatches.RefreshTrackedGuides(_pages);

            if (old != null)
            {
                for (int i = 0; i < old.Length; i++)
                    if (old[i] != null) UnityEngine.Object.Destroy(old[i]);
            }
        }

        private static Texture2D[] RenderAllPages(CoopGuideContent.GuidePage[] pages)
        {
            EnsureFontAndParchment();
            var result = new Texture2D[pages.Length];
            GameObject rig = null;
            Camera cam = null;
            Material backdropMat = null;
            RenderTexture rt = null;
            RenderTexture prevActive = RenderTexture.active;
            bool prevFog = RenderSettings.fog;

            try
            {
                var wrappedBodies = new string[pages.Length];
                var allBodyText = new StringBuilder(1024);
                var allHeadingText = new StringBuilder(256);
                var allCounterText = new StringBuilder(64);
                for (int i = 0; i < pages.Length; i++)
                {
                    wrappedBodies[i] = CoopGuideContent.WrapLines(pages[i].Lines, WrapColumns);
                    allBodyText.Append(wrappedBodies[i]);
                    allHeadingText.Append(pages[i].Heading);
                    allCounterText.Append(pages[i].Number).Append('/').Append(pages[i].Total);
                }

                PrewarmFontAtlas(allCounterText.ToString(), allHeadingText.ToString(), allBodyText.ToString());

                rig = new GameObject("CoopGuideRenderRig");
                rig.hideFlags = HideFlags.HideAndDontSave;
                rig.transform.position = new Vector3(0f, -9200f, 0f);
                rig.layer = RenderLayer;

                var camGo = new GameObject("Cam");
                camGo.transform.SetParent(rig.transform, false);
                camGo.layer = RenderLayer;
                cam = camGo.AddComponent<Camera>();
                cam.enabled = false;
                cam.orthographic = true;
                cam.orthographicSize = 3f;
                cam.aspect = 1f;
                cam.nearClipPlane = 0.1f;
                cam.farClipPlane = 10f;
                cam.cullingMask = 1 << RenderLayer;
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.backgroundColor = new Color(0.87f, 0.79f, 0.63f, 1f);
                cam.allowHDR = false;
                cam.allowMSAA = false;
                cam.stereoTargetEye = StereoTargetEyeMask.None;

                Shader unlit = Shader.Find("Unlit/Texture") ?? Shader.Find("Sprites/Default");
                if (unlit != null && _parchment != null)
                {
                    var quad = GameObject.CreatePrimitive(PrimitiveType.Quad);
                    UnityEngine.Object.DestroyImmediate(quad.GetComponent<Collider>());
                    quad.transform.SetParent(rig.transform, false);
                    quad.transform.localPosition = new Vector3(0f, 0f, 2f);
                    quad.transform.localScale = new Vector3(6f, 6f, 1f);
                    quad.layer = RenderLayer;
                    backdropMat = new Material(unlit) { mainTexture = _parchment };
                    quad.GetComponent<MeshRenderer>().sharedMaterial = backdropMat;
                }

                Color inkDark = new Color(0.16f, 0.10f, 0.05f, 1f);
                Color inkMuted = new Color(0.32f, 0.21f, 0.11f, 1f);

                TextMesh titleTm = CreateText(rig.transform, "Title", new Vector3(-2.58f, 2.66f, 1f),
                    TextAnchor.UpperLeft, TextAlignment.Left, 44, 0.058f, inkDark, FontStyle.Bold);
                TextMesh counterTm = CreateText(rig.transform, "Counter", new Vector3(2.58f, 2.62f, 1f),
                    TextAnchor.UpperRight, TextAlignment.Right, 36, 0.052f, inkMuted, FontStyle.Normal);
                TextMesh headingTm = CreateText(rig.transform, "Heading", new Vector3(-2.58f, 2.10f, 1f),
                    TextAnchor.UpperLeft, TextAlignment.Left, 36, 0.054f, inkDark, FontStyle.Bold);
                TextMesh bodyTm = CreateText(rig.transform, "Body", new Vector3(-2.58f, 1.62f, 1f),
                    TextAnchor.UpperLeft, TextAlignment.Left, 30, 0.048f, inkDark, FontStyle.Normal);
                bodyTm.lineSpacing = 1.20f;
                TextMesh footerTm = CreateText(rig.transform, "Footer", new Vector3(0f, -2.66f, 1f),
                    TextAnchor.LowerCenter, TextAlignment.Center, 28, 0.046f, inkMuted, FontStyle.Italic);

                rt = RenderTexture.GetTemporary(TexSize, TexSize, 16, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                cam.targetTexture = rt;
                RenderSettings.fog = false;

                for (int i = 0; i < pages.Length; i++)
                {
                    CoopGuideContent.GuidePage p = pages[i];
                    titleTm.text = CoopGuideContent.Title;
                    counterTm.text = p.Number + "/" + p.Total;
                    headingTm.text = p.Heading;
                    bodyTm.text = wrappedBodies[i];
                    footerTm.text = p.Footer;

                    cam.Render();
                    RenderTexture.active = rt;
                    var tex = new Texture2D(TexSize, TexSize, TextureFormat.RGBA32, true);
                    tex.name = "CoopGuidePage_" + p.Number;
                    tex.hideFlags = HideFlags.HideAndDontSave;
                    tex.wrapMode = TextureWrapMode.Clamp;
                    tex.filterMode = FilterMode.Bilinear;
                    tex.ReadPixels(new Rect(0, 0, TexSize, TexSize), 0, 0, false);
                    tex.Apply(true, false);
                    result[i] = tex;
                }
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogError("[CoopGuide] Failed rendering guide pages: " + e);
                for (int i = 0; i < result.Length; i++)
                {
                    if (result[i] == null) continue;
                    UnityEngine.Object.Destroy(result[i]);
                    result[i] = null;
                }
                return null;
            }
            finally
            {
                if (cam != null) cam.targetTexture = null;
                RenderSettings.fog = prevFog;
                RenderTexture.active = prevActive;
                if (rt != null) RenderTexture.ReleaseTemporary(rt);
                if (backdropMat != null) UnityEngine.Object.DestroyImmediate(backdropMat);
                if (rig != null) UnityEngine.Object.DestroyImmediate(rig);
            }

            return result;
        }

        // Loop until all 5 (size, style) buckets settle into the dynamic atlas with zero rebuilds,
        // preventing an atlas expansion on a later bucket from evicting glyphs from an earlier bucket.
        private static void PrewarmFontAtlas(string counters, string headings, string bodies)
        {
            if (_font == null) return;
            bool rebuilt = false;
            void OnRebuilt(Font f)
            {
                if (ReferenceEquals(f, _font)) rebuilt = true;
            }

            Font.textureRebuilt += OnRebuilt;
            try
            {
                for (int pass = 0; pass < 3; pass++)
                {
                    rebuilt = false;
                    _font.RequestCharactersInTexture(CoopGuideContent.Title, 44, FontStyle.Bold);
                    _font.RequestCharactersInTexture(counters, 36, FontStyle.Normal);
                    _font.RequestCharactersInTexture(headings, 36, FontStyle.Bold);
                    _font.RequestCharactersInTexture(bodies, 30, FontStyle.Normal);
                    _font.RequestCharactersInTexture(CoopGuideContent.Footer, 28, FontStyle.Italic);
                    if (!rebuilt) break;
                }
            }
            finally
            {
                Font.textureRebuilt -= OnRebuilt;
            }
        }

        private static TextMesh CreateText(Transform parent, string name, Vector3 localPos,
            TextAnchor anchor, TextAlignment alignment, int fontSize, float charSize, Color color, FontStyle style)
        {
            var go = new GameObject(name);
            go.layer = RenderLayer;
            go.transform.SetParent(parent, false);
            go.transform.localPosition = localPos;
            var tm = go.AddComponent<TextMesh>();
            tm.font = _font;
            tm.fontSize = fontSize;
            tm.fontStyle = style;
            tm.characterSize = charSize;
            tm.anchor = anchor;
            tm.alignment = alignment;
            tm.color = color;
            var mr = go.GetComponent<MeshRenderer>();
            if (mr != null && _font != null) mr.sharedMaterial = _font.material;
            return tm;
        }

        private static void EnsureFontAndParchment()
        {
            if (_font == null)
            {
                try
                {
                    _font = Font.CreateDynamicFontFromOSFont(
                        new[] { "Georgia", "Palatino Linotype", "Times New Roman", "Arial", "Liberation Serif" }, 32);
                }
                catch
                {
                    _font = null;
                }
                if (_font != null)
                {
                    _ownsFont = true;
                    _font.hideFlags = HideFlags.HideAndDontSave;
                }
                else
                {
                    _ownsFont = false;
                    _font = Resources.GetBuiltinResource<Font>("Arial.ttf");
                }
            }

            if (_parchment == null)
            {
                _parchment = BuildParchmentBackdrop(384, 384);
            }
        }

        private static Texture2D BuildParchmentBackdrop(int width, int height)
        {
            var tex = new Texture2D(width, height, TextureFormat.RGBA32, false);
            tex.name = "CoopGuideParchmentBackdrop";
            tex.hideFlags = HideFlags.HideAndDontSave;
            tex.wrapMode = TextureWrapMode.Clamp;

            var pixels = new Color32[width * height];
            for (int y = 0; y < height; y++)
            {
                float ny = (float)y / (height - 1);
                float edgeY = Mathf.Min(ny, 1f - ny);
                for (int x = 0; x < width; x++)
                {
                    float nx = (float)x / (width - 1);
                    float edgeX = Mathf.Min(nx, 1f - nx);
                    float edge = Mathf.Min(edgeX, edgeY);

                    float vignette = Mathf.Clamp01(edge / 0.08f);
                    float grain = (((x * 73856093) ^ (y * 19349663)) & 255) / 255f - 0.5f;
                    float shade = 0.88f + 0.12f * vignette + grain * 0.025f;

                    float r = 0.89f * shade;
                    float g = 0.80f * shade;
                    float b = 0.63f * shade;

                    bool outerBorder = (x == 12 || x == width - 13) && y >= 12 && y <= height - 13
                        || (y == 12 || y == height - 13) && x >= 12 && x <= width - 13;
                    bool headerRule = y == height - 52 && x >= 22 && x <= width - 23;
                    bool footerRule = y == 42 && x >= 22 && x <= width - 23;
                    if (outerBorder || headerRule || footerRule)
                    {
                        r *= 0.68f;
                        g *= 0.63f;
                        b *= 0.56f;
                    }

                    pixels[y * width + x] = new Color32(
                        (byte)Mathf.Clamp(Mathf.RoundToInt(r * 255f), 0, 255),
                        (byte)Mathf.Clamp(Mathf.RoundToInt(g * 255f), 0, 255),
                        (byte)Mathf.Clamp(Mathf.RoundToInt(b * 255f), 0, 255),
                        255);
                }
            }
            tex.SetPixels32(pixels);
            tex.Apply(false, true);
            return tex;
        }

        internal static void Dispose()
        {
            CoopGuideScrollPatches.ClearTrackedGuides();
            if (_pages != null)
            {
                for (int i = 0; i < _pages.Length; i++)
                    if (_pages[i] != null) UnityEngine.Object.Destroy(_pages[i]);
                _pages = null;
            }
            if (_parchment != null)
            {
                UnityEngine.Object.Destroy(_parchment);
                _parchment = null;
            }
            if (_ownsFont && _font != null)
            {
                UnityEngine.Object.Destroy(_font);
            }
            _font = null;
            _ownsFont = false;
            _renderedSignature = null;
            _dirty = false;
        }
    }
}
