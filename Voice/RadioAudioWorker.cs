using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using SailwindCoop.Net;

namespace SailwindCoop.Voice
{
    /// <summary>
    /// Runs radio encoding and decoding off the Unity thread. Resamples host stereo PCM to 48 kHz,
    /// primes transmission with 80 ms of audio, then sends one stereo Opus frame every 20 ms.
    /// Incoming audio uses forward error correction and packet-loss concealment.
    /// </summary>
    internal sealed class RadioAudioWorker : IDisposable
    {
        public const double FrameDurationMs = 20.0;
        public const double PrimeLeadMs = 80.0;
        private const int TxOutboxCapacity = 64;
        private const int RxInboxCapacity = 128;

        internal sealed class TxPacket
        {
            public int RadioId;
            public ushort Sequence;
            public byte Flags;
            public ushort Length;
            public readonly byte[] Buffer = new byte[VoiceNative.MaxMusicPacketBytes];
        }

        private sealed class RxPacket
        {
            public int RadioId;
            public ushort Sequence;
            public byte Flags;
            public int Length;
            public readonly byte[] Buffer = new byte[VoiceNative.MaxMusicPacketBytes];
        }

        private readonly Action<int, float[], int, bool, bool> _onDecoded;
        // 6 seconds at 48 kHz stereo (576,000 floats -> 1,048,576 power-of-two ring) fits RadioPlayback's 4 s lookahead.
        private readonly SpscFloatRing _txRing = new SpscFloatRing(VoiceNative.SampleRate * VoiceNative.StereoChannels * 6);
        private readonly object _tapLock = new object();
        private int _resamplerRate = VoiceNative.SampleRate;
        private double _resamplePhase;
        private float _lastL;
        private float _lastR;
        private float[] _resampleScratch = new float[8192];
        private int _tapRadioId;
        private int _pendingDiscontinuity = 1;
        private int _pendingEndRadioId;
        private int _pendingRxReset;

        private readonly object _txOutLock = new object();
        private readonly Queue<TxPacket> _txOutQueue = new Queue<TxPacket>(TxOutboxCapacity);
        private readonly Stack<TxPacket> _txPool = new Stack<TxPacket>(TxOutboxCapacity);

        private readonly object _rxInLock = new object();
        private readonly Queue<RxPacket> _rxInQueue = new Queue<RxPacket>(RxInboxCapacity);
        private readonly Stack<RxPacket> _rxPool = new Stack<RxPacket>(RxInboxCapacity);

        private readonly float[] _txPcm1920 = new float[VoiceNative.StereoFrameFloats];
        private readonly byte[] _encodeScratch = new byte[VoiceNative.MaxMusicPacketBytes];
        private readonly float[] _rxPcm1920 = new float[VoiceNative.StereoFrameFloats];

        private readonly AutoResetEvent _wake = new AutoResetEvent(false);
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private double _testClockMs = -1.0;

        private bool _txActive;
        private bool _txForceDiscontinuity;
        private double _nextTxMs;
        private int _txSequence;

        private bool _rxHasSeq;
        private int _rxRadioId;
        private ushort _rxLastSeq;

        private volatile bool _running;
        private volatile bool _disposed;
        private bool _threadStarted;
        private int _cleanedUp;
        private Thread _thread;
        private IntPtr _encoder;
        private IntPtr _decoder;

        public string CodecError { get; private set; } = "";
        public bool Ready => _encoder != IntPtr.Zero && _decoder != IntPtr.Zero;

        public RadioAudioWorker(Action<int, float[], int, bool, bool> onDecoded, string explicitNativeDir = null)
        {
            _onDecoded = onDecoded;
            for (int i = 0; i < TxOutboxCapacity; i++) _txPool.Push(new TxPacket());
            for (int i = 0; i < RxInboxCapacity; i++) _rxPool.Push(new RxPacket());

            VoiceNative.EnsureLoaded(explicitNativeDir);
            if (!VoiceNative.CreateStereoMusicEncoder(out _encoder, out string encErr))
                CodecError = encErr;
            if (!VoiceNative.CreateStereoDecoder(out _decoder, out string decErr) && CodecError.Length == 0)
                CodecError = decErr;
        }

        public void Start()
        {
            if (_disposed || _running || _thread != null) return;
            _running = true;
            _threadStarted = true;
            _thread = new Thread(WorkerLoop)
            {
                Name = "CoopRadioAudioWorker",
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal,
            };
            _thread.Start();
        }

        public void SubmitHostTap(int radioId, float[] stereoPcm, int frameCount, int sampleRate, long sampleClock)
        {
            _ = sampleClock;
            if (_disposed || stereoPcm == null || frameCount <= 0 || stereoPcm.Length < frameCount * VoiceNative.StereoChannels)
                return;
            if (sampleRate < 8000 || sampleRate > 192000)
                sampleRate = VoiceNative.SampleRate;

            lock (_tapLock)
            {
                if (_disposed) return;
                if (_tapRadioId != 0 && radioId != _tapRadioId)
                {
                    _txRing.RequestClear();
                    ResetResamplerState();
                    Volatile.Write(ref _pendingDiscontinuity, 1);
                }
                _tapRadioId = radioId;
                Volatile.Write(ref _pendingEndRadioId, 0);

                if (sampleRate != _resamplerRate)
                {
                    _resamplerRate = sampleRate;
                    ResetResamplerState();
                }

                if (sampleRate == VoiceNative.SampleRate)
                {
                    int needed = frameCount * VoiceNative.StereoChannels;
                    EnsureResampleScratch(needed);
                    for (int i = 0; i < needed; i++)
                        _resampleScratch[i] = Sanitize(stereoPcm[i]);
                    _txRing.Write(_resampleScratch, 0, needed);
                }
                else
                {
                    int maxOutFrames = (int)Math.Ceiling(frameCount * (double)VoiceNative.SampleRate / sampleRate) + 8;
                    int neededFloats = maxOutFrames * VoiceNative.StereoChannels;
                    EnsureResampleScratch(neededFloats);
                    int outFrames = ResampleStereo(stereoPcm, frameCount, sampleRate, _resampleScratch, maxOutFrames);
                    if (outFrames > 0)
                        _txRing.Write(_resampleScratch, 0, outFrames * VoiceNative.StereoChannels);
                }
            }
            SignalWorker();
        }

        public void FlushHostTap(bool sendEndMarker)
        {
            if (_disposed) return;
            lock (_tapLock)
            {
                if (_disposed) return;
                ResetResamplerState();
                _txRing.RequestClear();
                Volatile.Write(ref _pendingDiscontinuity, 1);
                if (sendEndMarker && _tapRadioId != 0)
                    Volatile.Write(ref _pendingEndRadioId, _tapRadioId);
            }
            SignalWorker();
        }

        public bool TryDequeueTx(out TxPacket packet)
        {
            lock (_txOutLock)
            {
                if (_txOutQueue.Count > 0)
                {
                    packet = _txOutQueue.Dequeue();
                    return true;
                }
            }
            packet = null;
            return false;
        }

        public void RecycleTxPacket(TxPacket packet)
        {
            if (packet == null) return;
            lock (_txOutLock)
            {
                if (_txPool.Count < TxOutboxCapacity)
                    _txPool.Push(packet);
            }
        }

        public void EnqueueRx(int radioId, ushort sequence, byte flags, byte[] payload, int length)
        {
            if (_disposed) return;
            int clamped = length < 0 ? 0 : (length > VoiceNative.MaxMusicPacketBytes ? VoiceNative.MaxMusicPacketBytes : length);
            if (clamped > 0 && (payload == null || payload.Length < clamped)) return;

            lock (_rxInLock)
            {
                if (_rxInQueue.Count >= RxInboxCapacity)
                {
                    RxPacket dropped = _rxInQueue.Dequeue();
                    _rxPool.Push(dropped);
                }
                RxPacket pkt = _rxPool.Count > 0 ? _rxPool.Pop() : new RxPacket();
                pkt.RadioId = radioId;
                pkt.Sequence = sequence;
                pkt.Flags = flags;
                pkt.Length = clamped;
                if (clamped > 0)
                    Buffer.BlockCopy(payload, 0, pkt.Buffer, 0, clamped);
                _rxInQueue.Enqueue(pkt);
            }
            SignalWorker();
        }

        public void ResetStreams()
        {
            lock (_tapLock)
            {
                ResetResamplerState();
                _tapRadioId = 0;
                _txRing.RequestClear();
                Volatile.Write(ref _pendingDiscontinuity, 1);
                Volatile.Write(ref _pendingEndRadioId, 0);
            }
            lock (_txOutLock)
            {
                while (_txOutQueue.Count > 0)
                    RecycleTxPacketLocked(_txOutQueue.Dequeue());
            }
            lock (_rxInLock)
            {
                while (_rxInQueue.Count > 0)
                    if (_rxPool.Count < RxInboxCapacity) _rxPool.Push(_rxInQueue.Dequeue());
                    else _rxInQueue.Dequeue();
                Volatile.Write(ref _pendingRxReset, 1);
            }
            SignalWorker();
        }

        internal void StepOnceForTest(double advanceMs = 0.0)
        {
            if (_testClockMs < 0.0)
                _testClockMs = Math.Floor(_clock.Elapsed.TotalMilliseconds);
            if (advanceMs > 0.0)
                _testClockMs += advanceMs;
            ProcessTx(_testClockMs);
            ProcessRx();
        }

        private void SignalWorker()
        {
            if (!_running) return;
            try { _wake.Set(); }
            catch (ObjectDisposedException) { } // worker may have exited after the flag check
        }

        private void WorkerLoop()
        {
            try
            {
                while (_running)
                {
                    _wake.WaitOne(5);
                    if (!_running) break;
                    double nowMs = _clock.Elapsed.TotalMilliseconds;
                    ProcessTx(nowMs);
                    ProcessRx();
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

        private void ProcessTx(double nowMs)
        {
            if (_txRing.ConsumeClearIfRequested())
                _txActive = false;

            if (Interlocked.Exchange(ref _pendingDiscontinuity, 0) != 0)
            {
                _txForceDiscontinuity = true;
                _txActive = false;
            }

            int endRadioId = Interlocked.Exchange(ref _pendingEndRadioId, 0);
            if (endRadioId != 0)
            {
                _txActive = false;
                _txForceDiscontinuity = true;
                EnqueueTxPacket(endRadioId, unchecked((ushort)_txSequence++),
                    (byte)(RadioAudioFlags.EndOfStream | RadioAudioFlags.Discontinuity), null, 0);
            }

            if (_encoder == IntPtr.Zero) return;

            while (_txRing.AvailableToRead >= VoiceNative.StereoFrameFloats)
            {
                if (!_txActive)
                {
                    if (_txForceDiscontinuity)
                        VoiceNative.ResetEncoder(_encoder);
                    _txActive = true;
                    _nextTxMs = nowMs - PrimeLeadMs;
                }
                if (nowMs + 1e-6 < _nextTxMs) break;
                if (nowMs - _nextTxMs > 120.0)
                    _nextTxMs = nowMs - 40.0;

                int read = _txRing.Read(_txPcm1920, 0, VoiceNative.StereoFrameFloats);
                if (read < VoiceNative.StereoFrameFloats) break;

                int encoded = VoiceNative.EncodeStereoFloat(_encoder, _txPcm1920, _encodeScratch, VoiceNative.MaxMusicPacketBytes);
                if (encoded > 0)
                {
                    byte flags = _txForceDiscontinuity ? (byte)RadioAudioFlags.Discontinuity : (byte)RadioAudioFlags.None;
                    _txForceDiscontinuity = false;
                    int radioId = Volatile.Read(ref _tapRadioId);
                    EnqueueTxPacket(radioId, unchecked((ushort)_txSequence++), flags, _encodeScratch, encoded);
                }
                _nextTxMs += FrameDurationMs;
            }

            if (_txActive && _txRing.AvailableToRead < VoiceNative.StereoFrameFloats && nowMs - _nextTxMs > 200.0)
            {
                _txActive = false;
                _txForceDiscontinuity = true;
            }
        }

        private void ProcessRx()
        {
            if (Interlocked.Exchange(ref _pendingRxReset, 0) != 0)
            {
                _rxHasSeq = false;
                _rxRadioId = 0;
                if (_decoder != IntPtr.Zero)
                    VoiceNative.ResetDecoder(_decoder);
            }

            for (int processed = 0; processed < 32; processed++)
            {
                RxPacket pkt;
                lock (_rxInLock)
                {
                    if (_rxInQueue.Count == 0) break;
                    pkt = _rxInQueue.Dequeue();
                }

                try
                {
                    DecodeRxPacket(pkt);
                }
                finally
                {
                    lock (_rxInLock)
                    {
                        if (_rxPool.Count < RxInboxCapacity)
                            _rxPool.Push(pkt);
                    }
                }
            }
        }

        private void DecodeRxPacket(RxPacket pkt)
        {
            if (_decoder == IntPtr.Zero) return;
            if ((pkt.Flags & (byte)RadioAudioFlags.EndOfStream) != 0)
            {
                _rxHasSeq = false;
                _rxRadioId = pkt.RadioId;
                VoiceNative.ResetDecoder(_decoder);
                _onDecoded?.Invoke(pkt.RadioId, null, 0, true, true);
                return;
            }
            if (pkt.Length <= 0) return;

            bool discont = !_rxHasSeq || pkt.RadioId != _rxRadioId ||
                           (pkt.Flags & (byte)RadioAudioFlags.Discontinuity) != 0;
            if (!discont)
            {
                short delta = unchecked((short)(pkt.Sequence - (ushort)(_rxLastSeq + 1)));
                if (delta < 0) return;
                if (delta > 2)
                {
                    discont = true;
                }
                else if (delta == 1)
                {
                    EmitRecoveredFrame(pkt.RadioId, pkt.Buffer, pkt.Length);
                }
                else if (delta == 2)
                {
                    int plcFrames = VoiceNative.DecodeStereoPlc(_decoder, _rxPcm1920);
                    if (plcFrames == VoiceNative.FrameSamples)
                        _onDecoded?.Invoke(pkt.RadioId, _rxPcm1920, VoiceNative.FrameSamples, false, false);
                    EmitRecoveredFrame(pkt.RadioId, pkt.Buffer, pkt.Length);
                }
            }

            if (discont)
                VoiceNative.ResetDecoder(_decoder);

            int decoded = VoiceNative.DecodeStereoFloat(_decoder, pkt.Buffer, pkt.Length, _rxPcm1920, false);
            if (decoded == VoiceNative.FrameSamples)
            {
                _rxHasSeq = true;
                _rxRadioId = pkt.RadioId;
                _rxLastSeq = pkt.Sequence;
                _onDecoded?.Invoke(pkt.RadioId, _rxPcm1920, VoiceNative.FrameSamples, discont, false);
            }
        }

        private void EmitRecoveredFrame(int radioId, byte[] packetBytes, int length)
        {
            int fec = VoiceNative.DecodeStereoFloat(_decoder, packetBytes, length, _rxPcm1920, true);
            if (fec != VoiceNative.FrameSamples)
                fec = VoiceNative.DecodeStereoPlc(_decoder, _rxPcm1920);
            if (fec == VoiceNative.FrameSamples)
                _onDecoded?.Invoke(radioId, _rxPcm1920, VoiceNative.FrameSamples, false, false);
        }

        private void EnqueueTxPacket(int radioId, ushort seq, byte flags, byte[] payload, int length)
        {
            lock (_txOutLock)
            {
                if (_txOutQueue.Count >= TxOutboxCapacity)
                    RecycleTxPacketLocked(_txOutQueue.Dequeue());
                TxPacket pkt = _txPool.Count > 0 ? _txPool.Pop() : new TxPacket();
                pkt.RadioId = radioId;
                pkt.Sequence = seq;
                pkt.Flags = flags;
                pkt.Length = (ushort)length;
                if (length > 0 && payload != null)
                    Buffer.BlockCopy(payload, 0, pkt.Buffer, 0, length);
                _txOutQueue.Enqueue(pkt);
            }
        }

        private void RecycleTxPacketLocked(TxPacket pkt)
        {
            if (pkt != null && _txPool.Count < TxOutboxCapacity)
                _txPool.Push(pkt);
        }

        private void ResetResamplerState()
        {
            _resamplePhase = 0.0;
            _lastL = 0f;
            _lastR = 0f;
        }

        private void EnsureResampleScratch(int needed)
        {
            if (_resampleScratch.Length >= needed) return;
            int cap = _resampleScratch.Length;
            while (cap < needed) cap <<= 1;
            _resampleScratch = new float[cap];
        }

        private int ResampleStereo(float[] src, int srcFrames, int srcRate, float[] dst, int maxOutFrames)
        {
            double step = (double)srcRate / VoiceNative.SampleRate;
            int outFrames = 0;

            while (outFrames < maxOutFrames)
            {
                double pos = _resamplePhase;
                if (pos < 0.0)
                {
                    float firstL = Sanitize(src[0]);
                    float firstR = Sanitize(src[1]);
                    float t = (float)(1.0 + pos);
                    int o = outFrames * 2;
                    dst[o] = _lastL + (firstL - _lastL) * t;
                    dst[o + 1] = _lastR + (firstR - _lastR) * t;
                    outFrames++;
                    _resamplePhase = pos + step;
                    continue;
                }

                int idx = (int)pos;
                if (idx >= srcFrames - 1) break;

                int i0 = idx * 2;
                int i1 = (idx + 1) * 2;
                float frac = (float)(pos - idx);
                int outOff = outFrames * 2;
                float s0L = Sanitize(src[i0]);
                float s0R = Sanitize(src[i0 + 1]);
                float s1L = Sanitize(src[i1]);
                float s1R = Sanitize(src[i1 + 1]);
                dst[outOff] = s0L + (s1L - s0L) * frac;
                dst[outOff + 1] = s0R + (s1R - s0R) * frac;
                outFrames++;
                _resamplePhase = pos + step;
            }

            int consumed;
            if (_resamplePhase < 0.0)
                consumed = 0;
            else
            {
                int idxAfter = (int)_resamplePhase;
                consumed = idxAfter >= srcFrames - 1 ? srcFrames : idxAfter;
            }

            if (consumed > 0)
            {
                _resamplePhase -= consumed;
                int lastOff = (consumed - 1) * 2;
                _lastL = Sanitize(src[lastOff]);
                _lastR = Sanitize(src[lastOff + 1]);
            }

            return outFrames;
        }

        private static float Sanitize(float x) => (float.IsNaN(x) || float.IsInfinity(x)) ? 0f : x;

        private void CleanupNativeAndWake()
        {
            if (Interlocked.Exchange(ref _cleanedUp, 1) != 0) return;

            IntPtr enc = Interlocked.Exchange(ref _encoder, IntPtr.Zero);
            if (enc != IntPtr.Zero) VoiceNative.DestroyEncoder(enc);

            IntPtr dec = Interlocked.Exchange(ref _decoder, IntPtr.Zero);
            if (dec != IntPtr.Zero) VoiceNative.DestroyDecoder(dec);

            try { _wake.Close(); } catch { }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _running = false;
            try { _wake.Set(); } catch { }

            if (_thread != null && _thread.IsAlive && !ReferenceEquals(_thread, Thread.CurrentThread))
                _thread.Join(250);
            _thread = null;

            if (!_threadStarted)
                CleanupNativeAndWake();
        }
    }
}
