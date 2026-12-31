using System.Collections.Generic;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    /// <summary>
    /// Prominent centered HUD banner for admin messages, warnings and teleport invitations.
    /// Non-blocking (Repaint-only): never steals focus or interrupts steering/interactions.
    /// Messages queue: one admin message holds 64 characters, so a longer one arrives in parts.
    /// </summary>
    public sealed class AdminBannerOverlay
    {
        private const float DefaultLifetimeSec = 10f;
        private const float FadeInSec = 0.2f;
        private const float FadeOutSec = 1.5f;
        private const float MinHoldSec = 5f; // reading time before a waiting message takes over
        private const int MaxPending = 6;

        private struct Message
        {
            internal string Title, Body;
            internal bool Warning;
            internal float LifetimeSec;
        }

        private readonly Queue<Message> _pending = new Queue<Message>();
        private string _title = "";
        private string _body = "";
        private bool _isWarning;
        private float _shownAt;
        private float _expiresAt;

        private bool _drawActive;
        private string _drawTitle = "";
        private string _drawBody = "";
        private bool _drawWarning;
        private float _drawAlpha;

        private GUIStyle _titleStyle;
        private GUIStyle _bodyStyle;
        private readonly GUIContent _titleContent = new GUIContent();
        private readonly GUIContent _bodyContent = new GUIContent();

        public void Show(string title, string body, bool isWarning = false, float lifetimeSec = DefaultLifetimeSec)
        {
            if (string.IsNullOrWhiteSpace(body)) return;
            if (_pending.Count >= MaxPending) _pending.Dequeue();
            _pending.Enqueue(new Message
            {
                Title = string.IsNullOrWhiteSpace(title) ? (isWarning ? "ADMIN WARNING" : "ADMIN MESSAGE") : title.Trim(),
                Body = body.Trim(),
                Warning = isWarning,
                LifetimeSec = Mathf.Max(2f, lifetimeSec),
            });
            Advance(Time.realtimeSinceStartup);
        }

        private void Advance(float now)
        {
            if (_body.Length > 0 && now >= _expiresAt) _body = "";
            if (_pending.Count == 0 || (_body.Length > 0 && now - _shownAt < MinHoldSec)) return;
            Message next = _pending.Dequeue();
            _title = next.Title;
            _body = next.Body;
            _isWarning = next.Warning;
            _shownAt = now;
            _expiresAt = now + next.LifetimeSec;
            try { UISoundPlayer.instance?.PlayParchmentSound(); } catch { }
        }

        public void Clear()
        {
            _pending.Clear();
            _title = "";
            _body = "";
            _isWarning = false;
            _shownAt = 0f;
            _expiresAt = 0f;
            _drawActive = false;
        }

        public void Draw()
        {
            if (Event.current.type == EventType.Layout)
            {
                float now = Time.realtimeSinceStartup;
                Advance(now);
                if (_body.Length == 0)
                {
                    _drawActive = false;
                }
                else
                {
                    float elapsed = now - _shownAt;
                    float remaining = _expiresAt - now;
                    float fadeIn = FadeInSec > 0f ? Mathf.Clamp01(elapsed / FadeInSec) : 1f;
                    float fadeOut = FadeOutSec > 0f ? Mathf.Clamp01(remaining / FadeOutSec) : 1f;
                    _drawActive = true;
                    _drawTitle = _title;
                    _drawBody = _body;
                    _drawWarning = _isWarning;
                    _drawAlpha = Mathf.Min(fadeIn, fadeOut);
                }
            }

            if (!_drawActive || _drawAlpha <= 0.01f || Event.current.type != EventType.Repaint) return;

            EnsureStyles();

            float screenW = Screen.width;
            float screenH = Screen.height;
            float width = Mathf.Min(Mathf.Clamp(screenW * 0.56f, 440f, 820f), Mathf.Max(0f, screenW - 48f));
            if (width <= 80f) return;

            _bodyStyle.fontSize = screenW < 800f ? 20 : 26;
            _titleStyle.fontSize = screenW < 800f ? 13 : 15;

            const float padX = 28f;
            const float topAccentH = 4f;
            const float padTop = 18f;
            const float gap = 8f;
            const float padBottom = 20f;
            float innerW = width - padX * 2f;

            _titleContent.text = _drawTitle;
            _bodyContent.text = _drawBody;
            float titleH = Mathf.Ceil(_titleStyle.CalcHeight(_titleContent, innerW));
            float bodyH = Mathf.Ceil(_bodyStyle.CalcHeight(_bodyContent, innerW));
            float height = topAccentH + padTop + titleH + gap + bodyH + padBottom;

            float x = (screenW - width) * 0.5f;
            float y = Mathf.Clamp(screenH * 0.28f, 110f, Mathf.Max(110f, screenH * 0.44f - height * 0.5f));
            var boxRect = new Rect(x, y, width, height);

            Color prevGuiColor = GUI.color;
            Color prevContentColor = GUI.contentColor;
            try
            {
                float a = _drawAlpha;
                Color bg = _drawWarning
                    ? new Color(0.22f, 0.05f, 0.05f, 0.92f * a)
                    : new Color(0.06f, 0.08f, 0.11f, 0.88f * a);
                Color accent = _drawWarning
                    ? new Color(0.98f, 0.34f, 0.24f, a)
                    : new Color(0.95f, 0.76f, 0.30f, a);
                Color border = _drawWarning
                    ? new Color(0.95f, 0.32f, 0.24f, 0.65f * a)
                    : new Color(0.92f, 0.76f, 0.38f, 0.50f * a);
                Color shadow = new Color(0f, 0f, 0f, 0.70f * a);
                Color textColor = new Color(0.99f, 0.97f, 0.92f, a);

                // Outer subtle drop shadow
                DrawSolid(new Rect(boxRect.x + 3f, boxRect.y + 4f, boxRect.width, boxRect.height), new Color(0f, 0f, 0f, 0.35f * a));
                // Background
                DrawSolid(boxRect, bg);
                // Thin border
                DrawSolid(new Rect(boxRect.x, boxRect.y, boxRect.width, 1f), border);
                DrawSolid(new Rect(boxRect.x, boxRect.yMax - 1f, boxRect.width, 1f), border);
                DrawSolid(new Rect(boxRect.x, boxRect.y, 1f, boxRect.height), border);
                DrawSolid(new Rect(boxRect.xMax - 1f, boxRect.y, 1f, boxRect.height), border);
                // Top accent bar
                DrawSolid(new Rect(boxRect.x, boxRect.y, boxRect.width, topAccentH), accent);

                var titleRect = new Rect(x + padX, y + topAccentH + padTop, innerW, titleH);
                var bodyRect = new Rect(x + padX, titleRect.yMax + gap, innerW, bodyH);

                GUI.color = Color.white;
                DrawShadowedText(titleRect, _titleContent, _titleStyle, accent, shadow, 1f);
                DrawShadowedText(bodyRect, _bodyContent, _bodyStyle, textColor, shadow, 2f);
            }
            finally
            {
                GUI.color = prevGuiColor;
                GUI.contentColor = prevContentColor;
            }
        }

        private void EnsureStyles()
        {
            if (_titleStyle == null)
            {
                _titleStyle = new GUIStyle(GUIStyle.none)
                {
                    fontSize = 15,
                    fontStyle = FontStyle.Bold,
                    alignment = TextAnchor.MiddleCenter,
                    wordWrap = true,
                    richText = false,
                    normal = { textColor = Color.white }
                };
            }
            if (_bodyStyle == null)
            {
                _bodyStyle = new GUIStyle(GUIStyle.none)
                {
                    fontSize = 26,
                    fontStyle = FontStyle.Bold,
                    alignment = TextAnchor.MiddleCenter,
                    wordWrap = true,
                    richText = false,
                    normal = { textColor = Color.white }
                };
            }
        }

        private static void DrawSolid(Rect rect, Color color)
        {
            GUI.color = color;
            GUI.DrawTexture(rect, Texture2D.whiteTexture);
        }

        private static void DrawShadowedText(Rect rect, GUIContent content, GUIStyle style, Color color, Color shadow, float offset)
        {
            GUI.contentColor = shadow;
            GUI.Label(new Rect(rect.x + offset, rect.y + offset, rect.width, rect.height), content, style);
            GUI.contentColor = color;
            GUI.Label(rect, content, style);
        }
    }
}
