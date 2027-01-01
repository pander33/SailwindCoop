using System;

namespace SailwindCoop.Net
{
    // p158's old query path generated this negative text when no receipt was
    // present. Recognize that specific legacy result on both patched peers:
    // it has no evidence of a native purchase failure and must not trigger a refund.
    internal static class FurstMatePurchaseOutcome
    {
        internal static bool IsWitnessed(bool success, string result) => success ||
            !string.Equals(result, "The dog purchase did not reach the host.", StringComparison.Ordinal);
    }
}
