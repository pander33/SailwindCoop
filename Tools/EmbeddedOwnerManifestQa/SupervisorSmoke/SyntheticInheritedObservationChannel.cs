using SailwindCoop.Runtime;

internal sealed class SyntheticInheritedObservationChannel(EmbeddedQaObservationContext context)
    : EmbeddedQaInheritedObservationChannel(context, Thread.CurrentThread)
{
    internal object Held = new();
    internal MemoryStream Request;
    internal MemoryStream Completion;
    internal bool CleanEof = true;
    internal Action OnTakeRequest;
    internal Action OnStageReply;
    internal int Requests;
    internal int Replies;
    internal byte[] Reply;

    internal override object ReadHeldInheritance() => Held;

    internal override EmbeddedQaChannelRead TakeRequest(byte[] destination, out int bytes)
    {
        bytes = 0;
        Requests++;
        OnTakeRequest?.Invoke();
        var request = Request;
        Request = null;
        if (request == null) return EmbeddedQaChannelRead.Pending;
        // The only implementation in this executable borrows a bounded
        // in-memory control buffer, never a caller-selected pipe or file.
        if (request.Length - request.Position != destination.Length) return EmbeddedQaChannelRead.Invalid;
        bytes = request.Read(destination, 0, destination.Length);
        return EmbeddedQaChannelRead.Frame;
    }

    internal override bool TryStageReply(byte[] exactFrame)
    {
        if (exactFrame?.Length != EmbeddedQaObservationFrame.ReplyBytes || Replies != 0) return false;
        using var buffer = new MemoryStream(EmbeddedQaObservationFrame.ReplyBytes);
        buffer.Write(exactFrame, 0, exactFrame.Length);
        Reply = buffer.ToArray();
        Replies++;
        OnStageReply?.Invoke();
        return true;
    }

    internal override EmbeddedQaChannelRead TakeCompletion(out byte signal, out bool exactEof)
    {
        signal = 0;
        exactEof = false;
        var completion = Completion;
        Completion = null;
        if (completion == null) return EmbeddedQaChannelRead.Pending;
        if (completion.Length - completion.Position != 1L) return EmbeddedQaChannelRead.Invalid;
        signal = (byte)completion.ReadByte();
        exactEof = CleanEof;
        return EmbeddedQaChannelRead.Frame;
    }
}
