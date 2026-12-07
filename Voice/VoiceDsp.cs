using System;
using System.Threading;

namespace SailwindCoop.Voice
{
    /// <summary>
    /// Single-producer / single-consumer lock-free float ring buffer using integer wrap indices
    /// with explicit <see cref="Volatile"/> fencing (safe on net46/Unity Mono and FMOD audio threads).
    /// </summary>
    internal sealed class SpscFloatRing
    {
        private readonly float[] _buf;
        private readonly int _mask;
        private int _writeIdx;
        private int _readIdx;
        private int _clearTarget;

        public int Capacity => _buf.Length - 1;

        public SpscFloatRing(int minCapacity)
        {
            int cap = 256;
            while (cap - 1 < minCapacity) cap <<= 1;
            _buf = new float[cap];
            _mask = cap - 1;
        }

        private int EffectiveReadIdx(int w)
        {
            int r = Volatile.Read(ref _readIdx);
            int targetPlusOne = Volatile.Read(ref _clearTarget);
            if (targetPlusOne > 0)
            {
                int target = targetPlusOne - 1;
                int avail = (w - r) & _mask;
                int drop = (target - r) & _mask;
                if (drop <= avail)
                    return target;
            }
            return r;
        }

        public int RawReadIndex => Volatile.Read(ref _readIdx);

        public int AvailableToRead
        {
            get
            {
                int w = Volatile.Read(ref _writeIdx);
                int r = EffectiveReadIdx(w);
                return (w - r) & _mask;
            }
        }

        public int AvailableToWrite
        {
            get
            {
                int w = Volatile.Read(ref _writeIdx);
                int r = Volatile.Read(ref _readIdx);
                return Capacity - ((w - r) & _mask);
            }
        }

        /// <summary>Signals the consumer thread to drop all samples currently queued without discarding newer writes.</summary>
        public void RequestClear()
        {
            int w = Volatile.Read(ref _writeIdx);
            Volatile.Write(ref _clearTarget, w + 1);
        }

        /// <summary>Applies any pending clear watermark; must only be called by the consumer thread.</summary>
        public bool ConsumeClearIfRequested()
        {
            int targetPlusOne = Interlocked.Exchange(ref _clearTarget, 0);
            if (targetPlusOne <= 0) return false;
            int target = targetPlusOne - 1;
            int w = Volatile.Read(ref _writeIdx);
            int r = Volatile.Read(ref _readIdx);
            int avail = (w - r) & _mask;
            int drop = (target - r) & _mask;
            if (drop > 0 && drop <= avail)
            {
                Volatile.Write(ref _readIdx, target);
                return true;
            }
            return false;
        }

        /// <summary>Clears immediately; call only while producer and consumer are idle or single-threaded.</summary>
        public void ClearDirect()
        {
            Volatile.Write(ref _clearTarget, 0);
            int w = Volatile.Read(ref _writeIdx);
            Volatile.Write(ref _readIdx, w);
        }

        /// <summary>Producer-only write of mono samples.</summary>
        public int Write(float[] src, int offset, int count)
        {
            if (src == null || count <= 0) return 0;
            int w = Volatile.Read(ref _writeIdx);
            int r = Volatile.Read(ref _readIdx);
            int free = Capacity - ((w - r) & _mask);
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

            Volatile.Write(ref _writeIdx, (w + toWrite) & _mask);
            return toWrite;
        }

        /// <summary>Producer-only downmix (stereo/multichannel -> mono) directly into the ring.</summary>
        public int WriteInterleavedToMono(float[] src, int srcFrames, int channels)
        {
            if (src == null || srcFrames <= 0 || channels <= 0) return 0;
            if (channels == 1) return Write(src, 0, srcFrames);

            int w = Volatile.Read(ref _writeIdx);
            int r = Volatile.Read(ref _readIdx);
            int free = Capacity - ((w - r) & _mask);
            int toWrite = srcFrames < free ? srcFrames : free;
            if (toWrite <= 0) return 0;

            float invCh = 1f / channels;
            int idx = w;
            for (int f = 0; f < toWrite; f++)
            {
                int baseOff = f * channels;
                float sum = 0f;
                for (int c = 0; c < channels; c++)
                {
                    float s = src[baseOff + c];
                    if (float.IsNaN(s) || float.IsInfinity(s)) s = 0f;
                    sum += s;
                }
                _buf[idx] = sum * invCh;
                idx = (idx + 1) & _mask;
            }
            Volatile.Write(ref _writeIdx, idx);
            return toWrite;
        }

        /// <summary>Consumer-only read of up to <paramref name="count"/> samples.</summary>
        public int Read(float[] dst, int offset, int count)
        {
            ConsumeClearIfRequested();
            if (dst == null || count <= 0) return 0;
            int w = Volatile.Read(ref _writeIdx);
            int r = Volatile.Read(ref _readIdx);
            int avail = (w - r) & _mask;
            int toRead = count < avail ? count : avail;
            if (toRead <= 0) return 0;

            int first = _buf.Length - r;
            if (first > toRead) first = toRead;
            Array.Copy(_buf, r, dst, offset, first);
            int second = toRead - first;
            if (second > 0) Array.Copy(_buf, 0, dst, offset + first, second);

            Volatile.Write(ref _readIdx, (r + toRead) & _mask);
            return toRead;
        }

        /// <summary>Consumer-only discard leaving at most <paramref name="keepSamples"/> newest samples.</summary>
        public int TrimTo(int keepSamples)
        {
            if (keepSamples < 0) keepSamples = 0;
            int w = Volatile.Read(ref _writeIdx);
            int r = Volatile.Read(ref _readIdx);
            int avail = (w - r) & _mask;
            if (avail <= keepSamples) return 0;
            int drop = avail - keepSamples;
            Volatile.Write(ref _readIdx, (r + drop) & _mask);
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

            int w = Volatile.Read(ref _writeIdx);
            int r = Volatile.Read(ref _readIdx);
            int avail = (w - r) & _mask;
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
                Volatile.Write(ref _readIdx, (r + direct) & _mask);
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
            Volatile.Write(ref _readIdx, r);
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
    /// Speech-aware automatic gain controller + soft clipper: boosts quiet mics up toward target RMS
    /// only while speech is detected, preventing background noise inflation during pauses.
    /// </summary>
    internal sealed class VoiceAgcLimiter
    {
        private const float TargetRms = 0.16f;
        private const float MinGain = 0.55f;
        private const float MaxGain = 2.8f;

        private float _gain = 1.0f;

        public float CurrentGain => _gain;

        public void Reset() => _gain = 1.0f;

        public void Process(float[] frame, int count, bool isSpeech)
        {
            if (frame == null || count <= 0) return;
            if (!(_gain >= MinGain && _gain <= MaxGain)) _gain = 1.0f;

            double sumSq = 0.0;
            float peak = 0f;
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
            float rms = (float)Math.Sqrt(sumSq / count);
            if (!(rms >= 0f) || float.IsInfinity(rms)) rms = 0f;

            if (peak * _gain > 0.92f)
            {
                float safe = 0.92f / peak;
                if (!(safe >= MinGain && safe <= MaxGain)) safe = MinGain;
                if (safe < _gain) _gain = safe;
            }
            else if (isSpeech && rms > 0.008f)
            {
                float desired = TargetRms / rms;
                if (!(desired <= MaxGain)) desired = MaxGain;
                else if (desired < MinGain) desired = MinGain;
                float coeff = desired < _gain ? 0.25f : 0.045f;
                _gain += (desired - _gain) * coeff;
            }
            else
            {
                _gain += (1.0f - _gain) * 0.01f;
            }

            if (!(_gain >= MinGain && _gain <= MaxGain)) _gain = 1.0f;
            float g = _gain;
            for (int i = 0; i < count; i++)
            {
                float v = frame[i] * g;
                if (!(v >= -16f && v <= 16f))
                    v = float.IsNaN(v) ? 0f : (v > 16f ? 16f : -16f);
                float abs = v < 0f ? -v : v;
                if (abs > 0.85f)
                {
                    float sign = v < 0f ? -1f : 1f;
                    float excess = abs - 0.85f;
                    v = sign * (0.85f + excess / (1f + excess * 6f));
                    if (v > 0.98f) v = 0.98f;
                    else if (v < -0.98f) v = -0.98f;
                }
                frame[i] = v;
            }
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
            if (!(_noiseFloor >= 0.0015f && _noiseFloor <= 0.06f)) _noiseFloor = 0.004f;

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

            float prevFloor = _noiseFloor;
            float prevGateOpen = prevFloor * 2.6f + 0.005f;
            if (rms < prevFloor * 1.4f)
                _noiseFloor = prevFloor * 0.96f + rms * 0.04f;
            else if (rms < prevGateOpen)
                _noiseFloor = prevFloor * 0.9995f + Math.Min(rms, 0.05f) * 0.0005f;

            if (!(_noiseFloor >= 0.0015f)) _noiseFloor = 0.0015f;
            else if (_noiseFloor > 0.06f) _noiseFloor = 0.06f;

            float gateOpen = _noiseFloor * 2.6f + 0.005f;
            if (rms <= gateOpen * 0.5f) return 0f;
            float prob = (rms - gateOpen * 0.5f) / (gateOpen * 2.0f);
            if (!(prob > 0f)) return 0f;
            return prob > 1f ? 1f : prob;
        }
    }
}
