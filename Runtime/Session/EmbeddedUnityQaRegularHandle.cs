#if EMBEDDED_OWNER_UNITY_QA
using System.IO;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    // Private QA observes the already-held handle; never opens or reads it.
    internal static class EmbeddedUnityQaRegularHandle
    {
        internal static bool Matches(FileStream stream, string expectedPath)
        {
            try { return stream != null && WindowsRegularReadHandle.Matches(stream.SafeFileHandle, expectedPath); }
            catch (System.ObjectDisposedException) { return false; }
        }
    }
}
#endif
