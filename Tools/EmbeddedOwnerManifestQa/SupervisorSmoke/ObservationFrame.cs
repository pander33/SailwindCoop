using System.Buffers.Binary;
using SailwindCoop.Runtime;

internal static class ObservationFrame
{
    internal const int RequestBytes = 64, ReplyBytes = 116;

    internal static byte[] Request(EmbeddedQaObservationContext context, long observation)
    {
        if (context.ManifestSha256 == null || observation <= 0) throw new ArgumentException("Expected a pinned request.");
        var payload = new byte[RequestBytes];
        payload[0] = (byte)'S'; payload[1] = (byte)'W'; payload[2] = 1; payload[3] = (byte)context.Role;
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(4, 8), observation);
        context.Run.TryWriteBytes(payload.AsSpan(12, 16));
        Convert.FromHexString(context.ManifestSha256).CopyTo(payload.AsSpan(28, 32));
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(60, 4), context.Slot);
        return payload;
    }

    internal static bool TryReadRequest(ReadOnlySpan<byte> payload, out EmbeddedQaObservationContext context, out long observation)
    {
        context = default;
        observation = 0;
        if (payload.Length != RequestBytes || payload[0] != (byte)'S' || payload[1] != (byte)'W' || payload[2] != 1)
            return false;
        long correlation = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(4, 8));
        if (correlation <= 0 || !EmbeddedQaObservationContext.TryCreate((EmbeddedQaObservationRole)payload[3],
            new Guid(payload.Slice(12, 16)), Convert.ToHexString(payload.Slice(28, 32)),
            BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(60, 4)), out context)) return false;
        observation = correlation;
        return true;
    }

    internal static byte[] Reply(EmbeddedQaPublicObservation cut, long observation, int pid)
    {
        var payload = new byte[ReplyBytes];
        Request(cut.Context, observation).CopyTo(payload, 0);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(64, 4), pid);
        cut.Player.TryWriteBytes(payload.AsSpan(68, 16));
        Convert.FromHexString(cut.PublicKey).CopyTo(payload.AsSpan(84, 32));
        return payload;
    }

    internal static bool TryReadReply(ReadOnlySpan<byte> payload, EmbeddedQaObservationContext expected, long observation,
        int trackedPid, out EmbeddedQaPublicObservation cut)
    {
        cut = default;
        return payload.Length == ReplyBytes && TryReadRequest(payload[..RequestBytes], out var context, out long actual) &&
            trackedPid > 0 && BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(64, 4)) == trackedPid &&
            observation == actual && context.Matches(expected) &&
            EmbeddedQaPublicObservation.TryCreate(context, new Guid(payload.Slice(68, 16)),
                Convert.ToHexString(payload.Slice(84, 32)), out cut);
    }
}
