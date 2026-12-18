using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using SailwindCoop.Net;

namespace SailwindCoop.Voice
{
    internal sealed class OutboundVoiceFrame
    {
        public ushort Sequence;
        public byte Flags;
        public int Length;
        public readonly byte[] Buffer = new byte[VoiceNative.MaxPacketBytes];
    }

    internal sealed class VoicePeerAudio
    {
        public readonly uint NetId;
        public readonly SpscFloatRing PlaybackRing = new SpscFloatRing(32768);
        public volatile int PlaybackEnabled = 1;
        public volatile float SpeakingLevel;
        public volatile int LatestFlags;
        public volatile int OutputSampleRate = VoiceNative.SampleRate;
        public volatile bool BurstActive;
        public volatile bool RemoveRequested;

        public VoicePeerAudio(uint netId)
        {
            NetId = netId;
        }
    }

    /// <summary>
    /// Processes microphone and playback audio on a background thread. Owns the RNNoise state, Opus codecs and
    /// jitter buffers. Steady-state processing allocates no managed memory and uses no Unity APIs.
    /// </summary>
    internal sealed class VoiceWorker : IDisposable
    {
        public const uint LoopbackNetId = uint.MaxValue;
        private const int InboundRingCapacity = 512; // power of two (>1s burst headroom for 10 simultaneous speakers)
        private const int OutboundRingCapacity = 64; // power of two
        private const int HangoverFrames = 13;       // ~260 ms @ 20 ms/frame
        private const int PreRollFrames = 3;         // 60 ms @ 20 ms/frame Open-Mic onset pre-roll

        private sealed class InboundSlot
        {
            public uint SpeakerNetId;
            public ushort Sequence;
            public byte Flags;
            public int Length;
            public readonly byte[] Buffer = new byte[VoiceNative.MaxPacketBytes];
        }

        private sealed class WorkerPeerDecoder
        {
            public readonly VoicePeerAudio Shared;
            public readonly VoiceJitterBuffer Jitter = new VoiceJitterBuffer();
            public readonly StreamResampler OutResampler = new StreamResampler(VoiceNative.SampleRate, VoiceNative.SampleRate);
            public IntPtr Decoder;
            public long LastPacketTickMs;
            public long LastDecodeTickMs;
            public int LastRingReadIdx;
            public long LastRingReadMoveMs;
            public float RxNoiseFloor = 0.004f;
            public bool HadSpeech;

            public WorkerPeerDecoder(VoicePeerAudio shared)
            {
                Shared = shared;
            }
        }

        private readonly SpscFloatRing _captureRing = new SpscFloatRing(65536);

        private readonly InboundSlot[] _inRing = new InboundSlot[InboundRingCapacity];
        private int _inWriteIdx;
        private int _inReadIdx;

        private readonly OutboundVoiceFrame[] _outRing = new OutboundVoiceFrame[OutboundRingCapacity];
        private int _outWriteIdx;
        private int _outReadIdx;
        private bool _pendingNetEobRepeat;
        private bool _pendingNetEobAllocSeq;
        private ushort _pendingNetEobSeq;
        private byte _pendingNetEobFlags;
        private long _pendingNetEobDueMs;

        private readonly object _peerLock = new object();
        private readonly Dictionary<uint, VoicePeerAudio> _sharedPeers = new Dictionary<uint, VoicePeerAudio>();
        private readonly Dictionary<uint, WorkerPeerDecoder> _workerPeers = new Dictionary<uint, WorkerPeerDecoder>();
        private readonly List<uint> _mainPruneScratch = new List<uint>();
        private readonly List<uint> _workerPruneScratch = new List<uint>();
        private readonly List<KeyValuePair<uint, VoicePeerAudio>> _addScratch = new List<KeyValuePair<uint, VoicePeerAudio>>();

        // Worker-exclusive TX state & scratch buffers.
        private readonly StreamResampler _txResampler = new StreamResampler(VoiceNative.SampleRate, VoiceNative.SampleRate);
        private readonly OnePoleHighPass _txHighPass = new OnePoleHighPass(70f, VoiceNative.SampleRate);
        private readonly RnnoiseDryDelay _rnDryDelay = new RnnoiseDryDelay();
        private readonly OnePoleHighShelf _txPresenceShelf = new OnePoleHighShelf(2200f, 0.45f, VoiceNative.SampleRate);
        private readonly VoiceAgcLimiter _txAgc = new VoiceAgcLimiter();
        private readonly FallbackRmsVad _fallbackVad = new FallbackRmsVad();
        private readonly FallbackRmsVad _unboostedVad = new FallbackRmsVad();
        private readonly float[] _capScratch = new float[8192];
        private readonly float[] _resampScratch = new float[8192];
        private readonly float[] _txAccum = new float[16384];
        private int _txAccumLen;
        private bool _wasPipelineActive;
        private readonly float[] _txFrame960 = new float[VoiceNative.FrameSamples];
        private readonly float[] _dryScratch960 = new float[VoiceNative.FrameSamples];
        private readonly float[] _preRollRing = new float[PreRollFrames * VoiceNative.FrameSamples];
        private readonly float[] _preRollScratch960 = new float[VoiceNative.FrameSamples];
        private int _preRollWriteSlot;
        private int _preRollCount;
        private float _rnPreGain = 1.6f;
        private float _prevRnVad;
        private float _fallbackGateGain = 0.12f;
        private bool _wasUsingRnnoise;
        private bool _wasNoiseSuppEnabled = true;
        private int _idleFramesSinceBurst = 100;
        private bool _useTestClock;
        private long _testClockMs;
        private int _captureDiscontinuity;
        private readonly float[] _rnFrame480 = new float[VoiceNative.RnnoiseFrameSamples];
        private readonly float[] _rnScratch480 = new float[VoiceNative.RnnoiseFrameSamples];
        private readonly byte[] _encodeScratch = new byte[VoiceNative.MaxPacketBytes];
        private readonly float[] _decodePcm960 = new float[VoiceNative.FrameSamples];
        private readonly float[] _decodeResampScratch = new float[4096];

        private readonly AutoResetEvent _wake = new AutoResetEvent(false);
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private volatile bool _running;
        private volatile bool _disposed;
        private bool _threadStarted;
        private int _cleanedUp;
        private Thread _thread;
        private IntPtr _encoder;
        private IntPtr _rnnoise;

        private volatile int _captureRate = VoiceNative.SampleRate;
        private volatile int _configuredRate = VoiceNative.SampleRate;
        private volatile int _outputSampleRate = VoiceNative.SampleRate;
        private int _txResetRequested;
        private int _txSequence;
        private int _loopSequence;
        private int _hangoverRemaining;
        private bool _wasBurstActive;
        private bool _wasNetworkBurst;
        private byte _activeBurstFlags;
        private long _lastBurstEndMs;

        // Live controls written from main thread (volatile, lock-free).
        public volatile bool TransmitNetwork;
        public volatile bool LoopbackEnabled;
        public volatile bool PushToTalkMode = true;
        public volatile bool PushToTalkHeld;
        public volatile bool ShoutActive;
        public volatile bool SpeakerUnderwater;
        public volatile bool NoiseSuppressionEnabled = false;
        internal const float DefaultMicGain = 1.5f;
        public volatile float MicGain = DefaultMicGain;

        internal static float EffectiveMicGain(float gain) => float.IsNaN(gain) || float.IsInfinity(gain)
            ? DefaultMicGain : Math.Max(0.1f, Math.Min(4.0f, gain));
        public volatile float VadThreshold = 0.10f;

        // Live read-only telemetry.
        public volatile float LastInputLevel;
        public volatile float LastVadProb;
        public volatile bool IsTransmitting;
        public volatile bool UsingNativeRnnoise;
        public long TxFrames;
        public long RxFrames;
        public long FecRecovered;
        public long PlcFrames;

        public string EncoderError { get; private set; } = "";
        public bool Ready => _encoder != IntPtr.Zero;

        public VoiceWorker(string explicitNativeDir = null)
        {
            for (int i = 0; i < InboundRingCapacity; i++) _inRing[i] = new InboundSlot();
            for (int i = 0; i < OutboundRingCapacity; i++) _outRing[i] = new OutboundVoiceFrame();

            VoiceNative.EnsureLoaded(explicitNativeDir);
            if (!VoiceNative.CreateEncoder(out _encoder, out string err))
                EncoderError = err;
            _rnnoise = VoiceNative.CreateDenoise();
        }

        public void Start()
        {
            if (_disposed || _running || _thread != null) return;
            _running = true;
            _threadStarted = true;
            _thread = new Thread(WorkerLoop)
            {
                Name = "CoopVoiceWorker",
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal,
            };
            _thread.Start();
        }

        public void SetOutputSampleRate(int outputSampleRate)
        {
            int valid = outputSampleRate > 0 ? outputSampleRate : VoiceNative.SampleRate;
            _outputSampleRate = valid;
            lock (_peerLock)
            {
                foreach (var kv in _sharedPeers)
                {
                    kv.Value.OutputSampleRate = valid;
                    kv.Value.PlaybackRing.RequestClear();
                }
            }
        }

        public void SetCaptureFormat(int sampleRate)
        {
            if (_disposed) return;
            int valid = sampleRate > 0 ? sampleRate : VoiceNative.SampleRate;
            _captureRate = valid;
            _captureRing.ResetDownmix();
            _captureRing.RequestClear();
            SafeWake();
        }

        public void ResetTxCapture()
        {
            _captureRing.ResetDownmix();
            _captureRing.RequestClear();
            Volatile.Write(ref _txResetRequested, 1);
            LastInputLevel = 0f;
            LastVadProb = 0f;
            IsTransmitting = false;
            SafeWake();
        }

        public void NotifyCaptureDiscontinuity()
        {
            Volatile.Write(ref _captureDiscontinuity, 1);
        }

        public void Wake()
        {
            SafeWake();
        }

        private void SafeWake()
        {
            if (!_disposed && _running)
            {
                try { _wake.Set(); }
                catch (ObjectDisposedException) { }
            }
        }

        /// <summary>Main-thread producer entry: writes raw microphone floats (mono or interleaved).</summary>
        public void PushMicrophoneSamples(float[] samples, int frameCount, int channels, bool wakeWorker = true)
        {
            if (_disposed || samples == null || frameCount <= 0 || channels <= 0) return;
            _captureRing.WriteInterleavedToMono(samples, frameCount, channels);
            if (wakeWorker) SafeWake();
        }

        /// <summary>Main-thread consumer entry: takes one encoded packet from TX without allocating.</summary>
        public bool TryDequeueOutbound(ref uint sequenceOut, out byte flagsOut, byte[] dstBuffer, out int lengthOut)
        {
            flagsOut = 0;
            lengthOut = 0;
            int w = Volatile.Read(ref _outWriteIdx);
            int r = Volatile.Read(ref _outReadIdx);
            if (w == r) return false;

            OutboundVoiceFrame slot = _outRing[r];
            sequenceOut = slot.Sequence;
            flagsOut = slot.Flags;
            lengthOut = slot.Length;
            if (lengthOut > 0 && dstBuffer != null)
            {
                int copy = lengthOut < dstBuffer.Length ? lengthOut : dstBuffer.Length;
                Array.Copy(slot.Buffer, 0, dstBuffer, 0, copy);
                lengthOut = copy;
            }
            Volatile.Write(ref _outReadIdx, (r + 1) & (OutboundRingCapacity - 1));
            return true;
        }

        /// <summary>Main-thread producer entry: queues an arriving VoiceDataMsg into the worker without allocating.</summary>
        public void EnqueueInbound(uint speakerNetId, ushort sequence, byte flags, byte[] data, int length)
        {
            if (_disposed || speakerNetId == 0) return;
            int w = Volatile.Read(ref _inWriteIdx);
            int r = Volatile.Read(ref _inReadIdx);
            int next = (w + 1) & (InboundRingCapacity - 1);
            if (next == r) return; // Ring full; drop packet.

            InboundSlot slot = _inRing[w];
            slot.SpeakerNetId = speakerNetId;
            slot.Sequence = sequence;
            slot.Flags = flags;
            int clamped = length < 0 ? 0 : (length > VoiceNative.MaxPacketBytes ? VoiceNative.MaxPacketBytes : length);
            slot.Length = clamped;
            if (clamped > 0 && data != null)
                Array.Copy(data, 0, slot.Buffer, 0, clamped);

            Volatile.Write(ref _inWriteIdx, next);
            SafeWake();
        }

        public VoicePeerAudio GetOrCreatePeerAudio(uint netId)
        {
            lock (_peerLock)
            {
                if (_sharedPeers.TryGetValue(netId, out VoicePeerAudio existing))
                {
                    existing.RemoveRequested = false;
                    return existing;
                }
                var created = new VoicePeerAudio(netId)
                {
                    OutputSampleRate = _outputSampleRate,
                };
                _sharedPeers[netId] = created;
                return created;
            }
        }

        public void RemovePeer(uint netId)
        {
            lock (_peerLock)
            {
                if (_sharedPeers.TryGetValue(netId, out VoicePeerAudio peer))
                {
                    peer.RemoveRequested = true;
                    peer.PlaybackEnabled = 0;
                    peer.PlaybackRing.RequestClear();
                    _sharedPeers.Remove(netId);
                }
            }
            SafeWake();
        }

        public void ClearRemotePeers(bool keepLoopback)
        {
            if (_disposed) return;
            lock (_peerLock)
            {
                _mainPruneScratch.Clear();
                foreach (var kv in _sharedPeers)
                {
                    if (keepLoopback && kv.Key == LoopbackNetId) continue;
                    kv.Value.RemoveRequested = true;
                    kv.Value.PlaybackEnabled = 0;
                    kv.Value.PlaybackRing.RequestClear();
                    _mainPruneScratch.Add(kv.Key);
                }
                for (int i = 0; i < _mainPruneScratch.Count; i++)
                    _sharedPeers.Remove(_mainPruneScratch[i]);
            }
            SafeWake();
        }

        /// <summary>
        /// Runs one synchronous worker tick cleanly (exposed internally so RuntimeSmoke can test
        /// deterministic encoding/decoding without sleeps).
        /// </summary>
        internal void StepOnceForTest(long advanceMs = 0)
        {
            if (!_useTestClock)
            {
                _useTestClock = true;
                _testClockMs = 1000;
            }
            if (advanceMs > 0) _testClockMs += advanceMs;
            long now = _testClockMs;
            SyncPeerDecoders(now);
            ProcessCapture(now);
            ProcessInbound(now);
            ProcessDecoders(now);
        }

        private void WorkerLoop()
        {
            try
            {
                long lastRxStepMs = _clock.ElapsedMilliseconds;
                while (_running)
                {
                    _wake.WaitOne(10);
                    if (!_running) break;

                    try
                    {
                        long now = _clock.ElapsedMilliseconds;
                        SyncPeerDecoders(now);
                        ProcessCapture(now);
                        ProcessInbound(now);

                        while (now - lastRxStepMs >= 20)
                        {
                            ProcessDecoders(now);
                            lastRxStepMs += 20;
                            if (now - lastRxStepMs > 120)
                            {
                                lastRxStepMs = now;
                                break;
                            }
                        }
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                    catch (Exception)
                    {
                    }
                }
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception)
            {
            }
            finally
            {
                _running = false;
                CleanupNativeAndWake();
            }
        }

        private void SyncPeerDecoders(long now)
        {
            _workerPruneScratch.Clear();
            _addScratch.Clear();

            lock (_peerLock)
            {
                foreach (var kv in _workerPeers)
                {
                    if (kv.Value.Shared.RemoveRequested ||
                        !_sharedPeers.TryGetValue(kv.Key, out VoicePeerAudio cur) ||
                        !ReferenceEquals(cur, kv.Value.Shared))
                    {
                        _workerPruneScratch.Add(kv.Key);
                    }
                }

                for (int i = 0; i < _workerPruneScratch.Count; i++)
                {
                    uint id = _workerPruneScratch[i];
                    if (_workerPeers.TryGetValue(id, out WorkerPeerDecoder old))
                    {
                        if (old.Decoder != IntPtr.Zero)
                            VoiceNative.DestroyDecoder(old.Decoder);
                        _workerPeers.Remove(id);
                    }
                }

                foreach (var kv in _sharedPeers)
                {
                    if (!kv.Value.RemoveRequested && !_workerPeers.ContainsKey(kv.Key))
                        _addScratch.Add(kv);
                }
            }

            // Allocate native OpusDecoder instances outside _peerLock so main thread never blocks.
            for (int i = 0; i < _addScratch.Count; i++)
            {
                KeyValuePair<uint, VoicePeerAudio> entry = _addScratch[i];
                if (!VoiceNative.CreateDecoder(out IntPtr dec, out _)) continue;

                bool keep = false;
                lock (_peerLock)
                {
                    if (!entry.Value.RemoveRequested &&
                        _sharedPeers.TryGetValue(entry.Key, out VoicePeerAudio cur) &&
                        ReferenceEquals(cur, entry.Value) &&
                        !_workerPeers.ContainsKey(entry.Key))
                    {
                        _workerPeers[entry.Key] = new WorkerPeerDecoder(entry.Value)
                        {
                            Decoder = dec,
                            LastPacketTickMs = now,
                        };
                        keep = true;
                    }
                }
                if (!keep)
                    VoiceNative.DestroyDecoder(dec);
            }
        }

        private void ProcessCapture(long now)
        {
            if (Interlocked.Exchange(ref _txResetRequested, 0) != 0)
            {
                if (_wasBurstActive)
                    FlushEndOfBurst(now);
                else if (!TransmitNetwork)
                {
                    _pendingNetEobRepeat = false;
                    _pendingNetEobFlags = 0;
                }
                _txAccumLen = 0;
                _hangoverRemaining = 0;
                _wasBurstActive = false;
                _wasNetworkBurst = false;
                _activeBurstFlags = 0;
                LastInputLevel = 0f;
                LastVadProb = 0f;
                IsTransmitting = false;
                ResetTxDspState();
                Interlocked.Exchange(ref _captureDiscontinuity, 0);
            }

            if (_captureRing.ConsumeClearIfRequested())
            {
                _txAccumLen = 0;
                ClearPreRoll();
                _idleFramesSinceBurst = 100;
                _txResampler.Reset(_configuredRate, VoiceNative.SampleRate);
            }

            int capRate = _captureRate;
            if (capRate != _configuredRate)
            {
                _configuredRate = capRate;
                _txResampler.Reset(capRate, VoiceNative.SampleRate);
                _txAccumLen = 0;
                ClearPreRoll();
                _idleFramesSinceBurst = 100;
            }

            bool activePipeline = TransmitNetwork || LoopbackEnabled;
            if (!activePipeline && _wasBurstActive)
            {
                FlushEndOfBurst(now);
            }
            else if (!TransmitNetwork && _wasNetworkBurst)
            {
                ushort seq = unchecked((ushort)_txSequence++);
                byte flags = (byte)(_activeBurstFlags | (byte)VoiceFlags.EndOfBurst);
                EnqueueOutbound(seq, flags, _encodeScratch, 0);
                _wasNetworkBurst = false;
                _pendingNetEobRepeat = false;
                _pendingNetEobFlags = 0;
            }

            if (!activePipeline)
            {
                if (_wasPipelineActive || _txAccumLen > 0 || LastInputLevel != 0f || LastVadProb != 0f)
                {
                    _wasPipelineActive = false;
                    _txAccumLen = 0;
                    _hangoverRemaining = 0;
                    LastInputLevel = 0f;
                    LastVadProb = 0f;
                    IsTransmitting = false;
                    ResetTxDspState();
                }
            }
            else
            {
                _wasPipelineActive = true;
            }

            // Drop excess lag (>250 ms) in capture rate samples and clear partial TX accumulation on discontinuities.
            int maxKeep = Math.Max(256, _configuredRate / 4);
            bool cleared = _captureRing.ConsumeClearIfRequested();
            bool trimmed = _captureRing.TrimTo(maxKeep) > 0;
            bool discont = Interlocked.Exchange(ref _captureDiscontinuity, 0) != 0;
            if (cleared || trimmed || discont)
            {
                _txAccumLen = 0;
                ClearPreRoll();
                _idleFramesSinceBurst = 100;
                _txResampler.Reset(_configuredRate, VoiceNative.SampleRate);
            }

            int readChunkCap = Math.Min(1024, _capScratch.Length);
            while (_captureRing.AvailableToRead > 0)
            {
                int read = _captureRing.Read(_capScratch, 0, readChunkCap);
                if (read <= 0) break;
                if (!activePipeline) continue;

                int srcOffset = 0;
                int remaining = read;
                while (remaining > 0)
                {
                    int produced = _txResampler.Process(_capScratch, srcOffset, remaining,
                        _resampScratch, _resampScratch.Length, out int consumed);
                    if (consumed <= 0 && produced <= 0) break;
                    srcOffset += consumed;
                    remaining -= consumed;
                    if (produced <= 0) continue;

                    if (_txAccumLen + produced > _txAccum.Length)
                    {
                        int overflow = (_txAccumLen + produced) - _txAccum.Length;
                        if (overflow >= _txAccumLen) _txAccumLen = 0;
                        else
                        {
                            Array.Copy(_txAccum, overflow, _txAccum, 0, _txAccumLen - overflow);
                            _txAccumLen -= overflow;
                        }
                    }
                    Array.Copy(_resampScratch, 0, _txAccum, _txAccumLen, produced);
                    _txAccumLen += produced;

                    while (_txAccumLen >= VoiceNative.FrameSamples)
                    {
                        Array.Copy(_txAccum, 0, _txFrame960, 0, VoiceNative.FrameSamples);
                        int remain = _txAccumLen - VoiceNative.FrameSamples;
                        if (remain > 0) Array.Copy(_txAccum, VoiceNative.FrameSamples, _txAccum, 0, remain);
                        _txAccumLen = remain;

                        ProcessTxFrame960(now);
                    }
                }
            }

            // Emit clean 0-byte EndOfBurst marker when stopping network transmission immediately.
            bool postActive = TransmitNetwork || LoopbackEnabled;
            if (!postActive && _wasBurstActive)
            {
                FlushEndOfBurst(now);
            }
            else if (!TransmitNetwork && _wasNetworkBurst)
            {
                ushort seq = unchecked((ushort)_txSequence++);
                byte flags = (byte)(_activeBurstFlags | (byte)VoiceFlags.EndOfBurst);
                EnqueueOutbound(seq, flags, _encodeScratch, 0);
                _wasNetworkBurst = false;
                _pendingNetEobRepeat = false;
                _pendingNetEobFlags = 0;
            }

            if (!postActive)
            {
                if (_wasPipelineActive || _txAccumLen > 0 || LastInputLevel != 0f || LastVadProb != 0f)
                {
                    _wasPipelineActive = false;
                    _txAccumLen = 0;
                    _hangoverRemaining = 0;
                    LastInputLevel = 0f;
                    LastVadProb = 0f;
                    IsTransmitting = false;
                    ResetTxDspState();
                }
            }
            else
            {
                _wasPipelineActive = true;
            }

            if (_pendingNetEobRepeat)
            {
                if (_wasBurstActive || !TransmitNetwork)
                {
                    _pendingNetEobRepeat = false;
                    _pendingNetEobFlags = 0;
                }
                else if (now - _pendingNetEobDueMs >= 0)
                {
                    _pendingNetEobRepeat = false;
                    ushort repSeq = _pendingNetEobAllocSeq ? unchecked((ushort)_txSequence++) : _pendingNetEobSeq;
                    EnqueueOutbound(repSeq, (byte)(_pendingNetEobFlags | (byte)VoiceFlags.EndOfBurst), _encodeScratch, 0);
                    _pendingNetEobAllocSeq = false;
                    _pendingNetEobFlags = 0;
                }
            }
        }

        private void ResetTxDspState()
        {
            _txResampler.Reset(_configuredRate, VoiceNative.SampleRate);
            _txHighPass.Reset();
            _rnDryDelay.Reset();
            _txPresenceShelf.Reset();
            _txAgc.Reset();
            _fallbackVad.Reset();
            _unboostedVad.Reset();
            VoiceNative.ResetDenoise(_rnnoise);
            _rnPreGain = 1.6f;
            _prevRnVad = 0f;
            _fallbackGateGain = 0.12f;
            _wasUsingRnnoise = false;
            _wasNoiseSuppEnabled = NoiseSuppressionEnabled;
            _idleFramesSinceBurst = 100;
            ClearPreRoll();
        }

        private void ClearPreRoll()
        {
            _preRollWriteSlot = 0;
            _preRollCount = 0;
        }

        private void PushPreRollFrame(float[] frame960)
        {
            Array.Copy(frame960, 0, _preRollRing, _preRollWriteSlot * VoiceNative.FrameSamples, VoiceNative.FrameSamples);
            _preRollWriteSlot = (_preRollWriteSlot + 1) % PreRollFrames;
            if (_preRollCount < PreRollFrames)
                _preRollCount++;
            if (_idleFramesSinceBurst < 10000)
                _idleFramesSinceBurst++;
        }

        private static float ComputeMeterLevel(float[] buf960, float gainScale)
        {
            double sumSq = 0.0;
            for (int i = 0; i < VoiceNative.FrameSamples; i++)
            {
                float s = buf960[i];
                if (float.IsNaN(s) || float.IsInfinity(s)) continue;
                sumSq += s * s;
            }
            float rms = (float)Math.Sqrt(sumSq / VoiceNative.FrameSamples);
            float level = rms * gainScale * 2.5f;
            if (float.IsNaN(level) || float.IsInfinity(level) || level <= 0f) return 0f;
            return level > 1f ? 1f : level;
        }

        private void ProcessTxFrame960(long now)
        {
            bool nsEnabled = NoiseSuppressionEnabled;
            bool useRnnoise = nsEnabled &&
                              !VoiceNative.ForceFallbackGate &&
                              VoiceNative.RnnoiseReady &&
                              _rnnoise != IntPtr.Zero;
            UsingNativeRnnoise = useRnnoise;

            if (useRnnoise != _wasUsingRnnoise)
            {
                VoiceNative.ResetDenoise(_rnnoise);
                _rnDryDelay.Reset();
                ClearPreRoll();
                _idleFramesSinceBurst = 100;
                _rnPreGain = 1.6f;
                _prevRnVad = 0f;
                _wasUsingRnnoise = useRnnoise;
            }
            if (nsEnabled != _wasNoiseSuppEnabled)
            {
                ClearPreRoll();
                _idleFramesSinceBurst = 100;
                _fallbackGateGain = 0.12f;
                _wasNoiseSuppEnabled = nsEnabled;
            }

            _txHighPass.ProcessInPlace(_txFrame960, VoiceNative.FrameSamples);
            float micGain = EffectiveMicGain(MicGain);
            for (int i = 0; i < VoiceNative.FrameSamples; i++)
                _txFrame960[i] *= micGain;

            // Keep the open-mic detector and gate in post-gain units as before. For PTT,
            // do not interpret a gain boost of steady room noise as permission to amplify it
            // a second time with speech AGC. Both detectors share the same RMS measurement.
            float fallbackProb = _fallbackVad.Evaluate(_txFrame960, VoiceNative.FrameSamples, out float inputRms);
            float unboostedProb = _unboostedVad.EvaluateRms(inputRms / micGain);
            float vadProb;
            if (useRnnoise)
            {
                float rawPeak = 0f;
                for (int i = 0; i < VoiceNative.FrameSamples; i++)
                {
                    float s = _txFrame960[i];
                    if (!(s >= -8f && s <= 8f))
                    {
                        s = float.IsNaN(s) ? 0f : (s > 8f ? 8f : -8f);
                        _txFrame960[i] = s;
                    }
                    float a = s < 0f ? -s : s;
                    if (a > rawPeak) rawPeak = a;
                }
                if (!(_rnPreGain >= 0.20f && _rnPreGain <= 1.6f)) _rnPreGain = 1.6f;
                float startPre = _rnPreGain;
                if (rawPeak > 0f && rawPeak * _rnPreGain > 0.85f)
                {
                    float safePre = 0.85f / rawPeak;
                    _rnPreGain = safePre < 0.20f ? 0.20f : safePre;
                }
                else
                {
                    _rnPreGain += (1.6f - _rnPreGain) * 0.02f;
                    if (_rnPreGain > 1.6f) _rnPreGain = 1.6f;
                }

                float endPre = _rnPreGain;
                int preRampLen = endPre < startPre ? 64 : VoiceNative.FrameSamples;
                float preStep = (endPre - startPre) / preRampLen;
                float preGain = startPre;
                for (int i = 0; i < VoiceNative.FrameSamples; i++)
                {
                    if (i < preRampLen) preGain += preStep;
                    else preGain = endPre;
                    float scaled = _txFrame960[i] * preGain;
                    _txFrame960[i] = scaled;
                    _dryScratch960[i] = scaled;
                }

                Array.Copy(_txFrame960, 0, _rnFrame480, 0, VoiceNative.RnnoiseFrameSamples);
                float p0 = VoiceNative.ProcessDenoiseFrame480(_rnnoise, _rnFrame480, _rnScratch480, out bool reset0);
                Array.Copy(_rnFrame480, 0, _txFrame960, 0, VoiceNative.RnnoiseFrameSamples);

                Array.Copy(_txFrame960, VoiceNative.RnnoiseFrameSamples, _rnFrame480, 0, VoiceNative.RnnoiseFrameSamples);
                float p1 = VoiceNative.ProcessDenoiseFrame480(_rnnoise, _rnFrame480, _rnScratch480, out bool reset1);
                Array.Copy(_rnFrame480, 0, _txFrame960, VoiceNative.RnnoiseFrameSamples, VoiceNative.RnnoiseFrameSamples);

                float currentRawRnVad = p0 > p1 ? p0 : p1;
                if (reset0 || reset1)
                {
                    _rnDryDelay.Reset();
                    _prevRnVad = 0f;
                    currentRawRnVad = 0f;
                }

                // RNNoise delays synthesized audio by 960 samples (1 frame), so align VAD to the output frame.
                float alignedRnVad = _prevRnVad;
                _prevRnVad = currentRawRnVad;

                bool drySpeechActive = alignedRnVad >= 0.08f;
                _rnDryDelay.BlendAndAdvance(_dryScratch960, _txFrame960, drySpeechActive);
                vadProb = alignedRnVad <= 0f ? 0f : (float)Math.Sqrt(alignedRnVad);
            }
            else
            {
                vadProb = fallbackProb;
                if (nsEnabled)
                {
                    if (!(_fallbackGateGain >= 0.05f && _fallbackGateGain <= 1.0f)) _fallbackGateGain = 0.12f;
                    float targetGate = 0.12f + 0.88f * vadProb;
                    float startGate = _fallbackGateGain;
                    float endGate = startGate + (targetGate - startGate) * (targetGate > startGate ? 0.65f : 0.28f);
                    _fallbackGateGain = endGate;
                    float gateStep = (endGate - startGate) / VoiceNative.FrameSamples;
                    float g = startGate;
                    for (int i = 0; i < VoiceNative.FrameSamples; i++)
                    {
                        _txFrame960[i] *= g;
                        g += gateStep;
                    }
                }
            }

            _txPresenceShelf.ProcessInPlace(_txFrame960, VoiceNative.FrameSamples);

            LastVadProb = vadProb;

            float vadThresh = VadThreshold;
            if (float.IsNaN(vadThresh) || float.IsInfinity(vadThresh)) vadThresh = 0.10f;
            else if (vadThresh < 0.05f) vadThresh = 0.05f;
            else if (vadThresh > 0.95f) vadThresh = 0.95f;

            float sustainScale = (useRnnoise && _wasBurstActive) ? 0.65f : 1.0f;
            bool vadSpeech = vadProb >= (vadThresh * sustainScale);

            bool wantTx = false;
            if (TransmitNetwork || LoopbackEnabled)
            {
                if (LoopbackEnabled && !TransmitNetwork)
                {
                    // Solo mic test: Open Mic honors VAD threshold; Push-to-Talk feeds continuously so user hears test immediately.
                    wantTx = PushToTalkMode || vadSpeech;
                }
                else if (PushToTalkMode)
                {
                    wantTx = PushToTalkHeld || ShoutActive;
                }
                else
                {
                    wantTx = vadSpeech;
                }
            }

            if (wantTx)
            {
                bool openingBurst = !_wasBurstActive;
                _hangoverRemaining = PushToTalkMode ? 0 : HangoverFrames;
                _pendingNetEobRepeat = false;
                _pendingNetEobFlags = 0;
                if (openingBurst)
                    VoiceNative.ResetEncoder(_encoder);
                _wasBurstActive = true;
                _activeBurstFlags = CurrentTxBaseFlags();
                IsTransmitting = true;

                if (openingBurst && !PushToTalkMode && _preRollCount > 0)
                {
                    bool fadeFirst = _idleFramesSinceBurst > _preRollCount;
                    _txAgc.PrimeFromSpeechFrame(_txFrame960, VoiceNative.FrameSamples,
                        denoiseActive: useRnnoise, ambientNoiseFloor: _fallbackVad.NoiseFloor);
                    int startSlot = (_preRollWriteSlot - _preRollCount + PreRollFrames) % PreRollFrames;
                    for (int k = 0; k < _preRollCount; k++)
                    {
                        int slot = (startSlot + k) % PreRollFrames;
                        Array.Copy(_preRollRing, slot * VoiceNative.FrameSamples, _preRollScratch960, 0, VoiceNative.FrameSamples);
                        if (k == 0 && fadeFirst)
                        {
                            for (int i = 0; i < 240; i++)
                                _preRollScratch960[i] *= i / 240f;
                        }
                        _txAgc.ApplyCurrentSpeechGain(_preRollScratch960, VoiceNative.FrameSamples,
                            rampFromCurrent: !(k == 0 && fadeFirst));
                        EmitEncodedFrame(_preRollScratch960, endOfBurst: false, _activeBurstFlags, now);
                    }
                    ClearPreRoll();
                    _txAgc.ApplyCurrentSpeechGain(_txFrame960, VoiceNative.FrameSamples, rampFromCurrent: true);
                }
                else
                {
                    ClearPreRoll();
                    bool agcSpeech = !PushToTalkMode ||
                        (useRnnoise ? vadProb >= 0.22f : Math.Min(vadProb, unboostedProb) >= 0.42f);
                    _txAgc.Process(_txFrame960, VoiceNative.FrameSamples, agcSpeech, holdGain: false,
                        denoiseActive: useRnnoise, ambientNoiseFloor: _fallbackVad.NoiseFloor);
                }

                _idleFramesSinceBurst = 0;
                LastInputLevel = ComputeMeterLevel(_txFrame960, 1.0f);
                EmitEncodedFrame(_txFrame960, endOfBurst: false, _activeBurstFlags, now);
            }
            else if (!PushToTalkMode && _hangoverRemaining > 0 && (TransmitNetwork || LoopbackEnabled))
            {
                ClearPreRoll();
                _txAgc.Process(_txFrame960, VoiceNative.FrameSamples, isSpeech: false, holdGain: true,
                    denoiseActive: useRnnoise, ambientNoiseFloor: _fallbackVad.NoiseFloor);
                _idleFramesSinceBurst = 0;
                LastInputLevel = ComputeMeterLevel(_txFrame960, 1.0f);

                _activeBurstFlags |= CurrentTxBaseFlags();
                _hangoverRemaining--;
                bool last = _hangoverRemaining == 0;
                byte flags = _activeBurstFlags;
                if (last)
                {
                    _wasBurstActive = false;
                    _activeBurstFlags = 0;
                    _lastBurstEndMs = now;
                    IsTransmitting = false;
                }
                EmitEncodedFrame(_txFrame960, endOfBurst: last, flags, now);
            }
            else if (_wasBurstActive)
            {
                ClearPreRoll();
                FlushEndOfBurst(now);
                _txAgc.RelaxIdle();
                LastInputLevel = ComputeMeterLevel(_txFrame960, _txAgc.SpeechGain);
            }
            else
            {
                IsTransmitting = false;
                if (!PushToTalkMode && (TransmitNetwork || LoopbackEnabled))
                    PushPreRollFrame(_txFrame960);
                else
                    ClearPreRoll();
                _txAgc.RelaxIdle();
                LastInputLevel = ComputeMeterLevel(_txFrame960, _txAgc.SpeechGain);
            }
        }

        private byte CurrentTxBaseFlags()
        {
            byte flags = 0;
            if (ShoutActive) flags |= (byte)VoiceFlags.Shout;
            if (SpeakerUnderwater) flags |= (byte)VoiceFlags.SpeakerUnderwater;
            return flags;
        }

        private void FlushEndOfBurst(long now)
        {
            ClearPreRoll();
            _idleFramesSinceBurst = 0;
            bool sendNetEnd = _wasNetworkBurst;
            byte flags = (byte)(_activeBurstFlags | (byte)VoiceFlags.EndOfBurst);
            _hangoverRemaining = 0;
            _wasBurstActive = false;
            _wasNetworkBurst = false;
            _activeBurstFlags = 0;
            _lastBurstEndMs = now;
            IsTransmitting = false;

            ushort seq = unchecked((ushort)_txSequence++);
            if (sendNetEnd)
            {
                EnqueueOutbound(seq, flags, _encodeScratch, 0);
                if (TransmitNetwork)
                {
                    _pendingNetEobRepeat = true;
                    _pendingNetEobAllocSeq = false;
                    _pendingNetEobSeq = seq;
                    _pendingNetEobFlags = flags;
                    _pendingNetEobDueMs = now + 20;
                }
                else
                {
                    _pendingNetEobRepeat = false;
                    _pendingNetEobAllocSeq = false;
                    _pendingNetEobFlags = 0;
                }
            }
            if (LoopbackEnabled && _workerPeers.TryGetValue(LoopbackNetId, out WorkerPeerDecoder loop))
            {
                ushort loopSeq = unchecked((ushort)_loopSequence++);
                loop.Jitter.Push(loopSeq, flags, _encodeScratch, 0);
                loop.LastPacketTickMs = now;
            }
        }

        private void EmitEncodedFrame(float[] pcm960, bool endOfBurst, byte baseFlags, long now)
        {
            if (_encoder == IntPtr.Zero) return;
            int encoded = VoiceNative.EncodeFloat(_encoder, pcm960, _encodeScratch, _encodeScratch.Length);
            if (encoded <= 0 || encoded > VoiceNative.MaxPacketBytes) return;

            ushort seq = unchecked((ushort)_txSequence++);
            byte flags = endOfBurst ? (byte)(baseFlags | (byte)VoiceFlags.EndOfBurst) : baseFlags;
            Interlocked.Increment(ref TxFrames);

            if (TransmitNetwork)
            {
                EnqueueOutbound(seq, flags, _encodeScratch, encoded);
                _wasNetworkBurst = !endOfBurst;
                if (endOfBurst)
                {
                    _pendingNetEobRepeat = true;
                    _pendingNetEobAllocSeq = true;
                    _pendingNetEobFlags = baseFlags;
                    _pendingNetEobDueMs = now + 20;
                }
            }
            else if (_wasNetworkBurst)
            {
                ushort netEndSeq = unchecked((ushort)_txSequence++);
                EnqueueOutbound(netEndSeq, (byte)(baseFlags | (byte)VoiceFlags.EndOfBurst), _encodeScratch, 0);
                _wasNetworkBurst = false;
                _pendingNetEobRepeat = false;
                _pendingNetEobFlags = 0;
            }

            if (LoopbackEnabled && _workerPeers.TryGetValue(LoopbackNetId, out WorkerPeerDecoder loop))
            {
                ushort loopSeq = unchecked((ushort)_loopSequence++);
                loop.Jitter.Push(loopSeq, flags, _encodeScratch, encoded);
                loop.LastPacketTickMs = now;
            }
        }

        private void EnqueueOutbound(ushort seq, byte flags, byte[] data, int len)
        {
            int w = Volatile.Read(ref _outWriteIdx);
            int r = Volatile.Read(ref _outReadIdx);
            int next = (w + 1) & (OutboundRingCapacity - 1);
            if (next == r) return;

            OutboundVoiceFrame slot = _outRing[w];
            slot.Sequence = seq;
            slot.Flags = flags;
            slot.Length = len;
            if (len > 0 && data != null)
                Array.Copy(data, 0, slot.Buffer, 0, len);
            Volatile.Write(ref _outWriteIdx, next);
        }

        private void ProcessInbound(long now)
        {
            while (true)
            {
                int w = Volatile.Read(ref _inWriteIdx);
                int r = Volatile.Read(ref _inReadIdx);
                if (w == r) break;

                InboundSlot slot = _inRing[r];
                if (_workerPeers.TryGetValue(slot.SpeakerNetId, out WorkerPeerDecoder peer))
                {
                    if (peer.Shared.PlaybackEnabled != 0)
                    {
                        peer.Jitter.Push(slot.Sequence, slot.Flags, slot.Buffer, slot.Length);
                        peer.LastPacketTickMs = now;
                    }
                    else
                    {
                        peer.Jitter.Reset();
                    }
                }
                Volatile.Write(ref _inReadIdx, (r + 1) & (InboundRingCapacity - 1));
            }
        }

        private void ProcessDecoders(long now)
        {
            foreach (var kv in _workerPeers)
            {
                WorkerPeerDecoder peer = kv.Value;
                if (peer.Decoder == IntPtr.Zero) continue;
                if (peer.Shared.PlaybackEnabled == 0)
                {
                    if (peer.HadSpeech || peer.Jitter.BufferedFrames > 0 || peer.Shared.SpeakingLevel > 0f || peer.Shared.LatestFlags != 0)
                    {
                        peer.Jitter.Reset();
                        VoiceNative.ResetDecoder(peer.Decoder);
                        peer.RxNoiseFloor = 0.004f;
                        peer.OutResampler.Reset(VoiceNative.SampleRate, peer.Shared.OutputSampleRate);
                        peer.Shared.PlaybackRing.RequestClear();
                        peer.Shared.SpeakingLevel = 0f;
                        peer.Shared.BurstActive = false;
                        peer.Shared.LatestFlags = 0;
                        peer.HadSpeech = false;
                    }
                    continue;
                }

                if (peer.OutResampler.DstRate != peer.Shared.OutputSampleRate)
                    peer.OutResampler.Reset(VoiceNative.SampleRate, peer.Shared.OutputSampleRate);

                int curReadIdx = peer.Shared.PlaybackRing.RawReadIndex;
                if (curReadIdx != peer.LastRingReadIdx)
                {
                    peer.LastRingReadIdx = curReadIdx;
                    peer.LastRingReadMoveMs = now;
                }

                long silenceMs = now - peer.LastPacketTickMs;
                if (silenceMs > 160 && peer.Jitter.BufferedFrames == 0 && peer.HadSpeech)
                {
                    peer.Jitter.Reset();
                    VoiceNative.ResetDecoder(peer.Decoder);
                    peer.RxNoiseFloor = 0.004f;
                    peer.OutResampler.Reset(VoiceNative.SampleRate, peer.Shared.OutputSampleRate);
                    peer.Shared.SpeakingLevel = 0f;
                    peer.Shared.BurstActive = false;
                    peer.Shared.LatestFlags = 0;
                    peer.HadSpeech = false;
                }
                else if (silenceMs > 220 && peer.Jitter.Buffering && peer.Jitter.BufferedFrames > 0)
                {
                    // Drain stranded 1-2 frame short utterances whose EndOfBurst packet dropped.
                    peer.Jitter.FlushStrandedBurst();
                }
                else if (silenceMs > 600 && !peer.HadSpeech && peer.Jitter.BufferedFrames == 0 && peer.Jitter.IsInitialized)
                {
                    peer.Jitter.Reset();
                }

                // Clear stale status once the decoded buffer empties (or if audio consumer stalled >200 ms without draining).
                bool ringStalled = (now - peer.LastDecodeTickMs) > 200 && (now - peer.LastRingReadMoveMs) > 200;
                bool ringDrainedOrStale = peer.Shared.PlaybackRing.AvailableToRead == 0 || ringStalled;
                if (!peer.HadSpeech && peer.Jitter.BufferedFrames == 0 && ringDrainedOrStale)
                {
                    if (peer.Shared.PlaybackRing.AvailableToRead > 0)
                        peer.Shared.PlaybackRing.RequestClear();
                    if (peer.Shared.LatestFlags != 0) peer.Shared.LatestFlags = 0;
                    if (peer.Shared.SpeakingLevel != 0f) peer.Shared.SpeakingLevel = 0f;
                    if (peer.Shared.BurstActive) peer.Shared.BurstActive = false;
                }

                // Consume 1 jitter step normally; allow 2 steps when sender clock drifts ahead into low PlaybackRing.
                int driftThreshold = Math.Max(800, peer.Shared.OutputSampleRate / 12);
                int maxPops = (peer.Jitter.BufferedFrames > VoiceJitterBuffer.TargetFrames + 2 &&
                               peer.Shared.PlaybackRing.AvailableToRead < driftThreshold) ? 2 : 1;
                for (int popIdx = 0; popIdx < maxPops; popIdx++)
                {
                    if (!peer.Jitter.PopNext(out JitterStep step))
                        break;

                    if (step.Kind == JitterStepKind.Silence)
                    {
                        if (step.ResetAfter)
                        {
                            VoiceNative.ResetDecoder(peer.Decoder);
                            peer.RxNoiseFloor = 0.004f;
                            peer.OutResampler.Reset(VoiceNative.SampleRate, peer.Shared.OutputSampleRate);
                            peer.Shared.BurstActive = false;
                            if (peer.Shared.PlaybackRing.AvailableToRead == 0)
                            {
                                peer.Shared.SpeakingLevel = 0f;
                                peer.Shared.LatestFlags = 0;
                            }
                            peer.HadSpeech = false;
                        }
                        else if (peer.Shared.PlaybackRing.AvailableToRead == 0 || ringStalled)
                        {
                            peer.Shared.SpeakingLevel = 0f;
                        }
                        break;
                    }

                    int samples;
                    if (step.Kind == JitterStepKind.DecodeNormal)
                    {
                        samples = VoiceNative.DecodeFloat(peer.Decoder, step.Data, step.Length, _decodePcm960, fec: false);
                        Interlocked.Increment(ref RxFrames);
                    }
                    else if (step.Kind == JitterStepKind.DecodeFec)
                    {
                        samples = VoiceNative.DecodeFloat(peer.Decoder, step.Data, step.Length, _decodePcm960, fec: true);
                        Interlocked.Increment(ref FecRecovered);
                    }
                    else
                    {
                        samples = VoiceNative.DecodePlc(peer.Decoder, _decodePcm960);
                        Interlocked.Increment(ref PlcFrames);
                    }

                    if (samples <= 0) continue;

                    double sumSq = 0.0;
                    for (int i = 0; i < samples; i++)
                    {
                        float s = _decodePcm960[i];
                        if (float.IsNaN(s) || float.IsInfinity(s)) { s = 0f; _decodePcm960[i] = 0f; }
                        sumSq += s * s;
                    }
                    float rms = (float)Math.Sqrt(sumSq / samples);
                    if (!(peer.RxNoiseFloor >= 0.002f && peer.RxNoiseFloor <= 0.035f))
                        peer.RxNoiseFloor = 0.004f;
                    if (rms < peer.RxNoiseFloor)
                        peer.RxNoiseFloor = peer.RxNoiseFloor * 0.80f + rms * 0.20f;
                    else if (rms < 0.04f)
                        peer.RxNoiseFloor = peer.RxNoiseFloor * 0.96f + rms * 0.04f;
                    if (peer.RxNoiseFloor < 0.002f) peer.RxNoiseFloor = 0.002f;
                    else if (peer.RxNoiseFloor > 0.035f) peer.RxNoiseFloor = 0.035f;

                    float speechRms = rms - peer.RxNoiseFloor * 1.8f;
                    if (speechRms < 0f) speechRms = 0f;
                    peer.Shared.SpeakingLevel = speechRms * 2.5f > 1f ? 1f : speechRms * 2.5f;
                    peer.Shared.LatestFlags = step.Flags;
                    if (peer.Shared.PlaybackRing.AvailableToRead == 0)
                    {
                        peer.LastRingReadIdx = peer.Shared.PlaybackRing.RawReadIndex;
                        peer.LastRingReadMoveMs = now;
                    }
                    peer.LastDecodeTickMs = now;
                    if (!step.ResetAfter)
                        peer.Shared.BurstActive = true;
                    peer.HadSpeech = !step.ResetAfter;

                    if (peer.OutResampler.SrcRate == peer.OutResampler.DstRate)
                    {
                        WriteToPlaybackRing(peer.Shared.PlaybackRing, _decodePcm960, samples);
                    }
                    else
                    {
                        int off = 0;
                        int rem = samples;
                        while (rem > 0)
                        {
                            int outCount = peer.OutResampler.Process(_decodePcm960, off, rem,
                                _decodeResampScratch, _decodeResampScratch.Length, out int consumed);
                            if (outCount > 0)
                                WriteToPlaybackRing(peer.Shared.PlaybackRing, _decodeResampScratch, outCount);
                            if (consumed <= 0 && outCount <= 0) break;
                            off += consumed;
                            rem -= consumed;
                        }
                    }

                    if (step.ResetAfter)
                    {
                        VoiceNative.ResetDecoder(peer.Decoder);
                        peer.RxNoiseFloor = 0.004f;
                        peer.OutResampler.Reset(VoiceNative.SampleRate, peer.Shared.OutputSampleRate);
                        peer.Shared.BurstActive = false;
                        if (peer.Shared.PlaybackRing.AvailableToRead == 0)
                            peer.Shared.SpeakingLevel = 0f;
                        break;
                    }
                }
            }
        }

        private static void WriteToPlaybackRing(SpscFloatRing ring, float[] buf, int count)
        {
            if (ring.Write(buf, 0, count) < count)
                ring.RequestClear();
        }

        private void CleanupNativeAndWake()
        {
            if (Interlocked.Exchange(ref _cleanedUp, 1) != 0) return;

            lock (_peerLock)
            {
                foreach (var kv in _workerPeers)
                    if (kv.Value.Decoder != IntPtr.Zero) VoiceNative.DestroyDecoder(kv.Value.Decoder);
                _workerPeers.Clear();
                _sharedPeers.Clear();
            }

            if (_encoder != IntPtr.Zero)
            {
                VoiceNative.DestroyEncoder(_encoder);
                _encoder = IntPtr.Zero;
            }
            if (_rnnoise != IntPtr.Zero)
            {
                VoiceNative.DestroyDenoise(_rnnoise);
                _rnnoise = IntPtr.Zero;
            }
            try { _wake.Dispose(); } catch { }
        }

        public void Dispose()
        {
            _disposed = true;
            _running = false;
            try { _wake.Set(); } catch { }

            if (_threadStarted)
            {
                if (_thread != null && _thread.IsAlive)
                    _thread.Join(2000);
                _thread = null;
            }
            else
            {
                CleanupNativeAndWake();
            }
        }
    }
}
