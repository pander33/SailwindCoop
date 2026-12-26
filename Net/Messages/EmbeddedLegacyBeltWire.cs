namespace SailwindCoop.Net
{
    // Directed Embedded host spawn has exactly one option, id=1 and no vessel.
    // Its otherwise-unused HullName metadata advertises lossless client preparation.
    // Echo id=0x81 ONLY for an imported character prepared against that offer.
    // Old servers never emit the marker, and old clients never echo the proof.
    internal static class EmbeddedLegacyBeltWire
    {
        internal const string OfferMarker = "coop:lossless-belt-v1";
        internal const byte ImportOptionId = 0x81;

        internal static byte SelectionId(SpawnOptionDto option, bool hasLegacy) =>
            hasLegacy && option.Kind == SpawnOptionDto.KindEmbeddedHost && option.OptionId == 1 &&
            option.HullName == OfferMarker ? ImportOptionId : option.OptionId;

        internal static bool Matches(SpawnSelectMsg msg) =>
            msg.Kind == SpawnOptionDto.KindEmbeddedHost &&
            msg.OptionId == (msg.LegacyCharacter != null ? ImportOptionId : (byte)1);
    }
}
