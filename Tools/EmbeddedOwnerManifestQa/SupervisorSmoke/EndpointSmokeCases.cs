#nullable enable
using SailwindCoop.Runtime;

internal static partial class Program
{
    private static void RunEndpointMemoryCases()
    {
        var b = Pin(EmbeddedQaObservationRole.GuestB, 2);
        var player = new Guid("1b757146-cbe1-44db-b2bd-c526808cf6ca");
        if (!EmbeddedQaPublicObservation.TryCreate(b, player, new string('2', 64), out var cut))
            throw new InvalidOperationException("Bad synthetic public fixture.");
        const long marker = 0x0102030405060708;
        var request = EmbeddedQaObservationFrame.Request(b, marker);
        const string ExpectedV1 =
            "535701020807060504030201082B4B94EB73CD4EA6E79E61FAB4CAD2";
        Check(Convert.ToHexString(request) == ExpectedV1 + new string('A', 64) + "02000000" &&
            EmbeddedQaObservationFrame.TryReadRequest(request, out var fromWire, out long generation) &&
            b.Matches(fromWire) && marker == generation, "Golden v1 request layout matches the existing supervisor");

        long now = 100L;
        bool sourceCurrent = true;
        int reads = 0;
        Action? onSource = null;
        EmbeddedQaSupervisorObservationSource FreshSource() => EmbeddedQaSupervisorObservationSource.CreateSynthetic(cut, () =>
        { reads++; onSource?.Invoke(); return sourceCurrent; });
        EmbeddedQaInheritedObservationEndpoint Attach(SyntheticInheritedObservationChannel channel,
            EmbeddedQaSupervisorObservationSource source)
        {
            if (!EmbeddedQaInheritedObservationEndpoint.TryAttachSynthetic(channel, source, out var endpoint, () => now, 10L))
                throw new InvalidOperationException("Expected attach to the exact synthetic inherited scope.");
            return endpoint;
        }
        SyntheticInheritedObservationChannel Open() => new(b);
        MemoryStream Bytes(byte[] data) => new(data, writable: false);
        void Send(SyntheticInheritedObservationChannel channel, byte[]? frame = null) =>
            channel.Request = Bytes(frame ?? request);
        void Finish(SyntheticInheritedObservationChannel channel, byte signal = EmbeddedQaObservationFrame.ObservationComplete,
            bool exactEof = true)
        { channel.Completion = Bytes(new[] { signal }); channel.CleanEof = exactEof; }

        {
            using var source = FreshSource();
            var channel = Open();
            channel.Held = null;
            Check(!EmbeddedQaInheritedObservationEndpoint.TryAttachSynthetic(channel, source, out var refused) && refused == null &&
                !EmbeddedQaInheritedObservationEndpoint.TryAttachSynthetic(null, source, out _),
                "Unavailable inherited scope has no effect");
        }
        {
            using var source = FreshSource();
            var channel = Open();
            var endpoint = Attach(channel, source);
            Send(channel);
            var fromOtherThread = Task.Run(endpoint.PumpOnceOnControlThread).GetAwaiter().GetResult();
            if (fromOtherThread != EmbeddedQaEndpointStep.NoAction || channel.Requests != 0 || reads != 0)
                throw new InvalidOperationException("Another thread touched the endpoint.");
            Check(endpoint.PumpOnceOnControlThread() == EmbeddedQaEndpointStep.ReplyStaged &&
                EmbeddedQaObservationFrame.TryReadReply(channel.Reply, b, marker, Environment.ProcessId, out var reply) &&
                cut.Matches(reply), "Bound control thread produces one exact public frame from the source");
            Finish(channel);
            Check(endpoint.PumpOnceOnControlThread() == EmbeddedQaEndpointStep.Observed &&
                endpoint.PumpOnceOnControlThread() == EmbeddedQaEndpointStep.NoAction && channel.Replies == 1,
                "Exact completion and EOF report one diagnostic, never replay");
            using var successor = FreshSource();
            Check(!EmbeddedQaInheritedObservationEndpoint.TryAttachSynthetic(channel, successor, out var duplicate) && duplicate == null,
                "A spent inherited mailbox cannot be attached to a second endpoint");
        }
        {
            int before = reads;
            using var source = FreshSource();
            var channel = Open();
            var endpoint = Attach(channel, source);
            bool waited = endpoint.PumpOnceOnControlThread() == EmbeddedQaEndpointStep.Waiting && before == reads;
            now += 10;
            Check(waited && endpoint.PumpOnceOnControlThread() == EmbeddedQaEndpointStep.Refused && channel.Replies == 0,
                "Idle endpoint never reads source and expires before a late request");
        }
        {
            int before = reads;
            var badFrames = new[] { request[..^1], request.Append((byte)0).ToArray(),
                EmbeddedQaObservationFrame.Request(Pin(EmbeddedQaObservationRole.OwnerA, b.Slot), marker),
                EmbeddedQaObservationFrame.Request(Pin(b.Role, b.Slot + 1), marker),
                EmbeddedQaObservationFrame.Request(Pin(b.Role, b.Slot, digest: new string('b', 64)), marker),
                EmbeddedQaObservationFrame.Request(Pin(b.Role, b.Slot, Guid.NewGuid()), marker) };
            foreach (var bad in badFrames)
            {
                using var source = FreshSource();
                var channel = Open();
                Send(channel, bad);
                if (Attach(channel, source).PumpOnceOnControlThread() != EmbeddedQaEndpointStep.Refused || channel.Replies != 0)
                    throw new InvalidOperationException("Bad request consumed a source.");
            }
            Check(before == reads, "Short/long frame or wrong role/run/manifest/slot never reads the source");
        }
        {
            int before = reads;
            using var source = FreshSource();
            var channel = Open();
            Send(channel);
            var endpoint = Attach(channel, source);
            channel.OnTakeRequest = () => channel.Held = new object();
            Check(endpoint.PumpOnceOnControlThread() == EmbeddedQaEndpointStep.Refused && channel.Replies == 0 &&
                before == reads, "Changed inherited ownership while taking the request cannot use the source");
        }
        {
            using var source = FreshSource();
            var channel = Open();
            Send(channel);
            var endpoint = Attach(channel, source);
            var held = channel.Held;
            onSource = () => channel.Held = new object();
            bool sawLoss = endpoint.PumpOnceOnControlThread() == EmbeddedQaEndpointStep.Refused && channel.Replies == 0;
            onSource = null;
            channel.Held = held;
            Check(sawLoss && endpoint.PumpOnceOnControlThread() == EmbeddedQaEndpointStep.NoAction,
                "Scope replaced during source read cannot stage or revive a reply");
        }
        {
            using var source = FreshSource();
            var channel = Open();
            Send(channel);
            var endpoint = Attach(channel, source);
            var hold = channel.Held;
            EmbeddedQaEndpointStep nested = EmbeddedQaEndpointStep.Refused;
            channel.OnStageReply = () =>
            {
                nested = endpoint.PumpOnceOnControlThread();
                channel.Held = null;
            };
            bool refused = endpoint.PumpOnceOnControlThread() == EmbeddedQaEndpointStep.Refused;
            channel.Held = hold;
            Finish(channel);
            Check(refused && nested == EmbeddedQaEndpointStep.NoAction && channel.Replies == 1 &&
                endpoint.PumpOnceOnControlThread() == EmbeddedQaEndpointStep.NoAction,
                "Reentrant or retired channel cannot positively complete a staged frame");
        }
        {
            using var source = FreshSource();
            var channel = Open();
            Send(channel);
            var endpoint = Attach(channel, source);
            bool replied = endpoint.PumpOnceOnControlThread() == EmbeddedQaEndpointStep.ReplyStaged;
            Finish(channel);
            sourceCurrent = false;
            Check(replied && endpoint.PumpOnceOnControlThread() == EmbeddedQaEndpointStep.Refused,
                "Source lost after reply refuses final observation");
            sourceCurrent = true;
        }
        {
            using var source = FreshSource();
            var channel = Open();
            Send(channel);
            var endpoint = Attach(channel, source);
            bool replied = endpoint.PumpOnceOnControlThread() == EmbeddedQaEndpointStep.ReplyStaged;
            Finish(channel, exactEof: false);
            Check(replied && endpoint.PumpOnceOnControlThread() == EmbeddedQaEndpointStep.Refused,
                "Completion with unexpected trailing input fails closed");
        }
        {
            using var source = FreshSource();
            var channel = Open();
            Send(channel);
            var endpoint = Attach(channel, source);
            bool replied = endpoint.PumpOnceOnControlThread() == EmbeddedQaEndpointStep.ReplyStaged;
            Finish(channel);
            now += 10;
            Check(replied && endpoint.PumpOnceOnControlThread() == EmbeddedQaEndpointStep.Refused,
                "Response cannot outlive the one-shot deadline");
        }
        {
            using var source = FreshSource();
            var channel = Open();
            var endpoint = Attach(channel, source);
            now--;
            bool refused = endpoint.PumpOnceOnControlThread() == EmbeddedQaEndpointStep.Refused;
            now++;
            Send(channel);
            Check(refused && endpoint.PumpOnceOnControlThread() == EmbeddedQaEndpointStep.NoAction && channel.Replies == 0,
                "Reversed clock retires the endpoint instead of extending its lifetime");
        }
        Console.WriteLine("Private inherited QA endpoint: 14 passed, 0 failed (in-memory fixture only).");

        static void Check(bool success, string label)
        {
            if (!success) throw new InvalidOperationException(label);
            Console.WriteLine("PASS " + label);
        }
    }
}
