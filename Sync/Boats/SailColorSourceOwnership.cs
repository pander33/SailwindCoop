using System;
using System.Collections.Generic;

namespace SailwindCoop.Sync
{
    internal enum FurledEmblemMatch
    {
        None = 0,
        DirectOrBaked = 1,
        VerifiedFurledPair = 2
    }

    // A vendor's per-sail source field may point directly at a shared renderer material.
    // Only the exact owning sail may mutate that reference. If the source is also the
    // currently worn base (paint still pending), both references must follow the copy;
    // an already baked canvas must remain installed for the vendor's repaint.
    internal static class SailColorSourceOwnership
    {
        internal static T ResolveWritable<T>(T source, T worn, bool ownsSource, Func<T, T> copy, out T nextWorn)
            where T : class
        {
            T writable = ownsSource ? source : copy(source);
            nextWorn = EqualityComparer<T>.Default.Equals(worn, source) ? writable : worn;
            return writable;
        }

        internal static T ResolveEmblemWritable<T>(
            T source, T worn, bool ownsSource, bool verifiedFurledPair, bool ownsWorn,
            Func<T, T> copy, out T nextWorn)
            where T : class
        {
            if (verifiedFurledPair && ownsWorn && worn != null)
            {
                nextWorn = worn;
                return worn;
            }
            return ResolveWritable(source, worn, ownsSource, copy, out nextWorn);
        }

        internal static FurledEmblemMatch ClassifyFurledEmblemWorn<TMaterial, TTexture>(
            TMaterial source, TMaterial worn, TMaterial mat, TMaterial twin, TMaterial placeholder,
            TTexture wornTex, TTexture matTex, TTexture twinTex,
            bool verifiedFurledPair)
            where TMaterial : class
            where TTexture : class
        {
            var matEq = EqualityComparer<TMaterial>.Default;
            if (source == null || worn == null) return FurledEmblemMatch.None;
            if (placeholder != null && (matEq.Equals(source, placeholder) || matEq.Equals(worn, placeholder)))
                return FurledEmblemMatch.None;
            if (matEq.Equals(source, mat) || matEq.Equals(source, twin))
                return FurledEmblemMatch.None;

            var texEq = EqualityComparer<TTexture>.Default;
            bool exactOrBaked =
                matEq.Equals(worn, source) ||
                matEq.Equals(worn, mat) ||
                matEq.Equals(worn, twin) ||
                (mat != null && matTex != null && texEq.Equals(wornTex, matTex)) ||
                (twin != null && twinTex != null && texEq.Equals(wornTex, twinTex));
            if (exactOrBaked) return FurledEmblemMatch.DirectOrBaked;

            return mat == null && twin == null && verifiedFurledPair
                ? FurledEmblemMatch.VerifiedFurledPair
                : FurledEmblemMatch.None;
        }
    }

    // Records the exact before -> after material pair produced by the current Reef.Furl()
    // for a specific sail and reef, without trusting a "(Instance)" name suffix alone.
    internal sealed class FurledMaterialPair<TReef, TMaterial>
        where TReef : class
        where TMaterial : class
    {
        private TReef _reef;
        private TMaterial _before;
        private TMaterial _after;

        internal bool HasPair => _reef != null && _before != null && _after != null;

        internal void Record(TReef reef, TMaterial before, TMaterial after, bool ownsAfter, TMaterial placeholder)
        {
            Clear();
            if (reef == null || before == null || after == null || !ownsAfter) return;
            var eq = EqualityComparer<TMaterial>.Default;
            if (eq.Equals(before, after)) return;
            if (placeholder != null && (eq.Equals(before, placeholder) || eq.Equals(after, placeholder))) return;
            _reef = reef;
            _before = before;
            _after = after;
        }

        internal bool Matches(
            TReef reef, TMaterial source, TMaterial worn, bool ownsWorn, TMaterial placeholder,
            Func<TMaterial, bool> isAlive = null)
        {
            if (reef == null || source == null || worn == null || !ownsWorn) return false;
            if (_reef == null || _before == null || _after == null) return false;
            if (!ReferenceEquals(_reef, reef)) return false;
            var eq = EqualityComparer<TMaterial>.Default;
            if (placeholder != null && (eq.Equals(source, placeholder) || eq.Equals(worn, placeholder))) return false;
            if (!eq.Equals(_before, source) || !eq.Equals(_after, worn)) return false;
            if (isAlive != null && (!isAlive(source) || !isAlive(worn))) return false;
            return true;
        }

        internal void Clear()
        {
            _reef = null;
            _before = null;
            _after = null;
        }

        internal void ClearForReef(TReef reef)
        {
            if (reef == null || ReferenceEquals(_reef, reef)) Clear();
        }
    }
}
