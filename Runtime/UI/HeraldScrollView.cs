using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Sync;
using UnityEngine;
using UnityEngine.Rendering;

namespace SailwindCoop.Runtime
{
    /// <summary>
    /// 3D diegetic Herald page surface and unread wax-seal indicator attached onto
    /// vanilla <see cref="ShipItemScroll"/> instances. Uses dynamic OS serif fonts for
    /// Cyrillic + Latin support and self-calibrating page basis from <see cref="HeraldScrollLayoutMath"/>.
    /// </summary>
    internal static class HeraldScrollAssets
    {
        private static readonly FieldInfo FPage = AccessTools.Field(typeof(ShipItemScroll), "page");
        private static readonly FieldInfo FArrowUp = AccessTools.Field(typeof(ShipItemScroll), "arrowUp");
        private static readonly FieldInfo FArrowDown = AccessTools.Field(typeof(ShipItemScroll), "arrowDown");
        private static readonly FieldInfo FFilter = AccessTools.Field(typeof(ShipItemScroll), "filter");
        private static readonly FieldInfo FOpenMesh = AccessTools.Field(typeof(ShipItemScroll), "openMesh");
        private static readonly FieldInfo FClosedMesh = AccessTools.Field(typeof(ShipItemScroll), "closedMesh");
        private static readonly MethodInfo MUpdateArrows = AccessTools.Method(typeof(ShipItemScroll), "UpdateArrows");

        private static Font _font;
        private static bool _ownsFont;
        private static Material _textMaterial;
        private static Material _badgeMaterial;
        private static bool _textureHooked;

        public static bool TryGetScrollParts(
            ShipItemScroll scroll,
            out Renderer pageRenderer,
            out GameObject arrowUp,
            out GameObject arrowDown,
            out MeshFilter filter,
            out Mesh openMesh,
            out Mesh closedMesh)
        {
            pageRenderer = null;
            arrowUp = null;
            arrowDown = null;
            filter = null;
            openMesh = null;
            closedMesh = null;
            if (scroll == null) return false;

            try
            {
                if (FPage != null) pageRenderer = FPage.GetValue(scroll) as Renderer;
                if (FArrowUp != null) arrowUp = FArrowUp.GetValue(scroll) as GameObject;
                if (FArrowDown != null) arrowDown = FArrowDown.GetValue(scroll) as GameObject;
                if (FFilter != null) filter = FFilter.GetValue(scroll) as MeshFilter;
                if (filter == null) filter = scroll.GetComponent<MeshFilter>();
                if (FOpenMesh != null) openMesh = FOpenMesh.GetValue(scroll) as Mesh;
                if (FClosedMesh != null) closedMesh = FClosedMesh.GetValue(scroll) as Mesh;
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[HeraldChat] Could not read ShipItemScroll parts: " + e.Message);
            }

            return pageRenderer != null;
        }

        public static void InvokeUpdateArrows(ShipItemScroll scroll)
        {
            if (scroll == null || MUpdateArrows == null) return;
            try { MUpdateArrows.Invoke(scroll, null); }
            catch { }
        }

        public static void EnsureTextResources(out Font font, out Material textMaterial)
        {
            if (_font == null)
            {
                try
                {
                    _font = Font.CreateDynamicFontFromOSFont(
                        new[] { "Georgia", "Palatino Linotype", "Times New Roman", "Arial", "Liberation Serif" },
                        32);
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

            if (_font != null && !_textureHooked)
            {
                Font.textureRebuilt += OnFontTextureRebuilt;
                _textureHooked = true;
            }

            if (_textMaterial == null)
            {
                Material template = FindGameTextMaterial();
                if (template != null)
                {
                    _textMaterial = new Material(template)
                    {
                        name = "SailwindCoop_HeraldTextMat",
                        hideFlags = HideFlags.HideAndDontSave,
                    };
                }
                else if (_font != null && _font.material != null)
                {
                    _textMaterial = new Material(_font.material)
                    {
                        name = "SailwindCoop_HeraldTextMat",
                        hideFlags = HideFlags.HideAndDontSave,
                    };
                }
                if (_textMaterial != null && _font != null && _font.material != null)
                    _textMaterial.mainTexture = _font.material.mainTexture;
            }

            font = _font;
            textMaterial = _textMaterial;
        }

        public static Material EnsureBadgeMaterial()
        {
            if (_badgeMaterial == null)
            {
                Shader shader = Shader.Find("Sprites/Default");
                if (shader == null) shader = Shader.Find("Unlit/Color");
                if (shader != null)
                {
                    _badgeMaterial = new Material(shader)
                    {
                        name = "SailwindCoop_HeraldBadgeMat",
                        hideFlags = HideFlags.HideAndDontSave,
                        color = new Color(0.92f, 0.28f, 0.14f, 1f),
                    };
                }
            }
            return _badgeMaterial;
        }

        public static void DisposeStatic()
        {
            if (_textureHooked)
            {
                Font.textureRebuilt -= OnFontTextureRebuilt;
                _textureHooked = false;
            }
            if (_textMaterial != null)
            {
                UnityEngine.Object.Destroy(_textMaterial);
                _textMaterial = null;
            }
            if (_badgeMaterial != null)
            {
                UnityEngine.Object.Destroy(_badgeMaterial);
                _badgeMaterial = null;
            }
            if (_font != null)
            {
                if (_ownsFont)
                    UnityEngine.Object.Destroy(_font);
                _font = null;
                _ownsFont = false;
            }
        }

        private static void OnFontTextureRebuilt(Font changedFont)
        {
            if (changedFont != null && ReferenceEquals(changedFont, _font) &&
                _textMaterial != null && _font.material != null)
            {
                _textMaterial.mainTexture = _font.material.mainTexture;
            }
        }

        private static Material FindGameTextMaterial()
        {
            try
            {
                var counts = new Dictionary<Material, int>();
                Material bestMat = null;
                int bestCount = 0;
                foreach (TextMesh tm in Resources.FindObjectsOfTypeAll<TextMesh>())
                {
                    if (tm == null || tm.font == null) continue;
                    MeshRenderer mr = tm.GetComponent<MeshRenderer>();
                    Material mat = mr != null ? mr.sharedMaterial : null;
                    if (mat == null) continue;
                    counts.TryGetValue(mat, out int c);
                    c++;
                    counts[mat] = c;
                    if (c > bestCount)
                    {
                        bestCount = c;
                        bestMat = mat;
                    }
                }
                return bestMat;
            }
            catch
            {
                return null;
            }
        }
    }

    internal sealed class HeraldScrollSurface
    {
        private static readonly Color InkSepiaDark = new Color(0.14f, 0.10f, 0.07f, 1f);
        private static readonly Color InkSepiaTitle = new Color(0.24f, 0.14f, 0.08f, 1f);
        private static readonly Color InkSepiaMuted = new Color(0.35f, 0.24f, 0.15f, 1f);
        private static readonly Color InkCompose = new Color(0.08f, 0.16f, 0.34f, 1f);
        private static readonly Color InkNotice = new Color(0.55f, 0.14f, 0.09f, 1f);
        private static readonly Color ParchmentDay = new Color(0.87f, 0.80f, 0.66f, 1f);
        private static readonly Color ParchmentNightFloor = new Color(0.16f, 0.14f, 0.11f, 1f);

        private readonly ShipItemScroll _scroll;
        private readonly Renderer _pageRenderer;
        private readonly GameObject _arrowUp;
        private readonly GameObject _arrowDown;
        private readonly MeshFilter _scrollFilter;
        private readonly Mesh _openMesh;
        private readonly Mesh _closedMesh;

        private GameObject _root;
        private GameObject _quadGo;
        private Material _quadMat;
        private TextMesh _headerLeft;
        private TextMesh _headerRight;
        private TextMesh _body;
        private TextMesh _composer;
        private TextMesh _footer;
        private bool _visible;
        private bool _openedDeskMesh;
        private float _lastNightLerp = -1f;
        private Vector3 _lastViewerSign;

        public int MaxCols { get; private set; } = 32;
        public int MaxLines { get; private set; } = 9;
        public bool IsValid => _scroll != null && _pageRenderer != null;
        public bool Visible => _visible;

        public HeraldScrollSurface(
            ShipItemScroll scroll,
            Renderer pageRenderer,
            GameObject arrowUp,
            GameObject arrowDown,
            MeshFilter scrollFilter,
            Mesh openMesh,
            Mesh closedMesh)
        {
            _scroll = scroll;
            _pageRenderer = pageRenderer;
            _arrowUp = arrowUp;
            _arrowDown = arrowDown;
            _scrollFilter = scrollFilter;
            _openMesh = openMesh;
            _closedMesh = closedMesh;
        }

        public void EnsureCalibrated()
        {
            if (!IsValid) return;
            EnsureBuilt();
            if (_root != null && (!_visible || ShouldRecalibrateBasis()))
                CalibrateBasis();
        }

        public void Show(bool deskMode, HeraldChatModel.FormattedHeraldPage pageData, bool composing, bool hasNotice)
        {
            if (!IsValid) return;

            if (deskMode && _scroll.held == null && _scrollFilter != null && _openMesh != null)
            {
                _scrollFilter.sharedMesh = _openMesh;
                _openedDeskMesh = true;
            }
            else if (_scroll.held != null)
            {
                _openedDeskMesh = false;
            }

            EnsureBuilt();
            if (_root == null) return;

            if (!_visible || ShouldRecalibrateBasis())
                CalibrateBasis();

            _visible = true;
            _pageRenderer.enabled = false;
            if (!_root.activeSelf)
                _root.SetActive(true);

            UpdateLighting();
            ApplyContent(pageData, composing, hasNotice);
        }

        public void Hide(bool restoreManualPageIfHeld)
        {
            if (_root != null && _root.activeSelf)
                _root.SetActive(false);

            bool wasVisible = _visible;
            _visible = false;

            if (_scroll != null)
            {
                if (_pageRenderer != null)
                    _pageRenderer.enabled = restoreManualPageIfHeld && _scroll.held != null;

                if (restoreManualPageIfHeld && _scroll.held != null)
                {
                    HeraldScrollAssets.InvokeUpdateArrows(_scroll);
                }
                else
                {
                    if (_arrowUp != null) _arrowUp.SetActive(false);
                    if (_arrowDown != null) _arrowDown.SetActive(false);
                }

                if (_openedDeskMesh && _scroll.held == null && _scrollFilter != null && _closedMesh != null)
                    _scrollFilter.sharedMesh = _closedMesh;
            }
            if (wasVisible && (_scroll == null || _scroll.held == null))
                _openedDeskMesh = false;
        }

        public void BounceArrow(bool up)
        {
            GameObject arrow = up ? _arrowUp : _arrowDown;
            if (arrow == null || !arrow.activeInHierarchy) return;
            try
            {
                if (arrow.transform.localScale == Vector3.one && Juicebox.juice != null)
                    Juicebox.juice.TweenScale(arrow, Vector3.one * 1.1f, 0.22f, JuiceboxTween.quadraticOut, returnToOrigin: true);
            }
            catch { }
        }

        public void Destroy()
        {
            Hide(restoreManualPageIfHeld: true);
            if (_root != null)
            {
                UnityEngine.Object.Destroy(_root);
                _root = null;
            }
            if (_quadMat != null)
            {
                UnityEngine.Object.Destroy(_quadMat);
                _quadMat = null;
            }
            _quadGo = null;
            _headerLeft = null;
            _headerRight = null;
            _body = null;
            _composer = null;
            _footer = null;
        }

        private void EnsureBuilt()
        {
            if (_root != null || _pageRenderer == null) return;

            HeraldScrollAssets.EnsureTextResources(out Font font, out Material textMat);
            int layer = _pageRenderer.gameObject.layer;

            _root = new GameObject("SailwindCoop_HeraldSurface");
            _root.layer = layer;
            _root.transform.SetParent(_pageRenderer.transform, false);
            _root.SetActive(false);

            _quadGo = GameObject.CreatePrimitive(PrimitiveType.Quad);
            _quadGo.name = "HeraldParchmentQuad";
            _quadGo.layer = layer;
            Collider col = _quadGo.GetComponent<Collider>();
            if (col != null)
            {
                col.enabled = false;
                UnityEngine.Object.Destroy(col);
            }
            _quadGo.transform.SetParent(_root.transform, false);

            MeshRenderer quadMr = _quadGo.GetComponent<MeshRenderer>();
            if (quadMr != null)
            {
                quadMr.shadowCastingMode = ShadowCastingMode.Off;
                quadMr.receiveShadows = true;
                Material srcMat = _pageRenderer.sharedMaterial;
                if (srcMat != null)
                {
                    _quadMat = new Material(srcMat)
                    {
                        name = "SailwindCoop_HeraldParchmentMat",
                        hideFlags = HideFlags.HideAndDontSave,
                    };
                    if (_quadMat.HasProperty("_MainTex"))
                        _quadMat.mainTexture = null;
                    if (_quadMat.HasProperty("_Color"))
                        _quadMat.color = ParchmentDay;
                }
                else
                {
                    Shader unlit = Shader.Find("Sprites/Default");
                    if (unlit != null)
                    {
                        _quadMat = new Material(unlit)
                        {
                            name = "SailwindCoop_HeraldParchmentMat",
                            hideFlags = HideFlags.HideAndDontSave,
                            color = ParchmentDay,
                        };
                    }
                }
                if (_quadMat != null)
                    quadMr.sharedMaterial = _quadMat;
            }

            _headerLeft = CreateText("HeraldHeaderLeft", _root.transform, layer, TextAnchor.UpperLeft, InkSepiaTitle, font, textMat);
            _headerRight = CreateText("HeraldHeaderRight", _root.transform, layer, TextAnchor.UpperRight, InkSepiaMuted, font, textMat);
            _body = CreateText("HeraldBody", _root.transform, layer, TextAnchor.UpperLeft, InkSepiaDark, font, textMat);
            _composer = CreateText("HeraldComposer", _root.transform, layer, TextAnchor.LowerLeft, InkSepiaMuted, font, textMat);
            _footer = CreateText("HeraldFooter", _root.transform, layer, TextAnchor.LowerLeft, InkSepiaMuted, font, textMat);

            CalibrateBasis();
        }

        private static TextMesh CreateText(string name, Transform parent, int layer, TextAnchor anchor, Color color, Font font, Material mat)
        {
            var go = new GameObject(name);
            go.layer = layer;
            go.transform.SetParent(parent, false);
            var tm = go.AddComponent<TextMesh>();
            tm.richText = false;
            tm.anchor = anchor;
            tm.alignment = anchor == TextAnchor.UpperRight ? TextAlignment.Right : TextAlignment.Left;
            tm.color = color;
            tm.fontSize = 32;
            tm.lineSpacing = 1.05f;
            if (font != null) tm.font = font;
            MeshRenderer mr = go.GetComponent<MeshRenderer>();
            if (mr != null)
            {
                mr.shadowCastingMode = ShadowCastingMode.Off;
                mr.receiveShadows = false;
                if (mat != null) mr.sharedMaterial = mat;
            }
            return tm;
        }

        private Camera PickCamera()
        {
            Camera cam = CoopBehaviour.Instance != null && CoopBehaviour.Instance.Players != null
                ? CoopBehaviour.Instance.Players.PickRenderCamera()
                : null;
            if (cam == null) cam = Camera.main;
            return cam;
        }

        private bool ShouldRecalibrateBasis()
        {
            if (_pageRenderer == null) return false;
            Camera cam = PickCamera();
            if (cam == null) return false;
            Vector3 viewerLocal = _pageRenderer.transform.InverseTransformPoint(cam.transform.position);
            Vector3 delta = viewerLocal - _lastViewerSign;
            return delta.sqrMagnitude > 0.04f;
        }

        private void CalibrateBasis()
        {
            if (_root == null || _pageRenderer == null) return;

            MeshFilter mf = _pageRenderer.GetComponent<MeshFilter>();
            Bounds b = (mf != null && mf.sharedMesh != null)
                ? mf.sharedMesh.bounds
                : new Bounds(Vector3.zero, new Vector3(0.32f, 0.42f, 0.01f));

            Camera cam = PickCamera();
            Vector3 viewerLocal = cam != null
                ? _pageRenderer.transform.InverseTransformPoint(cam.transform.position)
                : b.center + new Vector3(0f, 0f, -1f);
            _lastViewerSign = viewerLocal;

            bool hasArrows = _arrowUp != null && _arrowDown != null;
            Vector3 upArrowLocal = hasArrows ? _pageRenderer.transform.InverseTransformPoint(_arrowUp.transform.position) : Vector3.zero;
            Vector3 downArrowLocal = hasArrows ? _pageRenderer.transform.InverseTransformPoint(_arrowDown.transform.position) : Vector3.zero;

            HeraldScrollLayoutMath.PageBasis basis = HeraldScrollLayoutMath.ComputePageBasis(
                new HeraldScrollLayoutMath.Vec3(b.center.x, b.center.y, b.center.z),
                new HeraldScrollLayoutMath.Vec3(b.size.x, b.size.y, b.size.z),
                new HeraldScrollLayoutMath.Vec3(upArrowLocal.x, upArrowLocal.y, upArrowLocal.z),
                new HeraldScrollLayoutMath.Vec3(downArrowLocal.x, downArrowLocal.y, downArrowLocal.z),
                hasArrows,
                new HeraldScrollLayoutMath.Vec3(viewerLocal.x, viewerLocal.y, viewerLocal.z));

            _root.transform.localPosition = new Vector3(basis.Center.X, basis.Center.Y, basis.Center.Z);
            _root.transform.localRotation = Quaternion.LookRotation(
                new Vector3(-basis.FrontNormal.X, -basis.FrontNormal.Y, -basis.FrontNormal.Z),
                new Vector3(basis.Up.X, basis.Up.Y, basis.Up.Z));
            _root.transform.localScale = Vector3.one;

            if (_quadGo != null)
            {
                _quadGo.transform.localPosition = new Vector3(0f, 0f, -0.0012f);
                _quadGo.transform.localRotation = Quaternion.identity;
                _quadGo.transform.localScale = new Vector3(basis.Width * 0.96f, basis.Height * 0.96f, 1f);
            }

            float usableW = basis.Width * 0.86f;
            float usableH = basis.Height * 0.86f;
            HeraldScrollLayoutMath.VerticalMetrics vm = HeraldScrollLayoutMath.ComputeVerticalMetrics(usableH);

            MaxLines = vm.MaxLines;
            MaxCols = Mathf.Clamp((int)(usableW / (vm.BodyLineH * 0.48f)), 24, 44);

            const float textZ = -0.0028f;
            PlaceText(_headerLeft, -usableW * 0.5f, vm.HeaderY, textZ, vm.HeaderCharSize);
            PlaceText(_headerRight, usableW * 0.5f, vm.HeaderY, textZ, vm.FooterCharSize);
            PlaceText(_body, -usableW * 0.5f, vm.BodyY, textZ, vm.BodyCharSize);
            PlaceText(_composer, -usableW * 0.5f, vm.ComposerY, textZ, vm.ComposerCharSize);
            PlaceText(_footer, -usableW * 0.5f, vm.FooterY, textZ, vm.FooterCharSize);
        }

        private static void PlaceText(TextMesh tm, float x, float y, float z, float charSize)
        {
            if (tm == null) return;
            tm.transform.localPosition = new Vector3(x, y, z);
            tm.transform.localRotation = Quaternion.identity;
            tm.characterSize = charSize;
        }

        private void ApplyContent(HeraldChatModel.FormattedHeraldPage pageData, bool composing, bool hasNotice)
        {
            if (_headerLeft != null) _headerLeft.text = pageData.HeaderLeft ?? "";
            if (_headerRight != null) _headerRight.text = pageData.HeaderRight ?? "";
            if (_body != null) _body.text = pageData.BodyText ?? "";
            if (_composer != null)
            {
                _composer.text = pageData.ComposerLine ?? "";
                _composer.color = hasNotice ? InkNotice : composing ? InkCompose : InkSepiaMuted;
            }
            if (_footer != null) _footer.text = pageData.FooterLine ?? "";

            if (_arrowUp != null) _arrowUp.SetActive(pageData.CanScrollOlder);
            if (_arrowDown != null) _arrowDown.SetActive(pageData.CanScrollNewer);
        }

        private void UpdateLighting()
        {
            if (_quadMat == null) return;
            float night = 0f;
            if (GameState.playing && Sun.sun != null)
            {
                try { night = Mathf.Clamp01(Sun.sun.GetNightLerp()); } catch { night = 0f; }
            }
            if (Mathf.Abs(night - _lastNightLerp) < 0.02f) return;
            _lastNightLerp = night;

            if (_quadMat.HasProperty("_EmissionColor"))
            {
                _quadMat.EnableKeyword("_EMISSION");
                _quadMat.SetColor("_EmissionColor", ParchmentNightFloor * night);
            }
        }
    }
}
