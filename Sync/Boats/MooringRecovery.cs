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
        // A suspended refit or an unloaded hull has not consumed the *whole*
        // snapshot yet. Even an empty snapshot must retire old local springs.
        internal bool NeedsProjection { get; private set; }
        // A newer interaction wins even when the deferred snapshot omitted this slot.
        internal HashSet<ushort> ChangedSinceSnapshot { get; private set; }
        internal void Supersede(ushort index)
        {
            _links.Remove(index);
            if (NeedsProjection) (ChangedSinceSnapshot ??= new HashSet<ushort>()).Add(index);
        }

        internal void Defer(MooringLinkDto[] links)
        {
            Replace(links);
            NeedsProjection = true;
        }

        internal MooringLinkDto[] PendingLinks() => new List<MooringLinkDto>(_links.Values).ToArray();
        internal IEnumerable<ushort> Keys => _links.Keys;
        internal bool ContainsKey(ushort index) => _links.ContainsKey(index);
        internal bool TryGetValue(ushort index, out MooringLinkDto link) => _links.TryGetValue(index, out link);
        internal void Remove(ushort index) => _links.Remove(index);

        internal void Replace(MooringLinkDto[] links)
        {
            NeedsProjection = false;
            ChangedSinceSnapshot = null;
            _links.Clear();
            _retries = 0;
            if (links == null) return;
            foreach (var link in links)
                if (link != null && link.IsActive) _links[link.MooringIndex] = link;
        }

        internal void MergeInto(List<MooringLinkDto> snapshot)
        {
            if (NeedsProjection)
                for (int i = snapshot.Count - 1; i >= 0; i--)
                    if (ChangedSinceSnapshot?.Contains(snapshot[i].MooringIndex) != true) snapshot.RemoveAt(i);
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
