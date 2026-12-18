using System;
using System.Threading;

namespace SailwindCoop.Voice
{
    /// <summary>
    /// Single-producer / single-consumer lock-free float ring buffer using absolute sample positions
    /// with explicit <see cref="Volatile"/> fencing (safe on net46/Unity Mono and FMOD audio threads).
    /// </summary>
    internal sealed class SpscFloatRing
    {
        private readonly float[] _buf;
        private readonly int _mask;
        // Only array accesses wrap. Absolute positions order concurrent clears even across a lap.
        private long _writePosition;
        private long _readPosition;
        private long _clearTarget = -1;

        // Producer-only stateful downmix tracking (used exclusively by WriteInterleavedToMono / ClearDirect / ResetDownmix).
        private int _dmixChannels;
        private bool _dmixPrimed;
        private int _stereoMode; // 0 = Normal (0.5, 0.5), 1 = LeftOnly (1, 0), 2 = RightOnly (0, 1), 3 = AntiPhase (0.5, -0.5)
        private double _emaE0;
        private double _emaE1;
        private double _emaDot;
        private float _curW0 = 0.5f;
        private float _curW1 = 0.5f;
        private double[] _emaMulti;
        private double[] _chunkMultiScratch;
        private float[] _curMultiW;
        private ulong _multiActiveMask;
        private int _multiActiveCount;

        public int Capacity => _buf.Length - 1;

        public SpscFloatRing(int minCapacity)
        {
            int cap = 256;
            while (cap - 1 < minCapacity) cap <<= 1;
            _buf = new float[cap];
            _mask = cap - 1;
        }

        public int RawReadIndex => (int)(Volatile.Read(ref _readPosition) & _mask);

        public int AvailableToRead
        {
            get
            {
                long target = Volatile.Read(ref _clearTarget);
                long read = Volatile.Read(ref _readPosition);
                long write = Volatile.Read(ref _writePosition);
                return (int)Math.Min(Capacity, write - Math.Max(read, target));
            }
        }

        public int AvailableToWrite
        {
            get
            {
                long read = Volatile.Read(ref _readPosition);
                return Capacity - (int)Math.Min(Capacity, Volatile.Read(ref _writePosition) - read);
            }
        }

        /// <summary>Drop samples queued at this call, never later writes. Multiple callers may request a clear.</summary>
        public void RequestClear()
        {
            long target = Volatile.Read(ref _writePosition);
            long pending = Volatile.Read(ref _clearTarget);
            while (pending < target)
            {
                long observed = Interlocked.CompareExchange(ref _clearTarget, target, pending);
                if (observed == pending) return;
                pending = observed;
            }
        }

        /// <summary>Applies any pending clear watermark; must only be called by the consumer thread.</summary>
        public bool ConsumeClearIfRequested()
        {
            long target = Interlocked.Exchange(ref _clearTarget, -1);
            // A publisher may have been delayed until after this consumer passed its target.
            if (target < Volatile.Read(ref _readPosition)) return false;
            Volatile.Write(ref _readPosition, target);
            return true;
        }

        /// <summary>Clears immediately; call only while producer and consumer are idle or single-threaded.</summary>
        public void ClearDirect()
        {
            Volatile.Write(ref _clearTarget, -1L);
            Volatile.Write(ref _readPosition, Volatile.Read(ref _writePosition));
            ResetDownmix();
        }

        /// <summary>Producer-only reset of stateful multi-channel downmixer state.</summary>
        public void ResetDownmix()
        {
            _dmixChannels = 0;
            _dmixPrimed = false;
            _stereoMode = 0;
            _emaE0 = 0.0;
            _emaE1 = 0.0;
            _emaDot = 0.0;
            _curW0 = 0.5f;
            _curW1 = 0.5f;
            _multiActiveMask = 0UL;
            _multiActiveCount = 0;
            if (_emaMulti != null) Array.Clear(_emaMulti, 0, _emaMulti.Length);
            if (_curMultiW != null) Array.Clear(_curMultiW, 0, _curMultiW.Length);
        }

        /// <summary>Producer-only write of mono samples.</summary>
        public int Write(float[] src, int offset, int count)
        {
            if (src == null || count <= 0) return 0;
            long write = Volatile.Read(ref _writePosition);
            int w = (int)(write & _mask);
            int free = Capacity - (int)(write - Volatile.Read(ref _readPosition));
            int toWrite = count < free ? count : free;
            if (toWrite <= 0) return 0;

            int first = _buf.Length - w;
            if (first > toWrite) first = toWrite;
            Array.Copy(src, offset, _buf, w, first);
            int second = toWrite - first;
            if (second > 0) Array.Copy(src, offset + first, _buf, 0, second);

            int idx = w;
            for (int i = 0; i < toWrite; i++)
            {
                float s = _buf[idx];
                if (float.IsNaN(s) || float.IsInfinity(s)) _buf[idx] = 0f;
                idx = (idx + 1) & _mask;
            }

            Volatile.Write(ref _writePosition, write + toWrite);
            return toWrite;
        }

        /// <summary>Producer-only downmix (stereo/multichannel -> mono) directly into the ring using EMA hysteresis and slewed weights.</summary>
        public int WriteInterleavedToMono(float[] src, int srcFrames, int channels)
        {
            if (src == null || srcFrames <= 0 || channels <= 0) return 0;
            if (channels == 1) return Write(src, 0, srcFrames);

            long write = Volatile.Read(ref _writePosition);
            int w = (int)(write & _mask);
            int free = Capacity - (int)(write - Volatile.Read(ref _readPosition));
            int toWrite = srcFrames < free ? srcFrames : free;
            if (toWrite <= 0) return 0;

            if (channels != _dmixChannels)
            {
                ResetDownmix();
                _dmixChannels = channels;
            }

            int idx = w;
            if (channels == 2)
            {
                double chunkE0 = 0.0;
                double chunkE1 = 0.0;
                double chunkDot = 0.0;
                for (int f = 0; f < toWrite; f++)
                {
                    int off = f * 2;
                    float s0 = ClampEnergySample(src[off]);
                    float s1 = ClampEnergySample(src[off + 1]);
                    chunkE0 += s0 * s0;
                    chunkE1 += s1 * s1;
                    chunkDot += s0 * s1;
                }

                double meanE0 = chunkE0 / toWrite;
                double meanE1 = chunkE1 / toWrite;
                double meanDot = chunkDot / toWrite;
                double meanTotal = meanE0 + meanE1;

                if (!_dmixPrimed)
                {
                    if (meanTotal > 1e-9)
                    {
                        _emaE0 = meanE0;
                        _emaE1 = meanE1;
                        _emaDot = meanDot;
                        _stereoMode = ClassifyStereoInitial(_emaE0, _emaE1, _emaDot);
                        StereoModeWeights(_stereoMode, out _curW0, out _curW1);
                        _dmixPrimed = true;
                    }
                }
                else
                {
                    if (meanTotal > 1e-8)
                    {
                        double alpha = 1.0 - Math.Exp(-toWrite / 12000.0);
                        _emaE0 += (meanE0 - _emaE0) * alpha;
                        _emaE1 += (meanE1 - _emaE1) * alpha;
                        _emaDot += (meanDot - _emaDot) * alpha;
                    }

                    if (_emaE0 + _emaE1 > 2e-6)
                    {
                        switch (_stereoMode)
                        {
                            case 1:
                                if (_emaE1 > _emaE0 * 0.08)
                                    _stereoMode = _emaE0 < _emaE1 * 0.015 ? 2
                                        : (_emaE0 > 0.0 && _emaE1 > 0.0 && _emaDot < -0.65 * Math.Sqrt(_emaE0 * _emaE1) ? 3 : 0);
                                break;
                            case 2:
                                if (_emaE0 > _emaE1 * 0.08)
                                    _stereoMode = _emaE1 < _emaE0 * 0.015 ? 1
                                        : (_emaE0 > 0.0 && _emaE1 > 0.0 && _emaDot < -0.65 * Math.Sqrt(_emaE0 * _emaE1) ? 3 : 0);
                                break;
                            case 3:
                                if (_emaE1 < _emaE0 * 0.015) _stereoMode = 1;
                                else if (_emaE0 < _emaE1 * 0.015) _stereoMode = 2;
                                else if (_emaE0 > 0.0 && _emaE1 > 0.0 && _emaDot > -0.25 * Math.Sqrt(_emaE0 * _emaE1)) _stereoMode = 0;
                                break;
                            default:
                                if (_emaE1 < _emaE0 * 0.015) _stereoMode = 1;
                                else if (_emaE0 < _emaE1 * 0.015) _stereoMode = 2;
                                else if (_emaE0 > 0.0 && _emaE1 > 0.0 && _emaDot < -0.65 * Math.Sqrt(_emaE0 * _emaE1)) _stereoMode = 3;
                                break;
                        }
                    }
                }

                StereoModeWeights(_stereoMode, out float targetW0, out float targetW1);
                for (int f = 0; f < toWrite; f++)
                {
                    _curW0 += (targetW0 - _curW0) * 0.004f;
                    _curW1 += (targetW1 - _curW1) * 0.004f;
                    int off = f * 2;
                    float s0 = SanitizeFinite(src[off]);
                    float s1 = SanitizeFinite(src[off + 1]);
                    _buf[idx] = SanitizeFinite(s0 * _curW0 + s1 * _curW1);
                    idx = (idx + 1) & _mask;
                }
                Volatile.Write(ref _writePosition, write + toWrite);
                return toWrite;
            }

            if (channels > 64)
            {
                float invCh = 1f / channels;
                for (int f = 0; f < toWrite; f++)
                {
                    int baseOff = f * channels;
                    float sum = 0f;
                    for (int c = 0; c < channels; c++)
                        sum += SanitizeFinite(src[baseOff + c]);
                    _buf[idx] = SanitizeFinite(sum * invCh);
                    idx = (idx + 1) & _mask;
                }
                Volatile.Write(ref _writePosition, write + toWrite);
                return toWrite;
            }

            if (_emaMulti == null || _emaMulti.Length != channels)
            {
                _emaMulti = new double[channels];
                _chunkMultiScratch = new double[channels];
                _curMultiW = new float[channels];
            }

            double chunkSum = 0.0;
            for (int c = 0; c < channels; c++)
            {
                double ec = 0.0;
                for (int f = 0; f < toWrite; f++)
                {
                    float s = ClampEnergySample(src[f * channels + c]);
                    ec += s * s;
                }
                double meanEc = ec / toWrite;
                _chunkMultiScratch[c] = meanEc;
                chunkSum += meanEc;
            }

            bool justPrimed = false;
            if (!_dmixPrimed)
            {
                if (chunkSum > 1e-9)
                {
                    for (int c = 0; c < channels; c++)
                        _emaMulti[c] = _chunkMultiScratch[c];
                    _dmixPrimed = true;
                    justPrimed = true;
                }
            }
            else if (chunkSum > 1e-8)
            {
                double alpha = 1.0 - Math.Exp(-toWrite / 12000.0);
                for (int c = 0; c < channels; c++)
                    _emaMulti[c] += (_chunkMultiScratch[c] - _emaMulti[c]) * alpha;
            }

            double maxEma = 0.0;
            int bestChan = 0;
            for (int c = 0; c < channels; c++)
            {
                if (_emaMulti[c] > maxEma)
                {
                    maxEma = _emaMulti[c];
                    bestChan = c;
                }
            }

            if (!_dmixPrimed || maxEma < 1e-9)
            {
                float invCh = 1f / channels;
                for (int f = 0; f < toWrite; f++)
                {
                    int baseOff = f * channels;
                    float sum = 0f;
                    for (int c = 0; c < channels; c++)
                        sum += SanitizeFinite(src[baseOff + c]);
                    _buf[idx] = SanitizeFinite(sum * invCh);
                    idx = (idx + 1) & _mask;
                }
            }
            else
            {
                bool needWeightSnap = justPrimed || _multiActiveCount == 0;
                if (maxEma > 2e-6 || _multiActiveCount == 0)
                {
                    ulong nextMask = 0UL;
                    int nextCount = 0;
                    for (int c = 0; c < channels; c++)
                    {
                        bool wasActive = (_multiActiveMask & (1UL << c)) != 0UL;
                        double thresh = wasActive ? maxEma * 0.015 : maxEma * 0.05;
                        if (_emaMulti[c] >= thresh)
                        {
                            nextMask |= 1UL << c;
                            nextCount++;
                        }
                    }
                    if (nextCount == 0)
                    {
                        nextMask = 1UL << bestChan;
                        nextCount = 1;
                    }
                    _multiActiveMask = nextMask;
                    _multiActiveCount = nextCount;
                }

                float targetActiveW = 1f / _multiActiveCount;
                if (needWeightSnap)
                {
                    for (int c = 0; c < channels; c++)
                        _curMultiW[c] = ((_multiActiveMask & (1UL << c)) != 0UL) ? targetActiveW : 0f;
                }

                for (int f = 0; f < toWrite; f++)
                {
                    int baseOff = f * channels;
                    float sum = 0f;
                    for (int c = 0; c < channels; c++)
                    {
                        float targetWc = ((_multiActiveMask & (1UL << c)) != 0UL) ? targetActiveW : 0f;
                        float cw = _curMultiW[c];
                        if (cw < targetWc)
                        {
                            cw += 0.004f;
                            if (cw > targetWc) cw = targetWc;
                            _curMultiW[c] = cw;
                        }
                        else if (cw > targetWc)
                        {
                            cw -= 0.004f;
                            if (cw < targetWc) cw = targetWc;
                            _curMultiW[c] = cw;
                        }
                        if (cw != 0f)
                            sum += SanitizeFinite(src[baseOff + c]) * cw;
                    }
                    _buf[idx] = SanitizeFinite(sum);
                    idx = (idx + 1) & _mask;
                }
            }

            Volatile.Write(ref _writePosition, write + toWrite);
            return toWrite;
        }

        private static int ClassifyStereoInitial(double e0, double e1, double dot)
        {
            if (e1 < e0 * 0.02) return 1;
            if (e0 < e1 * 0.02) return 2;
            if (e0 > 0.0 && e1 > 0.0 && dot < -0.65 * Math.Sqrt(e0 * e1)) return 3;
            return 0;
        }

        private static void StereoModeWeights(int mode, out float w0, out float w1)
        {
            switch (mode)
            {
                case 1: w0 = 1.0f; w1 = 0.0f; break;
                case 2: w0 = 0.0f; w1 = 1.0f; break;
                case 3: w0 = 0.5f; w1 = -0.5f; break;
                default: w0 = 0.5f; w1 = 0.5f; break;
            }
        }

        private static float SanitizeFinite(float s)
            => (float.IsNaN(s) || float.IsInfinity(s)) ? 0f : s;

        private static float ClampEnergySample(float s)
            => !(s >= -8f && s <= 8f) ? (float.IsNaN(s) ? 0f : (s > 8f ? 8f : -8f)) : s;

        /// <summary>Consumer-only read of up to <paramref name="count"/> samples.</summary>
        public int Read(float[] dst, int offset, int count)
        {
            ConsumeClearIfRequested();
            if (dst == null || count <= 0) return 0;
            long read = Volatile.Read(ref _readPosition);
            long write = Volatile.Read(ref _writePosition);
            int r = (int)(read & _mask);
            int avail = (int)(write - read);
            int toRead = count < avail ? count : avail;
            if (toRead <= 0) return 0;

            int first = _buf.Length - r;
            if (first > toRead) first = toRead;
            Array.Copy(_buf, r, dst, offset, first);
            int second = toRead - first;
            if (second > 0) Array.Copy(_buf, 0, dst, offset + first, second);

            Volatile.Write(ref _readPosition, read + toRead);
            return toRead;
        }

        /// <summary>Consumer-only discard leaving at most <paramref name="keepSamples"/> newest samples.</summary>
        public int TrimTo(int keepSamples)
        {
            ConsumeClearIfRequested();
            if (keepSamples < 0) keepSamples = 0;
            long read = Volatile.Read(ref _readPosition);
            int avail = (int)(Volatile.Read(ref _writePosition) - read);
            if (avail <= keepSamples) return 0;
            int drop = avail - keepSamples;
            Volatile.Write(ref _readPosition, read + drop);
            return drop;
        }

        /// <summary>
        /// Consumer-only interpolated read supporting subtle clock-drift pitchless stretch (<paramref name="step"/>
        /// near 1.0f, e.g. 0.995f .. 1.005f). When <paramref name="drainTail"/> is true, consumes the final
        /// remaining sample cleanly at burst end instead of leaving 1 stranded sample.
        /// </summary>
        public int ReadResampled(float[] dst, int offset, int count, float step, ref float fracPos, bool drainTail = false)
        {
            if (ConsumeClearIfRequested())
                fracPos = 0f;
            if (dst == null || count <= 0) return 0;

            long read = Volatile.Read(ref _readPosition);
            long write = Volatile.Read(ref _writePosition);
            int r = (int)(read & _mask);
            int avail = (int)(write - read);
            if (avail <= 0)
            {
                fracPos = 0f;
                return 0;
            }

            if (!(step > 0.5f && step < 2.0f)) step = 1f;
            if (!(fracPos >= 0f && fracPos < 16f)) fracPos = 0f;

            if (Math.Abs(step - 1f) < 0.0001f && Math.Abs(fracPos) < 0.0001f)
            {
                fracPos = 0f;
                int direct = count < avail ? count : avail;
                int first = _buf.Length - r;
                if (first > direct) first = direct;
                Array.Copy(_buf, r, dst, offset, first);
                int second = direct - first;
                if (second > 0) Array.Copy(_buf, 0, dst, offset + first, second);
                Volatile.Write(ref _readPosition, read + direct);
                return direct;
            }

            int produced = 0;
            while (produced < count && avail > 0)
            {
                int i0 = (int)fracPos;
                if (i0 >= avail) break;

                float s0 = _buf[(r + i0) & _mask];
                float sample;
                if (i0 + 1 < avail)
                {
                    float s1 = _buf[(r + i0 + 1) & _mask];
                    float alpha = fracPos - i0;
                    sample = s0 + (s1 - s0) * alpha;
                }
                else
                {
                    if (!drainTail) break;
                    sample = s0;
                }

                dst[offset + produced++] = sample;
                fracPos += step;
                int advance = (int)fracPos;
                if (advance > 0)
                {
                    if (advance > avail) advance = avail;
                    r = (r + advance) & _mask;
                    avail -= advance;
                    fracPos -= advance;
                }
            }

            if (avail == 0) fracPos = 0f;
            Volatile.Write(ref _readPosition, write - avail);
            return produced;
        }
    }

    /// <summary>First-order IIR high-pass filter for rumble (80 Hz) and Shout horn shaping (220 Hz).</summary>
    internal sealed class OnePoleHighPass
    {
        private float _alpha;
        private float _prevIn;
        private float _prevOut;

        public OnePoleHighPass(float cutoffHz, int sampleRate)
        {
            Configure(cutoffHz, sampleRate);
        }

        public void Configure(float cutoffHz, int sampleRate)
        {
            if (sampleRate <= 0 || cutoffHz <= 0f)
            {
                _alpha = 1f;
                return;
            }
            double dt = 1.0 / sampleRate;
            double rc = 1.0 / (2.0 * Math.PI * cutoffHz);
            _alpha = (float)(rc / (rc + dt));
        }

        public void Reset()
        {
            _prevIn = 0f;
            _prevOut = 0f;
        }

        public void ProcessInPlace(float[] buf, int count)
        {
            if (buf == null || count <= 0) return;
            float a = _alpha;
            float prevIn = (float.IsNaN(_prevIn) || float.IsInfinity(_prevIn)) ? 0f : _prevIn;
            float prevOut = (float.IsNaN(_prevOut) || float.IsInfinity(_prevOut)) ? 0f : _prevOut;
            for (int i = 0; i < count; i++)
            {
                float x = buf[i];
                if (float.IsNaN(x) || float.IsInfinity(x)) x = 0f;
                float y = a * (prevOut + x - prevIn);
                if (float.IsNaN(y) || float.IsInfinity(y)) { y = 0f; prevIn = 0f; prevOut = 0f; }
                else if (y > -1e-20f && y < 1e-20f) y = 0f;
                buf[i] = y;
                prevIn = x;
                prevOut = y;
            }
            _prevIn = prevIn;
            _prevOut = prevOut;
        }

        public float ProcessSample(float x)
        {
            if (float.IsNaN(x) || float.IsInfinity(x)) x = 0f;
            if (float.IsNaN(_prevIn) || float.IsInfinity(_prevIn) || float.IsNaN(_prevOut) || float.IsInfinity(_prevOut))
                Reset();
            float y = _alpha * (_prevOut + x - _prevIn);
            if (float.IsNaN(y) || float.IsInfinity(y))
            {
                Reset();
                return 0f;
            }
            if (y > -1e-20f && y < 1e-20f) y = 0f;
            _prevIn = x;
            _prevOut = y;
            return y;
        }
    }

    /// <summary>First-order IIR low-pass filter used when speaker or listener is underwater (~550 Hz).</summary>
    internal sealed class OnePoleLowPass
    {
        private float _alpha;
        private float _state;

        public OnePoleLowPass(float cutoffHz, int sampleRate)
        {
            Configure(cutoffHz, sampleRate);
        }

        public void Configure(float cutoffHz, int sampleRate)
        {
            if (sampleRate <= 0 || cutoffHz <= 0f)
            {
                _alpha = 1f;
                return;
            }
            double dt = 1.0 / sampleRate;
            double rc = 1.0 / (2.0 * Math.PI * cutoffHz);
            _alpha = (float)(dt / (rc + dt));
        }

        public void Reset() => _state = 0f;

        public void Prime(float sample)
        {
            _state = (float.IsNaN(sample) || float.IsInfinity(sample)) ? 0f : sample;
        }

        public float ProcessSample(float x)
        {
            if (float.IsNaN(x) || float.IsInfinity(x)) x = 0f;
            if (float.IsNaN(_state) || float.IsInfinity(_state)) _state = 0f;
            _state += _alpha * (x - _state);
            if (float.IsNaN(_state) || float.IsInfinity(_state)) _state = 0f;
            else if (_state > -1e-20f && _state < 1e-20f) _state = 0f;
            return _state;
        }
    }

    /// <summary>First-order complementary high-shelf filter (+3.2 dB above 2.2 kHz) for vocal consonant clarity over ocean rumble.</summary>
    internal sealed class OnePoleHighShelf
    {
        private float _alpha;
        private float _boost;
        private float _lpState;

        public OnePoleHighShelf(float cornerHz, float boostLinear, int sampleRate)
        {
            Configure(cornerHz, boostLinear, sampleRate);
        }

        public void Configure(float cornerHz, float boostLinear, int sampleRate)
        {
            _boost = (float.IsNaN(boostLinear) || float.IsInfinity(boostLinear) || boostLinear < 0f) ? 0f : (boostLinear > 2f ? 2f : boostLinear);
            if (sampleRate <= 0 || cornerHz <= 0f)
            {
                _alpha = 1f;
                return;
            }
            double dt = 1.0 / sampleRate;
            double rc = 1.0 / (2.0 * Math.PI * cornerHz);
            _alpha = (float)(dt / (rc + dt));
        }

        public void Reset() => _lpState = 0f;

        public void ProcessInPlace(float[] buf, int count)
        {
            if (buf == null || count <= 0) return;
            float a = _alpha;
            float b = _boost;
            float lp = (float.IsNaN(_lpState) || float.IsInfinity(_lpState)) ? 0f : _lpState;
            for (int i = 0; i < count; i++)
            {
                float x = buf[i];
                if (!(x >= -8f && x <= 8f))
                    x = float.IsNaN(x) ? 0f : (x > 8f ? 8f : -8f);
                lp += a * (x - lp);
                if (float.IsNaN(lp) || float.IsInfinity(lp)) lp = 0f;
                else if (lp > -1e-20f && lp < 1e-20f) lp = 0f;
                float y = x + b * (x - lp);
                if (float.IsNaN(y) || float.IsInfinity(y)) y = 0f;
                buf[i] = y;
            }
            _lpState = lp;
        }
    }

    /// <summary>
    /// Exact 960-sample (20 ms) dry delay line matched to Xiph RNNoise v0.2's total synthesis latency
    /// (480-sample STFT overlap-add + 480-sample <c>delayed_X</c> lookahead) and internal 60 Hz 2nd-order HPF biquad,
    /// preserving unvoiced consonant onsets and breath tails without comb-filter phase cancellation.
    /// </summary>
    internal sealed class RnnoiseDryDelay
    {
        private const float IdleDryMix = 0.03f;
        private const float SpeechDryMix = 0.14f;

        private readonly float[] _delay960 = new float[VoiceNative.FrameSamples];
        private double _m0;
        private double _m1;
        private float _dryMix = IdleDryMix;

        public void Reset()
        {
            Array.Clear(_delay960, 0, _delay960.Length);
            _m0 = 0.0;
            _m1 = 0.0;
            _dryMix = IdleDryMix;
        }

        public void BlendAndAdvance(float[] currentPreDenoise960, float[] denoisedInOut960, bool speechActive)
        {
            if (currentPreDenoise960 == null || denoisedInOut960 == null ||
                currentPreDenoise960.Length < VoiceNative.FrameSamples ||
                denoisedInOut960.Length < VoiceNative.FrameSamples)
                return;

            if (!(_dryMix >= 0f && _dryMix <= 1f)) _dryMix = IdleDryMix;
            float targetMix = speechActive ? SpeechDryMix : IdleDryMix;
            float startMix = _dryMix;
            float endMix = startMix + (targetMix - startMix) * (targetMix > startMix ? 0.35f : 0.12f);
            _dryMix = endMix;
            float mixStep = (endMix - startMix) / VoiceNative.FrameSamples;
            float mix = startMix;

            double m0 = (double.IsNaN(_m0) || double.IsInfinity(_m0)) ? 0.0 : _m0;
            double m1 = (double.IsNaN(_m1) || double.IsInfinity(_m1)) ? 0.0 : _m1;

            for (int i = 0; i < VoiceNative.FrameSamples; i++)
            {
                float delayedDry = _delay960[i];
                if (float.IsNaN(delayedDry) || float.IsInfinity(delayedDry)) delayedDry = 0f;

                float wet = denoisedInOut960[i];
                if (float.IsNaN(wet) || float.IsInfinity(wet)) wet = 0f;

                float blended = wet * (1f - mix) + delayedDry * mix;
                if (blended > 1f) blended = 1f;
                else if (blended < -1f) blended = -1f;
                else if (float.IsNaN(blended)) blended = 0f;
                denoisedInOut960[i] = blended;
                mix += mixStep;

                float x = currentPreDenoise960[i];
                if (!(x >= -1f && x <= 1f))
                    x = float.IsNaN(x) ? 0f : (x > 1f ? 1f : -1f);

                double y = x + m0;
                m0 = m1 - 2.0 * x + 1.99599 * y;
                m1 = x - 0.99600 * y;
                if (double.IsNaN(y) || double.IsInfinity(y) || double.IsNaN(m0) || double.IsInfinity(m0) || double.IsNaN(m1) || double.IsInfinity(m1))
                {
                    y = 0.0; m0 = 0.0; m1 = 0.0;
                }
                else
                {
                    if (y > -1e-20 && y < 1e-20) y = 0.0;
                    if (m0 > -1e-20 && m0 < 1e-20) m0 = 0.0;
                    if (m1 > -1e-20 && m1 < 1e-20) m1 = 0.0;
                }
                float yf = (float)(y > 1.0 ? 1.0 : (y < -1.0 ? -1.0 : y));
                _delay960[i] = yf;
            }

            _m0 = m0;
            _m1 = m1;
        }
    }

    /// <summary>
    /// Stateful streaming linear resampler for mismatched hardware capture/output rates
    /// (zero allocations, straight copy when rates match, exact phase tracking under maxDst truncation).
    /// </summary>
    internal sealed class StreamResampler
    {
        public int SrcRate { get; private set; }
        public int DstRate { get; private set; }

        private double _phase;
        private float _lastSample;
        private bool _hasLast;

        public StreamResampler(int srcRate, int dstRate)
        {
            Reset(srcRate, dstRate);
        }

        public void Reset(int srcRate, int dstRate)
        {
            SrcRate = srcRate > 0 ? srcRate : 48000;
            DstRate = dstRate > 0 ? dstRate : 48000;
            _phase = 0.0;
            _lastSample = 0f;
            _hasLast = false;
        }

        private static float Sanitize(float x) => (float.IsNaN(x) || float.IsInfinity(x)) ? 0f : x;

        public int Process(float[] src, int srcCount, float[] dst, int maxDst)
            => Process(src, 0, srcCount, dst, maxDst, out _);

        public int Process(float[] src, int srcOffset, int srcCount, float[] dst, int maxDst, out int srcConsumed)
        {
            if (src == null || dst == null || srcCount <= 0 || maxDst <= 0)
            {
                srcConsumed = 0;
                return 0;
            }
            if (SrcRate == DstRate)
            {
                int copy = srcCount < maxDst ? srcCount : maxDst;
                for (int i = 0; i < copy; i++)
                    dst[i] = Sanitize(src[srcOffset + i]);
                _lastSample = dst[copy - 1];
                _hasLast = true;
                srcConsumed = copy;
                return copy;
            }

            double step = (double)SrcRate / DstRate;
            int outCount = 0;

            while (outCount < maxDst)
            {
                double pos = _phase;
                if (pos < 0.0)
                {
                    float firstIn = Sanitize(src[srcOffset]);
                    float a = _hasLast ? _lastSample : firstIn;
                    float t = (float)(1.0 + pos);
                    dst[outCount++] = a + (firstIn - a) * t;
                    _phase = pos + step;
                    continue;
                }

                int idx = (int)pos;
                if (idx >= srcCount - 1) break;

                float s0 = Sanitize(src[srcOffset + idx]);
                float s1 = Sanitize(src[srcOffset + idx + 1]);
                float frac = (float)(pos - idx);
                dst[outCount++] = s0 + (s1 - s0) * frac;
                _phase = pos + step;
            }

            int consumed;
            if (_phase < 0.0)
            {
                consumed = 0;
            }
            else
            {
                int idxAfter = (int)_phase;
                consumed = idxAfter >= srcCount - 1 ? srcCount : idxAfter;
            }

            if (consumed > 0)
            {
                _phase -= consumed;
                _lastSample = Sanitize(src[srcOffset + consumed - 1]);
                _hasLast = true;
            }

            srcConsumed = consumed;
            return outCount;
        }
    }

    /// <summary>
    /// Dual-state speech-aware automatic gain controller + soft limiter: remembers learned microphone gain
    /// across pauses up to +20 dB (10x), stays idle-neutral during noise, and protects peaks against clipping.
    /// </summary>
    internal sealed class VoiceAgcLimiter
    {
        public const float TargetRms = 0.22f;
        public const float MinGain = 0.50f;
        public const float MaxGain = 10.0f;
        private const float MinSpeechRms = 0.0012f;
        private const float DefaultSpeechGain = 1.6f;

        private float _appliedGain = 1.0f;
        private float _speechGain = DefaultSpeechGain;
        private bool _calibrated;

        public float CurrentGain => _appliedGain;
        public float SpeechGain => _speechGain;

        public void Reset()
        {
            _appliedGain = 1.0f;
            _speechGain = DefaultSpeechGain;
            _calibrated = false;
        }

        private static float ComputeEffectiveMaxGain(bool denoiseActive, float ambientNoiseFloor)
        {
            if (denoiseActive || !(ambientNoiseFloor > 0.001f))
                return MaxGain;
            float cap = 0.030f / ambientNoiseFloor;
            if (cap < 1.5f) return 1.5f;
            return cap > MaxGain ? MaxGain : cap;
        }

        private static void MeasureFrame(float[] frame, int count, out float rms, out float peak)
        {
            double sumSq = 0.0;
            peak = 0f;
            for (int i = 0; i < count; i++)
            {
                float s = frame[i];
                if (!(s >= -8f && s <= 8f))
                {
                    s = float.IsNaN(s) ? 0f : (s > 8f ? 8f : -8f);
                    frame[i] = s;
                }
                sumSq += s * s;
                float a = s < 0f ? -s : s;
                if (a > peak) peak = a;
            }
            rms = (float)Math.Sqrt(sumSq / count);
            if (!(rms >= 0f) || float.IsInfinity(rms)) rms = 0f;
        }

        private static float ClampGain(float g, float fallback)
            => (g >= MinGain && g <= MaxGain) ? g : fallback;

        private static void ApplyGainAndLimit(float[] frame, int count, float startGain, float endGain)
        {
            float g = startGain;
            int rampLen = (endGain < startGain && count > 64) ? 64 : count;
            float gStep = rampLen > 0 ? (endGain - startGain) / rampLen : 0f;
            for (int i = 0; i < count; i++)
            {
                if (i < rampLen)
                    g += gStep;
                else
                    g = endGain;
                float v = frame[i] * g;
                if (!(v >= -16f && v <= 16f))
                    v = float.IsNaN(v) ? 0f : (v > 16f ? 16f : -16f);
                float abs = v < 0f ? -v : v;
                if (abs > 0.82f)
                {
                    float sign = v < 0f ? -1f : 1f;
                    float excess = abs - 0.82f;
                    v = sign * (0.82f + excess / (1f + excess * 5.5f));
                    if (v > 0.98f) v = 0.98f;
                    else if (v < -0.98f) v = -0.98f;
                }
                frame[i] = v;
            }
        }

        public void PrimeFromSpeechFrame(float[] frame, int count, bool denoiseActive, float ambientNoiseFloor)
        {
            if (frame == null || count <= 0) return;
            _appliedGain = ClampGain(_appliedGain, 1.0f);
            _speechGain = ClampGain(_speechGain, DefaultSpeechGain);

            MeasureFrame(frame, count, out float rms, out float peak);
            if (rms > MinSpeechRms)
            {
                float effMax = ComputeEffectiveMaxGain(denoiseActive, ambientNoiseFloor);
                float desired = TargetRms / rms;
                if (!(desired <= effMax)) desired = effMax;
                else if (desired < MinGain) desired = MinGain;
                float maxStep = _speechGain * 3.5f;
                if (desired > maxStep) desired = maxStep;
                if (peak > 0.001f && peak * desired > 0.92f)
                {
                    float safe = 0.92f / peak;
                    desired = safe < MinGain ? MinGain : safe;
                }
                if (!_calibrated)
                {
                    _speechGain += (desired - _speechGain) * 0.60f;
                    _calibrated = true;
                }
                else
                {
                    float coeff = desired < _speechGain ? 0.25f : 0.16f;
                    _speechGain += (desired - _speechGain) * coeff;
                }
                _speechGain = ClampGain(_speechGain, DefaultSpeechGain);
            }
        }

        public void ApplyCurrentSpeechGain(float[] frame, int count, bool rampFromCurrent = false)
        {
            if (frame == null || count <= 0) return;
            _speechGain = ClampGain(_speechGain, DefaultSpeechGain);
            _appliedGain = ClampGain(_appliedGain, 1.0f);

            MeasureFrame(frame, count, out _, out float peak);
            float targetG = _speechGain;
            if (peak > 0f && peak * targetG > 0.92f)
            {
                float safe = 0.92f / peak;
                if (!(safe >= MinGain && safe <= MaxGain)) safe = MinGain;
                if (safe < targetG) targetG = safe;
                if (safe < _speechGain) _speechGain += (safe - _speechGain) * 0.12f;
                _speechGain = ClampGain(_speechGain, DefaultSpeechGain);
            }
            float startG = rampFromCurrent ? _appliedGain : targetG;
            _appliedGain = targetG;
            ApplyGainAndLimit(frame, count, startG, targetG);
        }

        public void RelaxIdle()
        {
            _appliedGain = ClampGain(_appliedGain, 1.0f);
            _speechGain = ClampGain(_speechGain, DefaultSpeechGain);
            _appliedGain += (1.0f - _appliedGain) * 0.08f;
            _speechGain += (DefaultSpeechGain - _speechGain) * 0.0008f;
            _appliedGain = ClampGain(_appliedGain, 1.0f);
            _speechGain = ClampGain(_speechGain, DefaultSpeechGain);
        }

        public void Process(float[] frame, int count, bool isSpeech)
            => Process(frame, count, isSpeech, holdGain: false, denoiseActive: true, ambientNoiseFloor: 0f);

        public void Process(float[] frame, int count, bool isSpeech, bool holdGain, bool denoiseActive = true, float ambientNoiseFloor = 0f)
        {
            if (frame == null || count <= 0) return;
            _appliedGain = ClampGain(_appliedGain, 1.0f);
            _speechGain = ClampGain(_speechGain, DefaultSpeechGain);

            MeasureFrame(frame, count, out float rms, out float peak);

            float startGain = _appliedGain;
            float effMax = ComputeEffectiveMaxGain(denoiseActive, ambientNoiseFloor);

            if (isSpeech && rms > MinSpeechRms)
            {
                float rawDesired = TargetRms / rms;
                if (!(rawDesired <= effMax)) rawDesired = effMax;
                else if (rawDesired < MinGain) rawDesired = MinGain;
                float desired = rawDesired;
                bool crestLimited = false;
                if (peak > 0.001f && peak * desired > 0.92f)
                {
                    float safe = 0.92f / peak;
                    desired = safe < MinGain ? MinGain : safe;
                    crestLimited = true;
                }
                if (!_calibrated)
                {
                    _speechGain += (desired - _speechGain) * 0.55f;
                    _calibrated = true;
                }
                else
                {
                    float coeff = desired < _speechGain ? (crestLimited && rawDesired >= _speechGain * 0.8f ? 0.12f : 0.25f) : 0.14f;
                    _speechGain += (desired - _speechGain) * coeff;
                }
                _speechGain = ClampGain(_speechGain, DefaultSpeechGain);
                _appliedGain += (_speechGain - _appliedGain) * 0.45f;
                if (peak > 0f && peak * _appliedGain > 0.92f)
                {
                    float safe = 0.92f / peak;
                    if (!(safe >= MinGain && safe <= MaxGain)) safe = MinGain;
                    if (safe < _appliedGain) _appliedGain = safe;
                }
            }
            else
            {
                if (holdGain)
                {
                    _speechGain += (DefaultSpeechGain - _speechGain) * 0.0005f;
                }
                else
                {
                    _appliedGain += (1.0f - _appliedGain) * 0.08f;
                    _speechGain += (DefaultSpeechGain - _speechGain) * 0.0008f;
                }
                if (peak > 0f && peak * _appliedGain > 0.92f)
                {
                    float safe = 0.92f / peak;
                    if (!(safe >= MinGain && safe <= MaxGain)) safe = MinGain;
                    if (safe < _appliedGain) _appliedGain = safe;
                    if (safe < _speechGain) _speechGain += (safe - _speechGain) * 0.12f;
                }
            }

            _appliedGain = ClampGain(_appliedGain, 1.0f);
            _speechGain = ClampGain(_speechGain, DefaultSpeechGain);
            float endGain = _appliedGain;
            ApplyGainAndLimit(frame, count, startGain, endGain);
        }
    }

    /// <summary>
    /// Pure-C# adaptive noise-floor + RMS speech detector used when RNNoise is disabled or missing.
    /// </summary>
    internal sealed class FallbackRmsVad
    {
        private float _noiseFloor = 0.004f;

        public float NoiseFloor => _noiseFloor;

        public void Reset() => _noiseFloor = 0.004f;

        public float Evaluate(float[] frame, int count, out float rms)
        {
            if (frame == null || count <= 0)
            {
                rms = 0f;
                return 0f;
            }
            double sumSq = 0.0;
            for (int i = 0; i < count; i++)
            {
                float s = frame[i];
                if (!(s >= -8f && s <= 8f))
                    s = float.IsNaN(s) ? 0f : (s > 8f ? 8f : -8f);
                sumSq += s * s;
            }
            rms = (float)Math.Sqrt(sumSq / count);
            if (!(rms >= 0f) || float.IsInfinity(rms)) rms = 0f;
            return EvaluateRms(rms);
        }

        internal float EvaluateRms(float rms)
        {
            if (!(_noiseFloor >= 0.0004f && _noiseFloor <= 0.06f)) _noiseFloor = 0.004f;
            if (rms < 0.00005f)
            {
                if (_noiseFloor < 0.004f)
                    _noiseFloor += (0.004f - _noiseFloor) * 0.02f;
                return 0f;
            }

            float prevFloor = _noiseFloor;
            float prevGateOpen = prevFloor * 3.5f + 0.0014f;
            if (rms < prevFloor * 1.4f)
                _noiseFloor = prevFloor * 0.96f + rms * 0.04f;
            else if (rms < prevGateOpen)
                _noiseFloor = prevFloor * 0.9995f + Math.Min(rms, 0.05f) * 0.0005f;
            else if (prevFloor < 0.0032f)
                _noiseFloor = prevFloor * 0.9990f + Math.Min(rms, 0.0032f) * 0.0010f;

            if (!(_noiseFloor >= 0.0004f)) _noiseFloor = 0.0004f;
            else if (_noiseFloor > 0.06f) _noiseFloor = 0.06f;

            float gateOpen = _noiseFloor * 3.5f + 0.0014f;
            if (rms <= gateOpen * 0.5f) return 0f;
            float prob = (rms - gateOpen * 0.5f) / (gateOpen * 2.0f);
            if (!(prob > 0f)) return 0f;
            return prob > 1f ? 1f : prob;
        }
    }
}
