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
        // Sepia ink matching Sailwind's vanilla manual pages, applied over a fully transparent background
        // so the scroll mesh's own parchment texture shows directly beneath the writing.
        private const byte InkR = 36;
        private const byte InkG = 23;
        private const byte InkB = 13;

        private static Font _font;
        private static bool _ownsFont;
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
            EnsureFont();
            var result = new Texture2D[pages.Length];
            GameObject rig = null;
            Camera cam = null;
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
                // Render dark ink mask on pure white, then convert luminance into straight alpha
                // with constant sepia ink RGB so the scroll's native texture shows through with zero fringes.
                cam.backgroundColor = Color.white;
                cam.allowHDR = false;
                cam.allowMSAA = false;
                cam.stereoTargetEye = StereoTargetEyeMask.None;

                Color maskStrong = Color.black;
                Color maskMuted = new Color(0.22f, 0.22f, 0.22f, 1f);

                TextMesh titleTm = CreateText(rig.transform, "Title", new Vector3(-2.58f, 2.66f, 1f),
                    TextAnchor.UpperLeft, TextAlignment.Left, 44, 0.058f, maskStrong, FontStyle.Bold);
                TextMesh counterTm = CreateText(rig.transform, "Counter", new Vector3(2.58f, 2.62f, 1f),
                    TextAnchor.UpperRight, TextAlignment.Right, 36, 0.052f, maskMuted, FontStyle.Normal);
                TextMesh headingTm = CreateText(rig.transform, "Heading", new Vector3(-2.58f, 2.10f, 1f),
                    TextAnchor.UpperLeft, TextAlignment.Left, 36, 0.054f, maskStrong, FontStyle.Bold);
                TextMesh bodyTm = CreateText(rig.transform, "Body", new Vector3(-2.58f, 1.62f, 1f),
                    TextAnchor.UpperLeft, TextAlignment.Left, 30, 0.048f, maskStrong, FontStyle.Normal);
                bodyTm.lineSpacing = 1.20f;
                TextMesh footerTm = CreateText(rig.transform, "Footer", new Vector3(0f, -2.66f, 1f),
                    TextAnchor.LowerCenter, TextAlignment.Center, 26, 0.040f, maskMuted, FontStyle.Italic);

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
                    ConvertMaskToTransparentInk(tex);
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
                if (rig != null) UnityEngine.Object.DestroyImmediate(rig);
            }

            return result;
        }

        private static void ConvertMaskToTransparentInk(Texture2D tex)
        {
            Color32[] pixels = tex.GetPixels32();
            for (int i = 0; i < pixels.Length; i++)
            {
                Color32 p = pixels[i];
                int lum = (p.r + p.g + p.b) / 3;
                int alpha = 255 - lum;
                if (alpha < 2) alpha = 0;
                pixels[i] = new Color32(InkR, InkG, InkB, (byte)alpha);
            }

            // Subtle horizontal ink rules separating header/body and body/footer (no panel border).
            DrawHorizontalRule(pixels, TexSize, yStart: 670, thickness: 2, xStart: 64, xEnd: TexSize - 64, alpha: 155);
            DrawHorizontalRule(pixels, TexSize, yStart: 87, thickness: 2, xStart: 64, xEnd: TexSize - 64, alpha: 155);

            tex.SetPixels32(pixels);
        }

        private static void DrawHorizontalRule(Color32[] pixels, int size, int yStart, int thickness, int xStart, int xEnd, byte alpha)
        {
            int yEnd = Math.Min(size, yStart + thickness);
            int minX = Math.Max(0, xStart);
            int maxX = Math.Min(size, xEnd);
            for (int y = Math.Max(0, yStart); y < yEnd; y++)
            {
                int row = y * size;
                for (int x = minX; x < maxX; x++)
                {
                    int idx = row + x;
                    if (pixels[idx].a < alpha)
                        pixels[idx] = new Color32(InkR, InkG, InkB, alpha);
                }
            }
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
                    _font.RequestCharactersInTexture(CoopGuideContent.Footer, 26, FontStyle.Italic);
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

        private static void EnsureFont()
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
