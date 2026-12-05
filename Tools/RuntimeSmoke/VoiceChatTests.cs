using System;
using System.IO;
using System.Threading;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.Voice;

namespace SailwindCoop.RuntimeSmoke
{
    internal static class VoiceChatTests
    {
        public static void Run(Action<string, Action> test, Action<bool, string> assert, string tempDir)
        {
            test("VoiceNative: loads native Opus + RNNoise win-x64 DLLs and runs codec + denoise frames", () =>
            {
                VoiceNative.EnsureLoaded();
                assert(VoiceNative.OpusReady, "sailwind_opus.dll failed to load: " + VoiceNative.OpusError);
                assert(VoiceNative.RnnoiseReady, "sailwind_rnnoise.dll failed to load: " + VoiceNative.RnnoiseError);

                IntPtr rn = VoiceNative.CreateDenoise();
                assert(rn != IntPtr.Zero, "CreateDenoise returned null");
                try
                {
                    var frame480 = new float[VoiceNative.RnnoiseFrameSamples];
                    var scratch480 = new float[VoiceNative.RnnoiseFrameSamples];
                    // Silence pass warms internal state without NaN/Inf.
                    float silentProb = VoiceNative.ProcessDenoiseFrame480(rn, frame480, scratch480);
                    assert(silentProb >= 0f && silentProb <= 1f && !float.IsNaN(silentProb), "invalid silent VAD prob: " + silentProb);

                    // Speech-band complex tone (300 Hz + 750 Hz + 1400 Hz).
                    for (int i = 0; i < frame480.Length; i++)
                    {
                        double t = i / 48000.0;
                        frame480[i] = (float)(0.22 * Math.Sin(2.0 * Math.PI * 300.0 * t)
                                            + 0.14 * Math.Sin(2.0 * Math.PI * 750.0 * t)
                                            + 0.08 * Math.Sin(2.0 * Math.PI * 1400.0 * t));
                    }
                    float speechProb = VoiceNative.ProcessDenoiseFrame480(rn, frame480, scratch480);
                    assert(speechProb >= 0f && speechProb <= 1f && !float.IsNaN(speechProb), "invalid speech VAD prob: " + speechProb);
                    for (int i = 0; i < frame480.Length; i++)
                        assert(!float.IsNaN(frame480[i]) && !float.IsInfinity(frame480[i]), "RNNoise produced NaN/Inf");

                    // NaN/Inf sanitization on RNNoise + clean recovery.
                    for (int i = 0; i < frame480.Length; i++)
                        frame480[i] = (i % 3 == 0) ? float.NaN : (i % 3 == 1 ? float.PositiveInfinity : float.NegativeInfinity);
                    float badProb = VoiceNative.ProcessDenoiseFrame480(rn, frame480, scratch480);
                    assert(badProb >= 0f && badProb <= 1f && !float.IsNaN(badProb), "RNNoise NaN input produced bad prob: " + badProb);
                    for (int i = 0; i < frame480.Length; i++)
                        assert(!float.IsNaN(frame480[i]) && !float.IsInfinity(frame480[i]), "RNNoise leaked NaN/Inf output");

                    for (int i = 0; i < frame480.Length; i++)
                        frame480[i] = 0.2f * (float)Math.Sin(2.0 * Math.PI * 300.0 * i / 48000.0);
                    float recProb = VoiceNative.ProcessDenoiseFrame480(rn, frame480, scratch480);
                    assert(recProb >= 0f && recProb <= 1f && !float.IsNaN(recProb), "RNNoise failed recovery after NaN: " + recProb);
                }
                finally
                {
                    VoiceNative.DestroyDenoise(rn);
                }

                assert(VoiceNative.CreateEncoder(out IntPtr enc, out string encErr), "CreateEncoder failed: " + encErr);
                assert(VoiceNative.CreateDecoder(out IntPtr dec, out string decErr), "CreateDecoder failed: " + decErr);
                try
                {
                    var pcmIn = new float[VoiceNative.FrameSamples];
                    var packet = new byte[VoiceNative.MaxPacketBytes];
                    var pcmOut = new float[VoiceNative.FrameSamples];
                    for (int i = 0; i < pcmIn.Length; i++)
                        pcmIn[i] = 0.3f * (float)Math.Sin(2.0 * Math.PI * 440.0 * i / 48000.0);

                    int encodedBytes = VoiceNative.EncodeFloat(enc, pcmIn, packet, packet.Length);
                    assert(encodedBytes > 0 && encodedBytes <= VoiceNative.MaxPacketBytes, "unexpected Opus byte size: " + encodedBytes);

                    int decoded = VoiceNative.DecodeFloat(dec, packet, encodedBytes, pcmOut, fec: false);
                    assert(decoded == VoiceNative.FrameSamples, "expected 960 decoded samples, got " + decoded);

                    double energy = 0.0;
                    for (int i = 0; i < pcmOut.Length; i++) energy += pcmOut[i] * pcmOut[i];
                    assert(Math.Sqrt(energy / pcmOut.Length) > 0.05, "decoded Opus frame had near-zero energy");

                    int fecDecoded = VoiceNative.DecodeFloat(dec, packet, encodedBytes, pcmOut, fec: true);
                    assert(fecDecoded == VoiceNative.FrameSamples, "FEC decode failed: " + fecDecoded);

                    int plcDecoded = VoiceNative.DecodePlc(dec, pcmOut);
                    assert(plcDecoded == VoiceNative.FrameSamples, "PLC decode failed: " + plcDecoded);

                    // NaN/Inf sanitization on Opus encode + clean recovery.
                    for (int i = 0; i < pcmIn.Length; i++)
                        pcmIn[i] = (i % 2 == 0) ? float.NaN : float.NegativeInfinity;
                    int badEnc = VoiceNative.EncodeFloat(enc, pcmIn, packet, packet.Length);
                    assert(badEnc > 0, "Opus encode after NaN sanitization failed");
                    int badDec = VoiceNative.DecodeFloat(dec, packet, badEnc, pcmOut, fec: false);
                    assert(badDec == VoiceNative.FrameSamples, "Opus decode after NaN sanitization failed");
                    for (int i = 0; i < badDec; i++)
                        assert(!float.IsNaN(pcmOut[i]) && !float.IsInfinity(pcmOut[i]), "Opus produced NaN/Inf after NaN input");

                    // Verify EncodeFloat sanitization prevented poisoning OpusEncoder internal IIR state (without ResetEncoder).
                    for (int i = 0; i < pcmIn.Length; i++)
                        pcmIn[i] = 0.3f * (float)Math.Sin(2.0 * Math.PI * 440.0 * i / 48000.0);
                    int recEnc = VoiceNative.EncodeFloat(enc, pcmIn, packet, packet.Length);
                    int recDec = VoiceNative.DecodeFloat(dec, packet, recEnc, pcmOut, fec: false);
                    assert(recDec == VoiceNative.FrameSamples, "Opus recovery encode/decode failed after NaN frame: " + recDec);
                    double recEnergy = 0.0;
                    for (int i = 0; i < recDec; i++) recEnergy += pcmOut[i] * pcmOut[i];
                    assert(Math.Sqrt(recEnergy / recDec) > 0.05, "OpusEncoder state poisoned by NaN input");
                }
                finally
                {
                    VoiceNative.DestroyDecoder(dec);
                    VoiceNative.DestroyEncoder(enc);
                }
            });

            test("VoiceJitterBuffer: reorders packets, triggers Inband FEC, caps PLC, handles wraparound and EndOfBurst", () =>
            {
                var jb = new VoiceJitterBuffer();
                var payload = new byte[12];

                assert(VoiceJitterBuffer.TargetFrames == 3, "expected TargetFrames == 3");

                // Out-of-order arrival: 0, 2, 1.
                payload[0] = 10; jb.Push(0, 0, payload, 8);
                payload[0] = 12; jb.Push(2, 0, payload, 8);
                assert(jb.Buffering, "should buffer until TargetFrames");
                payload[0] = 11; jb.Push(1, 0, payload, 8);
                assert(!jb.Buffering, "should leave buffering at TargetFrames=3");

                assert(jb.PopNext(out JitterStep s0) && s0.Kind == JitterStepKind.DecodeNormal && s0.Data[0] == 10, "expected seq 0");
                assert(jb.PopNext(out JitterStep s1) && s1.Kind == JitterStepKind.DecodeNormal && s1.Data[0] == 11, "expected seq 1");
                assert(jb.PopNext(out JitterStep s2) && s2.Kind == JitterStepKind.DecodeNormal && s2.Data[0] == 12, "expected seq 2");

                // Out-of-order burst start (11, 12, 13, 10 before first pop) still rewinds to 10.
                jb.Reset();
                payload[0] = 71; jb.Push(11, 0, payload, 8);
                payload[0] = 72; jb.Push(12, 0, payload, 8);
                payload[0] = 73; jb.Push(13, (byte)VoiceFlags.EndOfBurst, payload, 8);
                assert(!jb.Buffering, "expected !Buffering after 3 frames");
                payload[0] = 70; jb.Push(10, 0, payload, 8);
                assert(jb.PopNext(out JitterStep r0) && r0.Data[0] == 70, "expected rewound seq 10 first");
                assert(jb.PopNext(out JitterStep r1) && r1.Data[0] == 71, "expected seq 11 second");
                assert(jb.PopNext(out JitterStep r2) && r2.Data[0] == 72, "expected seq 12 third");
                assert(jb.PopNext(out JitterStep r3) && r3.Data[0] == 73, "expected seq 13 fourth");

                // Duplicate EndOfBurst after burst closes must NOT replay.
                payload[0] = 80; jb.Push(20, (byte)VoiceFlags.EndOfBurst, payload, 8);
                assert(jb.PopNext(out JitterStep dupFirst) && dupFirst.Data[0] == 80 && dupFirst.ResetAfter, "expected EOB seq 20");
                assert(jb.Buffering, "expected Buffering after EOB");
                payload[0] = 81; jb.Push(20, (byte)VoiceFlags.EndOfBurst, payload, 8);
                assert(!jb.PopNext(out _), "duplicate retired EOB seq 20 replayed!");

                // Lost burst start after prior burst (10 retired at 10, packet 10 missing, 11..13 arrive) skips empty slot 10 cleanly.
                payload[0] = 91; jb.Push(22, 0, payload, 8);
                payload[0] = 92; jb.Push(23, 0, payload, 8);
                payload[0] = 93; jb.Push(24, 0, payload, 8);
                assert(!jb.Buffering, "expected gap-skipped burst ready");
                assert(jb.PopNext(out JitterStep g1) && g1.Data[0] == 91, "expected seq 22 without stalling on lost 21");

                // Single ancient packet is ignored (< 3 streak); pushing valid seq resets streak; 3 consecutive ancient packets reset.
                jb.Reset();
                payload[0] = 1; jb.Push(200, 0, payload, 8);
                payload[0] = 2; jb.Push(201, 0, payload, 8);
                payload[0] = 3; jb.Push(202, 0, payload, 8);
                assert(jb.PopNext(out _), "expected seq 200");
                payload[0] = 99; jb.Push(0, 0, payload, 8); // streak = 1
                payload[0] = 4; jb.Push(203, 0, payload, 8); // valid seq resets streak to 0
                assert(jb.PopNext(out JitterStep still201) && still201.Data[0] == 2, "single ancient packet caused false reset");
                payload[0] = 100; jb.Push(0, 0, payload, 8); // streak = 1
                payload[0] = 101; jb.Push(1, 0, payload, 8); // streak = 2
                payload[0] = 102; jb.Push(2, 0, payload, 8); // streak = 3 -> resets on seq 2
                payload[0] = 103; jb.Push(3, 0, payload, 8);
                payload[0] = 104; jb.Push(4, 0, payload, 8); // reaches TargetFrames = 3
                assert(jb.PopNext(out JitterStep anc2) && anc2.Data[0] == 102, "3-packet ancient streak did not reset");

                // SpanAhead fast-forward uses newest sequence (59) rather than rewound seq (50).
                jb.Reset();
                payload[0] = 159; jb.Push(59, 0, payload, 8);
                payload[0] = 157; jb.Push(57, 0, payload, 8);
                payload[0] = 158; jb.Push(58, 0, payload, 8);
                payload[0] = 150; jb.Push(50, 0, payload, 8);
                assert(jb.PopNext(out JitterStep ff0) && ff0.Kind == JitterStepKind.DecodeNormal && ff0.Data[0] == 157,
                    "SpanAhead fast-forward did not jump cleanly to seq 57");

                // FlushStrandedBurst releases 2-frame (< TargetFrames) tail and resets cleanly.
                jb.Reset();
                payload[0] = 170; jb.Push(70, 0, payload, 8);
                payload[0] = 171; jb.Push(71, 0, payload, 8);
                assert(jb.Buffering, "2 frames should stay buffered");
                jb.FlushStrandedBurst();
                assert(!jb.Buffering, "FlushStrandedBurst should release buffering");
                assert(jb.PopNext(out JitterStep fs0) && fs0.Data[0] == 170 && !fs0.ResetAfter, "FlushStrandedBurst frame 0");
                assert(jb.PopNext(out JitterStep fs1) && fs1.Data[0] == 171 && fs1.ResetAfter && jb.Buffering, "FlushStrandedBurst frame 1 should reset after");

                // Drop seq 3 and deliver seq 4 + seq 5 -> FEC on 4.
                jb.Reset();
                payload[0] = 20; jb.Push(0, 0, payload, 8);
                payload[0] = 21; jb.Push(1, 0, payload, 8);
                payload[0] = 22; jb.Push(2, 0, payload, 8);
                assert(jb.PopNext(out _) && jb.PopNext(out _) && jb.PopNext(out _), "pop warmup failed");

                payload[0] = 24; jb.Push(4, 0, payload, 8);
                payload[0] = 25; jb.Push(5, 0, payload, 8);
                assert(jb.PopNext(out JitterStep fec) && fec.Kind == JitterStepKind.DecodeFec && fec.Data[0] == 24,
                    "expected DecodeFec referencing seq 4");
                assert(jb.PopNext(out JitterStep n4) && n4.Kind == JitterStepKind.DecodeNormal && n4.Data[0] == 24, "expected seq 4 after FEC");

                // Multi-packet loss hits MaxPlcFrames = 4 then returns false (Buffering = true).
                jb.Reset();
                payload[0] = 30; jb.Push(0, 0, payload, 8);
                payload[0] = 31; jb.Push(1, 0, payload, 8);
                payload[0] = 32; jb.Push(2, 0, payload, 8);
                assert(jb.PopNext(out _) && jb.PopNext(out _) && jb.PopNext(out _), "pop warmup for PLC failed");
                for (int p = 0; p < VoiceJitterBuffer.MaxPlcFrames; p++)
                    assert(jb.PopNext(out JitterStep plc) && plc.Kind == JitterStepKind.DecodePlc, "expected PLC #" + p);
                assert(!jb.PopNext(out _) && jb.Buffering, "should re-enter buffering after MaxPlcFrames");

                // Sequence wraparound across ushort.MaxValue.
                jb.Reset();
                payload[0] = 40; jb.Push(65534, 0, payload, 8);
                payload[0] = 41; jb.Push(65535, 0, payload, 8);
                payload[0] = 42; jb.Push(0, 0, payload, 8);
                payload[0] = 43; jb.Push(1, 0, payload, 8);
                assert(jb.PopNext(out JitterStep w0) && w0.Data[0] == 40, "wrap 65534");
                assert(jb.PopNext(out JitterStep w1) && w1.Data[0] == 41, "wrap 65535");
                assert(jb.PopNext(out JitterStep w2) && w2.Data[0] == 42, "wrap 0");
                assert(jb.PopNext(out JitterStep w3) && w3.Data[0] == 43, "wrap 1");

                // Zero-byte EndOfBurst closes burst cleanly.
                jb.Reset();
                payload[0] = 50; jb.Push(0, 0, payload, 8);
                payload[0] = 51; jb.Push(1, (byte)VoiceFlags.Shout, payload, 8);
                jb.Push(2, (byte)(VoiceFlags.Shout | VoiceFlags.EndOfBurst), payload, 0);
                assert(jb.PopNext(out JitterStep e0) && e0.Kind == JitterStepKind.DecodeNormal && !e0.ResetAfter, "eob 0");
                assert(jb.PopNext(out JitterStep e1) && e1.Kind == JitterStepKind.DecodeNormal && !e1.ResetAfter, "eob 1");
                assert(jb.PopNext(out JitterStep e2) && e2.Kind == JitterStepKind.Silence && e2.ResetAfter && jb.Buffering,
                    "expected Silence + ResetAfter on 0-byte EndOfBurst");

                // Out-of-order 0-byte EndOfBurst arriving before audio payload with same seq upgrades slot in-place.
                jb.Reset();
                payload[0] = 60; jb.Push(30, 0, payload, 8);
                payload[0] = 61; jb.Push(31, 0, payload, 8);
                jb.Push(32, (byte)VoiceFlags.EndOfBurst, payload, 0);
                assert(!jb.Buffering, "should leave buffering on 0-byte EOB");
                payload[0] = 62; jb.Push(32, (byte)(VoiceFlags.Shout | VoiceFlags.EndOfBurst), payload, 8);
                assert(jb.BufferedFrames == 3, "slot upgrade must not double-count BufferedFrames");
                assert(jb.PopNext(out JitterStep up0) && up0.Data[0] == 60, "upgrade seq 30");
                assert(jb.PopNext(out JitterStep up1) && up1.Data[0] == 61, "upgrade seq 31");
                assert(jb.PopNext(out JitterStep up2) && up2.Kind == JitterStepKind.DecodeNormal && up2.Data[0] == 62 && up2.ResetAfter && (up2.Flags & (byte)VoiceFlags.Shout) != 0,
                    "reordered 0-byte EOB prevented audio payload upgrade on same seq");

                // Trace 1A: 0-byte EndOfBurst after Burst 1 (and in same batch before Burst 2) must keep TargetFrames=3 cushion on Burst 2.
                jb.Reset();
                payload[0] = 70; jb.Push(10, (byte)VoiceFlags.EndOfBurst, payload, 8);
                assert(jb.PopNext(out JitterStep b1) && b1.ResetAfter && jb.Buffering, "Burst 1 should reset buffering");
                jb.Push(11, (byte)VoiceFlags.EndOfBurst, payload, 0);
                assert(jb.Buffering && !jb.PopNext(out _), "0-byte EOB on empty buffer exited buffering");
                payload[0] = 72; jb.Push(12, 0, payload, 8);
                assert(jb.Buffering && !jb.PopNext(out _), "Burst 2 bypassed TargetFrames=3 cushion after idle 0-byte EOB");
                payload[0] = 73; jb.Push(13, 0, payload, 8);
                payload[0] = 74; jb.Push(14, 0, payload, 8);
                assert(!jb.Buffering, "Burst 2 should leave buffering at 3 audio frames");
                assert(jb.PopNext(out JitterStep b20) && b20.Data[0] == 72, "Burst 2 seq 12");
                assert(jb.PopNext(out JitterStep b21) && b21.Data[0] == 73, "Burst 2 seq 13");
                assert(jb.PopNext(out JitterStep b22) && b22.Data[0] == 74, "Burst 2 seq 14");

                jb.Reset();
                payload[0] = 80; jb.Push(20, (byte)VoiceFlags.EndOfBurst, payload, 8);
                jb.Push(21, (byte)VoiceFlags.EndOfBurst, payload, 0);
                payload[0] = 82; jb.Push(22, 0, payload, 8);
                assert(jb.PopNext(out JitterStep s20) && s20.Kind == JitterStepKind.DecodeNormal && s20.Data[0] == 80, "expected seq 20");
                assert(jb.PopNext(out JitterStep s21) && s21.Kind == JitterStepKind.Silence && s21.ResetAfter && jb.Buffering,
                    "0-byte EOB swallowed batched Burst 2 boundary instead of resetting into buffering");
                assert(!jb.PopNext(out _), "Burst 2 frame 22 popped early without TargetFrames=3 cushion");

                // Trace 1B: Reordered 0-byte EndOfBurst arriving before 1-frame PTT audio waits for audio and plays it intact.
                jb.Reset();
                jb.Push(101, (byte)VoiceFlags.EndOfBurst, payload, 0);
                assert(jb.Buffering && !jb.PopNext(out _), "orphan reordered 0-byte EOB prematurely popped before audio");
                payload[0] = 100; jb.Push(100, 0, payload, 8);
                assert(!jb.Buffering, "audio + following EOB should exit buffering");
                assert(jb.PopNext(out JitterStep r100) && r100.Kind == JitterStepKind.DecodeNormal && r100.Data[0] == 100 && !r100.ResetAfter,
                    "reordered 1-frame PTT audio dropped behind 0-byte EOB");
                assert(jb.PopNext(out JitterStep r101) && r101.Kind == JitterStepKind.Silence && r101.ResetAfter && jb.Buffering,
                    "expected trailing 0-byte EOB close after 1-frame PTT");
            });

            test("VoiceDsp: SpscFloatRing wraparound/ReadResampled and StreamResampler maintain sample counts", () =>
            {
                var ring = new SpscFloatRing(1024);
                var src = new float[600];
                var dst = new float[600];
                for (int round = 0; round < 10; round++)
                {
                    for (int i = 0; i < src.Length; i++) src[i] = round * 1000f + i;
                    int written = ring.Write(src, 0, src.Length);
                    assert(written == src.Length, "ring write short");
                    int read = ring.Read(dst, 0, dst.Length);
                    assert(read == dst.Length, "ring read short");
                    for (int i = 0; i < read; i++)
                        assert(Math.Abs(dst[i] - src[i]) < 1e-4f, "ring value mismatch at round " + round);
                }
                assert(ring.AvailableToRead == 0, "expected empty ring");

                // Test ReadResampled across drift steps.
                float frac = 0f;
                var ramp = new float[1000];
                for (int i = 0; i < ramp.Length; i++) ramp[i] = i / 1000f;
                ring.Write(ramp, 0, ramp.Length);
                var rOut = new float[256];
                int nSlow = ring.ReadResampled(rOut, 0, 200, 0.995f, ref frac);
                int nNorm = ring.ReadResampled(rOut, 0, 200, 1.000f, ref frac);
                int nFast = ring.ReadResampled(rOut, 0, 200, 1.005f, ref frac);
                assert(nSlow == 200 && nNorm == 200 && nFast == 200, "unexpected ReadResampled counts");

                // StreamResampler 44100 <-> 48000 ratio check over 1 second (100 x 10 ms chunks).
                var up = new StreamResampler(44100, 48000);
                var chunk441 = new float[441];
                var outScratch = new float[2048];
                int totalUp = 0;
                for (int c = 0; c < 100; c++)
                    totalUp += up.Process(chunk441, chunk441.Length, outScratch, outScratch.Length);
                assert(Math.Abs(totalUp - 48000) <= 16, "44100->48000 count drifted: " + totalUp);

                var down = new StreamResampler(48000, 44100);
                var chunk480 = new float[480];
                int totalDown = 0;
                for (int c = 0; c < 100; c++)
                    totalDown += down.Process(chunk480, chunk480.Length, outScratch, outScratch.Length);
                assert(Math.Abs(totalDown - 44100) <= 16, "48000->44100 count drifted: " + totalDown);

                // Watermark RequestClear drops older samples while preserving newer writes.
                ring.ClearDirect();
                var oldBatch = new float[100];
                var newBatch = new float[100];
                for (int i = 0; i < 100; i++) { oldBatch[i] = i + 1f; newBatch[i] = 200f + i + 1f; }
                ring.Write(oldBatch, 0, 100);
                int freeBeforeClear = ring.AvailableToWrite;
                ring.RequestClear();
                assert(ring.AvailableToRead == 0, "AvailableToRead should be 0 immediately after RequestClear");
                assert(ring.AvailableToWrite == freeBeforeClear, "AvailableToWrite should reflect raw unconsumed slots while clear is pending");
                ring.Write(newBatch, 0, 100);
                assert(ring.AvailableToRead == 100, "AvailableToRead should reflect samples written after RequestClear");
                float wmFrac = 0f;
                var wmOut = new float[100];
                int wmRead = ring.ReadResampled(wmOut, 0, 100, 1.0f, ref wmFrac, drainTail: true);
                assert(wmRead == 100 && Math.Abs(wmOut[0] - 201f) < 1e-4f && Math.Abs(wmOut[99] - 300f) < 1e-4f,
                    "watermark RequestClear corrupted post-clear samples");

                // ReadResampled with step < 1.0f preserves final sample until drainTail=true.
                ring.ClearDirect();
                var tailSrc = new float[10];
                for (int i = 0; i < 10; i++) tailSrc[i] = i + 1f;
                ring.Write(tailSrc, 0, 10);
                float slowFrac = 0f;
                var tailOut = new float[11];
                int nMid = ring.ReadResampled(tailOut, 0, 11, 0.995f, ref slowFrac, drainTail: false);
                assert(nMid == 10 && ring.AvailableToRead == 1, "step=0.995 drainTail=false must hold final sample (got n=" + nMid + ", avail=" + ring.AvailableToRead + ")");
                int nTail = ring.ReadResampled(tailOut, 0, 10, 0.995f, ref slowFrac, drainTail: true);
                assert(nTail == 1 && ring.AvailableToRead == 0 && Math.Abs(slowFrac) < 1e-6f, "drainTail=true should drain final sample");
                ring.ClearDirect();

                // StreamResampler multi-chunk partial output cap (maxDst=128) leaves no phase spike.
                var smallDst = new float[128];
                foreach (var rates in new[] { new[] { 44100, 48000, 4410, 4800 }, new[] { 48000, 44100, 4800, 4410 }, new[] { 16000, 48000, 1600, 4800 } })
                {
                    var rs = new StreamResampler(rates[0], rates[1]);
                    var bigSrc = new float[rates[2]];
                    for (int i = 0; i < bigSrc.Length; i++)
                        bigSrc[i] = 0.25f * (float)Math.Sin(2.0 * Math.PI * 300.0 * i / rates[0]);
                    int off = 0, rem = bigSrc.Length, producedTotal = 0, guard = 0;
                    while (rem > 0 && guard++ < 500)
                    {
                        int outN = rs.Process(bigSrc, off, rem, smallDst, smallDst.Length, out int used);
                        for (int k = 0; k < outN; k++)
                            assert(!float.IsNaN(smallDst[k]) && !float.IsInfinity(smallDst[k]), "resampler NaN");
                        producedTotal += outN;
                        off += used;
                        rem -= used;
                        if (used <= 0 && outN <= 0) break;
                    }
                    assert(rem == 0 && Math.Abs(producedTotal - rates[3]) <= 16,
                        "partial maxDst resample failed " + rates[0] + "->" + rates[1] + ": rem=" + rem + " out=" + producedTotal);
                }

                // FallbackRmsVad stays open over 5 seconds (250 frames) of continuous speech at rms=0.04f.
                var vad = new FallbackRmsVad();
                var vadSpeech = new float[VoiceNative.FrameSamples];
                for (int i = 0; i < vadSpeech.Length; i++)
                    vadSpeech[i] = 0.04f * (float)Math.Sqrt(2.0) * (float)Math.Sin(2.0 * Math.PI * 240.0 * i / 48000.0);
                float lastVadProb = 0f;
                for (int f = 0; f < 250; f++)
                    lastVadProb = vad.Evaluate(vadSpeech, vadSpeech.Length, out _);
                assert(lastVadProb >= 0.45f && vad.NoiseFloor < 0.01f,
                    "FallbackRmsVad gated off continuous speech (prob=" + lastVadProb + ", floor=" + vad.NoiseFloor + ")");

                // DSP NaN/Inf resilience across ring, filters, AGC, and FallbackRmsVad.
                ring.ClearDirect();
                var nanMix = new float[] { float.NaN, 0.2f, float.PositiveInfinity, -0.3f, float.NegativeInfinity, 0.1f };
                ring.Write(nanMix, 0, nanMix.Length);
                var nanRead = new float[nanMix.Length];
                ring.Read(nanRead, 0, nanRead.Length);
                for (int i = 0; i < nanRead.Length; i++)
                    assert(!float.IsNaN(nanRead[i]) && !float.IsInfinity(nanRead[i]), "ring.Write leaked NaN/Inf");

                ring.WriteInterleavedToMono(nanMix, 3, 2);
                ring.Read(nanRead, 0, 3);
                for (int i = 0; i < 3; i++)
                    assert(!float.IsNaN(nanRead[i]) && !float.IsInfinity(nanRead[i]), "WriteInterleavedToMono leaked NaN/Inf");

                var hp = new OnePoleHighPass(80f, 48000);
                var lp = new OnePoleLowPass(550f, 48000);
                var agc = new VoiceAgcLimiter();
                float hpBad = hp.ProcessSample(float.NaN);
                float lpBad = lp.ProcessSample(float.PositiveInfinity);
                assert(!float.IsNaN(hpBad) && !float.IsInfinity(hpBad) && !float.IsNaN(lpBad) && !float.IsInfinity(lpBad), "IIR leaked NaN/Inf");
                vad.Evaluate(nanMix, nanMix.Length, out float badRms);
                assert(!float.IsNaN(badRms) && !float.IsInfinity(badRms), "FallbackRmsVad leaked NaN/Inf");
                agc.Process(nanMix, nanMix.Length, true);
                for (int i = 0; i < nanMix.Length; i++)
                    assert(!float.IsNaN(nanMix[i]) && !float.IsInfinity(nanMix[i]), "AGC leaked NaN/Inf");
            });

            test("VoiceWorker: synchronous TX->RX pipeline with native RNNoise and ForceFallbackGate", () =>
            {
                RunWorkerRoundTrip(assert, useFallbackGate: false);
                RunWorkerRoundTrip(assert, useFallbackGate: true);
                RunWorkerPttAndLoopbackTest(assert);
                RunWorkerHardeningTests(assert);
            });

            test("VoicePrefsStore & Helpers: persistence, injection guard, transient keys, VoiceKeyUtil, 200%", () =>
            {
                string prefsPath = Path.Combine(tempDir, "voice_peers_test.txt");
                if (File.Exists(prefsPath)) File.Delete(prefsPath);
                if (File.Exists(prefsPath + ".bak")) File.Delete(prefsPath + ".bak");
                var store = new VoicePrefsStore();
                store.Load(prefsPath);
                store.Set("peerA", true, 1.75f);
                store.Set("peerB", false, 5.0f); // clamps to 2.0f
                store.Set("#evil\t1\t0.00\nfoo", true, 1.25f);
                store.Set("netid-2", true, 0.50f); // transient: memory-only
                assert(store.IsMuted("netid-2") && Math.Abs(store.GetVolume("netid-2") - 0.50f) < 1e-4f,
                    "transient netid-2 missing from memory");
                string writtenText = File.ReadAllText(prefsPath);
                assert(writtenText.IndexOf("netid-2", StringComparison.OrdinalIgnoreCase) < 0,
                    "transient netid-2 key must not be persisted to disk");

                var reloaded = new VoicePrefsStore();
                reloaded.Load(prefsPath);
                VoicePrefsStore.Entry pA = reloaded.Get("peerA");
                VoicePrefsStore.Entry pB = reloaded.Get("peerB");
                VoicePrefsStore.Entry pEvil = reloaded.Get("#evil\t1\t0.00\nfoo");
                assert(pA.Muted && Math.Abs(pA.Volume - 1.75f) < 1e-4f, "peerA round-trip failed");
                assert(!pB.Muted && Math.Abs(pB.Volume - 2.0f) < 1e-4f, "peerB clamp failed");
                assert(pEvil.Muted && Math.Abs(pEvil.Volume - 1.25f) < 1e-4f, "sanitized key round-trip failed");
                assert(!reloaded.IsMuted("netid-2"), "transient netid-2 should not survive reload");

                string cleanKey = "0123456789abcdef";
                assert(object.ReferenceEquals(VoicePrefsStore.SanitizeKey(cleanKey), cleanKey),
                    "SanitizeKey allocated on already-clean key");

                string k1 = VoiceKeyUtil.Derive("guid-1", 1);
                string k2 = VoiceKeyUtil.Derive("guid-1", 5);
                assert(k1 == k2 && k1.Length <= 32, "VoiceKeyUtil.Derive should depend on GUID only");
                assert(VoiceKeyUtil.Derive("", 12) == "netid-12", "VoiceKeyUtil empty fallback failed");

                assert(Math.Abs(CoopSettingsLogic.StepVolume(1.9f, +2, 2f) - 2.0f) < 1e-4f, "StepVolume 200% ceiling failed");
                assert(Math.Abs(CoopSettingsLogic.StepVolume(0.0f, -1, 2f) - 0.0f) < 1e-4f, "StepVolume floor failed");
                assert(CoopSettingsLogic.FormatVolume(2.0f, 2f) == "200%", "FormatVolume 200% failed");
                assert(CoopSettingsLogic.FormatVolume(0.0f, 2f) == "Muted", "FormatVolume 0% failed");

                string transientOnlyPath = Path.Combine(tempDir, "voice_transient_only.txt");
                if (File.Exists(transientOnlyPath)) File.Delete(transientOnlyPath);
                if (File.Exists(transientOnlyPath + ".bak")) File.Delete(transientOnlyPath + ".bak");
                var transientStore = new VoicePrefsStore();
                transientStore.Load(transientOnlyPath);
                transientStore.Set("netid-77", true, 0.50f);
                assert(transientStore.IsMuted("netid-77") && !File.Exists(transientOnlyPath),
                    "Set on transient netid-* key flushed file to disk");
            });
        }

        private static void RunWorkerRoundTrip(Action<bool, string> assert, bool useFallbackGate)
        {
            VoiceNative.ForceFallbackGate = useFallbackGate;
            try
            {
                using (var worker = new VoiceWorker())
                {
                    assert(worker.Ready, "VoiceWorker encoder not ready: " + worker.EncoderError);
                    worker.TransmitNetwork = true;
                    worker.PushToTalkMode = false;
                    worker.NoiseSuppressionEnabled = true;
                    worker.VadThreshold = 0.05f;
                    worker.MicGain = 1.0f;

                    VoicePeerAudio peer = worker.GetOrCreatePeerAudio(2);
                    peer.PlaybackEnabled = 1;

                    // Continuous-phase speech-like harmonic formant wave (12 frames = 240 ms) with syllable modulation.
                    var frame = new float[VoiceNative.FrameSamples];
                    byte[] pktBuf = new byte[VoiceNative.MaxPacketBytes];
                    int queuedOutbound = 0;
                    int sampleIdx = 0;
                    for (int step = 0; step < 12; step++)
                    {
                        for (int i = 0; i < frame.Length; i++)
                        {
                            double t = sampleIdx++ / 48000.0;
                            double s = 0.0;
                            for (int k = 1; k <= 8; k++)
                                s += (1.0 / k) * Math.Sin(2.0 * Math.PI * 160.0 * k * t);
                            double env = 0.65 + 0.35 * Math.Sin(2.0 * Math.PI * 4.0 * t);
                            frame[i] = (float)(0.16 * env * s);
                        }

                        worker.PushMicrophoneSamples(frame, frame.Length, 1);
                        worker.StepOnceForTest();

                        uint seq = 0;
                        while (worker.TryDequeueOutbound(ref seq, out byte flags, pktBuf, out int len))
                        {
                            queuedOutbound++;
                            worker.EnqueueInbound(2, (ushort)seq, flags, pktBuf, len);
                        }
                    }

                    // Drain jitter buffer by calling StepOnceForTest for rx playout ticks.
                    for (int i = 0; i < 8; i++)
                        worker.StepOnceForTest();

                    assert(worker.UsingNativeRnnoise == !useFallbackGate,
                        "UsingNativeRnnoise mismatch for ForceFallbackGate=" + useFallbackGate);
                    assert(worker.TxFrames > 0 && queuedOutbound > 0, "expected TX frames in loopback");
                    assert(worker.RxFrames > 0, "expected decoded RX frames");
                    int avail = peer.PlaybackRing.AvailableToRead;
                    assert(avail >= VoiceNative.FrameSamples * 3,
                        "expected at least 3 decoded frames in peer PlaybackRing, got " + avail);

                    var decoded = new float[avail];
                    int read = peer.PlaybackRing.Read(decoded, 0, decoded.Length);
                    assert(read > VoiceNative.FrameSamples, "expected read > FrameSamples, got " + read);
                    double sumSq = 0.0;
                    int measured = read - VoiceNative.FrameSamples;
                    for (int i = VoiceNative.FrameSamples; i < read; i++)
                        sumSq += decoded[i] * decoded[i];
                    double rms = Math.Sqrt(sumSq / measured);
                    assert(rms > 0.02, "decoded PlaybackRing audio after lookahead was silent (rms=" + rms + ")");
                }
            }
            finally
            {
                VoiceNative.ForceFallbackGate = false;
            }
        }

        private static void RunWorkerPttAndLoopbackTest(Action<bool, string> assert)
        {
            using (var worker = new VoiceWorker())
            {
                assert(worker.Ready, "VoiceWorker encoder not ready: " + worker.EncoderError);
                worker.TransmitNetwork = true;
                worker.LoopbackEnabled = true;
                worker.PushToTalkMode = true;
                worker.PushToTalkHeld = true;
                worker.ShoutActive = true;
                worker.SpeakerUnderwater = true;

                VoicePeerAudio loopPeer = worker.GetOrCreatePeerAudio(VoiceWorker.LoopbackNetId);
                loopPeer.PlaybackEnabled = 1;

                var frame = new float[VoiceNative.FrameSamples];
                for (int i = 0; i < frame.Length; i++)
                    frame[i] = 0.25f * (float)Math.Sin(2.0 * Math.PI * 330.0 * i / 48000.0);

                for (int i = 0; i < 6; i++)
                {
                    worker.PushMicrophoneSamples(frame, frame.Length, 1);
                    worker.StepOnceForTest();
                }

                uint seq = 0;
                byte seenFlags = 0;
                byte[] pktBuf = new byte[VoiceNative.MaxPacketBytes];
                int outCount = 0;
                while (worker.TryDequeueOutbound(ref seq, out byte flags, pktBuf, out _))
                {
                    outCount++;
                    seenFlags |= flags;
                }
                assert(outCount > 0, "expected PTT outbound frames");
                assert((seenFlags & (byte)VoiceFlags.Shout) != 0, "expected VoiceFlags.Shout");
                assert((seenFlags & (byte)VoiceFlags.SpeakerUnderwater) != 0, "expected VoiceFlags.SpeakerUnderwater");
                assert(loopPeer.PlaybackRing.AvailableToRead >= VoiceNative.FrameSamples, "expected loopback decoded audio");
            }
        }

        private static void RunWorkerHardeningTests(Action<bool, string> assert)
        {
            // 1. Open Mic EndOfBurst drains cleanly to SpeakingLevel == 0 and LatestFlags == 0,
            //    and Shout Flag persists on FlushEndOfBurst when ShoutActive + PTT drop simultaneously.
            using (var worker = new VoiceWorker())
            {
                assert(worker.Ready, "VoiceWorker encoder not ready");
                VoicePeerAudio peer = worker.GetOrCreatePeerAudio(2);
                peer.PlaybackEnabled = 1;

                var speech = new float[VoiceNative.FrameSamples];
                for (int i = 0; i < speech.Length; i++)
                    speech[i] = 0.25f * (float)Math.Sin(2.0 * Math.PI * 220.0 * i / 48000.0);
                var silence = new float[VoiceNative.FrameSamples];
                byte[] pktBuf = new byte[VoiceNative.MaxPacketBytes];
                uint seq = 0;

                worker.TransmitNetwork = true;
                worker.PushToTalkMode = false;
                worker.NoiseSuppressionEnabled = false;
                worker.VadThreshold = 0.20f;

                for (int i = 0; i < 6; i++)
                {
                    worker.PushMicrophoneSamples(speech, speech.Length, 1);
                    worker.StepOnceForTest();
                    while (worker.TryDequeueOutbound(ref seq, out byte f, pktBuf, out int l))
                        worker.EnqueueInbound(2, (ushort)seq, f, pktBuf, l);
                }
                for (int i = 0; i < 20; i++)
                {
                    worker.PushMicrophoneSamples(silence, silence.Length, 1);
                    worker.StepOnceForTest();
                    while (worker.TryDequeueOutbound(ref seq, out byte f, pktBuf, out int l))
                        worker.EnqueueInbound(2, (ushort)seq, f, pktBuf, l);
                }
                for (int i = 0; i < 12; i++)
                    worker.StepOnceForTest();

                peer.PlaybackRing.ClearDirect();
                worker.StepOnceForTest();
                assert(peer.SpeakingLevel == 0f && peer.LatestFlags == 0,
                    "Open Mic SpeakingLevel/LatestFlags leaked after burst end (lvl=" + peer.SpeakingLevel + ", flags=" + peer.LatestFlags + ")");

                // Stranded short 2-frame PTT tap (without EndOfBurst) drains and plays after > 220 ms via FlushStrandedBurst.
                var validPkt1 = new byte[VoiceNative.MaxPacketBytes];
                var validPkt2 = new byte[VoiceNative.MaxPacketBytes];
                int len1 = 0, len2 = 0;
                worker.PushToTalkMode = true;
                worker.PushToTalkHeld = true;
                for (int i = 0; i < 2; i++)
                {
                    worker.PushMicrophoneSamples(speech, speech.Length, 1);
                    worker.StepOnceForTest();
                    while (worker.TryDequeueOutbound(ref seq, out _, pktBuf, out int pLen))
                    {
                        if (i == 0) { len1 = pLen; Array.Copy(pktBuf, validPkt1, pLen); }
                        else { len2 = pLen; Array.Copy(pktBuf, validPkt2, pLen); }
                    }
                }
                assert(len1 > 0 && len2 > 0, "failed to encode 2-frame PTT test frames");
                worker.PushToTalkHeld = false;
                worker.ResetTxCapture();
                worker.StepOnceForTest();
                while (worker.TryDequeueOutbound(ref seq, out _, pktBuf, out _)) { }
                worker.StepOnceForTest(25); // consume EOB repeat before test
                while (worker.TryDequeueOutbound(ref seq, out _, pktBuf, out _)) { }

                peer.PlaybackRing.ClearDirect();
                long beforeStrandedRx = worker.RxFrames;
                worker.EnqueueInbound(2, 500, 0, validPkt1, len1);
                worker.EnqueueInbound(2, 501, 0, validPkt2, len2);
                worker.StepOnceForTest();
                assert(worker.RxFrames == beforeStrandedRx, "2-frame burst should wait buffered until FlushStrandedBurst");
                worker.StepOnceForTest(240);
                worker.StepOnceForTest(20);
                worker.StepOnceForTest(20);
                assert(worker.RxFrames == beforeStrandedRx + 2 && peer.PlaybackRing.AvailableToRead >= VoiceNative.FrameSamples * 2,
                    "stranded 2-frame utterance failed to play after FlushStrandedBurst (rxDelta=" + (worker.RxFrames - beforeStrandedRx) + ")");
                peer.PlaybackRing.ClearDirect();

                // Simultaneous PTT + Shout release preserves Shout on EndOfBurst and emits 20 ms redundant EOB follow-up.
                worker.PushToTalkMode = true;
                worker.PushToTalkHeld = true;
                worker.ShoutActive = true;
                for (int i = 0; i < 4; i++)
                {
                    var mixed = i == 1 ? new float[VoiceNative.FrameSamples] : speech;
                    if (i == 1) mixed[0] = float.NaN;
                    worker.PushMicrophoneSamples(mixed, mixed.Length, 1);
                    worker.StepOnceForTest();
                    while (worker.TryDequeueOutbound(ref seq, out _, pktBuf, out _)) { }
                }
                worker.ShoutActive = false;
                worker.PushToTalkHeld = false;
                worker.PushMicrophoneSamples(silence, silence.Length, 1);
                worker.StepOnceForTest();
                bool sawShoutEob = false;
                uint shoutEobSeq = 0;
                while (worker.TryDequeueOutbound(ref seq, out byte endFlags, pktBuf, out _))
                {
                    if ((endFlags & (byte)VoiceFlags.EndOfBurst) != 0 && (endFlags & (byte)VoiceFlags.Shout) != 0)
                    {
                        sawShoutEob = true;
                        shoutEobSeq = seq;
                    }
                }
                assert(sawShoutEob, "FlushEndOfBurst lost Shout flag when ShoutActive released with PTT");
                worker.StepOnceForTest(5);
                assert(!worker.TryDequeueOutbound(ref seq, out _, pktBuf, out _),
                    "20 ms redundant EndOfBurst follow-up fired prematurely before deadline");
                worker.StepOnceForTest(20);
                bool sawRepeatEob = false;
                while (worker.TryDequeueOutbound(ref seq, out byte repFlags, pktBuf, out int repLen))
                {
                    if (repLen == 0 && (repFlags & (byte)VoiceFlags.EndOfBurst) != 0 && seq == shoutEobSeq)
                        sawRepeatEob = true;
                }
                assert(sawRepeatEob, "20 ms redundant EndOfBurst follow-up with matching sequence was not emitted");

                // Rapid PTT re-press within 20 ms cancels pending EndOfBurst repeat (no stale 0-byte EOB emitted).
                worker.PushToTalkHeld = true;
                worker.PushMicrophoneSamples(speech, speech.Length, 1);
                worker.StepOnceForTest(20);
                while (worker.TryDequeueOutbound(ref seq, out _, pktBuf, out _)) { }
                worker.PushToTalkHeld = false;
                worker.PushMicrophoneSamples(silence, silence.Length, 1);
                worker.StepOnceForTest(20);
                int initialPttEndCount = 0;
                while (worker.TryDequeueOutbound(ref seq, out _, pktBuf, out _)) initialPttEndCount++;
                assert(initialPttEndCount == 1, "expected 1 initial PTT EndOfBurst packet");
                worker.PushToTalkHeld = true;
                worker.PushMicrophoneSamples(speech, speech.Length, 1);
                worker.StepOnceForTest(5);
                bool staleRepeatLeaked = false;
                while (worker.TryDequeueOutbound(ref seq, out byte fNew, pktBuf, out int lNew))
                    if (lNew == 0 && (fNew & (byte)VoiceFlags.EndOfBurst) != 0) staleRepeatLeaked = true;
                worker.PushMicrophoneSamples(speech, speech.Length, 1);
                worker.StepOnceForTest(25);
                while (worker.TryDequeueOutbound(ref seq, out byte fCont, pktBuf, out int lCont))
                    if (lCont == 0 && (fCont & (byte)VoiceFlags.EndOfBurst) != 0) staleRepeatLeaked = true;
                assert(!staleRepeatLeaked, "rapid PTT re-press leaked stale pending EndOfBurst repeat");
                worker.PushToTalkHeld = false;
                worker.ResetTxCapture();
                worker.StepOnceForTest();
                worker.StepOnceForTest(25);
                while (worker.TryDequeueOutbound(ref seq, out _, pktBuf, out _)) { }

                // Open-Mic hangover end emits audio EOB at seq=S and +20ms 0-byte backup EOB at seq=S+1 (no seq collision).
                worker.PushToTalkMode = false;
                worker.NoiseSuppressionEnabled = false;
                worker.VadThreshold = 0.20f;
                worker.TransmitNetwork = true;
                worker.LoopbackEnabled = false;
                for (int i = 0; i < 2; i++)
                {
                    worker.PushMicrophoneSamples(speech, speech.Length, 1);
                    worker.StepOnceForTest(20);
                    while (worker.TryDequeueOutbound(ref seq, out _, pktBuf, out _)) { }
                }
                bool sawOpenAudioEob = false;
                uint openAudioSeq = 0;
                for (int i = 0; i < 16 && !sawOpenAudioEob; i++)
                {
                    worker.PushMicrophoneSamples(silence, silence.Length, 1);
                    worker.StepOnceForTest(20);
                    while (worker.TryDequeueOutbound(ref seq, out byte oFlags, pktBuf, out int oLen))
                    {
                        if (oLen > 0 && (oFlags & (byte)VoiceFlags.EndOfBurst) != 0)
                        {
                            sawOpenAudioEob = true;
                            openAudioSeq = seq;
                        }
                    }
                }
                assert(sawOpenAudioEob, "Open-Mic hangover did not emit final audio frame with EndOfBurst");
                worker.StepOnceForTest(5);
                assert(!worker.TryDequeueOutbound(ref seq, out _, pktBuf, out _),
                    "Open-Mic 20 ms backup EndOfBurst fired before deadline");
                worker.StepOnceForTest(20);
                bool sawOpenBackupEob = false;
                uint openBackupSeq = 0;
                while (worker.TryDequeueOutbound(ref seq, out byte bFlags, pktBuf, out int bLen))
                {
                    if (bLen == 0 && (bFlags & (byte)VoiceFlags.EndOfBurst) != 0)
                    {
                        sawOpenBackupEob = true;
                        openBackupSeq = seq;
                    }
                }
                assert(sawOpenBackupEob && openBackupSeq == unchecked((ushort)(openAudioSeq + 1)),
                    "Open-Mic backup EOB must use distinct S+1 seq (audioSeq=" + openAudioSeq + ", backupSeq=" + openBackupSeq + ")");

                // Switching TransmitNetwork=false while LoopbackEnabled=true right before final Open-Mic hangover emits net EOB with no loopback hole.
                VoicePeerAudio loopOpenPeer = worker.GetOrCreatePeerAudio(VoiceWorker.LoopbackNetId);
                loopOpenPeer.PlaybackEnabled = 1;
                long plcBeforeSwitch = worker.PlcFrames;
                long fecBeforeSwitch = worker.FecRecovered;
                for (int i = 0; i < 2; i++)
                {
                    worker.PushMicrophoneSamples(speech, speech.Length, 1);
                    worker.StepOnceForTest(20);
                    while (worker.TryDequeueOutbound(ref seq, out _, pktBuf, out _)) { }
                }
                int hangoverTicks = 0;
                for (int i = 0; i < 16 && hangoverTicks < 12; i++)
                {
                    worker.PushMicrophoneSamples(silence, silence.Length, 1);
                    worker.StepOnceForTest(20);
                    while (worker.TryDequeueOutbound(ref seq, out _, pktBuf, out _)) { }
                    if (worker.LastVadProb < worker.VadThreshold)
                        hangoverTicks++;
                }
                assert(hangoverTicks == 12, "failed to advance to final Open-Mic hangover frame");
                worker.TransmitNetwork = false;
                worker.LoopbackEnabled = true;
                worker.PushMicrophoneSamples(silence, silence.Length, 1);
                worker.StepOnceForTest(20);
                bool sawOpenSwitchEob = false;
                while (worker.TryDequeueOutbound(ref seq, out byte swOpenFlags, pktBuf, out _))
                {
                    if ((swOpenFlags & (byte)VoiceFlags.EndOfBurst) != 0) sawOpenSwitchEob = true;
                }
                assert(sawOpenSwitchEob, "Switching to loopback on final Open-Mic hangover frame dropped network EndOfBurst");
                for (int i = 0; i < 4; i++)
                {
                    worker.PushMicrophoneSamples(speech, speech.Length, 1);
                    worker.StepOnceForTest(20);
                }
                for (int i = 0; i < 2; i++) worker.StepOnceForTest(20);
                assert(loopOpenPeer.PlaybackRing.AvailableToRead >= VoiceNative.FrameSamples * 4,
                    "expected all 4 loopback frames in PlaybackRing, got " + loopOpenPeer.PlaybackRing.AvailableToRead);
                assert(worker.PlcFrames == plcBeforeSwitch && worker.FecRecovered == fecBeforeSwitch,
                    "Switching to loopback mid-burst introduced loopback sequence hole (plc=" + (worker.PlcFrames - plcBeforeSwitch) + ", fec=" + (worker.FecRecovered - fecBeforeSwitch) + ")");
                worker.LoopbackEnabled = false;
                worker.ResetTxCapture();
                worker.RemovePeer(VoiceWorker.LoopbackNetId);
                worker.StepOnceForTest(20);
                while (worker.TryDequeueOutbound(ref seq, out _, pktBuf, out _)) { }
                worker.PushToTalkMode = true;
                worker.TransmitNetwork = true;

                // ResetTxCapture mid-burst emits EndOfBurst.
                worker.PushToTalkHeld = true;
                worker.PushMicrophoneSamples(speech, speech.Length, 1);
                worker.StepOnceForTest();
                while (worker.TryDequeueOutbound(ref seq, out _, pktBuf, out _)) { }
                worker.ResetTxCapture();
                worker.StepOnceForTest();
                bool sawResetEob = false;
                while (worker.TryDequeueOutbound(ref seq, out byte rFlags, pktBuf, out _))
                {
                    if ((rFlags & (byte)VoiceFlags.EndOfBurst) != 0) sawResetEob = true;
                }
                assert(sawResetEob, "ResetTxCapture mid-burst did not emit EndOfBurst");
                worker.StepOnceForTest(25); // drain repeat before next subtest
                while (worker.TryDequeueOutbound(ref seq, out _, pktBuf, out _)) { }

                // TransmitNetwork=false while LoopbackEnabled=true emits network EndOfBurst with zero loopback sequence gap,
                // and ending loopback emits no spurious net EOB.
                worker.GetOrCreatePeerAudio(VoiceWorker.LoopbackNetId).PlaybackEnabled = 1;
                long plcSim = worker.PlcFrames;
                long fecSim = worker.FecRecovered;
                worker.LoopbackEnabled = true;
                worker.PushToTalkHeld = true;
                worker.PushMicrophoneSamples(speech, speech.Length, 1);
                worker.StepOnceForTest(20);
                while (worker.TryDequeueOutbound(ref seq, out _, pktBuf, out _)) { }
                worker.TransmitNetwork = false;
                worker.PushMicrophoneSamples(speech, speech.Length, 1);
                worker.StepOnceForTest(20);
                bool sawLoopSwitchEob = false;
                while (worker.TryDequeueOutbound(ref seq, out byte swFlags, pktBuf, out _))
                {
                    if ((swFlags & (byte)VoiceFlags.EndOfBurst) != 0) sawLoopSwitchEob = true;
                }
                assert(sawLoopSwitchEob, "Switching to loopback mid-burst did not emit network EndOfBurst");
                for (int i = 0; i < 3; i++)
                {
                    worker.PushMicrophoneSamples(speech, speech.Length, 1);
                    worker.StepOnceForTest(20);
                }
                worker.StepOnceForTest(20);
                assert(worker.PlcFrames == plcSim && worker.FecRecovered == fecSim,
                    "Dropping TransmitNetwork while LoopbackEnabled caused loopback sequence gap (plc=" + (worker.PlcFrames - plcSim) + ", fec=" + (worker.FecRecovered - fecSim) + ")");
                worker.PushToTalkHeld = false;
                worker.PushMicrophoneSamples(silence, silence.Length, 1);
                worker.StepOnceForTest(20);
                assert(!worker.TryDequeueOutbound(ref seq, out _, pktBuf, out _),
                    "Ending MicTest without _wasNetworkBurst emitted spurious network EndOfBurst");

                // Rapid peer churn + ClearRemotePeers(keepLoopback).
                worker.GetOrCreatePeerAudio(VoiceWorker.LoopbackNetId);
                for (int r = 0; r < 5; r++)
                {
                    worker.RemovePeer(3);
                    worker.GetOrCreatePeerAudio(3).PlaybackEnabled = 1;
                    worker.StepOnceForTest();
                }
                worker.ClearRemotePeers(keepLoopback: true);
                worker.StepOnceForTest();
                worker.ClearRemotePeers(keepLoopback: false);
                worker.StepOnceForTest();
            }
        }
    }
}
