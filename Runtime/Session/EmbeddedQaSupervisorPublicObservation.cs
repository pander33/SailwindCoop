#if EMBEDDED_OWNER_UNITY_QA
using System;
using System.IO;

namespace SailwindCoop.Runtime
{
    internal enum EmbeddedQaObservationRole : byte { OwnerA = 1, GuestB = 2 }

    // Public stage correlation only. No path, capability, secret or grant.
    internal readonly struct EmbeddedQaObservationContext
    {
        internal readonly EmbeddedQaObservationRole Role;
        internal readonly Guid Run;
        internal readonly string ManifestSha256;
        internal readonly int Slot;

        private EmbeddedQaObservationContext(EmbeddedQaObservationRole role, Guid run, string digest, int slot)
        { Role = role; Run = run; ManifestSha256 = digest; Slot = slot; }

        internal static bool TryCreate(EmbeddedQaObservationRole role, Guid run, string digest, int slot,
            out EmbeddedQaObservationContext context)
        {
            context = default;
            if ((role != EmbeddedQaObservationRole.OwnerA && role != EmbeddedQaObservationRole.GuestB) ||
                run == Guid.Empty || slot < 0 || slot >= 64 || !IsNonzeroHex32(digest)) return false;
            context = new EmbeddedQaObservationContext(role, run, digest.ToLowerInvariant(), slot);
            return true;
        }

        internal bool Matches(EmbeddedQaObservationContext other) => ManifestSha256 != null &&
            Role == other.Role && Run == other.Run && Slot == other.Slot && ManifestSha256 == other.ManifestSha256;

        internal bool HasSameStage(EmbeddedQaObservationContext other) => ManifestSha256 != null &&
            Run == other.Run && ManifestSha256 == other.ManifestSha256;

        internal static bool IsNonzeroHex32(string text)
        {
            if (text?.Length != 64) return false;
            bool nonzero = false;
            foreach (char c in text)
            {
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'))) return false;
                nonzero |= c != '0';
            }
            return nonzero;
        }
    }

    internal readonly struct EmbeddedQaPublicObservation
    {
        internal readonly EmbeddedQaObservationContext Context;
        internal readonly Guid Player;
        internal readonly string PublicKey;

        private EmbeddedQaPublicObservation(EmbeddedQaObservationContext context, Guid player, string publicKey)
        { Context = context; Player = player; PublicKey = publicKey; }

        internal static bool TryCreate(EmbeddedQaObservationContext context, Guid player, string publicKey,
            out EmbeddedQaPublicObservation observation)
        {
            observation = default;
            if (context.ManifestSha256 == null || player == Guid.Empty ||
                !EmbeddedQaObservationContext.IsNonzeroHex32(publicKey)) return false;
            observation = new EmbeddedQaPublicObservation(context, player, publicKey.ToLowerInvariant());
            return true;
        }

        internal bool Matches(EmbeddedQaPublicObservation other) => Context.Matches(other.Context) &&
            Player == other.Player && PublicKey == other.PublicKey;
    }

    // This is a read of one retained producer, not an IPC authority. A decoded
    // value is deliberately unable to construct a source in the game build.
    internal sealed partial class EmbeddedQaSupervisorObservationSource : IDisposable
    {
        private readonly EmbeddedQaPublicObservation _public;
        private Func<bool> _isCurrent;
        private bool _reading;

        private EmbeddedQaSupervisorObservationSource(EmbeddedQaPublicObservation snapshot, Func<bool> isCurrent)
        { _public = snapshot; _isCurrent = isCurrent; }

        internal bool TryRead(EmbeddedQaObservationContext expected, out EmbeddedQaPublicObservation snapshot)
        {
            snapshot = default;
            var current = _isCurrent;
            if (_reading || current == null || !_public.Context.Matches(expected)) return false;
            _reading = true;
            try
            {
                if (!current() || !ReferenceEquals(current, _isCurrent)) { Dispose(); return false; }
                snapshot = _public;
                return true;
            }
            catch (Exception error) when (error is InvalidOperationException || error is IOException ||
                error is UnauthorizedAccessException) { Dispose(); return false; }
            finally { _reading = false; }
        }

        public void Dispose() => _isCurrent = null;

    }
}
#endif
