using System;
using System.Collections.Generic;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    /// <summary>
    /// Shared Sailwind-native 3D parchment visuals: sepia ink palette, subtle ink dividers,
    /// unscaled-time panel slide transitions, UI-camera hover detection (including disabled buttons),
    /// slider math/formatting, and unified 3D text editing helpers.
    /// </summary>
    internal static class GameMenuVisuals
    {
        // Warm sepia ink matching Sailwind's native manual/scroll pages (CoopGuideScrollRenderer RGB 36,23,13).
        internal static readonly Color InkColor = new Color(0.14f, 0.09f, 0.05f, 1f);
        internal static readonly Color MutedInkColor = new Color(0.28f, 0.20f, 0.13f, 0.85f);
        internal static readonly Color VersionInkColor = new Color(0.18f, 0.12f, 0.07f, 0.72f);
        internal static readonly Color AccentInkColor = new Color(0.03f, 0.14f, 0.36f, 1f);
        internal static readonly Color GoodInkColor = new Color(0.06f, 0.28f, 0.12f, 1f);
        internal static readonly Color WarnInkColor = new Color(0.45f, 0.06f, 0.04f, 1f);
        internal static readonly Color DividerColor = new Color(0.22f, 0.14f, 0.08f, 0.42f);

        private const int UiLayerMask = 1 << 5; // Exact layer mask used by Sailwind's MouseButtonPointer.
        private static Camera _cachedUiCam;

        internal static Material CreateInkMaterial(Color color, string name)
        {
            Shader shader = Shader.Find("Sprites/Default") ?? Shader.Find("Unlit/Color") ?? Shader.Find("Standard");
            if (shader == null) return null;
            var mat = new Material(shader) { name = name, color = color, hideFlags = HideFlags.HideAndDontSave };
            return mat;
        }

        internal static GameObject CreateDivider(Transform parent, string name, float y, float width, float z,
            Material material, int layer, float thickness = 0.0085f, float x = 0f, Quaternion? localRotation = null)
        {
            if (parent == null || material == null) return null;
            GameObject quad = GameObject.CreatePrimitive(PrimitiveType.Quad);
            quad.name = name;
            quad.layer = layer;
            Collider col = quad.GetComponent<Collider>();
            if (col != null) UnityEngine.Object.DestroyImmediate(col);
            quad.transform.SetParent(parent, false);
            quad.transform.localPosition = new Vector3(x, y, z);
            quad.transform.localRotation = localRotation ?? Quaternion.identity;
            quad.transform.localScale = new Vector3(width, thickness, 1f);
            MeshRenderer mr = quad.GetComponent<MeshRenderer>();
            if (mr != null)
            {
                mr.sharedMaterial = material;
                mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                mr.receiveShadows = false;
            }
            return quad;
        }

        internal static GoPointerButton RaycastHoveredUiButton()
        {
            if (!GameState.inCursorMenu) return null;
            if (_cachedUiCam == null)
            {
                GameObject camObj = GameObject.Find("UI camera");
                if (camObj != null) _cachedUiCam = camObj.GetComponent<Camera>();
            }
            if (_cachedUiCam == null) return null;
            Ray ray = _cachedUiCam.ScreenPointToRay(Input.mousePosition);
            if (Physics.Raycast(ray, out RaycastHit hit, 160f, UiLayerMask) && hit.collider != null)
                return hit.collider.GetComponent<GoPointerButton>();
            return null;
        }

        internal static float EvaluateSliderHit(float localHitX, float min, float max, float step = 0.05f)
        {
            if (float.IsNaN(localHitX) || float.IsInfinity(localHitX)) return min;
            if (max <= min) return min;
            // Native Sailwind button meshes have local X span [-0.5, +0.5] (1 unit quad/box scaled by localScale.x).
            // Slight 1.08x margin makes reaching exact 0% and 100% effortless near the edges.
            float normalized = Mathf.Clamp01(localHitX * 1.08f + 0.5f);
            float raw = min + normalized * (max - min);
            if (step > 0f)
                raw = Mathf.Round(raw / step) * step;
            return Mathf.Clamp(raw, min, max);
        }

        internal static string FormatSliderBar(float value, float min, float max, int segments = 16, char fill = '|', char empty = '.')
        {
            int count = Math.Max(4, segments);
            float t = max <= min || float.IsNaN(value) || float.IsInfinity(value)
                ? 0f
                : Mathf.Clamp01((value - min) / (max - min));
            int filled = Mathf.RoundToInt(t * count);
            if (filled < 0) filled = 0;
            else if (filled > count) filled = count;
            return new string(fill, filled) + new string(empty, count - filled);
        }

        internal static Color ClassifyStatusColor(string message)
        {
            if (string.IsNullOrWhiteSpace(message)) return MutedInkColor;
            string lower = message.ToLowerInvariant();
            if (lower.Contains("error") || lower.Contains("fail") || lower.Contains("could not") ||
                lower.Contains("cannot") || lower.Contains("invalid") || lower.Contains("incorrect") ||
                lower.Contains("wrong") || lower.Contains("refused") || lower.Contains("expired") ||
                lower.Contains("lost") || lower.Contains("no longer") || lower.Contains("busy") ||
                lower.Contains("blocked") || lower.Contains("mismatch"))
                return WarnInkColor;
            if (lower.Contains("copied") || lower.Contains("saved") || lower.Contains("accepted") ||
                lower.Contains("unlocked") || lower.Contains("resumed") || lower.Contains("session open"))
                return GoodInkColor;
            return AccentInkColor;
        }

        /// <summary>
        /// Reads keyboard input for an inline 3D text field. Supports Enter, Escape, Backspace,
        /// Ctrl+V paste, and Ctrl+A / Ctrl+U / Ctrl+Backspace quick clear.
        /// </summary>
        internal static bool ReadTextEdit(ref string text, int maxLength, bool allowPaste, Func<char, bool> allowChar,
            out bool submitted, out bool cancelled)
        {
            submitted = false;
            cancelled = false;
            text ??= "";
            string before = text;

            if (Input.GetKeyDown(KeyCode.Escape))
            {
                cancelled = true;
                return false;
            }

            bool control = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
            if (control && (Input.GetKeyDown(KeyCode.A) || Input.GetKeyDown(KeyCode.U) || Input.GetKeyDown(KeyCode.Backspace)))
            {
                text = "";
            }
            else if (allowPaste && control && Input.GetKeyDown(KeyCode.V))
            {
                string clip = (GUIUtility.systemCopyBuffer ?? "").Replace("\r", "").Replace("\n", "").Trim();
                foreach (char c in clip)
                {
                    if (text.Length >= maxLength) break;
                    if (!char.IsControl(c) && (allowChar == null || allowChar(c)))
                        text += c;
                }
            }

            foreach (char c in Input.inputString)
            {
                if (c == '\n' || c == '\r')
                {
                    submitted = true;
                    break;
                }
                if (c == '\b')
                {
                    if (text.Length > 0) text = text.Substring(0, text.Length - 1);
                }
                else if (!char.IsControl(c) && text.Length < maxLength && (allowChar == null || allowChar(c)))
                {
                    text += c;
                }
            }

            if (text.Length > maxLength) text = text.Substring(0, maxLength);
            return text != before;
        }

        internal static bool PasteInto(ref string text, int maxLength, Func<char, bool> allowChar = null)
        {
            text ??= "";
            string clip = (GUIUtility.systemCopyBuffer ?? "").Replace("\r", "").Replace("\n", "").Trim();
            if (clip.Length == 0) return false;
            string before = text;
            foreach (char c in clip)
            {
                if (text.Length >= maxLength) break;
                if (!char.IsControl(c) && (allowChar == null || allowChar(c)))
                    text += c;
            }
            return text != before;
        }
    }

    /// <summary>
    /// Lightweight unscaled-time exponentialOut local-position tween for 3D parchment panels.
    /// Works identically at normal speed (title screen) and when paused (Time.timeScale == 0).
    /// </summary>
    internal sealed class PanelSlideAnimator
    {
        private struct Anim
        {
            internal Transform Target;
            internal Vector3 Start;
            internal Vector3 End;
            internal float Elapsed;
            internal float Duration;
        }

        private readonly List<Anim> _active = new List<Anim>(4);

        internal void Start(Transform target, Vector3 fromLocalPos, Vector3 toLocalPos, float duration = 0.20f)
        {
            if (target == null) return;
            Remove(target);
            if (duration <= 0.001f || (fromLocalPos - toLocalPos).sqrMagnitude < 0.00001f)
            {
                target.localPosition = toLocalPos;
                if (!Physics.autoSyncTransforms) Physics.SyncTransforms();
                return;
            }
            target.localPosition = fromLocalPos;
            _active.Add(new Anim
            {
                Target = target,
                Start = fromLocalPos,
                End = toLocalPos,
                Elapsed = 0f,
                Duration = duration,
            });
            if (!Physics.autoSyncTransforms) Physics.SyncTransforms();
        }

        internal void Snap(Transform target, Vector3 toLocalPos)
        {
            if (target == null) return;
            Remove(target);
            if ((target.localPosition - toLocalPos).sqrMagnitude > 0.00001f)
            {
                target.localPosition = toLocalPos;
                if (!Physics.autoSyncTransforms) Physics.SyncTransforms();
            }
        }

        internal void Remove(Transform target)
        {
            for (int i = _active.Count - 1; i >= 0; i--)
                if (_active[i].Target == target) _active.RemoveAt(i);
        }

        internal void Clear() => _active.Clear();

        internal void Tick()
        {
            if (_active.Count == 0) return;
            float dt = Mathf.Min(Time.unscaledDeltaTime, 0.05f);
            bool moved = false;
            for (int i = _active.Count - 1; i >= 0; i--)
            {
                Anim anim = _active[i];
                if (anim.Target == null || !anim.Target.gameObject.activeInHierarchy)
                {
                    if (anim.Target != null) anim.Target.localPosition = anim.End;
                    _active.RemoveAt(i);
                    continue;
                }
                anim.Elapsed += dt;
                float u = Mathf.Clamp01(anim.Elapsed / anim.Duration);
                // Smooth exponentialOut matching Sailwind's JuiceboxTween.exponentialOut.
                float eased = u >= 1f ? 1f : 1f - Mathf.Pow(2f, -10f * u);
                anim.Target.localPosition = Vector3.LerpUnclamped(anim.Start, anim.End, eased);
                moved = true;
                if (u >= 1f)
                    _active.RemoveAt(i);
                else
                    _active[i] = anim;
            }
            if (moved && !Physics.autoSyncTransforms) Physics.SyncTransforms();
        }
    }
}
