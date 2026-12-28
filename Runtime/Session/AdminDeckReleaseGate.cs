using System;

namespace SailwindCoop.Runtime
{
    // One failed native restoration must not prevent release of the remaining
    // exact captured components. False means no new pose epoch may be adopted.
    internal static class AdminDeckReleaseGate
    {
        internal static bool TryAll(params Action[] releases)
        {
            bool restored=true;
            foreach(var release in releases)
                try{release?.Invoke();}catch{restored=false;}
            return restored;
        }
    }
}
