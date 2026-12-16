using System;
using System.Collections.Generic;

namespace SailwindCoop.Runtime
{
    internal sealed class DedicatedAdminReplyHistory
    {
        private const int Capacity = 5;
        private readonly Queue<string> _replies = new Queue<string>(Capacity);
        private string[] _snapshot;
        private const float ReplyWaitSeconds = 12f, PauseFeedbackSeconds = 6f;
        private float _sentAt, _pauseReplyUntil;
        private string _pauseReply = "";
        private bool _pendingPause;
        internal bool CommandPending { get; private set; }

        internal bool TryBeginCommand(float now, bool pause)
        {
            if (CommandPending) return false;
            CommandPending = true;
            _sentAt = now;
            _pendingPause = pause;
            _pauseReply = "";
            return true;
        }

        internal string CommandStatus(float now, bool pauseMenu)
        {
            if (CommandPending)
                return now - _sentAt >= ReplyWaitSeconds ? "No admin reply yet. Reconnect before retrying."
                    : "Waiting for the admin reply...";
            return pauseMenu && now < _pauseReplyUntil ? _pauseReply : "";
        }

        internal void Record(string reply)
        {
            if (_replies.Count == Capacity) _replies.Dequeue();
            _replies.Enqueue(string.IsNullOrEmpty(reply) ? "(empty reply)" : reply);
            _snapshot = null;
        }

        // The server sends exactly one CommandResult on the ordered admin route. Keep one
        // outstanding request even after the display timeout: a late reply cannot be attributed
        // to a newer command. Other server notices never reach this method.
        internal void CompleteCommand(string reply, float now)
        {
            if (!CommandPending) return;
            CommandPending = false;
            if (!_pendingPause) return;
            _pauseReplyUntil = now + PauseFeedbackSeconds;
            string line = (reply ?? "").Trim();
            int newline = line.IndexOf('\n');
            if (newline >= 0) line = line.Substring(0, newline).TrimEnd();
            _pauseReply = line.Length == 0 ? "Server replied." :
                line.Length > 90 ? line.Substring(0, 87) + "..." : line;
        }

        // Snapshot once for IMGUI layout/repaint; the reply callback cannot mutate this array.
        internal string[] Snapshot()
        {
            if (_snapshot == null)
            {
                _snapshot = _replies.Count == 0 ? Array.Empty<string>() : _replies.ToArray();
                Array.Reverse(_snapshot);
            }
            return _snapshot;
        }

        internal void Clear()
        {
            _replies.Clear();
            _snapshot = null;
            CommandPending = _pendingPause = false;
            _pauseReplyUntil = 0f;
            _pauseReply = "";
        }
    }
}
