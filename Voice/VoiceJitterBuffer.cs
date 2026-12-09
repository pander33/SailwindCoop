using System;

namespace SailwindCoop.Voice
{
    internal enum JitterStepKind : byte
    {
        Silence = 0,
        DecodeNormal = 1,
        DecodeFec = 2,
        DecodePlc = 3,
    }

    internal struct JitterStep
    {
        public JitterStepKind Kind;
        public byte[] Data;
        public int Length;
        public byte Flags;
        public bool ResetAfter;
    }

    /// <summary>
    /// Fixed 32-slot preallocated Opus jitter buffer with sequence wraparound handling,
    /// single-packet Inband FEC lookup on frame N+1, bounded PLC on multi-frame drops,
    /// and clean tail reset on EndOfBurst.
    /// </summary>
    internal sealed class VoiceJitterBuffer
    {
        public const int SlotCount = 32;
        public const int TargetFrames = 3;      // 60 ms @ 20 ms/frame
        public const int MaxBufferedFrames = 9; // 180 ms upper cap
        public const int MaxPlcFrames = 4;      // 80 ms concealment ceiling
        private const int AncientStreakResetThreshold = 3;

        private struct Slot
        {
            public bool Occupied;
            public ushort Seq;
            public byte Flags;
            public int Length;
            public byte[] Data;
        }

        private readonly Slot[] _slots = new Slot[SlotCount];
        private bool _initialized;
        private bool _buffering = true;
        private bool _poppedInBurst;
        private int _ancientStreak;
        private ushort _nextSeq;
        private bool _hasMinSeq;
        private ushort _minSeq;
        private int _bufferedCount;
        private int _consecutivePlc;
        private byte _lastFlags;

        public VoiceJitterBuffer()
        {
            for (int i = 0; i < SlotCount; i++)
                _slots[i].Data = new byte[VoiceNative.MaxPacketBytes];
        }

        public bool IsInitialized => _initialized;
        public bool Buffering => _buffering;
        public int BufferedFrames => _bufferedCount;
        public byte LastFlags => _lastFlags;

        public void Reset()
        {
            for (int i = 0; i < SlotCount; i++) _slots[i].Occupied = false;
            _initialized = false;
            _buffering = true;
            _poppedInBurst = false;
            _ancientStreak = 0;
            _nextSeq = 0;
            _hasMinSeq = false;
            _minSeq = 0;
            _bufferedCount = 0;
            _consecutivePlc = 0;
            _lastFlags = 0;
        }

        private static int SeqDiff(ushort a, ushort b) => unchecked((short)(a - b));

        public void Push(ushort seq, byte flags, byte[] data, int len)
        {
            if (len < 0) len = 0;
            if (len > VoiceNative.MaxPacketBytes) len = VoiceNative.MaxPacketBytes;

            if (!_initialized)
            {
                _initialized = true;
                _nextSeq = seq;
                _buffering = true;
                _poppedInBurst = false;
                _ancientStreak = 0;
                _consecutivePlc = 0;
            }
            else
            {
                int diff = SeqDiff(seq, _nextSeq);
                if (diff < 0)
                {
                    if (!_poppedInBurst && diff > -SlotCount && (!_hasMinSeq || SeqDiff(seq, _minSeq) >= 0) && WithinSlotWindowOfOccupied(seq))
                    {
                        _nextSeq = seq;
                        _ancientStreak = 0;
                    }
                    else if (diff < -50)
                    {
                        _ancientStreak++;
                        if (_ancientStreak < AncientStreakResetThreshold)
                            return;
                        Reset();
                        _initialized = true;
                        _nextSeq = seq;
                    }
                    else
                    {
                        return; // Too late: playout already passed this sequence number.
                    }
                }
                else
                {
                    _ancientStreak = 0;
                    if (diff >= SlotCount)
                    {
                        if (diff > 50)
                        {
                            Reset();
                            _initialized = true;
                            _nextSeq = seq;
                        }
                        else
                        {
                            // Fast-forward oldest edge to stay within slot window.
                            AdvanceNextSeqTo((ushort)(seq - (SlotCount - 1)));
                        }
                    }
                }
            }

            int idx = seq & (SlotCount - 1);
            if (_slots[idx].Occupied && _slots[idx].Seq == seq)
            {
                if (_slots[idx].Length == 0 && len > 0 && data != null)
                {
                    Array.Copy(data, 0, _slots[idx].Data, 0, len);
                    _slots[idx].Length = len;
                    _slots[idx].Flags |= flags;
                    RefreshBufferingReady();
                }
                return; // Duplicate packet.
            }

            if (_slots[idx].Occupied)
                _bufferedCount = Math.Max(0, _bufferedCount - 1);

            if (len > 0 && data != null)
                Array.Copy(data, 0, _slots[idx].Data, 0, len);

            _slots[idx].Occupied = true;
            _slots[idx].Seq = seq;
            _slots[idx].Flags = flags;
            _slots[idx].Length = len;
            _bufferedCount++;

            if (SpanAhead(out ushort newestSeq) > MaxBufferedFrames)
                AdvanceNextSeqTo(unchecked((ushort)(newestSeq - TargetFrames)));

            if (_buffering)
            {
                RefreshBufferingReady();
            }
            else if (!_poppedInBurst)
            {
                while (HasAnyAhead() && !_slots[_nextSeq & (SlotCount - 1)].Occupied)
                    _nextSeq = unchecked((ushort)(_nextSeq + 1));
            }
        }

        private void RefreshBufferingReady()
        {
            if (!_buffering || !_initialized) return;

            bool hasAudio = false;
            ushort firstAudioSeq = 0;
            int bestAudioDiff = int.MaxValue;
            for (int i = 0; i < SlotCount; i++)
            {
                if (!_slots[i].Occupied || _slots[i].Length <= 0) continue;
                int d = SeqDiff(_slots[i].Seq, _nextSeq);
                if (d >= 0 && d < bestAudioDiff)
                {
                    bestAudioDiff = d;
                    firstAudioSeq = _slots[i].Seq;
                    hasAudio = true;
                }
            }

            if (!hasAudio)
            {
                while (HasAnyAhead() && !_slots[_nextSeq & (SlotCount - 1)].Occupied)
                    _nextSeq = unchecked((ushort)(_nextSeq + 1));
                return;
            }

            while (SeqDiff(_nextSeq, firstAudioSeq) < 0)
            {
                int idx = _nextSeq & (SlotCount - 1);
                if (_slots[idx].Occupied && _slots[idx].Seq == _nextSeq && _slots[idx].Length == 0)
                {
                    _slots[idx].Occupied = false;
                    _bufferedCount = Math.Max(0, _bufferedCount - 1);
                    _hasMinSeq = true;
                    _minSeq = unchecked((ushort)(_nextSeq + 1));
                }
                _nextSeq = unchecked((ushort)(_nextSeq + 1));
            }

            int audioAhead = 0;
            bool hasEobAtOrAfterAudio = false;
            for (int i = 0; i < SlotCount; i++)
            {
                if (!_slots[i].Occupied) continue;
                int d = SeqDiff(_slots[i].Seq, _nextSeq);
                if (d < 0) continue;
                if (_slots[i].Length > 0)
                    audioAhead++;
                if ((_slots[i].Flags & (byte)Net.VoiceFlags.EndOfBurst) != 0 && SeqDiff(_slots[i].Seq, firstAudioSeq) >= 0)
                    hasEobAtOrAfterAudio = true;
            }

            if (audioAhead >= TargetFrames || (audioAhead > 0 && hasEobAtOrAfterAudio))
                _buffering = false;
        }

        public bool PopNext(out JitterStep step)
        {
            step = default(JitterStep);
            if (!_initialized || _buffering) return false;

            int idx = _nextSeq & (SlotCount - 1);
            if (_slots[idx].Occupied && _slots[idx].Seq == _nextSeq)
            {
                byte flags = _slots[idx].Flags;
                int len = _slots[idx].Length;
                bool endOfBurst = (flags & (byte)Net.VoiceFlags.EndOfBurst) != 0;
                _lastFlags = flags;
                _slots[idx].Occupied = false;
                _bufferedCount = Math.Max(0, _bufferedCount - 1);
                _consecutivePlc = 0;
                _nextSeq = unchecked((ushort)(_nextSeq + 1));
                _hasMinSeq = true;
                _minSeq = _nextSeq;

                bool hasFollowing = HasAnyAhead();
                bool resetAfter = endOfBurst && !hasFollowing;

                if (len > 0)
                {
                    step = new JitterStep
                    {
                        Kind = JitterStepKind.DecodeNormal,
                        Data = _slots[idx].Data,
                        Length = len,
                        Flags = flags,
                        ResetAfter = resetAfter,
                    };
                    if (resetAfter)
                    {
                        _buffering = true;
                        _poppedInBurst = false;
                    }
                    else
                    {
                        _poppedInBurst = true;
                    }
                    return true;
                }

                // Zero-length EndOfBurst marker always ends the current burst cleanly so any following burst re-buffers.
                if (endOfBurst)
                {
                    _buffering = true;
                    _poppedInBurst = false;
                    RefreshBufferingReady();
                    step = new JitterStep
                    {
                        Kind = JitterStepKind.Silence,
                        Flags = flags,
                        ResetAfter = true,
                    };
                    return true;
                }
                return PopNext(out step);
            }

            // Missing frame N: inspect N+1 for Inband FEC recovery without consuming N+1.
            ushort nextSeq = unchecked((ushort)(_nextSeq + 1));
            int nextIdx = nextSeq & (SlotCount - 1);
            if (_slots[nextIdx].Occupied && _slots[nextIdx].Seq == nextSeq && _slots[nextIdx].Length > 0)
            {
                _lastFlags = _slots[nextIdx].Flags;
                _consecutivePlc = 0;
                _nextSeq = nextSeq;
                _hasMinSeq = true;
                _minSeq = _nextSeq;
                _poppedInBurst = true;
                step = new JitterStep
                {
                    Kind = JitterStepKind.DecodeFec,
                    Data = _slots[nextIdx].Data,
                    Length = _slots[nextIdx].Length,
                    Flags = _slots[nextIdx].Flags,
                    ResetAfter = false,
                };
                return true;
            }

            // Two or more frames lost (or awaiting next packet): use PLC up to cap.
            if (_consecutivePlc < MaxPlcFrames)
            {
                _consecutivePlc++;
                _nextSeq = nextSeq;
                _hasMinSeq = true;
                _minSeq = _nextSeq;
                _poppedInBurst = true;
                step = new JitterStep
                {
                    Kind = JitterStepKind.DecodePlc,
                    Flags = _lastFlags,
                    ResetAfter = false,
                };
                return true;
            }

            _buffering = true;
            _poppedInBurst = false;
            return false;
        }

        private int SpanAhead(out ushort newestSeq)
        {
            int maxDiff = 0;
            newestSeq = _nextSeq;
            for (int i = 0; i < SlotCount; i++)
            {
                if (!_slots[i].Occupied) continue;
                int d = SeqDiff(_slots[i].Seq, _nextSeq) + 1;
                if (d > maxDiff)
                {
                    maxDiff = d;
                    newestSeq = _slots[i].Seq;
                }
            }
            return maxDiff;
        }

        private bool HasAnyAhead()
        {
            for (int i = 0; i < SlotCount; i++)
                if (_slots[i].Occupied && SeqDiff(_slots[i].Seq, _nextSeq) >= 0)
                    return true;
            return false;
        }

        private bool WithinSlotWindowOfOccupied(ushort candidateOldest)
        {
            for (int i = 0; i < SlotCount; i++)
            {
                if (_slots[i].Occupied && SeqDiff(_slots[i].Seq, candidateOldest) >= SlotCount)
                    return false;
            }
            return true;
        }

        private void AdvanceNextSeqTo(ushort targetSeq)
        {
            while (SeqDiff(_nextSeq, targetSeq) < 0)
            {
                int idx = _nextSeq & (SlotCount - 1);
                if (_slots[idx].Occupied && _slots[idx].Seq == _nextSeq)
                {
                    _slots[idx].Occupied = false;
                    _bufferedCount = Math.Max(0, _bufferedCount - 1);
                }
                _nextSeq = unchecked((ushort)(_nextSeq + 1));
            }
            _hasMinSeq = true;
            _minSeq = _nextSeq;
        }

        /// <summary>Releases any buffered sub-TargetFrames tail (e.g., short PTT tap whose EndOfBurst dropped).</summary>
        public void FlushStrandedBurst()
        {
            if (!_initialized || _bufferedCount <= 0)
            {
                Reset();
                return;
            }
            while (HasAnyAhead() && !_slots[_nextSeq & (SlotCount - 1)].Occupied)
                _nextSeq = unchecked((ushort)(_nextSeq + 1));

            int bestDiff = -1;
            int lastIdx = -1;
            bool anyAudio = false;
            for (int i = 0; i < SlotCount; i++)
            {
                if (!_slots[i].Occupied) continue;
                int d = SeqDiff(_slots[i].Seq, _nextSeq);
                if (d >= 0)
                {
                    if (_slots[i].Length > 0) anyAudio = true;
                    if (d > bestDiff)
                    {
                        bestDiff = d;
                        lastIdx = i;
                    }
                }
            }
            if (!anyAudio || lastIdx < 0)
            {
                Reset();
                return;
            }
            _slots[lastIdx].Flags |= (byte)Net.VoiceFlags.EndOfBurst;
            _buffering = false;
        }
    }
}
