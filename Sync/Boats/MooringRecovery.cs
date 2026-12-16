using System.Collections.Generic;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    // One ledger per vessel, owned by the session rather than the replaceable Unity hull.
    // A missing component is not an authoritative unmoor. Keep the saved link until
    // Unity confirms it, a player changes the rope, or a new snapshot replaces it.
    internal sealed class MooringRecovery
    {
        private readonly Dictionary<ushort, MooringLinkDto> _links = new Dictionary<ushort, MooringLinkDto>();
        private int _retries;
        internal float NextRetryDelay() => ++_retries >= 20 ? 5f : 1f;
        internal int Count => _links.Count;
        internal IEnumerable<ushort> Keys => _links.Keys;
        internal bool ContainsKey(ushort index) => _links.ContainsKey(index);
        internal bool TryGetValue(ushort index, out MooringLinkDto link) => _links.TryGetValue(index, out link);
        internal void Remove(ushort index) => _links.Remove(index);

        internal void Replace(MooringLinkDto[] links)
        {
            _links.Clear();
            _retries = 0;
            if (links == null) return;
            foreach (var link in links)
                if (link != null && link.IsActive) _links[link.MooringIndex] = link;
        }

        internal void MergeInto(List<MooringLinkDto> snapshot)
        {
            foreach (var link in _links.Values)
            {
                // A stale local spring can still point at the previous dock.
                int i = 0;
                while (i < snapshot.Count && snapshot[i].MooringIndex != link.MooringIndex) i++;
                if (i < snapshot.Count) snapshot[i] = link;
                else snapshot.Add(link);
            }
        }
    }
}
