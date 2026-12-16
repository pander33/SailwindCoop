using System;
using System.Collections.Generic;

namespace SailwindCoop.Sync
{
    // One disk commit may attempt scene projection once. A failed operation
    // must not be retried against partially changed Unity objects or balances.
    internal sealed class ClassicRentalProjectionFence
    {
        private readonly IDictionary<string, string> _dataAtWrite;
        private bool _attempted, _loading;

        internal ClassicRentalProjectionFence(IDictionary<string, string> dataAtWrite) => _dataAtWrite = dataAtWrite;

        internal void BeginLoad() => _loading = true;

        internal bool CanReopen(IDictionary<string, string> loaded, bool ready, Func<bool> matchesSavedState) =>
            _loading && ready && loaded != null && !ReferenceEquals(loaded, _dataAtWrite) && matchesSavedState();

        internal bool TryProject(Func<bool> applyAndVerify)
        {
            if (_attempted) return false;
            _attempted = true;
            return applyAndVerify();
        }
    }
}
