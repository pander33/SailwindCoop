namespace SailwindCoop.Sync
{
    internal sealed class DedicatedLocalModNotice
    {
        internal string Details { get; private set; } = "";
        private int _pendingCount;
        internal bool HasPendingToast => _pendingCount != 0;

        internal void Record(System.Collections.Generic.IEnumerable<string> names)
        {
            Clear();
            if (names == null) return;
            var entries = new System.Collections.Generic.List<string>();
            foreach (string name in names)
            {
                if (string.IsNullOrWhiteSpace(name)) continue;
                var clean = new System.Text.StringBuilder();
                foreach (char c in name)
                    clean.Append(char.IsControl(c) ? ' ' : c == '<' ? '[' : c == '>' ? ']' : c);
                string label = clean.ToString().Trim();
                if (label.Length > 0) entries.Add(label);
            }
            if (entries.Count == 0) return;
            _pendingCount = entries.Count;
            Details = "Only on your client (not listed by this server):\n- " + string.Join("\n- ", entries.ToArray());
        }

        internal string TakeToast(bool ready, string menu)
        {
            if (!ready || _pendingCount == 0) return "";
            int n = _pendingCount;
            _pendingCount = 0;
            return n + (n == 1 ? " mod is" : " mods are") + " only on your client. " + menu + " for the list.";
        }

        internal void Clear()
        {
            Details = "";
            _pendingCount = 0;
        }
    }
}
