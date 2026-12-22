using System;
using SailwindCoop.Net;
using DescribeWorldOperation = System.Action<
    System.Action<uint>, System.Action<uint, float?, float?>,
    System.Action<int, ushort, UnityEngine.Vector3, UnityEngine.Quaternion, float>,
    System.Action<int, UnityEngine.Vector3, UnityEngine.Quaternion, float>, System.Action<int, int>,
    System.Action<byte, ushort, uint, System.Guid, string, ushort, byte[], uint, byte>, System.Action<int, ushort, byte[]>,
    System.Action<byte, ushort, uint, System.Guid, string, ushort, byte[], uint, byte>, System.Action<int, ushort, byte[]>>;

namespace SailwindCoop.ModApi
{
    public static partial class CoopModApiBridgeEntry
    {
        // Optional additive source SDK surface. The typed runtime owns routing, receipts and all mutation.
        public static bool IsWorldOperationAvailable(string modGuid) =>
            CoopModApi.TryGetModHandle(modGuid, out var h) && h.World.IsAvailable;

        public static bool SubmitWorldOperation(string modGuid, Guid requestId, DescribeWorldOperation operation,
            Action<byte, uint[], string> onResult) => OfferWorldOperation(modGuid, requestId, operation, onResult, false);

        public static bool RetryWorldOperation(string modGuid, Guid requestId, DescribeWorldOperation operation,
            Action<byte, uint[], string> onResult) => OfferWorldOperation(modGuid, requestId, operation, onResult, true);

        private static bool OfferWorldOperation(string modGuid, Guid requestId, DescribeWorldOperation operation,
            Action<byte, uint[], string> onResult, bool repeat)
        {
            if (requestId == Guid.Empty || operation == null || onResult == null ||
                !CoopModApi.TryGetModHandle(modGuid, out var h)) return false;
            Action<ModWorldOperationBuilder> describe = build => operation(
                id => build.Consume(id),
                (id, amount, health) => build.Update(id, amount, health),
                (prefab, boat, pos, rot, amount) => build.CreateOnBoat(prefab, boat, pos, rot, amount),
                (prefab, pos, rot, amount) => build.CreateOnShore(prefab, pos, rot, amount),
                (currency, cost) => build.Charge(currency, cost),
                (scope, boat, item, player, scene, keyId, value, revision, visibility) =>
                {
                    if (!TryScopeKey(scope, boat, item, player, scene, out var key) ||
                        visibility > (byte)ModVisibility.BubbleOnly)
                        throw new ArgumentException("Supply an exact world operation state key and visibility.");
                    build.State(tx => tx.PutCas(key.Scope, keyId, value, revision, key.BoatIndex,
                        key.ItemId, key.PlayerId, key.SceneKey, (ModVisibility)visibility));
                },
                (index, key, value) => build.CreatedItemState(index, key, value),
                (scope, boat, item, player, scene, keyId, value, revision, visibility) =>
                {
                    if (!TryScopeKey(scope, boat, item, player, scene, out var key) ||
                        visibility > (byte)ModVisibility.BubbleOnly)
                        throw new ArgumentException("Supply an exact world operation state key and visibility.");
                    build.PutBoundState(key, keyId, value, revision, (ModVisibility)visibility);
                },
                (index, key, value) => build.CreatedItemBoundState(index, key, value));
            var receipt = ReceiptFor(requestId, onResult);
            return repeat ? h.World.Retry(requestId, describe, receipt) : h.World.Submit(requestId, describe, receipt);
        }

        public static bool QueryWorldOperation(string modGuid, Guid requestId, Action<byte, uint[], string> onResult)
        {
            if (requestId == Guid.Empty || onResult == null || !CoopModApi.TryGetModHandle(modGuid, out var h)) return false;
            // Status only: the typed route may allow an admitted reader to recover a receipt while writes are unavailable.
            return h.World.QueryStatus(requestId, ReceiptFor(requestId, onResult));
        }

        private static Action<ModWorldOperationResult> ReceiptFor(Guid exact, Action<byte, uint[], string> onResult) =>
            result =>
            {
                if (result.RequestId == exact)
                    onResult((byte)result.Status, result.CreatedItemIds, result.ErrorMessage);
            };
    }
}
