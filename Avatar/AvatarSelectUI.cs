using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace SailwindCoop.Avatar
{
    /// <summary>
    /// Full 2-column IMGUI Character Studio and Avatar Selector.
    /// Left column renders a live 3D rotating NPC preview (via NpcPreviewStudio) with turntable & framing controls.
    /// Right column provides modular Body/Head, Clothes/Gear, whole-body & per-part RGB/Palette Colors,
    /// saved Outfits (outfits.txt), and captured World NPC lists.
    /// All state displayed on screen is snapshotted once per EventType.Layout so Repaint always matches Layout.
    /// </summary>
    public sealed class AvatarSelectUI : IDisposable
    {
        public delegate bool PreviewResolver(
            string selection,
            out NpcAppearance resolved,
            out bool isLegacy,
            out string legacyKey,
            out uint tintId,
            out string sig);

        private const int TabCustomize = 0;
        private const int TabOutfits = 1;
        private const int TabWorldNpcs = 2;

        private const int SubBody = 0;
        private const int SubGear = 1;
        private const int SubColors = 2;

        private static readonly int[] BodySlots = { 1, 2, 3, 4 };
        private static readonly int[] GearHeadSlots = { 5, 9, 10 };
        private static readonly int[] GearUpperSlots = { 6, 12, 13, 16 };
        private static readonly int[] GearLowerSlots = { 15, 7, 14, 8, 11 };

        private struct PaintTargetView
        {
            public int SlotIndex;
            public string Label;
            public bool HasCustom;
        }

        private struct SwatchButtonView
        {
            public string Name;
            public Rgb24 Color;
            public bool Selected;
        }

        public bool Visible;
        public PreviewResolver ResolvePreview;
        public Action OnBack;

        private readonly NpcPreviewStudio _studio;
        private readonly List<Texture2D> _ownedTextures = new List<Texture2D>();
        private readonly Dictionary<int, Texture2D> _swatchTextures = new Dictionary<int, Texture2D>();

        // Draft appearance currently edited; synced when selection changes outside the slider controls.
        private NpcAppearance _draft = NpcAppearance.Default();
        private string _syncedSelection = "";
        private string _lastAppliedDraftKey = "";

        private int _mainTab = TabCustomize;
        private int _subTab = SubBody;
        private int _paintSlot;      // 0 = Whole Outfit, else paintable slot index
        private int _colorChannel = 2; // Cloth default when entering Colors
        private string _hexInput = "";
        private string _hexSyncTag = "";
        private string _outfitNameInput = "";
        private string _statusMessage = "";
        private float _statusUntil;

        private readonly Vector2[] _tabScrolls = new Vector2[3];
        private bool _draggingPreview;
        private Vector2 _lastDragMouse;
        private bool _isTypingText;
        private bool _layoutVisible;
        private AvatarSelectLayout.Metrics _viewLayout = AvatarSelectLayout.Compute(1280, 720);
        private float _viewScale = 1f;

        // Snapshot fields read exclusively between Layout and Repaint.
        private int _viewMainTab;
        private int _viewSubTab;
        private bool _viewCanBuild;
        private bool _viewIsAuto;
        private bool _viewIsCustom;
        private bool _viewIsLegacyNpc;
        private string _viewCurrentSelection = "";
        private string _viewCurrentLabel = "";
        private NpcPreviewStudio.FramingMode _viewFraming;
        private NpcPreviewStudio.PreviewMotion _viewMotion;
        private bool _viewHasStudioTex;

        private NpcAppearance _viewDisplayApp = NpcAppearance.Default();
        private bool _viewEffectiveFemale;
        private bool _viewHasFemaleRig;
        private bool _viewHoodHidesHairHat;
        private bool _viewFaceHidesBeard;
        private readonly int[] _viewSlotCounts = new int[NpcAppearance.Slots.Length];
        private readonly int[] _viewSlotMins = new int[NpcAppearance.Slots.Length];
        private readonly int[] _viewSlotMaxs = new int[NpcAppearance.Slots.Length];
        private readonly byte[] _viewSlotValues = new byte[NpcAppearance.Slots.Length];
        private byte _viewStubble;

        private PaintTargetView[] _viewPaintTargets = new PaintTargetView[0];
        private int _viewPaintSlot;
        private int[] _viewColorChannels = new int[0];
        private int _viewColorChannel;
        private Rgb24 _viewActiveColor;
        private bool _viewHasActiveOverride;
        private SwatchButtonView[] _viewSwatches = new SwatchButtonView[0];
        private int _viewPartOverrideRows;

        private bool _viewOutfitsLoadFailed;
        private AvatarOutfitStore.OutfitEntry[] _viewOutfits = new AvatarOutfitStore.OutfitEntry[0];
        private AvatarCatalog.Entry[] _viewWorldNpcs = new AvatarCatalog.Entry[0];
        private string _viewStatus = "";

        // GUI Styles
        private bool _stylesReady;
        private int _stylesScaleKey = -1;
        private GUISkin _scaledSkin;
        private Texture2D _backdropTex;
        private Texture2D _windowTex;
        private Texture2D _borderTex;
        private Texture2D _lineTex;
        private Texture2D _cardTex;
        private Texture2D _darkTex;
        private Texture2D _warmTex;
        private Texture2D _warmHoverTex;
        private Texture2D _accentTex;
        private Texture2D _accentHoverTex;
        private Texture2D _redTex;
        private Texture2D _redHoverTex;
        private Texture2D _ghostTex;
        private Texture2D _fieldTex;
        private Texture2D _fieldFocusTex;
        private Texture2D _pillTex;
        private Texture2D _transparentTex;
        private Texture2D _sliderTrackTex;
        private Texture2D _scrollTrackTex;
        private Texture2D _activeColorTex;
        private int _activeColorTexRgb = -1;
        private GUIStyle _titleStyle;
        private GUIStyle _captionStyle;
        private GUIStyle _textStyle;
        private GUIStyle _mutedStyle;
        private GUIStyle _warnStyle;
        private GUIStyle _cardStyle;
        private GUIStyle _darkBoxStyle;
        private GUIStyle _pillStyle;
        private GUIStyle _buttonStyle;
        private GUIStyle _primaryButtonStyle;
        private GUIStyle _dangerButtonStyle;
        private GUIStyle _smallButtonStyle;
        private GUIStyle _tabStyle;
        private GUIStyle _tabOnStyle;
        private GUIStyle _fieldStyle;
        private GUIStyle _stepValueStyle;
        private GUIStyle _swatchStyle;
        private GUIStyle _sliderTrackStyle;
        private GUIStyle _sliderThumbStyle;

        public AvatarSelectUI(string currentSelection, PreviewResolver previewResolver, Action onBack = null)
        {
            ResolvePreview = previewResolver;
            OnBack = onBack;
            _studio = new NpcPreviewStudio(() => Visible);
            SyncDraftFromSelection(currentSelection, force: true);
        }

        public bool IsTypingText => Visible && _isTypingText;

        public void Open()
        {
            AvatarCatalog.Scan();
            AvatarCatalog.ReloadOutfits();
            SyncDraftFromSelection(AvatarCatalog.CurrentSelection, force: true);
            Visible = true;
            _isTypingText = false;
            TickLate(Time.unscaledTime);
        }

        public void Close()
        {
            if (Visible)
            {
                Visible = false;
                AvatarCatalog.FlushPending();
            }
            _draggingPreview = false;
            _isTypingText = false;
            GUIUtility.keyboardControl = 0;
            _studio.Close();
        }

        public void HandleEscapeKey()
        {
            if (!Visible) return;
            if (_isTypingText)
            {
                GUI.FocusControl(null);
                GUIUtility.keyboardControl = 0;
                _isTypingText = false;
                return;
            }
            if (OnBack != null) OnBack();
            else Close();
        }

        public void TickLate(float unscaledTime)
        {
            if (!Visible)
            {
                if (_studio.IsActive) _studio.Close();
                return;
            }

            if (!NpcSkinLibrary.CanBuild)
                NpcSkinLibrary.Scan(force: false);

            string sel = NpcAppearance.NormalizeNpcSelection(AvatarCatalog.CurrentSelection);
            if (!NpcSkinLibrary.CanBuild)
            {
                if (_studio.IsActive) _studio.Close();
                return;
            }

            if (ResolveSelectionForStudio(sel, out NpcAppearance resolved, out bool isLegacy,
                out string legacyKey, out uint tintId, out string sig))
            {
                bool shown = isLegacy
                    ? _studio.ShowLegacyKey(legacyKey, tintId, sig)
                    : _studio.ShowAppearance(resolved, sig);
                if (!shown && isLegacy && NpcSkinLibrary.CanBuild)
                {
                    ulong fbSeed = NpcAppearance.ComputeIdentitySeed("", legacyKey);
                    shown = _studio.ShowAppearance(
                        NpcAppearance.FromSeed(fbSeed),
                        "fallback:" + fbSeed.ToString("x16", CultureInfo.InvariantCulture));
                }
                if (shown) _studio.RenderNow(unscaledTime);
                else if (_studio.IsActive) _studio.Close();
            }
            else if (_studio.IsActive)
            {
                _studio.Close();
            }
        }

        public void Draw()
        {
            if (Event.current.type == EventType.Layout)
            {
                _layoutVisible = Visible;
                if (_layoutVisible)
                {
                    _viewLayout = AvatarSelectLayout.Compute(Screen.width, Screen.height);
                    _viewScale = _viewLayout.Scale;
                    Snapshot();
                }
            }
            if (!_layoutVisible) return;

            EnsureStyles();

            var rect = new Rect(_viewLayout.WindowX, _viewLayout.WindowY, _viewLayout.WindowWidth, _viewLayout.WindowHeight);
            float border = Mathf.Max(1f, S(1f));
            float padX = S(12f);
            float padY = S(10f);

            if (Runtime.CoopBehaviour.Instance?.CoopMenuOpen != true && _backdropTex != null)
                GUI.DrawTexture(new Rect(0f, 0f, Screen.width, Screen.height), _backdropTex, ScaleMode.StretchToFill);
            GUI.DrawTexture(new Rect(rect.x - border, rect.y - border, rect.width + border * 2f, rect.height + border * 2f), _borderTex, ScaleMode.StretchToFill);
            GUI.DrawTexture(rect, _windowTex, ScaleMode.StretchToFill);

            GUISkin prevSkin = GUI.skin;
            if (_scaledSkin != null) GUI.skin = _scaledSkin;
            try
            {
                GUILayout.BeginArea(new Rect(rect.x + padX, rect.y + padY, rect.width - padX * 2f, rect.height - padY * 2f));
                try
                {
                    DrawHeader();
                    GUILayout.Space(S(4f));

                    GUILayout.BeginHorizontal(GUILayout.ExpandHeight(true));
                    DrawLeftPreviewColumn();
                    GUILayout.Space(S(8f));
                    DrawRightEditorColumn();
                    GUILayout.EndHorizontal();
                }
                finally
                {
                    GUILayout.EndArea();
                }
            }
            finally
            {
                GUI.skin = prevSkin;
            }

            string focused = GUI.GetNameOfFocusedControl();
            _isTypingText = !string.IsNullOrEmpty(focused) && focused.StartsWith("Avatar", StringComparison.Ordinal);
        }

        public void Dispose()
        {
            _studio.Dispose();
            if (_scaledSkin != null)
            {
                UnityEngine.Object.Destroy(_scaledSkin);
                _scaledSkin = null;
            }
            for (int i = 0; i < _ownedTextures.Count; i++)
            {
                if (_ownedTextures[i] != null) UnityEngine.Object.Destroy(_ownedTextures[i]);
            }
            _ownedTextures.Clear();
            _swatchTextures.Clear();
            _backdropTex = null;
            _windowTex = null;
            _borderTex = null;
            _lineTex = null;
            _cardTex = null;
            _darkTex = null;
            _warmTex = null;
            _warmHoverTex = null;
            _accentTex = null;
            _accentHoverTex = null;
            _redTex = null;
            _redHoverTex = null;
            _ghostTex = null;
            _fieldTex = null;
            _fieldFocusTex = null;
            _pillTex = null;
            _transparentTex = null;
            _sliderTrackTex = null;
            _scrollTrackTex = null;
            _activeColorTex = null;
            _stylesReady = false;
            _stylesScaleKey = -1;
        }

        private float S(float basePx) => AvatarSelectLayout.ScalePx(basePx, _viewScale);
        private int Si(int basePx) => AvatarSelectLayout.ScaleInt(basePx, _viewScale);

        private void Snapshot()
        {
            string sel = NpcAppearance.NormalizeNpcSelection(AvatarCatalog.CurrentSelection);
            _viewCurrentSelection = sel;
            _viewCurrentLabel = AvatarCatalog.DisplayNameFor(sel);
            _viewCanBuild = NpcSkinLibrary.CanBuild;
            _viewIsAuto = NpcAppearance.IsAutoKey(sel, out _, out _);
            _viewIsCustom = NpcAppearance.IsCustomKey(sel);
            _viewIsLegacyNpc = !_viewIsAuto && !_viewIsCustom && NpcAppearance.IsNpcKey(sel);

            SyncDraftFromSelection(sel, force: false);

            NpcAppearance display = _draft;
            if (!_viewIsCustom && ResolveSelectionForStudio(sel, out NpcAppearance resolved, out bool isLegacy,
                out string legacyKey, out _, out _))
            {
                if (!isLegacy && resolved != null)
                    display = resolved;
                else if (isLegacy && NpcSkinLibrary.TryExtractAppearance(legacyKey, out NpcAppearance extracted))
                    display = extracted;
            }
            _viewDisplayApp = display.Clone();

            _viewMainTab = _mainTab;
            _viewSubTab = _subTab;
            _viewFraming = _studio.Framing;
            _viewMotion = _studio.Motion;
            _viewHasStudioTex = _viewCanBuild && _studio.IsActive && _studio.Texture != null;

            _viewHasFemaleRig = !_viewCanBuild || (NpcSkinLibrary.GetGroupCount("Female_03_Torso") > 0 &&
                                                   NpcSkinLibrary.GetGroupCount("Female_Head_All_Elements") > 0);
            _viewEffectiveFemale = _viewCanBuild
                ? _viewDisplayApp.IsEffectiveFemale(NpcSkinLibrary.GetGroupCount)
                : _viewDisplayApp.IsFemale;

            for (int i = 0; i < NpcAppearance.Slots.Length; i++)
            {
                int count = _viewCanBuild
                    ? NpcSkinLibrary.GetWearableCount(i, _viewEffectiveFemale)
                    : NpcAppearance.GetFallbackWearableCount(i, _viewEffectiveFemale);
                _viewSlotCounts[i] = count;
                int lo = NpcAppearance.Slots[i].AllowsNone ? 0 : 1;
                _viewSlotMins[i] = count > 0 ? lo : 0;
                _viewSlotMaxs[i] = count;
                _viewSlotValues[i] = count > 0
                    ? NpcAppearance.NormalizeValue(i, count, _viewDisplayApp[i])
                    : _viewDisplayApp[i];
            }
            _viewStubble = _viewDisplayApp.Stubble;

            _viewHoodHidesHairHat = _viewSlotCounts[9] > 0 && _viewSlotValues[9] > 0;
            _viewFaceHidesBeard = _viewSlotCounts[10] > 0 && _viewSlotValues[10] > 0;

            SnapshotColorsTab();

            _viewOutfitsLoadFailed = AvatarCatalog.Outfits.LoadFailed;
            _viewOutfits = AvatarCatalog.Outfits.Outfits.ToArray();

            var entries = AvatarCatalog.Entries;
            var npcs = new AvatarCatalog.Entry[entries.Count];
            for (int i = 0; i < entries.Count; i++)
                npcs[i] = entries[i];
            _viewWorldNpcs = npcs;

            _viewStatus = Time.unscaledTime <= _statusUntil ? _statusMessage : "";
        }

        private void SnapshotColorsTab()
        {
            var targets = new List<PaintTargetView>(12)
            {
                new PaintTargetView { SlotIndex = 0, Label = "Whole Outfit", HasCustom = false }
            };
            bool paintSlotValid = _paintSlot == 0;
            for (int i = 1; i < NpcAppearance.Slots.Length; i++)
            {
                NpcPartSlot slot = NpcAppearance.Slots[i];
                if (!slot.Paintable) continue;
                bool active = _viewSlotCounts[i] > 0 && (_viewSlotValues[i] > 0 || !slot.AllowsNone);
                bool hasCustom = _viewDisplayApp.HasPartColors(i);
                if (!active && !hasCustom) continue;
                targets.Add(new PaintTargetView { SlotIndex = i, Label = slot.Label, HasCustom = hasCustom });
                if (_paintSlot == i) paintSlotValid = true;
            }
            if (!paintSlotValid) _paintSlot = 0;

            _viewPaintTargets = targets.ToArray();
            _viewPaintSlot = _paintSlot;
            _viewPartOverrideRows = (_viewPaintTargets.Length + 3) / 4;

            if (_viewPaintSlot == 0)
            {
                _viewColorChannels = new[] { 0, 1, 2, 3, 4, 5 };
            }
            else
            {
                _viewColorChannels = new[] { 2, 3, 4, 5 };
                if (_colorChannel < 2 || _colorChannel >= NpcAppearance.ColorSlots.Length)
                    _colorChannel = 2;
            }
            _viewColorChannel = _colorChannel;

            Rgb24 resolvedColor = ResolveDisplayedColor(_viewDisplayApp, _viewPaintSlot, _viewColorChannel, out _viewHasActiveOverride);
            _viewActiveColor = resolvedColor;

            NpcColorSlot cSlot = NpcAppearance.ColorSlots[_viewColorChannel];
            int palIdx = _viewPaintSlot == 0 && !cSlot.PerPart
                ? (_viewDisplayApp.TryGetRgb(_viewColorChannel, out _) ? 0 : _viewDisplayApp.GetColor(_viewColorChannel))
                : (_viewHasActiveOverride ? 0 : _viewDisplayApp.GetColor(_viewColorChannel));

            _viewSwatches = new SwatchButtonView[cSlot.Palette.Length];
            for (int i = 0; i < cSlot.Palette.Length; i++)
            {
                Rgb24 palColor = cSlot.Palette[i].Color;
                bool selMatch = _viewPaintSlot == 0
                    ? (!_viewDisplayApp.TryGetRgb(_viewColorChannel, out _) && palIdx == i + 1)
                    : (_viewHasActiveOverride && resolvedColor.Equals(palColor));
                _viewSwatches[i] = new SwatchButtonView
                {
                    Name = cSlot.Palette[i].Name,
                    Color = palColor,
                    Selected = selMatch,
                };
            }

            string tag = _viewPaintSlot + ":" + _viewColorChannel + ":" + resolvedColor.ToHex();
            if (!string.Equals(_hexSyncTag, tag, StringComparison.Ordinal) &&
                GUI.GetNameOfFocusedControl() != "AvatarHexField")
            {
                _hexSyncTag = tag;
                _hexInput = "#" + resolvedColor.ToHex();
            }
        }

        private void DrawHeader()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label("Character Studio", _titleStyle);
            GUILayout.FlexibleSpace();
            GUILayout.Label(_viewCurrentLabel, _pillStyle, GUILayout.Height(S(24f)), GUILayout.MaxWidth(S(260f)));
            GUILayout.Space(S(6f));
            if (GUILayout.Button("Back", _buttonStyle, GUILayout.Width(S(74f)), GUILayout.Height(S(26f))))
            {
                if (OnBack != null) OnBack();
                else Close();
            }
            GUILayout.EndHorizontal();

            Rect line = GUILayoutUtility.GetRect(1f, Mathf.Max(1f, S(1f)), GUILayout.ExpandWidth(true));
            if (Event.current.type == EventType.Repaint)
                GUI.DrawTexture(line, _lineTex, ScaleMode.StretchToFill);
        }

        private void DrawLeftPreviewColumn()
        {
            GUILayout.BeginVertical(GUILayout.Width(_viewLayout.LeftColumnWidth), GUILayout.ExpandHeight(true));
            GUILayout.BeginVertical(_darkBoxStyle, GUILayout.ExpandHeight(true));

            if (_viewHasStudioTex)
            {
                Rect vpRect = GUILayoutUtility.GetRect(S(10f), S(10f), GUILayout.ExpandWidth(true), GUILayout.ExpandHeight(true));
                HandlePreviewMouse(vpRect);
                if (Event.current.type == EventType.Repaint && vpRect.width > 16f && vpRect.height > 16f && _studio.Texture != null)
                {
                    _studio.SetViewportSize(Mathf.RoundToInt(vpRect.width), Mathf.RoundToInt(vpRect.height));
                    GUI.DrawTexture(vpRect, _studio.Texture, ScaleMode.ScaleToFit, false);
                }
            }
            else
            {
                GUILayout.FlexibleSpace();
                GUILayout.Label("Preview Waiting for NPC Rig", _captionStyle);
                GUILayout.Space(S(6f));
                GUILayout.Label("Sailwind loads the shared NPC template once you load a save or approach a populated port.", _mutedStyle);
                GUILayout.Space(S(8f));
                if (GUILayout.Button("Scan NPCs", _buttonStyle, GUILayout.Height(S(26f))))
                {
                    AvatarCatalog.Scan();
                    SetStatus(NpcSkinLibrary.CanBuild ? "NPC template ready." : "No NPC template loaded yet.");
                }
                GUILayout.FlexibleSpace();
            }

            GUILayout.EndVertical();

            // Framing & turntable controls
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Full", _viewFraming == NpcPreviewStudio.FramingMode.FullBody ? _tabOnStyle : _tabStyle,
                GUILayout.Height(S(24f)), GUILayout.Width(S(52f))))
                _studio.Framing = NpcPreviewStudio.FramingMode.FullBody;
            if (GUILayout.Button("Head", _viewFraming == NpcPreviewStudio.FramingMode.HeadAndHat ? _tabOnStyle : _tabStyle,
                GUILayout.Height(S(24f)), GUILayout.Width(S(52f))))
                _studio.Framing = NpcPreviewStudio.FramingMode.HeadAndHat;
            GUILayout.Space(S(4f));
            if (GUILayout.Button("<", _smallButtonStyle, GUILayout.Height(S(24f)), GUILayout.ExpandWidth(true)))
                _studio.YawDegrees += 30f;
            if (GUILayout.Button("0\u00b0", _smallButtonStyle, GUILayout.Height(S(24f)), GUILayout.Width(S(38f))))
                _studio.ResetYaw(0f);
            if (GUILayout.Button(">", _smallButtonStyle, GUILayout.Height(S(24f)), GUILayout.ExpandWidth(true)))
                _studio.YawDegrees -= 30f;
            GUILayout.EndHorizontal();

            // Motion preview strip (Idle / Walk / Run / Sit / Wave / Dance)
            GUILayout.Space(S(2f));
            GUILayout.BeginHorizontal();
            DrawMotionButton("Idle", NpcPreviewStudio.PreviewMotion.Idle);
            DrawMotionButton("Walk", NpcPreviewStudio.PreviewMotion.Walk);
            DrawMotionButton("Run", NpcPreviewStudio.PreviewMotion.Run);
            DrawMotionButton("Sit", NpcPreviewStudio.PreviewMotion.Sit);
            DrawMotionButton("Wave", NpcPreviewStudio.PreviewMotion.Wave);
            DrawMotionButton("Dance", NpcPreviewStudio.PreviewMotion.Dance);
            GUILayout.EndHorizontal();

            GUILayout.Space(S(4f));
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Randomize", _primaryButtonStyle, GUILayout.Height(S(28f)), GUILayout.ExpandWidth(true)))
            {
                var rng = new System.Random(unchecked((int)(Environment.TickCount ^ (Time.frameCount * 2654435761L))));
                NpcAppearance next = NpcAppearance.CreateRandom(rng, keepGender: false, currentGender: 1);
                ApplyDraft(next, immediate: true);
                _mainTab = TabCustomize;
                SetStatus("Randomized sailor.");
            }
            GUILayout.Space(S(4f));
            if (GUILayout.Button("Auto Sailor", _viewIsAuto ? _tabOnStyle : _buttonStyle, GUILayout.Height(S(28f)), GUILayout.Width(S(104f))))
            {
                AvatarCatalog.SetSelection(NpcAppearance.AutoKey, immediateBroadcast: true, Time.unscaledTime);
                SetStatus("Auto Sailor selected.");
            }
            GUILayout.EndHorizontal();

            if (_viewStatus.Length > 0)
            {
                GUILayout.Space(S(2f));
                GUILayout.Label(_viewStatus, _mutedStyle);
            }

            GUILayout.EndVertical();
        }

        private void DrawMotionButton(string label, NpcPreviewStudio.PreviewMotion mode)
        {
            if (GUILayout.Button(label, _viewMotion == mode ? _tabOnStyle : _tabStyle, GUILayout.Height(S(22f)), GUILayout.ExpandWidth(true)))
                _studio.Motion = mode;
        }

        private void HandlePreviewMouse(Rect vpRect)
        {
            Event e = Event.current;
            if (e == null) return;
            if (_draggingPreview && !Input.GetMouseButton(0)) _draggingPreview = false;

            if (e.type == EventType.MouseDown && e.button == 0 && vpRect.Contains(e.mousePosition))
            {
                _draggingPreview = true;
                _lastDragMouse = e.mousePosition;
                GUI.FocusControl(null);
                e.Use();
            }
            else if (e.type == EventType.MouseDrag && _draggingPreview)
            {
                float dx = e.mousePosition.x - _lastDragMouse.x;
                _lastDragMouse = e.mousePosition;
                _studio.YawDegrees -= (dx / Mathf.Max(0.5f, _viewScale)) * 0.6f;
                e.Use();
            }
            else if (e.type == EventType.MouseUp && _draggingPreview)
            {
                _draggingPreview = false;
                e.Use();
            }
            else if (e.type == EventType.ScrollWheel && vpRect.Contains(e.mousePosition))
            {
                _studio.Framing = e.delta.y < 0f
                    ? NpcPreviewStudio.FramingMode.HeadAndHat
                    : NpcPreviewStudio.FramingMode.FullBody;
                e.Use();
            }
        }

        private void DrawRightEditorColumn()
        {
            GUILayout.BeginVertical(GUILayout.ExpandWidth(true), GUILayout.ExpandHeight(true));

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Customize", _viewMainTab == TabCustomize ? _tabOnStyle : _tabStyle, GUILayout.Height(S(28f))))
                _mainTab = TabCustomize;
            if (GUILayout.Button("Outfits (" + _viewOutfits.Length + ")", _viewMainTab == TabOutfits ? _tabOnStyle : _tabStyle, GUILayout.Height(S(28f))))
                _mainTab = TabOutfits;
            if (GUILayout.Button("World NPCs (" + _viewWorldNpcs.Length + ")", _viewMainTab == TabWorldNpcs ? _tabOnStyle : _tabStyle, GUILayout.Height(S(28f))))
                _mainTab = TabWorldNpcs;
            GUILayout.EndHorizontal();
            GUILayout.Space(S(6f));

            GUILayout.BeginVertical(_cardStyle, GUILayout.ExpandHeight(true));
            if (_viewMainTab == TabCustomize)
                DrawCustomizeTab();
            else if (_viewMainTab == TabOutfits)
                DrawOutfitsTab();
            else
                DrawWorldNpcsTab();
            GUILayout.EndVertical();

            GUILayout.EndVertical();
        }

        private void DrawCustomizeTab()
        {
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Body & Head", _viewSubTab == SubBody ? _tabOnStyle : _tabStyle, GUILayout.Height(S(24f))))
                _subTab = SubBody;
            if (GUILayout.Button("Clothes & Gear", _viewSubTab == SubGear ? _tabOnStyle : _tabStyle, GUILayout.Height(S(24f))))
                _subTab = SubGear;
            if (GUILayout.Button("Colors", _viewSubTab == SubColors ? _tabOnStyle : _tabStyle, GUILayout.Height(S(24f))))
                _subTab = SubColors;
            GUILayout.EndHorizontal();
            GUILayout.Space(S(6f));

            if (!_viewCanBuild)
            {
                GUILayout.Label("Editing slots without an active NPC template; range updates automatically once loaded.", _mutedStyle);
                GUILayout.Space(S(4f));
            }

            _tabScrolls[TabCustomize] = GUILayout.BeginScrollView(_tabScrolls[TabCustomize], GUILayout.ExpandHeight(true));

            if (_viewSubTab == SubBody)
                DrawBodySubTab();
            else if (_viewSubTab == SubGear)
                DrawGearSubTab();
            else
                DrawColorsSubTab();

            GUILayout.EndScrollView();
        }

        private void DrawBodySubTab()
        {
            GUILayout.Label("IDENTITY", _captionStyle);
            GUILayout.BeginHorizontal();
            GUILayout.Label("Gender", _textStyle, GUILayout.Width(S(96f)));
            bool isFemale = _viewDisplayApp.IsFemale;
            if (GUILayout.Button("Male", !isFemale ? _tabOnStyle : _tabStyle, GUILayout.Height(S(24f)), GUILayout.ExpandWidth(true)))
            {
                NpcAppearance next = EnsureEditableDraft();
                next[0] = 1;
                ApplyDraft(next, immediate: true);
            }
            if (GUILayout.Button("Female", isFemale ? _tabOnStyle : _tabStyle, GUILayout.Height(S(24f)), GUILayout.ExpandWidth(true)))
            {
                NpcAppearance next = EnsureEditableDraft();
                next[0] = 2;
                ApplyDraft(next, immediate: true);
            }
            GUILayout.EndHorizontal();

            if (isFemale && !_viewHasFemaleRig)
                GUILayout.Label("Note: Captured template uses male parts fallback.", _mutedStyle);

            GUILayout.Space(S(6f));
            GUILayout.Label("FACE & HAIR", _captionStyle);
            for (int i = 0; i < BodySlots.Length; i++)
                DrawSlotRow(BodySlots[i]);

            if (_viewHoodHidesHairHat)
                GUILayout.Label("Hood equipped: Hair & Hat hidden until Hood is set to None.", _mutedStyle);
            if (_viewFaceHidesBeard)
                GUILayout.Label("Face cover equipped: Beard hidden until Face cover is set to None.", _mutedStyle);

            GUILayout.Space(S(6f));
            GUILayout.Label("STUBBLE", _captionStyle);
            GUILayout.BeginHorizontal();
            for (byte s = 0; s < NpcAppearance.StubbleNames.Length; s++)
            {
                if (GUILayout.Button(NpcAppearance.StubbleNames[s],
                    _viewStubble == s ? _tabOnStyle : _tabStyle, GUILayout.Height(S(24f))))
                {
                    NpcAppearance next = EnsureEditableDraft();
                    next.Stubble = s;
                    ApplyDraft(next, immediate: true);
                }
            }
            GUILayout.EndHorizontal();
            if (_viewEffectiveFemale)
                GUILayout.Label("Note: Stubble applies only when using Male body parts.", _mutedStyle);
        }

        private void DrawGearSubTab()
        {
            GUILayout.Label("HEADWEAR & FACE", _captionStyle);
            for (int i = 0; i < GearHeadSlots.Length; i++) DrawSlotRow(GearHeadSlots[i]);

            if (_viewHoodHidesHairHat)
                GUILayout.Label("Hood hides Hat & Hair until removed.", _mutedStyle);

            GUILayout.Space(S(6f));
            GUILayout.Label("UPPER BODY & ARMS", _captionStyle);
            for (int i = 0; i < GearUpperSlots.Length; i++) DrawSlotRow(GearUpperSlots[i]);

            GUILayout.Space(S(6f));
            GUILayout.Label("LOWER BODY & BACK", _captionStyle);
            for (int i = 0; i < GearLowerSlots.Length; i++) DrawSlotRow(GearLowerSlots[i]);
        }

        private void DrawSlotRow(int slotIndex)
        {
            NpcPartSlot slot = NpcAppearance.Slots[slotIndex];
            int count = _viewSlotCounts[slotIndex];
            int min = _viewSlotMins[slotIndex];
            int max = _viewSlotMaxs[slotIndex];
            int val = _viewSlotValues[slotIndex];

            GUILayout.BeginHorizontal();
            GUILayout.Label(slot.Label, _textStyle, GUILayout.Width(S(96f)));

            if (count <= 0)
            {
                string naText = (_viewEffectiveFemale && slot.FemaleGroup == null && slot.AllGenderGroup == null)
                    ? "Male rig only"
                    : (_viewCanBuild ? "N/A on template" : ("#" + val));
                GUILayout.Label(naText, _mutedStyle, GUILayout.ExpandWidth(true));
                GUILayout.EndHorizontal();
                return;
            }

            if (GUILayout.Button("<", _smallButtonStyle, GUILayout.Width(S(24f)), GUILayout.Height(S(22f))))
            {
                NpcAppearance next = EnsureEditableDraft();
                next[slotIndex] = NpcAppearance.NormalizeValue(slotIndex, count, val - 1);
                ApplyDraft(next, immediate: true);
            }

            string text = val == 0 ? (slot.MatchesTorso ? "Auto" : "None") : ("#" + val + "/" + count);
            GUILayout.Label(text, _stepValueStyle, GUILayout.Width(S(58f)), GUILayout.Height(S(22f)));

            if (GUILayout.Button(">", _smallButtonStyle, GUILayout.Width(S(24f)), GUILayout.Height(S(22f))))
            {
                NpcAppearance next = EnsureEditableDraft();
                next[slotIndex] = NpcAppearance.NormalizeValue(slotIndex, count, val + 1);
                ApplyDraft(next, immediate: true);
            }

            if (max > min)
            {
                float raw = GUILayout.HorizontalSlider(val, min, max, _sliderTrackStyle, _sliderThumbStyle, GUILayout.ExpandWidth(true));
                int rounded = Mathf.Clamp(Mathf.RoundToInt(raw), min, max);
                if (rounded != val)
                {
                    NpcAppearance next = EnsureEditableDraft();
                    next[slotIndex] = (byte)rounded;
                    ApplyDraft(next, immediate: false);
                }
            }
            else
            {
                GUILayout.FlexibleSpace();
            }

            GUILayout.EndHorizontal();
            GUILayout.Space(S(2f));
        }

        private void DrawColorsSubTab()
        {
            GUILayout.Label("PAINT SCOPE", _captionStyle);
            for (int r = 0; r < _viewPartOverrideRows; r++)
            {
                GUILayout.BeginHorizontal();
                for (int c = 0; c < 4; c++)
                {
                    int idx = r * 4 + c;
                    if (idx >= _viewPaintTargets.Length) break;
                    PaintTargetView t = _viewPaintTargets[idx];
                    string caption = t.HasCustom ? (t.Label + "*") : t.Label;
                    if (GUILayout.Button(caption, _viewPaintSlot == t.SlotIndex ? _tabOnStyle : _tabStyle,
                        GUILayout.Height(S(22f)), GUILayout.ExpandWidth(true)))
                    {
                        _paintSlot = t.SlotIndex;
                        _hexSyncTag = "";
                    }
                }
                GUILayout.EndHorizontal();
            }

            GUILayout.Space(S(4f));
            GUILayout.BeginHorizontal();
            GUILayout.Label(_viewPaintSlot == 0
                ? "Target: Whole Outfit"
                : ("Target: " + NpcAppearance.Slots[_viewPaintSlot].Label + " only"), _mutedStyle);
            GUILayout.FlexibleSpace();
            if (_viewPaintSlot != 0)
            {
                if (GUILayout.Button("Reset Part", _smallButtonStyle, GUILayout.Width(S(90f)), GUILayout.Height(S(22f))))
                {
                    NpcAppearance next = EnsureEditableDraft();
                    next.ClearPartColors(_viewPaintSlot);
                    ApplyDraft(next, immediate: true);
                }
            }
            else
            {
                if (GUILayout.Button("Reset All Colors", _smallButtonStyle, GUILayout.Width(S(116f)), GUILayout.Height(S(22f))))
                {
                    NpcAppearance next = EnsureEditableDraft();
                    next.ClearAllColors();
                    ApplyDraft(next, immediate: true);
                }
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(S(4f));
            GUILayout.Label("CHANNEL", _captionStyle);
            GUILayout.BeginHorizontal();
            for (int i = 0; i < _viewColorChannels.Length; i++)
            {
                int ch = _viewColorChannels[i];
                if (GUILayout.Button(NpcAppearance.ColorSlots[ch].Label,
                    _viewColorChannel == ch ? _tabOnStyle : _tabStyle, GUILayout.Height(S(22f))))
                {
                    _colorChannel = ch;
                    _hexSyncTag = "";
                }
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(S(6f));
            GUILayout.Label("PALETTE", _captionStyle);
            const int perRow = 7;
            int rows = (_viewSwatches.Length + perRow - 1) / perRow;
            for (int r = 0; r < rows; r++)
            {
                GUILayout.BeginHorizontal();
                for (int c = 0; c < perRow; c++)
                {
                    int idx = r * perRow + c;
                    if (idx >= _viewSwatches.Length)
                    {
                        GUILayout.Space(S(30f));
                        continue;
                    }
                    SwatchButtonView sw = _viewSwatches[idx];
                    DrawColorSwatch(sw, idx + 1);
                }
                GUILayout.FlexibleSpace();
                GUILayout.EndHorizontal();
                GUILayout.Space(S(2f));
            }

            GUILayout.Space(S(6f));
            GUILayout.Label("CUSTOM RGB & HEX", _captionStyle);
            GUILayout.BeginHorizontal();
            Texture2D previewTex = GetActiveColorTexture(_viewActiveColor);
            Rect swRect = GUILayoutUtility.GetRect(S(32f), S(26f), GUILayout.Width(S(32f)), GUILayout.Height(S(26f)));
            if (Event.current.type == EventType.Repaint && previewTex != null)
                GUI.DrawTexture(swRect, previewTex, ScaleMode.StretchToFill);

            GUI.SetNextControlName("AvatarHexField");
            _hexInput = GUILayout.TextField(_hexInput ?? "", 7, _fieldStyle, GUILayout.Width(S(82f)), GUILayout.Height(S(26f)));
            if (GUILayout.Button("Apply Hex", _smallButtonStyle, GUILayout.Width(S(82f)), GUILayout.Height(S(26f))))
            {
                if (Rgb24.TryParseHex(_hexInput, out Rgb24 parsed))
                {
                    SetEditedColor(parsed, paletteIndex: 0, immediate: true);
                    _hexSyncTag = "";
                }
                else
                {
                    SetStatus("Invalid hex (expected #RRGGBB).");
                }
            }
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("Clear Channel", _smallButtonStyle, GUILayout.Width(S(96f)), GUILayout.Height(S(26f))))
            {
                ClearEditedChannel();
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(S(4f));
            int curR = _viewActiveColor.R;
            int curG = _viewActiveColor.G;
            int curB = _viewActiveColor.B;
            int newR = DrawRgbSliderRow("R", curR);
            int newG = DrawRgbSliderRow("G", curG);
            int newB = DrawRgbSliderRow("B", curB);
            if (newR != curR || newG != curG || newB != curB)
            {
                SetEditedColor(new Rgb24((byte)newR, (byte)newG, (byte)newB), paletteIndex: 0, immediate: false);
            }
        }

        private int DrawRgbSliderRow(string axis, int value)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(axis, _textStyle, GUILayout.Width(S(18f)), GUILayout.Height(S(22f)));
            float raw = GUILayout.HorizontalSlider(value, 0f, 255f, _sliderTrackStyle, _sliderThumbStyle, GUILayout.ExpandWidth(true));
            GUILayout.Label(value.ToString(CultureInfo.InvariantCulture), _stepValueStyle, GUILayout.Width(S(34f)), GUILayout.Height(S(22f)));
            GUILayout.EndHorizontal();
            return Mathf.Clamp(Mathf.RoundToInt(raw), 0, 255);
        }

        private void DrawColorSwatch(SwatchButtonView sw, int oneBasedPaletteIndex)
        {
            Texture2D tex = GetPaletteSwatchTexture(sw.Color);
            float swW = S(26f);
            float swH = S(22f);
            float b = Mathf.Max(1f, S(1f));
            Rect r = GUILayoutUtility.GetRect(swW, swH, GUILayout.Width(swW), GUILayout.Height(swH));
            if (Event.current.type == EventType.Repaint)
            {
                if (sw.Selected)
                    GUI.DrawTexture(new Rect(r.x - b, r.y - b, r.width + b * 2f, r.height + b * 2f), _borderTex, ScaleMode.StretchToFill);
                if (tex != null)
                    GUI.DrawTexture(new Rect(r.x + b, r.y + b, r.width - b * 2f, r.height - b * 2f), tex, ScaleMode.StretchToFill);
            }
            if (GUI.Button(r, sw.Selected ? "\u2713" : "", _swatchStyle))
            {
                SetEditedColor(sw.Color, oneBasedPaletteIndex, immediate: true);
                _hexSyncTag = "";
            }
            GUILayout.Space(S(2f));
        }

        private void DrawOutfitsTab()
        {
            if (_viewOutfitsLoadFailed)
            {
                GUILayout.Label("Warning: outfits.txt could not be parsed cleanly. Fix the file or click Reload before saving.", _warnStyle);
                GUILayout.Space(S(4f));
                if (GUILayout.Button("Reload outfits.txt", _primaryButtonStyle, GUILayout.Height(S(26f)), GUILayout.Width(S(160f))))
                {
                    AvatarCatalog.ReloadOutfits();
                    SetStatus(AvatarCatalog.Outfits.LoadFailed ? "outfits.txt still has parse errors." : "outfits.txt reloaded.");
                }
                GUILayout.Space(S(6f));
            }
            else
            {
                GUILayout.Label("SAVE CURRENT APPEARANCE", _captionStyle);
                GUILayout.BeginHorizontal();
                GUI.SetNextControlName("AvatarOutfitName");
                _outfitNameInput = GUILayout.TextField(_outfitNameInput ?? "", 48, _fieldStyle, GUILayout.ExpandWidth(true), GUILayout.Height(S(26f)));
                GUILayout.Space(S(6f));
                if (GUILayout.Button("Save New", _primaryButtonStyle, GUILayout.Width(S(96f)), GUILayout.Height(S(26f))))
                {
                    string key = BuildSaveableCurrentKey();
                    string rawName = string.IsNullOrWhiteSpace(_outfitNameInput) ? AvatarCatalog.Outfits.NextName() : _outfitNameInput;
                    if (AvatarCatalog.Outfits.Upsert(rawName, key, out string cleanName) && AvatarCatalog.SaveOutfits())
                    {
                        _outfitNameInput = "";
                        AvatarCatalog.SetSelection(key, immediateBroadcast: true, Time.unscaledTime);
                        SetStatus("Saved outfit: " + cleanName);
                    }
                    else
                    {
                        SetStatus("Could not save outfit.");
                    }
                }
                GUILayout.EndHorizontal();
                GUILayout.Space(S(8f));
            }

            GUILayout.Label("SAVED OUTFITS", _captionStyle);
            _tabScrolls[TabOutfits] = GUILayout.BeginScrollView(_tabScrolls[TabOutfits], GUILayout.ExpandHeight(true));
            if (_viewOutfits.Length == 0)
            {
                GUILayout.Label("No saved outfits yet. Customize a sailor and click Save New.", _mutedStyle);
            }
            else
            {
                for (int i = 0; i < _viewOutfits.Length; i++)
                {
                    AvatarOutfitStore.OutfitEntry entry = _viewOutfits[i];
                    bool active = string.Equals(entry.Key, _viewCurrentSelection, StringComparison.OrdinalIgnoreCase);
                    GUILayout.BeginHorizontal();
                    GUILayout.Label((active ? "\u2713 " : "") + entry.Name, _textStyle, GUILayout.ExpandWidth(true));
                    if (GUILayout.Button("Wear", active ? _tabOnStyle : _buttonStyle, GUILayout.Width(S(64f)), GUILayout.Height(S(24f))))
                    {
                        AvatarCatalog.SetSelection(entry.Key, immediateBroadcast: true, Time.unscaledTime);
                        SetStatus("Wearing: " + entry.Name);
                    }
                    if (!_viewOutfitsLoadFailed)
                    {
                        if (GUILayout.Button("Update", _smallButtonStyle, GUILayout.Width(S(64f)), GUILayout.Height(S(24f))))
                        {
                            string key = BuildSaveableCurrentKey();
                            if (AvatarCatalog.Outfits.Upsert(entry.Name, key, out string cleanName) && AvatarCatalog.SaveOutfits())
                                SetStatus("Updated: " + cleanName);
                        }
                        if (GUILayout.Button("X", _dangerButtonStyle, GUILayout.Width(S(28f)), GUILayout.Height(S(24f))))
                        {
                            AvatarCatalog.Outfits.DeleteAt(i);
                            AvatarCatalog.SaveOutfits();
                            SetStatus("Deleted: " + entry.Name);
                        }
                    }
                    GUILayout.EndHorizontal();
                    GUILayout.Space(S(2f));
                }
            }
            GUILayout.EndScrollView();
        }

        private void DrawWorldNpcsTab()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label("NPC appearances captured from loaded ports and nearby islands.", _mutedStyle);
            if (GUILayout.Button("Refresh", _smallButtonStyle, GUILayout.Width(S(74f)), GUILayout.Height(S(24f))))
            {
                AvatarCatalog.Scan();
                SetStatus("Catalog refreshed.");
            }
            GUILayout.EndHorizontal();
            GUILayout.Space(S(4f));

            _tabScrolls[TabWorldNpcs] = GUILayout.BeginScrollView(_tabScrolls[TabWorldNpcs], GUILayout.ExpandHeight(true));

            GUILayout.Label("CAPTURED WORLD NPCS (" + _viewWorldNpcs.Length + ")", _captionStyle);
            if (_viewWorldNpcs.Length == 0)
            {
                GUILayout.Label("No world NPCs captured yet. Load a world or sail close to an island, then click Refresh.", _mutedStyle);
            }
            else
            {
                for (int i = 0; i < _viewWorldNpcs.Length; i++)
                {
                    AvatarCatalog.Entry e = _viewWorldNpcs[i];
                    bool selected = string.Equals(e.Key, _viewCurrentSelection, StringComparison.OrdinalIgnoreCase);
                    GUILayout.BeginHorizontal();
                    GUILayout.Label((selected ? "\u2713 " : "") + e.DisplayName, _textStyle, GUILayout.ExpandWidth(true));
                    if (GUILayout.Button("Use NPC", selected ? _tabOnStyle : _smallButtonStyle, GUILayout.Width(S(72f)), GUILayout.Height(S(24f))))
                    {
                        AvatarCatalog.SetSelection(e.Key, immediateBroadcast: true, Time.unscaledTime);
                    }
                    if (GUILayout.Button("Customize", _smallButtonStyle, GUILayout.Width(S(84f)), GUILayout.Height(S(24f))))
                    {
                        if (NpcSkinLibrary.TryExtractAppearance(e.Key, out NpcAppearance extracted))
                        {
                            ApplyDraft(extracted, immediate: true);
                            _mainTab = TabCustomize;
                            SetStatus("Loaded " + e.DisplayName + " into editor.");
                        }
                        else
                        {
                            SetStatus("NPC template needed to extract parts.");
                        }
                    }
                    GUILayout.EndHorizontal();
                    GUILayout.Space(S(2f));
                }
            }

            GUILayout.EndScrollView();
        }

        private NpcAppearance EnsureEditableDraft()
        {
            if (_viewIsCustom) return _draft.Clone();
            return _viewDisplayApp.Clone();
        }

        private void ApplyDraft(NpcAppearance next, bool immediate)
        {
            if (next == null) return;
            _draft = next.Clone();
            string key = _draft.ToCustomKey();
            _lastAppliedDraftKey = key;
            _syncedSelection = key;
            AvatarCatalog.SetSelection(key, immediateBroadcast: immediate, Time.unscaledTime);
        }

        private void SetEditedColor(Rgb24 rgb, int paletteIndex, bool immediate)
        {
            NpcAppearance next = EnsureEditableDraft();
            if (_viewPaintSlot == 0)
            {
                if (paletteIndex > 0)
                {
                    next.SetRgbRaw(_viewColorChannel, null);
                    next.SetColor(_viewColorChannel, (byte)paletteIndex);
                }
                else
                {
                    next.SetRgb(_viewColorChannel, rgb);
                }
            }
            else
            {
                next.SetPartRgb(_viewPaintSlot, _viewColorChannel, rgb);
            }
            ApplyDraft(next, immediate);
        }

        private void ClearEditedChannel()
        {
            NpcAppearance next = EnsureEditableDraft();
            if (_viewPaintSlot == 0)
            {
                next.SetRgbRaw(_viewColorChannel, null);
                next.SetColor(_viewColorChannel, 0);
            }
            else
            {
                next.SetPartRgb(_viewPaintSlot, _viewColorChannel, null);
            }
            ApplyDraft(next, immediate: true);
            _hexSyncTag = "";
        }

        private string BuildSaveableCurrentKey()
        {
            if (_viewIsCustom) return _draft.ToCustomKey();
            if (_viewIsLegacyNpc)
            {
                if (NpcSkinLibrary.CanBuild && NpcSkinLibrary.TryExtractAppearance(_viewCurrentSelection, out NpcAppearance extracted))
                    return extracted.ToCustomKey();
                if (NpcAppearance.IsLegacyNpcKey(_viewCurrentSelection))
                    return _viewCurrentSelection;
            }
            return _viewDisplayApp.ToCustomKey();
        }

        private bool ResolveSelectionForStudio(
            string selection,
            out NpcAppearance resolved,
            out bool isLegacy,
            out string legacyKey,
            out uint tintId,
            out string sig)
        {
            if (ResolvePreview != null)
                return ResolvePreview(selection, out resolved, out isLegacy, out legacyKey, out tintId, out sig);

            resolved = null;
            isLegacy = false;
            legacyKey = "";
            tintId = 0;
            sig = "";

            string clean = NpcAppearance.NormalizeNpcSelection(selection);

            if (NpcAppearance.IsAutoKey(clean, out ulong seed, out bool hasSeed))
            {
                ulong effective = hasSeed ? seed : NpcAppearance.DefaultUnseededAutoSeed;
                resolved = NpcAppearance.FromSeed(effective);
                sig = "auto:" + effective.ToString("x16", CultureInfo.InvariantCulture);
                return true;
            }
            if (NpcAppearance.TryParseCustomKey(clean, out NpcAppearance custom))
            {
                resolved = custom;
                sig = "custom:" + custom.Serialize();
                return true;
            }

            isLegacy = true;
            legacyKey = clean;
            sig = "legacy:" + clean;
            return true;
        }

        private void SyncDraftFromSelection(string selection, bool force)
        {
            string s = selection ?? "";
            if (!force && string.Equals(s, _syncedSelection, StringComparison.Ordinal))
                return;
            if (!force && string.Equals(s, _lastAppliedDraftKey, StringComparison.Ordinal))
            {
                _syncedSelection = s;
                return;
            }

            _syncedSelection = s;
            if (NpcAppearance.TryParseCustomKey(s, out NpcAppearance parsed))
                _draft = parsed;
            else if (NpcSkinLibrary.TryExtractAppearance(s, out NpcAppearance extracted))
                _draft = extracted;
            else if (ResolveSelectionForStudio(s, out NpcAppearance resolved, out bool isLegacy, out string legacyKey, out _, out _) &&
                     !isLegacy && resolved != null)
                _draft = resolved.Clone();
            else if (NpcAppearance.IsAutoKey(s, out ulong seed, out bool hasSeed))
                _draft = NpcAppearance.FromSeed(hasSeed ? seed : NpcAppearance.DefaultUnseededAutoSeed);
            else if (force)
                _draft = NpcAppearance.Default();
        }

        private static Rgb24 ResolveDisplayedColor(NpcAppearance app, int paintSlot, int colorChannel, out bool hasPartOverride)
        {
            hasPartOverride = false;
            if (paintSlot > 0 && app.TryGetPartRgb(paintSlot, colorChannel, out Rgb24 partRgb))
            {
                hasPartOverride = true;
                return partRgb;
            }
            return app.EffectiveBodyColor(colorChannel, ReadTemplateColorOrFallback);
        }

        private static Rgb24 ReadTemplateColorOrFallback(string propName)
        {
            Material mat = NpcSkinLibrary.SharedBaseMaterial;
            if (mat != null && !string.IsNullOrEmpty(propName) && mat.HasProperty(propName))
            {
                Color c = mat.GetColor(propName);
                return Rgb24.FromFloats(c.r, c.g, c.b);
            }
            return new Rgb24(160, 140, 120);
        }

        private void SetStatus(string text)
        {
            _statusMessage = text ?? "";
            _statusUntil = Time.unscaledTime + 3.5f;
        }

        private Texture2D GetPaletteSwatchTexture(Rgb24 color)
        {
            int key = (color.R << 16) | (color.G << 8) | color.B;
            if (_swatchTextures.TryGetValue(key, out Texture2D tex) && tex != null) return tex;
            tex = MakeSolidTex(new Color(color.Rf, color.Gf, color.Bf, 1f));
            _swatchTextures[key] = tex;
            return tex;
        }

        private Texture2D GetActiveColorTexture(Rgb24 color)
        {
            int rgb = (color.R << 16) | (color.G << 8) | color.B;
            if (_activeColorTex == null)
                _activeColorTex = MakeSolidTex(new Color(color.Rf, color.Gf, color.Bf, 1f));
            else if (_activeColorTexRgb != rgb)
            {
                _activeColorTex.SetPixel(0, 0, new Color(color.Rf, color.Gf, color.Bf, 1f));
                _activeColorTex.Apply();
            }
            _activeColorTexRgb = rgb;
            return _activeColorTex;
        }

        private void EnsureTextures()
        {
            if (_windowTex != null) return;
            _backdropTex = MakeSolidTex(new Color(0f, 0f, 0f, 0.45f));
            _windowTex = MakeSolidTex(new Color(0.045f, 0.040f, 0.034f, 0.98f));
            _borderTex = MakeSolidTex(new Color(0.55f, 0.43f, 0.27f, 0.95f));
            _lineTex = MakeSolidTex(new Color(0.55f, 0.43f, 0.27f, 0.55f));
            _cardTex = MakeSolidTex(new Color(0.095f, 0.084f, 0.070f, 0.96f));
            _darkTex = MakeSolidTex(new Color(0.065f, 0.075f, 0.095f, 0.98f));
            _warmTex = MakeSolidTex(new Color(0.24f, 0.19f, 0.14f, 0.98f));
            _warmHoverTex = MakeSolidTex(new Color(0.33f, 0.26f, 0.18f, 0.98f));
            _accentTex = MakeSolidTex(new Color(0.62f, 0.45f, 0.20f, 0.98f));
            _accentHoverTex = MakeSolidTex(new Color(0.74f, 0.55f, 0.26f, 0.98f));
            _redTex = MakeSolidTex(new Color(0.42f, 0.15f, 0.12f, 0.98f));
            _redHoverTex = MakeSolidTex(new Color(0.55f, 0.20f, 0.15f, 0.98f));
            _ghostTex = MakeSolidTex(new Color(0.14f, 0.12f, 0.10f, 0.96f));
            _fieldTex = MakeSolidTex(new Color(0.02f, 0.02f, 0.018f, 0.95f));
            _fieldFocusTex = MakeSolidTex(new Color(0.07f, 0.06f, 0.045f, 0.98f));
            _pillTex = MakeSolidTex(new Color(0.18f, 0.15f, 0.11f, 0.98f));
            _transparentTex = MakeSolidTex(new Color(0f, 0f, 0f, 0f));
            _scrollTrackTex = MakeSolidTex(new Color(0.055f, 0.048f, 0.040f, 0.95f));
            _sliderTrackTex = MakeSliderTrackTex(
                new Color(0.16f, 0.14f, 0.11f, 0.98f),
                new Color(0.36f, 0.28f, 0.19f, 0.95f));
        }

        private void EnsureStyles()
        {
            int scaleKey = Mathf.RoundToInt(_viewScale * 100f);
            if (_stylesReady && _windowTex != null && _scaledSkin != null && _stylesScaleKey == scaleKey) return;

            EnsureTextures();
            _stylesReady = true;
            _stylesScaleKey = scaleKey;

            var cream = new Color(0.96f, 0.90f, 0.78f);
            var sand = new Color(0.74f, 0.70f, 0.62f);
            var gold = new Color(0.86f, 0.68f, 0.38f);
            var none = new RectOffset(0, 0, 0, 0);
            int m2 = Si(2);
            int m3 = Si(3);
            int m4 = Si(4);
            int p3 = Si(3);
            int p6 = Si(6);

            _titleStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = Si(18),
                fontStyle = FontStyle.Bold,
                margin = new RectOffset(m2, m2, m2, m2),
                padding = none,
                normal = { textColor = cream },
            };
            _captionStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = Si(11),
                fontStyle = FontStyle.Bold,
                margin = new RectOffset(m2, m2, m2, m2),
                padding = none,
                normal = { textColor = gold },
            };
            _textStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = Si(12),
                wordWrap = true,
                margin = new RectOffset(m2, m2, m2, m2),
                padding = none,
                normal = { textColor = cream },
            };
            _mutedStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = Si(11),
                wordWrap = true,
                margin = new RectOffset(m2, m2, m2, m2),
                padding = none,
                normal = { textColor = sand },
            };
            _warnStyle = new GUIStyle(_mutedStyle)
            {
                normal = { textColor = new Color(1f, 0.72f, 0.38f) },
            };
            _cardStyle = new GUIStyle(GUI.skin.box)
            {
                normal = { background = _cardTex },
                border = none,
                margin = none,
                padding = new RectOffset(Si(10), Si(10), Si(8), Si(8)),
            };
            _darkBoxStyle = new GUIStyle(GUI.skin.box)
            {
                normal = { background = _darkTex },
                border = none,
                padding = new RectOffset(p6, p6, p6, p6),
                margin = new RectOffset(0, 0, 0, p6),
            };
            _pillStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = Si(11),
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
                clipping = TextClipping.Clip,
                margin = new RectOffset(m2, m2, m2, m2),
                padding = new RectOffset(Si(8), Si(8), m2, m2),
                normal = { background = _pillTex, textColor = cream },
            };
            _buttonStyle = new GUIStyle(GUI.skin.button)
            {
                fontSize = Si(12),
                fontStyle = FontStyle.Bold,
                border = none,
                margin = new RectOffset(m2, m2, m2, m2),
                padding = new RectOffset(p6, p6, m2, m2),
                normal = { background = _warmTex, textColor = cream },
                hover = { background = _warmHoverTex, textColor = Color.white },
                active = { background = _warmHoverTex, textColor = Color.white },
            };
            _primaryButtonStyle = new GUIStyle(_buttonStyle)
            {
                normal = { background = _accentTex, textColor = Color.white },
                hover = { background = _accentHoverTex, textColor = Color.white },
                active = { background = _accentHoverTex, textColor = Color.white },
            };
            _dangerButtonStyle = new GUIStyle(_buttonStyle)
            {
                fontSize = Si(11),
                normal = { background = _redTex, textColor = new Color(1f, 0.88f, 0.82f) },
                hover = { background = _redHoverTex, textColor = Color.white },
                active = { background = _redHoverTex, textColor = Color.white },
            };
            _smallButtonStyle = new GUIStyle(_buttonStyle)
            {
                fontSize = Si(11),
                padding = new RectOffset(Si(4), Si(4), m2, m2),
            };
            _tabStyle = new GUIStyle(_buttonStyle)
            {
                fontSize = Si(11),
                wordWrap = false,
                padding = new RectOffset(p3, p3, m2, m2),
                normal = { background = _ghostTex, textColor = sand },
                hover = { background = _warmTex, textColor = cream },
                active = { background = _warmTex, textColor = cream },
            };
            _tabOnStyle = new GUIStyle(_primaryButtonStyle)
            {
                fontSize = Si(11),
                wordWrap = false,
                padding = new RectOffset(p3, p3, m2, m2),
            };
            _fieldStyle = new GUIStyle(GUI.skin.textField)
            {
                fontSize = Si(12),
                border = none,
                alignment = TextAnchor.MiddleLeft,
                margin = new RectOffset(m2, m2, m2, m2),
                padding = new RectOffset(p6, p6, p3, p3),
                normal = { background = _fieldTex, textColor = Color.white },
                hover = { background = _fieldTex, textColor = Color.white },
                focused = { background = _fieldFocusTex, textColor = Color.white },
            };
            _stepValueStyle = new GUIStyle(_mutedStyle)
            {
                alignment = TextAnchor.MiddleCenter,
                normal = { textColor = cream },
            };
            _swatchStyle = new GUIStyle(GUI.skin.label)
            {
                alignment = TextAnchor.MiddleCenter,
                fontSize = Si(11),
                fontStyle = FontStyle.Bold,
                margin = none,
                padding = none,
                normal = { background = _transparentTex, textColor = Color.white },
            };

            float sliderH = S(16f);
            _sliderTrackStyle = new GUIStyle
            {
                normal = { background = _sliderTrackTex },
                fixedHeight = sliderH,
                stretchWidth = true,
                stretchHeight = false,
                margin = new RectOffset(m4, m4, m3, m3),
                padding = none,
                border = none,
            };
            _sliderThumbStyle = new GUIStyle
            {
                normal = { background = _accentTex },
                hover = { background = _accentHoverTex },
                active = { background = _accentHoverTex },
                fixedWidth = S(10f),
                fixedHeight = sliderH,
                stretchWidth = false,
                stretchHeight = false,
                margin = none,
                padding = none,
                border = none,
            };

            UpdateScaledSkin(none, m4);
        }

        private void UpdateScaledSkin(RectOffset none, int scrollMargin)
        {
            if (_scaledSkin == null)
            {
                _scaledSkin = UnityEngine.Object.Instantiate(GUI.skin);
                _scaledSkin.hideFlags = HideFlags.HideAndDontSave;
            }

            float sbSize = S(14f);
            int sbPad = Si(2);
            float thumbSize = Mathf.Max(4f, sbSize - sbPad * 2);

            ConfigureScrollbarTrack(_scaledSkin.verticalScrollbar, sbSize, vertical: true, sbPad, scrollMargin, none);
            ConfigureScrollbarThumb(_scaledSkin.verticalScrollbarThumb, thumbSize, vertical: true, none);
            CollapseScrollbarButton(_scaledSkin.verticalScrollbarUpButton, none);
            CollapseScrollbarButton(_scaledSkin.verticalScrollbarDownButton, none);

            ConfigureScrollbarTrack(_scaledSkin.horizontalScrollbar, sbSize, vertical: false, sbPad, scrollMargin, none);
            ConfigureScrollbarThumb(_scaledSkin.horizontalScrollbarThumb, thumbSize, vertical: false, none);
            CollapseScrollbarButton(_scaledSkin.horizontalScrollbarLeftButton, none);
            CollapseScrollbarButton(_scaledSkin.horizontalScrollbarRightButton, none);
        }

        private void ConfigureScrollbarTrack(GUIStyle style, float size, bool vertical, int pad, int margin, RectOffset none)
        {
            if (style == null) return;
            style.fixedWidth = vertical ? size : 0f;
            style.fixedHeight = vertical ? 0f : size;
            style.border = none;
            style.overflow = none;
            style.padding = new RectOffset(pad, pad, pad, pad);
            style.margin = vertical ? new RectOffset(margin, 0, 0, 0) : new RectOffset(0, 0, margin, 0);
            style.normal.background = _scrollTrackTex;
            style.hover.background = _scrollTrackTex;
            style.active.background = _scrollTrackTex;
        }

        private void ConfigureScrollbarThumb(GUIStyle style, float size, bool vertical, RectOffset none)
        {
            if (style == null) return;
            int minThumbHalf = Si(12);
            style.fixedWidth = vertical ? size : 0f;
            style.fixedHeight = vertical ? 0f : size;
            style.border = none;
            style.overflow = none;
            // SliderHandler.ThumbSize() reads padding along the scroll axis when fixed size is 0.
            style.padding = vertical
                ? new RectOffset(0, 0, minThumbHalf, minThumbHalf)
                : new RectOffset(minThumbHalf, minThumbHalf, 0, 0);
            style.margin = none;
            style.normal.background = _warmTex;
            style.hover.background = _warmHoverTex;
            style.active.background = _accentTex;
        }

        private static void CollapseScrollbarButton(GUIStyle style, RectOffset none)
        {
            if (style == null) return;
            style.fixedWidth = 0f;
            style.fixedHeight = 0f;
            style.border = none;
            style.overflow = none;
            style.padding = none;
            style.margin = none;
            style.normal.background = null;
            style.hover.background = null;
            style.active.background = null;
        }

        private Texture2D MakeSliderTrackTex(Color fill, Color border)
        {
            const int h = 16;
            var t = new Texture2D(1, h, TextureFormat.ARGB32, false);
            t.hideFlags = HideFlags.HideAndDontSave;
            t.wrapMode = TextureWrapMode.Clamp;
            t.filterMode = FilterMode.Point;
            var clear = new Color(0f, 0f, 0f, 0f);
            for (int y = 0; y < h; y++)
            {
                if (y == 5 || y == 10) t.SetPixel(0, y, border);
                else if (y > 5 && y < 10) t.SetPixel(0, y, fill);
                else t.SetPixel(0, y, clear);
            }
            t.Apply();
            _ownedTextures.Add(t);
            return t;
        }

        private Texture2D MakeSolidTex(Color c)
        {
            var t = new Texture2D(1, 1);
            t.hideFlags = HideFlags.HideAndDontSave;
            t.SetPixel(0, 0, c);
            t.Apply();
            _ownedTextures.Add(t);
            return t;
        }
    }
}
