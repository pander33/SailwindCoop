using System;

namespace SailwindCoop.WorldServer
{
    /// <summary>Local observations for leader election only, never persisted or serialized.</summary>
    internal sealed class LeaderLinkMeasurements
    {
        private const int WindowSize = 32;
        private const long HeartbeatSilenceMs = 5000;
        private const long CheckpointSilenceMs = 6000;
        private const long RecoveryHoldMs = 10000;
        internal const long SampleLifetimeMs = 45000;

        private struct Sample
        {
            public long AtMs;
            public int Rtt;
            public long Sent;
            public long Retries;
        }

        private readonly Sample[] _samples = new Sample[WindowSize];
        private readonly int[] _sortedRtts = new int[WindowSize];
        private int _next;
        private int _count;
        private long _previousSent = -1;
        private long _previousRetries = -1;
        private long _lastHeartbeat;
        private bool _heartbeatEstablished;
        private long _lastCheckpoint;
        private bool _checkpointEstablished;
        private uint _checkpointBubble;
        private uint _checkpointEpoch;
        private long _checkpointHoldUntil;

        public void RecordTransportSample(long nowMs, int rttMs, long sent, long retries)
        {
            if (rttMs < 0) return;
            var sample = new Sample { AtMs = nowMs, Rtt = Math.Min(5000, rttMs) };
            if (sent >= 0 && retries >= 0 && _previousSent >= 0 &&
                sent >= _previousSent && retries >= _previousRetries)
            {
                sample.Sent = sent - _previousSent;
                sample.Retries = Math.Min(sample.Sent, retries - _previousRetries);
            }
            // A reset or the first reading is a baseline, not a huge burst of traffic.
            _previousSent = sent;
            _previousRetries = retries;
            _samples[_next] = sample;
            _next = (_next + 1) % WindowSize;
            _count = Math.Min(_count + 1, WindowSize);
        }

        public void ReadTransport(long nowMs, int fallbackPing, out float p95, out float jitter, out float loss)
            => ReadTransport(nowMs,fallbackPing,out p95,out jitter,out loss,out _);

        internal void ReadTransport(long nowMs, int fallbackPing, out float p95, out float jitter, out float loss,out int samples)
        {
            int n = 0, priorRtt = 0;
            double variation = 0d, sent = 0d, retries = 0d;
            for (int i = 0; i < _count; i++)
            {
                var sample = _samples[(_next - _count + i + WindowSize) % WindowSize];
                if (nowMs - sample.AtMs > SampleLifetimeMs) continue;
                if (n > 0) variation += Math.Abs(sample.Rtt - priorRtt);
                priorRtt = sample.Rtt;
                _sortedRtts[n++] = sample.Rtt;
                sent += sample.Sent;
                retries += sample.Retries;
            }

            samples=n;
            Array.Sort(_sortedRtts, 0, n);
            p95 = n > 0 ? _sortedRtts[(n * 95 + 99) / 100 - 1] : fallbackPing;
            jitter = n > 1 ? (float)(variation / (n - 1)) : 2f;
            // LiteNetLib counts observed retransmissions; this is a send-side proxy,
            // not an estimate of dropped unreliable traffic or a report from the guest.
            loss = sent > 0 ? (float)(retries / sent) : 0f;
        }

        public void RecordHeartbeat(long nowMs)
        {
            if (_lastHeartbeat > 0 && nowMs > _lastHeartbeat && nowMs - _lastHeartbeat < HeartbeatSilenceMs)
                _heartbeatEstablished = true;
            _lastHeartbeat = nowMs;
        }

        public void RecordCheckpoint(uint bubble, uint epoch, long nowMs)
        {
            if (bubble != _checkpointBubble || epoch != _checkpointEpoch)
                ResetCheckpointCadence();
            if (_lastCheckpoint > 0 && nowMs > _lastCheckpoint && nowMs - _lastCheckpoint < CheckpointSilenceMs)
                _checkpointEstablished = true;
            _checkpointBubble = bubble;
            _checkpointEpoch = epoch;
            _lastCheckpoint = nowMs;
        }

        public void NoteCheckpointSuspended(uint bubble, uint epoch, long nowMs)
        {
            if (_checkpointEstablished && bubble == _checkpointBubble && epoch == _checkpointEpoch && nowMs > _lastCheckpoint)
                _lastCheckpoint = nowMs;
        }

        public bool IsDegraded(long nowMs, bool paused, bool expectsCheckpoint, uint bubble, uint epoch)
        {
            if (paused)
            {
                _lastHeartbeat = 0;
                _heartbeatEstablished = false;
                ResetCheckpointCadence();
                return false;
            }

            if (!expectsCheckpoint || bubble != _checkpointBubble || epoch != _checkpointEpoch)
                ResetCheckpointCadence();
            else if (_checkpointEstablished && nowMs - _lastCheckpoint >= CheckpointSilenceMs)
                _checkpointHoldUntil = nowMs + RecoveryHoldMs;

            // Keep a stale former leader from being picked immediately after a handover.
            // A peer that has not established a cadence is not penalized for missing one.
            return nowMs < _checkpointHoldUntil ||
                (_heartbeatEstablished && nowMs - _lastHeartbeat >= HeartbeatSilenceMs);
        }

        private void ResetCheckpointCadence()
        {
            _lastCheckpoint = 0;
            _checkpointEstablished = false;
        }
    }
}
