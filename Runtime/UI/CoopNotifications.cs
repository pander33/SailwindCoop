using System.Collections.Generic;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Runtime
{
	/// <summary>Small, bounded queue of transient co-op events. Actionable failures remain in LastNotice.</summary>
	public sealed class CoopNotifications
	{
		private sealed class Entry
		{
			public string Text;
			public float ExpiresAt;
		}

		private const int MaxVisible = 3;
		private const float LifetimeSec = 5f;
		private readonly List<Entry> _entries = new List<Entry>();
		private readonly List<string> _drawTexts = new List<string>();
		private GUIStyle _style;
		private readonly GUIContent _drawContent = new GUIContent();

		public void Add(string text, float lifetimeSec = LifetimeSec)
		{
			if (string.IsNullOrWhiteSpace(text)) return;
			float now = Time.realtimeSinceStartup;
			for (int i = 0; i < _entries.Count; i++)
			{
				if (_entries[i].Text != text) continue;
				_entries[i].ExpiresAt = now + lifetimeSec;
				return;
			}
			while (_entries.Count >= MaxVisible) _entries.RemoveAt(0);
			_entries.Add(new Entry { Text = text.Trim(), ExpiresAt = now + lifetimeSec });
		}

		internal void AddWithPlayerNames(GameplayNoticeMsg msg, System.Func<uint, string> playerName)
		{
			if (msg == null) return;
						string actor = msg.ActorNetId == 0 ? "Player" :
				playerName?.Invoke(msg.ActorNetId) ?? "Player " + msg.ActorNetId;
			string text;
			switch (msg.Kind)
			{
				case GameplayNoticeKind.PlayerJoined: text = actor + " joined"; break;
				case GameplayNoticeKind.PlayerReady: text = actor + " is ready"; break;
				case GameplayNoticeKind.PlayerLeft: text = actor + " left"; break;
				case GameplayNoticeKind.PlayerKicked: text = actor + " was removed by the host"; break;
				case GameplayNoticeKind.SessionOpened: text = "Session opened to new players"; break;
				case GameplayNoticeKind.SessionLocked: text = "Session locked"; break;
				case GameplayNoticeKind.AnchorDropped: text = msg.ActorNetId == 0 ? "Anchor set" : actor + " dropped the anchor"; break;
				case GameplayNoticeKind.AnchorRaised: text = msg.ActorNetId == 0 ? "Anchor raised" : actor + " raised the anchor"; break;
				case GameplayNoticeKind.SleepStarted: text = msg.ActorNetId == 0 ? "The crew fell asleep" : actor + " started sleeping"; break;
				case GameplayNoticeKind.SleepEnded: text = msg.ActorNetId == 0 ? "The crew woke up" : actor + " woke up"; break;
				case GameplayNoticeKind.ItemBought: text = actor + " bought " + msg.Detail; break;
				case GameplayNoticeKind.ItemSold: text = actor + " sold " + msg.Detail; break;
				case GameplayNoticeKind.ActionUnavailable:
					if (string.IsNullOrEmpty(msg.Detail)) return;
					text = msg.Detail;
					break;
				default: return;
			}
			Add(text);
		}

		public void Draw()
		{
			if (Event.current.type == EventType.Layout)
			{
				float now = Time.realtimeSinceStartup;
				for (int i = _entries.Count - 1; i >= 0; i--)
					if (_entries[i].ExpiresAt <= now) _entries.RemoveAt(i);
				_drawTexts.Clear();
				for (int i = 0; i < _entries.Count; i++)
					_drawTexts.Add(_entries[i].Text);
			}
			if (_drawTexts.Count == 0 || Event.current.type != EventType.Repaint) return;

			if (_style == null)
			{
				_style = new GUIStyle(GUI.skin.box)
				{
					fontSize = 14,
					alignment = TextAnchor.MiddleLeft,
					wordWrap = true,
					padding = new RectOffset(12, 12, 9, 9),
					fixedWidth = 0f,
					fixedHeight = 0f,
					normal = { textColor = new Color(0.96f, 0.90f, 0.78f) }
				};
			}

			// Measure against the actual wrapping width. Each notice gets its own padded
			// rectangle, so a multiline hint or additional notice cannot squeeze another.
			float width = NoticeWidth(Screen.width);
			if (width <= 0f) return;
			float x = Screen.width - width - 12f;
			float y = 12f;
			for (int i = 0; i < _drawTexts.Count; i++)
			{
				_drawContent.text = _drawTexts[i];
				float height = NoticeHeight(_style.CalcHeight(_drawContent, width));
				GUI.Label(new Rect(x, y, width, height), _drawContent, _style);
				y = NextNoticeY(y, height);
			}
		}

		private static float NoticeWidth(float screenWidth) => Mathf.Max(0f, Mathf.Min(500f, screenWidth - 24f));
		private static float NoticeHeight(float measuredHeight) => Mathf.Max(42f, Mathf.Ceil(measuredHeight) + 2f);
		private static float NextNoticeY(float y, float height) => y + height + 6f;

		public void Remove(string text)
		{
			if (string.IsNullOrWhiteSpace(text)) return;
			string trimmed = text.Trim();
			for (int i = _entries.Count - 1; i >= 0; i--)
				if (_entries[i].Text == trimmed) _entries.RemoveAt(i);
		}

		public void Clear() { _entries.Clear(); }
	}
}
