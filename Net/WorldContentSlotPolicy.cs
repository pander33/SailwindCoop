namespace SailwindCoop.Net
{
    // Same-slot products are durable item/cargo offers, not consumable boxes.
    internal static class WorldContentSlotPolicy
    {
        // A registered same-slot product may be a native readable instrument.
        // Its physical page is independent of the protected purchase/quantity
        // fields; distinct consumable boxes and units never take this route.
        internal static bool AllowsScrollPresentation(bool freshHolderState, bool exactNativeItem,
            bool negotiated, bool isBox, int prefab, int unit, int capacity)
            => freshHolderState && exactNativeItem && negotiated && isBox && prefab > 0 && prefab == unit && capacity == 1;

        internal static bool IsHeraldGroundScrollProduct(string guid, string key)
            => string.Equals(guid, "com.pander33.sailwind.heraldchat.content", System.StringComparison.Ordinal) &&
               string.Equals(key, "herald-scroll", System.StringComparison.Ordinal);

        // Stable optional mod interop values: 0=legacy, 1=blocked/pending,
        // 2=ready. Only a proven old route is allowed local-only fallback.
        internal static int GroundScrollAvailability(bool protocol, bool routeKnown, bool routeEnabled,
            bool leaderAssigned, bool freeReady)
            => !protocol ? 0 : !routeKnown || !leaderAssigned ? 1 :
               !routeEnabled ? 0 : freeReady ? 2 : 1;

        // A no-change/stale-request rejection may repeat the current serial
        // and revision. It resolves only the matching outstanding intent.
        internal static bool AcknowledgesScrollRequest(uint sent, uint received, bool exactEntry,
            uint revision, uint current, long serial, long last, bool sameBit)
            => sent != 0 && sent == received && exactEntry && revision != 0 && revision >= current &&
               serial > 0 && (serial > last || serial == last && sameBit);

        internal static bool MatchesScrollRoute(uint bubble, uint epoch, int stampedBubble, int stampedEpoch)
            => bubble != 0 && epoch != 0 && unchecked((uint)stampedBubble) == bubble && unchecked((uint)stampedEpoch) == epoch;

        // The general ledger is not advanced by every live ItemState. A
        // direct free-page reply proves only its visual incarnation/revision.
        internal static uint ScrollRequestRevision(uint ledger, uint tracked, uint presentationProof)
            => System.Math.Max(ledger, System.Math.Max(tracked, presentationProof));

        internal static bool AcceptScrollSnapshot(bool negotiated, bool fromServer, uint revision,
            uint currentRevision, long sequence, long previousSequence, uint previousProof)
            => negotiated && fromServer && revision != 0 && revision >= currentRevision && sequence > 0 &&
               (sequence > previousSequence || sequence == previousSequence && revision > previousProof);

        internal static bool TryResolve(byte op, int prefab, int unit, int capacity,
            bool isBox, int amount, out int grant)
        {
            grant = 0;
            if (amount <= 0 || amount > capacity) return false;
            if (op == 1)
            {
                if (!isBox || amount != capacity) return false;
                grant = prefab;
                return true;
            }
            if (op == 2 && isBox && prefab != unit)
            {
                grant = unit;
                return true;
            }
            if (op == 3 && !isBox && prefab == unit && amount == 1)
            {
                grant = unit;
                return true;
            }
            return false;
        }
    }
}
