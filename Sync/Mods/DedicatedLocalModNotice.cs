namespace SailwindCoop.Sync
{
    /// <summary>
    /// The player's answers about unknown mods, kept until the game closes: installed mods cannot change
    /// before that, and an automatic reconnect must not stop at a question that was already answered.
    /// </summary>
    internal sealed class UnknownModConsent
    {
        private readonly System.Collections.Generic.HashSet<string> _agreed =
            new System.Collections.Generic.HashSet<string>(System.StringComparer.OrdinalIgnoreCase);

        internal bool IsNeeded(string server, System.Collections.Generic.IEnumerable<string> guids)
        {
            foreach (string guid in guids)
                if (!_agreed.Contains(server + "\n" + guid)) return true;
            return false;
        }

        internal void Give(string server, System.Collections.Generic.IEnumerable<string> guids)
        {
            foreach (string guid in guids) _agreed.Add(server + "\n" + guid);
        }
    }

    internal sealed class DedicatedLocalModNotice
    {
        internal string Details { get; private set; } = "";
        private int _pendingCount;
        private bool _pendingUnknown;
        internal bool HasPendingToast => _pendingCount != 0;

        /// <param name="names">Mods that the server does not list.</param>
        /// <param name="unknown">Mods that the server reported as unknown. They are the ones worth a warning.</param>
        internal void Record(System.Collections.Generic.IEnumerable<string> names, System.Collections.Generic.IEnumerable<string> unknown = null)
        {
            Clear();
            var entries = CleanLabels(names);
            var warned = CleanLabels(unknown);
            _pendingUnknown = warned.Count > 0;
            _pendingCount = _pendingUnknown ? warned.Count : entries.Count;
            Details = DescribeUnknown(warned);
            if (entries.Count > 0)
                Details += (Details.Length > 0 ? "\n\n" : "") + "Only on your client (not listed by this server):\n- " + string.Join("\n- ", entries.ToArray());
        }

        internal static string DescribeUnknown(System.Collections.Generic.IEnumerable<string> names)
        {
            var entries = CleanLabels(names);
            return entries.Count == 0 ? "" : "Not verified for co-op (this server does not know them):\n- " + string.Join("\n- ", entries.ToArray()) +
                "\nOther players may not see what these mods change, and what they add may be lost when you leave.";
        }

        private static System.Collections.Generic.List<string> CleanLabels(System.Collections.Generic.IEnumerable<string> names)
        {
            var entries = new System.Collections.Generic.List<string>();
            if (names == null) return entries;
            foreach (string name in names)
            {
                if (string.IsNullOrWhiteSpace(name)) continue;
                var clean = new System.Text.StringBuilder();
                foreach (char c in name)
                    clean.Append(char.IsControl(c) ? ' ' : c == '<' ? '[' : c == '>' ? ']' : c);
                string label = clean.ToString().Trim();
                if (label.Length > 0) entries.Add(label);
            }
            return entries;
        }

        internal string TakeToast(bool ready, string menu)
        {
            if (!ready || _pendingCount == 0) return "";
            int n = _pendingCount;
            _pendingCount = 0;
            if (_pendingUnknown)
                return n + (n == 1 ? " of your mods is" : " of your mods are") + " not verified for co-op. " + menu + " for the list.";
            return n + (n == 1 ? " mod is" : " mods are") + " only on your client. " + menu + " for the list.";
        }

        internal void Clear()
        {
            Details = "";
            _pendingCount = 0;
            _pendingUnknown = false;
        }
    }
}
