#if EMBEDDED_OWNER_UNITY_QA
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace SailwindCoop.Runtime
{
    internal enum EmbeddedQaChannelRead : byte { Pending, Frame, Invalid }

    // Only the separately reviewed bootstrap that owns already-inherited
    // endpoints may implement this control-thread side of their mailbox. All
    // operations are non-blocking handoff of bounded buffers. The plugin has
    // no implementation, discovery, reader of raw handles or console bridge.
    internal abstract class EmbeddedQaInheritedObservationChannel
    {
        internal readonly EmbeddedQaObservationContext Context;
        internal readonly Thread ControlThread;
        private int _endpointClaimed;

        private protected EmbeddedQaInheritedObservationChannel(EmbeddedQaObservationContext context, Thread controlThread)
        { Context = context; ControlThread = controlThread; }

        // Stable owner-generated reference while the exact inherited endpoints
        // and their outer parent/role lease remain held; null if unverified.
        internal abstract object ReadHeldInheritance();
        internal abstract EmbeddedQaChannelRead TakeRequest(byte[] destination, out int bytes);
        internal abstract bool TryStageReply(byte[] exactFrame);
        internal abstract EmbeddedQaChannelRead TakeCompletion(out byte signal, out bool exactEof);

        // A second attach cannot steal queued requests or completion evidence
        // from the original endpoint, even if a caller holds the same mailbox.
        internal bool TryClaimEndpoint() => ReferenceEquals(ControlThread, Thread.CurrentThread) &&
            Interlocked.CompareExchange(ref _endpointClaimed, 1, 0) == 0;
    }

    internal enum EmbeddedQaEndpointStep : byte { NoAction, Waiting, ReplyStaged, Observed, Refused }

    // One explicit, private diagnostic read on the supplied control thread.
    // The endpoint neither starts nor owns the process/transport and cannot
    // convert a reply or completion into any player or world state.
    internal sealed partial class EmbeddedQaInheritedObservationEndpoint
    {
        private readonly EmbeddedQaInheritedObservationChannel _channel;
        private readonly object _held;
        private readonly EmbeddedQaSupervisorObservationSource _source;
        private readonly Func<long> _clock;
        private readonly long _ends;
        private readonly int _selfPid;
        private readonly byte[] _request = new byte[EmbeddedQaObservationFrame.RequestBytes];
        private long _lastNow;
        private bool _reading, _waitingCompletion, _terminal;
        private EmbeddedQaPublicObservation _sent;

        private EmbeddedQaInheritedObservationEndpoint(EmbeddedQaInheritedObservationChannel channel, object held,
            EmbeddedQaSupervisorObservationSource source, Func<long> clock, long start, long ends, int selfPid)
        {
            _channel = channel; _held = held; _source = source; _clock = clock; _lastNow = start;
            _ends = ends; _selfPid = selfPid;
        }

        private static bool OnControlThread(EmbeddedQaInheritedObservationChannel channel) =>
            channel != null && ReferenceEquals(channel.ControlThread, Thread.CurrentThread);

        private static object ReadHeld(EmbeddedQaInheritedObservationChannel channel)
        {
            if (!OnControlThread(channel) || channel.Context.ManifestSha256 == null) return null;
            try { return channel.ReadHeldInheritance(); }
            catch (Exception error) when (Unavailable(error)) { return null; }
        }

        private static bool TryCreate(EmbeddedQaInheritedObservationChannel channel, object held,
            EmbeddedQaSupervisorObservationSource source, Func<long> clock, long window,
            out EmbeddedQaInheritedObservationEndpoint endpoint)
        {
            endpoint = null;
            if (held == null || source == null || clock == null || window <= 0L ||
                !ReferenceEquals(held, ReadHeld(channel))) return false;
            try
            {
                long start = clock();
                if (start < 0L || start > long.MaxValue - window) return false;
                int selfPid;
                using (var self = Process.GetCurrentProcess()) selfPid = self.Id;
                if (selfPid <= 0 || !ReferenceEquals(held, ReadHeld(channel)) || !channel.TryClaimEndpoint()) return false;
                endpoint = new EmbeddedQaInheritedObservationEndpoint(channel, held, source, clock, start, start + window, selfPid);
                return true;
            }
            catch (Exception error) when (Unavailable(error)) { return false; }
        }

        private bool IsCurrent()
        {
            if (_terminal || !ReferenceEquals(_held, ReadHeld(_channel))) return false;
            long now = _clock();
            if (now < _lastNow || now >= _ends || _terminal) return false;
            if (!ReferenceEquals(_held, ReadHeld(_channel)) || _terminal) return false;
            _lastNow = now;
            return true;
        }

        internal EmbeddedQaEndpointStep PumpOnceOnControlThread()
        {
            if (!OnControlThread(_channel) || _reading || _terminal) return EmbeddedQaEndpointStep.NoAction;
            _reading = true;
            try
            {
                if (!IsCurrent()) return Finish(EmbeddedQaEndpointStep.Refused);
                return _waitingCompletion ? Complete() : Reply();
            }
            catch (Exception error) when (Unavailable(error)) { return Finish(EmbeddedQaEndpointStep.Refused); }
            finally { _reading = false; }
        }

        internal void RetireOnControlThread()
        {
            if (OnControlThread(_channel) && !_terminal) Finish(EmbeddedQaEndpointStep.Refused);
        }

        private EmbeddedQaEndpointStep Reply()
        {
            var status = _channel.TakeRequest(_request, out int length);
            if (!IsCurrent()) return Finish(EmbeddedQaEndpointStep.Refused);
            if (status == EmbeddedQaChannelRead.Pending && length == 0) return EmbeddedQaEndpointStep.Waiting;
            if (status != EmbeddedQaChannelRead.Frame || length != _request.Length ||
                !EmbeddedQaObservationFrame.TryReadRequest(_request, out var context, out long generation) ||
                !_channel.Context.Matches(context) || !_source.TryRead(context, out var snapshot) || !IsCurrent())
                return Finish(EmbeddedQaEndpointStep.Refused);

            // Staging is bounded and not itself success. If the read lease
            // changes inside staging, there can be no positive completion.
            var response = EmbeddedQaObservationFrame.Reply(snapshot, generation, _selfPid);
            if (!_channel.TryStageReply(response) || !IsCurrent()) return Finish(EmbeddedQaEndpointStep.Refused);
            _sent = snapshot;
            _waitingCompletion = true;
            return EmbeddedQaEndpointStep.ReplyStaged;
        }

        private EmbeddedQaEndpointStep Complete()
        {
            var status = _channel.TakeCompletion(out byte signal, out bool exactEof);
            if (!IsCurrent()) return Finish(EmbeddedQaEndpointStep.Refused);
            if (status == EmbeddedQaChannelRead.Pending && signal == 0 && !exactEof) return EmbeddedQaEndpointStep.Waiting;
            bool observed = status == EmbeddedQaChannelRead.Frame && signal == EmbeddedQaObservationFrame.ObservationComplete &&
                exactEof && _source.TryRead(_channel.Context, out var again) && _sent.Matches(again) && IsCurrent();
            return Finish(observed ? EmbeddedQaEndpointStep.Observed : EmbeddedQaEndpointStep.Refused);
        }

        private EmbeddedQaEndpointStep Finish(EmbeddedQaEndpointStep result)
        {
            if (!_terminal)
            {
                _terminal = true;
                _sent = default;
                _source.Dispose(); // Only this private view, not its producer or the inherited channel.
            }
            return result;
        }

        private static bool Unavailable(Exception error) => error is IOException || error is InvalidOperationException ||
            error is UnauthorizedAccessException || error is System.ComponentModel.Win32Exception;
    }
}
#endif
