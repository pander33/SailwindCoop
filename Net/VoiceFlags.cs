using System.Globalization;
using System.Text;

namespace SailwindCoop.Net
{
    [System.Flags]
    public enum VoiceFlags : byte
    {
        None = 0,
        Shout = 1 << 0,
        SpeakerUnderwater = 1 << 1,
        EndOfBurst = 1 << 2,
    }

    [System.Flags]
    public enum RadioAudioFlags : byte
    {
        None = 0,
        Discontinuity = 1 << 0,
        EndOfStream = 1 << 1,
    }

    internal static class VoiceKeyUtil
    {
        /// <summary>
        /// Derives a stable, compact peer key from <see cref="playerGuid"/> (without putting raw
        /// Steam IDs or local GUIDs on the wire) so per-crewmate voice mutes persist across sessions.
        /// </summary>
        public static string Derive(string playerGuid, uint fallbackNetId)
        {
            string normalized = playerGuid != null ? playerGuid.Trim() : "";
            if (normalized.Length == 0)
                return "netid-" + fallbackNetId.ToString(CultureInfo.InvariantCulture);

            const ulong offsetBasis = 14695981039346656037UL;
            const ulong prime = 1099511628211UL;
            ulong hash = offsetBasis;
            byte[] bytes = Encoding.UTF8.GetBytes("sailwind-voice-v1:" + normalized);
            for (int i = 0; i < bytes.Length; i++)
            {
                hash ^= bytes[i];
                hash *= prime;
            }
            return hash.ToString("x16", CultureInfo.InvariantCulture);
        }
    }
}
