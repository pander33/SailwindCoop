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
        public static void TestAuditClearWatermark(Action<bool, string> assert)
        {
            var ring = new SpscFloatRing(255);
            var samples = new float[256];
            var output = new float[256];
            // Cross the physical end of the array between requests, then preserve new samples.
            ring.Write(samples, 0, 230);
            ring.TrimTo(0);
            ring.Write(samples, 0, 20);
            ring.RequestClear();
            ring.Write(samples, 0, 30);
            ring.RequestClear();
            samples[0] = 0.75f;
            ring.Write(samples, 0, 1);
            assert(ring.AvailableToRead == 1 && ring.Read(output, 0, 256) == 1 && output[0] == 0.75f,
                "Wrapped clear keeps only samples after the latest watermark");

            // Two publishers, one writer, no writes after the final request until both are done.
            var other = new Thread(() =>
            {
                for (int i = 0; i < 2048; i++) ring.RequestClear();
            });
            other.Start();
            for (int i = 0; i < 1024; i++)
            {
                ring.Write(samples, 0, 32);
                ring.RequestClear();
                ring.ConsumeClearIfRequested();
            }
            assert(other.Join(5000), "Concurrent clear publisher must finish");
            ring.Write(samples, 0, 1);
            assert(ring.Read(output, 0, output.Length) == 1 && output[0] == 0.75f,
                "A delayed clear never rewinds the reader or drops a later sample");
            ring.RequestClear();
            assert(ring.ConsumeClearIfRequested() && !ring.ConsumeClearIfRequested(), "An empty-ring clear is consumed once");
        }

        public static void Run(Action<string, Action> test, Action<bool, string> assert, string tempDir)
        {
            test("Audio: concurrent clear across a wrapped sample boundary", () => TestAuditClearWatermark(assert));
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

                // Pre-playout rewind ignores delayed packet >= SlotCount (32) behind newest buffered packet (modulo slot collision guard).
                jb.Reset();
                payload[0] = 182; jb.Push(82, 0, payload, 8);
                payload[0] = 183; jb.Push(83, 0, payload, 8);
                payload[0] = 151; jb.Push(51, 0, payload, 8);
                payload[0] = 184; jb.Push(84, 0, payload, 8);
                assert(jb.PopNext(out JitterStep g82) && g82.Data[0] == 182, "expected seq 82 after 32-span rewind guard");
                assert(jb.PopNext(out JitterStep g83) && g83.Data[0] == 183, "32-span pre-playout rewind overwrote newest seq 83 modulo SlotCount");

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

                // Smart multi-channel downmix (single-active-channel XLR unity, phase-inverted stereo, 4ch single-mic).
                var dmixOut = new float[16];
                var dmixIn2 = new float[32];
                for (int i = 0; i < 16; i++) { dmixIn2[i * 2] = 0.30f; dmixIn2[i * 2 + 1] = 0f; }
                ring.ClearDirect();
                ring.WriteInterleavedToMono(dmixIn2, 16, 2);
                ring.Read(dmixOut, 0, 16);
                assert(Math.Abs(dmixOut[0] - 0.30f) < 1e-4f, "XLR left-only channel halved: " + dmixOut[0]);

                for (int i = 0; i < 16; i++) { dmixIn2[i * 2] = 0f; dmixIn2[i * 2 + 1] = -0.24f; }
                ring.ClearDirect();
                ring.WriteInterleavedToMono(dmixIn2, 16, 2);
                ring.Read(dmixOut, 0, 16);
                assert(Math.Abs(dmixOut[0] - (-0.24f)) < 1e-4f, "right-only channel halved: " + dmixOut[0]);

                for (int i = 0; i < 16; i++) { dmixIn2[i * 2] = 0.28f; dmixIn2[i * 2 + 1] = -0.28f; }
                ring.ClearDirect();
                ring.WriteInterleavedToMono(dmixIn2, 16, 2);
                ring.Read(dmixOut, 0, 16);
                assert(Math.Abs(dmixOut[0] - 0.28f) < 1e-4f, "anti-phase stereo cancelled instead of aligned: " + dmixOut[0]);

                for (int i = 0; i < 16; i++) { dmixIn2[i * 2] = 0.25f; dmixIn2[i * 2 + 1] = 0.25f; }
                ring.ClearDirect();
                ring.WriteInterleavedToMono(dmixIn2, 16, 2);
                ring.Read(dmixOut, 0, 16);
                assert(Math.Abs(dmixOut[0] - 0.25f) < 1e-4f, "correlated stereo mismatch: " + dmixOut[0]);

                var dmixIn4 = new float[16 * 4];
                for (int i = 0; i < 16; i++) dmixIn4[i * 4 + 2] = 0.22f;
                ring.ClearDirect();
                ring.WriteInterleavedToMono(dmixIn4, 16, 4);
                ring.Read(dmixOut, 0, 16);
                assert(Math.Abs(dmixOut[0] - 0.22f) < 1e-4f, "4-channel single active mic attenuated: " + dmixOut[0]);

                // OnePoleHighShelf vocal presence boost + NaN resilience.
                var shelf = new OnePoleHighShelf(2200f, 0.45f, 48000);
                var shelfBuf = new float[VoiceNative.FrameSamples];
                for (int f = 0; f < 2; f++)
                {
                    for (int i = 0; i < shelfBuf.Length; i++)
                        shelfBuf[i] = 0.1f * (float)Math.Sin(2.0 * Math.PI * 200.0 * (f * shelfBuf.Length + i) / 48000.0);
                    shelf.ProcessInPlace(shelfBuf, shelfBuf.Length);
                }
                double e200 = 0.0;
                for (int i = 0; i < shelfBuf.Length; i++) e200 += shelfBuf[i] * shelfBuf[i];
                shelf.Reset();
                for (int f = 0; f < 2; f++)
                {
                    for (int i = 0; i < shelfBuf.Length; i++)
                        shelfBuf[i] = 0.1f * (float)Math.Sin(2.0 * Math.PI * 4000.0 * (f * shelfBuf.Length + i) / 48000.0);
                    shelf.ProcessInPlace(shelfBuf, shelfBuf.Length);
                }
                double e4000 = 0.0;
                for (int i = 0; i < shelfBuf.Length; i++) e4000 += shelfBuf[i] * shelfBuf[i];
                double rms200 = Math.Sqrt(e200 / shelfBuf.Length);
                double rms4000 = Math.Sqrt(e4000 / shelfBuf.Length);
                assert(rms4000 > rms200 * 1.25, "OnePoleHighShelf did not boost 4 kHz presence (200=" + rms200 + ", 4k=" + rms4000 + ")");
                var shelfNan = new float[] { float.NaN, 0.2f, float.PositiveInfinity, -0.3f, float.NegativeInfinity, 0.1f };
                shelf.ProcessInPlace(shelfNan, shelfNan.Length);
                for (int i = 0; i < shelfNan.Length; i++)
                    assert(!float.IsNaN(shelfNan[i]) && !float.IsInfinity(shelfNan[i]), "OnePoleHighShelf leaked NaN/Inf");

                // RnnoiseDryDelay exact 960-sample delay alignment + NaN resilience.
                var dryDelay = new RnnoiseDryDelay();
                var dryIn = new float[VoiceNative.FrameSamples];
                var wetOut = new float[VoiceNative.FrameSamples];
                for (int i = 0; i < dryIn.Length; i++) dryIn[i] = 0.25f;
                dryDelay.BlendAndAdvance(dryIn, wetOut, speechActive: true);
                assert(Math.Abs(wetOut[0]) < 1e-5f, "RnnoiseDryDelay emitted signal without 960-sample delay");
                Array.Clear(dryIn, 0, dryIn.Length);
                Array.Clear(wetOut, 0, wetOut.Length);
                dryDelay.BlendAndAdvance(dryIn, wetOut, speechActive: true);
                assert(wetOut[0] > 0.01f, "RnnoiseDryDelay failed to deliver 960-sample delayed frame 0 (got " + wetOut[0] + ")");
                dryIn[0] = float.NaN;
                wetOut[0] = float.PositiveInfinity;
                dryDelay.BlendAndAdvance(dryIn, wetOut, speechActive: true);
                for (int i = 0; i < wetOut.Length; i++)
                    assert(!float.IsNaN(wetOut[i]) && !float.IsInfinity(wetOut[i]), "RnnoiseDryDelay leaked NaN/Inf");

                // FallbackRmsVad settles cleanly to quiet mic floors (~0.0005) and detects quiet speech (~0.0055).
                var quietVad = new FallbackRmsVad();
                var quietNoise = new float[VoiceNative.FrameSamples];
                for (int i = 0; i < quietNoise.Length; i++)
                    quietNoise[i] = 0.0005f * (float)Math.Sqrt(2.0) * (float)Math.Sin(2.0 * Math.PI * 240.0 * i / 48000.0);
                for (int f = 0; f < 120; f++)
                    quietVad.Evaluate(quietNoise, quietNoise.Length, out _);
                var quietSpeech = new float[VoiceNative.FrameSamples];
                for (int i = 0; i < quietSpeech.Length; i++)
                    quietSpeech[i] = 0.0055f * (float)Math.Sqrt(2.0) * (float)Math.Sin(2.0 * Math.PI * 240.0 * i / 48000.0);
                float qProb = quietVad.Evaluate(quietSpeech, quietSpeech.Length, out _);
                assert(qProb >= 0.45f, "FallbackRmsVad failed to open for quiet speech on clean mic (prob=" + qProb + ", floor=" + quietVad.NoiseFloor + ")");

                // ConsumeClearIfRequested on already-empty ring still returns true so downstream accumulators reset.
                ring.ClearDirect();
                ring.RequestClear();
                assert(ring.ConsumeClearIfRequested(), "ConsumeClearIfRequested returned false on empty ring");

                // Stateful EMA downmix preserves unity gain and zero clicks across 128/32/8/1 chunk boundaries.
                var xlrRing = new SpscFloatRing(65536);
                int[] chunkSizes = new[] { 128, 32, 8, 1 };
                var xlrChunk = new float[128 * 2];
                int samplePos = 0, chunkIdx = 0;
                while (samplePos < 48000)
                {
                    int nFrames = Math.Min(chunkSizes[chunkIdx++ % chunkSizes.Length], 48000 - samplePos);
                    for (int i = 0; i < nFrames; i++)
                    {
                        int sIdx = samplePos + i;
                        xlrChunk[i * 2] = 0.08f * (float)Math.Sin(2.0 * Math.PI * 220.0 * sIdx / 48000.0);
                        xlrChunk[i * 2 + 1] = 0.0012f * (((sIdx % 7) - 3) / 3.0f);
                    }
                    xlrRing.WriteInterleavedToMono(xlrChunk, nFrames, 2);
                    samplePos += nFrames;
                }
                var xlrOut = new float[48000];
                int xlrRead = xlrRing.Read(xlrOut, 0, xlrOut.Length);
                assert(xlrRead == 48000, "expected 48000 downmixed XLR samples, got " + xlrRead);
                double xlrSq = 0.0;
                float maxXlrStep = 0f;
                for (int i = 24000; i < xlrRead; i++)
                {
                    xlrSq += xlrOut[i] * xlrOut[i];
                    float d = Math.Abs(xlrOut[i] - xlrOut[i - 1]);
                    if (d > maxXlrStep) maxXlrStep = d;
                }
                double xlrRms = Math.Sqrt(xlrSq / 24000);
                assert(xlrRms > 0.054 && xlrRms < 0.059 && maxXlrStep < 0.01f,
                    "128/32/8/1 XLR downmix clicked or lost gain (rms=" + xlrRms + ", maxStep=" + maxXlrStep + ")");

                // Off-axis dual-capsule stereo (7-sample ITD on 220 Hz + 3.5 kHz) keeps consistent mode across 128/32/8/1 chunks.
                xlrRing.ClearDirect();
                samplePos = 0; chunkIdx = 0;
                Func<int, float> sigFn = idx =>
                {
                    double t = idx / 48000.0;
                    return 0.06f * (float)Math.Sin(2.0 * Math.PI * 220.0 * t) + 0.04f * (float)Math.Sin(2.0 * Math.PI * 3500.0 * t);
                };
                while (samplePos < 48000)
                {
                    int nFrames = Math.Min(chunkSizes[chunkIdx++ % chunkSizes.Length], 48000 - samplePos);
                    for (int i = 0; i < nFrames; i++)
                    {
                        int sIdx = samplePos + i;
                        xlrChunk[i * 2] = sigFn(sIdx);
                        xlrChunk[i * 2 + 1] = sigFn(sIdx - 7);
                    }
                    xlrRing.WriteInterleavedToMono(xlrChunk, nFrames, 2);
                    samplePos += nFrames;
                }
                xlrRing.Read(xlrOut, 0, xlrOut.Length);
                double itdMaxStep = 0.0;
                for (int i = 24000; i < 48000; i++)
                {
                    double d = Math.Abs(xlrOut[i] - xlrOut[i - 1]);
                    if (d > itdMaxStep) itdMaxStep = d;
                }
                assert(itdMaxStep < 0.025, "7-sample ITD dual-mic had polarity-flip spike (maxStep=" + itdMaxStep + ")");

                // Hardware mute (0.0f) does not decay FallbackRmsVad floor down to 0.0004f and lock on upon unmute.
                var hwMuteVad = new FallbackRmsVad();
                var digitalSilence = new float[VoiceNative.FrameSamples];
                for (int f = 0; f < 150; f++)
                    hwMuteVad.Evaluate(digitalSilence, digitalSilence.Length, out _);
                var roomHiss = new float[VoiceNative.FrameSamples];
                for (int i = 0; i < roomHiss.Length; i++)
                    roomHiss[i] = 0.004f * (float)Math.Sqrt(2.0) * (float)Math.Sin(2.0 * Math.PI * 240.0 * i / 48000.0);
                float unmuteProb = 0f;
                for (int f = 0; f < 20; f++)
                    unmuteProb = hwMuteVad.Evaluate(roomHiss, roomHiss.Length, out _);
                assert(unmuteProb < 0.35f && hwMuteVad.NoiseFloor >= 0.002f,
                    "FallbackRmsVad locked Open Mic ON after hardware mute (prob=" + unmuteProb + ", floor=" + hwMuteVad.NoiseFloor + ")");
            });

            test("VoiceWorker: synchronous TX->RX pipeline with native RNNoise and ForceFallbackGate", () =>
            {
                RunWorkerRoundTrip(assert, useFallbackGate: false);
                RunWorkerRoundTrip(assert, useFallbackGate: true);
                RunWorkerPttAndLoopbackTest(assert);
                RunWorkerHardeningTests(assert);
                RunQuietVoiceAndPreRollTests(assert);
                RunCycle1HardeningTests(assert);
                RunCycle2HardeningTests(assert);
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

                store.Set("netid-5", true, 0.25f);
                store.Set("netid-6", true, 0.30f);
                store.RemoveTransient(5);
                assert(!store.IsMuted("netid-5") && store.IsMuted("netid-6"), "RemoveTransient did not remove only netid-5");
                store.ClearTransient();
                assert(!store.IsMuted("netid-6") && store.IsMuted("peerA"), "ClearTransient did not purge transient keys while keeping durable keys");
            });

            test("VoiceAvatarVisuals: normalizes speaking level, rejects NaN/Inf, and smooths envelope attack/release", () =>
            {
                assert(VoiceAvatarVisuals.NormalizeSpeakingLevel(float.NaN) == 0f, "NaN should normalize to 0");
                assert(VoiceAvatarVisuals.NormalizeSpeakingLevel(float.PositiveInfinity) == 0f, "+Inf should normalize to 0");
                assert(VoiceAvatarVisuals.NormalizeSpeakingLevel(-0.5f) == 0f, "negative input should normalize to 0");
                assert(VoiceAvatarVisuals.NormalizeSpeakingLevel(0.02f) == 0f, "noise floor should normalize to 0");
                float mid = VoiceAvatarVisuals.NormalizeSpeakingLevel(0.285f);
                assert(Math.Abs(mid - 0.5f) < 1e-3f, "expected 0.5 midpoint, got " + mid);
                assert(VoiceAvatarVisuals.NormalizeSpeakingLevel(0.95f) == 1f, "loud speech should clamp to 1");

                float env = VoiceAvatarVisuals.StepEnvelope(0f, 1f, 0.04f);
                assert(env > 0.50f && env < 1f, "expected fast attack > 0.5, got " + env);
                float released = VoiceAvatarVisuals.StepEnvelope(1f, 0f, 0.04f);
                assert((1f - released) < env, "expected slower release than attack (attack=" + env + ", decay=" + (1f - released) + ")");

                float tail = 0.01f;
                for (int i = 0; i < 40 && tail > 0f; i++)
                    tail = VoiceAvatarVisuals.StepEnvelope(tail, 0f, 0.05f);
                assert(tail == 0f, "envelope release should snap to exact zero cleanly, got " + tail);
                assert(VoiceAvatarVisuals.StepEnvelope(float.NaN, float.PositiveInfinity, float.NaN) == 0f, "NaN/Inf envelope inputs must sanitize to 0");
            });

            test("VoiceAvatarVisuals: head micro-nods stay bounded and zero at rest", () =>
            {
                VoiceAvatarVisuals.ComputeHeadMotion(0.01f, true, 1.2f, 0.5f, out float p0, out float r0, out float y0);
                assert(p0 == 0f && r0 == 0f && y0 == 0f, "quiet avatar should have zero head motion");
                VoiceAvatarVisuals.ComputeHeadMotion(float.NaN, false, 1f, 0f, out p0, out r0, out y0);
                assert(p0 == 0f && r0 == 0f && y0 == 0f, "NaN envelope should produce zero head motion");
                VoiceAvatarVisuals.ComputeHeadMotion(float.PositiveInfinity, false, 1f, 0f, out p0, out r0, out y0);
                assert(p0 == 0f && r0 == 0f && y0 == 0f, "+Inf envelope should produce zero head motion");

                float minP = float.MaxValue, maxP = float.MinValue;
                for (int i = 0; i < 20; i++)
                {
                    float t = i * 0.07f;
                    VoiceAvatarVisuals.ComputeHeadMotion(0.8f, false, t, 0.4f, out float pn, out float rn, out float yn);
                    assert(pn >= -2.2f && pn <= 2.7f && Math.Abs(rn) <= 1.35f && Math.Abs(yn) <= 0.85f,
                        "normal head motion out of bounds: " + pn + "/" + rn + "/" + yn);
                    VoiceAvatarVisuals.ComputeHeadMotion(0.8f, true, t, 0.4f, out float ps, out float rs, out float ys);
                    assert(ps >= -2.6f && ps <= 3.5f && Math.Abs(rs) <= 1.85f && Math.Abs(ys) <= 1.25f,
                        "shout head motion out of bounds: " + ps + "/" + rs + "/" + ys);
                    if (ps < minP) minP = ps;
                    if (ps > maxP) maxP = ps;
                }
                assert(maxP - minP > 1.5f, "head motion did not oscillate naturally over time");
            });

            test("VoiceAvatarVisuals: shout hand hold bridges short pauses and selects a free hand", () =>
            {
                float silentHold = VoiceAvatarVisuals.StepShoutCupHold(0f, true, 0.01f, 0.02f);
                assert(silentHold == 0f, "holding shout in silence from rest must stay 0, got " + silentHold);

                float hold = VoiceAvatarVisuals.StepShoutCupHold(0f, true, 0.4f, 0.02f);
                assert(Math.Abs(hold - 0.45f) < 1e-4f, "expected 0.45s hold on shout speech");
                hold = VoiceAvatarVisuals.StepShoutCupHold(hold, true, 0.01f, 0.20f);
                hold = VoiceAvatarVisuals.StepShoutCupHold(hold, true, 0.01f, 0.10f);
                assert(hold > 0.10f, "expected shout cup hold to bridge 0.30s inter-word pause, got " + hold);

                float drop = VoiceAvatarVisuals.StepShoutCupHold(hold, false, 0.5f, 0.05f);
                assert(drop <= 0.071f, "stopping shout key must clamp remaining hold fast, got " + drop);
                drop = VoiceAvatarVisuals.StepShoutCupHold(drop, false, 0.5f, 0.10f);
                assert(drop == 0f, "hold should reach zero quickly after shout ends");

                assert(VoiceAvatarVisuals.TryGetShoutCupHand(true, false, false, false, false, false, false, 15f,
                    out bool r1, out float x1, out float y1, out float z1) && r1 && x1 < 0f && y1 > 0.2f && z1 > 0.2f,
                    "both hands free should pick right hand beside mouth");
                assert(VoiceAvatarVisuals.TryGetShoutCupHand(true, false, false, false, false, true, false, float.NaN,
                    out bool r2, out float x2, out float y2, out _) && !r2 && x2 < 0f && !float.IsNaN(y2),
                    "busy right hand should fall back to free left hand and sanitize NaN pitch");
                assert(!VoiceAvatarVisuals.TryGetShoutCupHand(true, false, false, false, false, true, true, 0f, out _, out _, out _, out _),
                    "both hands busy must suppress shout cup hand");
                assert(!VoiceAvatarVisuals.TryGetShoutCupHand(true, true, false, false, false, false, false, 0f, out _, out _, out _, out _),
                    "lying must suppress shout cup hand");
                assert(!VoiceAvatarVisuals.TryGetShoutCupHand(true, false, true, false, false, false, false, 0f, out _, out _, out _, out _),
                    "chartNav must suppress shout cup hand");
                assert(!VoiceAvatarVisuals.TryGetShoutCupHand(true, false, false, true, false, false, false, 0f, out _, out _, out _, out _),
                    "emoteActive must suppress shout cup hand");
                assert(!VoiceAvatarVisuals.TryGetShoutCupHand(true, false, false, false, true, false, false, 0f, out _, out _, out _, out _),
                    "two-handed eye item must suppress shout cup hand");
                assert(!VoiceAvatarVisuals.TryGetShoutCupHand(false, false, false, false, false, false, false, 0f, out _, out _, out _, out _),
                    "inactive shoutCup must return false");
            });

            test("VoiceAvatarVisuals: mouth effects obey wave mode, underwater bubbles, and cold speech vapor", () =>
            {
                VoiceAvatarVisuals.ComputeMouthEffects(0.6f, false, false, VoiceAvatarVisuals.WavesAlways, 0f, false, false,
                    out float nRate, out float nScale, out float nBub, out float nBreath);
                assert(nRate > 2f && nScale > 0.9f && nBub == 0f && nBreath == 0f, "Always mode above water normal failed");

                VoiceAvatarVisuals.ComputeMouthEffects(0.6f, true, false, VoiceAvatarVisuals.WavesAlways, 0f, false, false,
                    out float sRate, out float sScale, out _, out _);
                assert(sRate > nRate && sScale > nScale, "shout waves should be stronger/faster than normal speech");

                VoiceAvatarVisuals.ComputeMouthEffects(0.6f, false, false, VoiceAvatarVisuals.WavesShoutOnly, 0f, false, false,
                    out float soNormalRate, out _, out _, out _);
                VoiceAvatarVisuals.ComputeMouthEffects(0.6f, true, false, VoiceAvatarVisuals.WavesShoutOnly, 0f, false, false,
                    out float soShoutRate, out _, out _, out _);
                assert(soNormalRate == 0f && soShoutRate > 0f, "ShoutOnly should emit only on shout");

                VoiceAvatarVisuals.ComputeMouthEffects(0.8f, true, false, VoiceAvatarVisuals.WavesOff, 0f, false, false,
                    out float offRate, out _, out _, out _);
                assert(offRate == 0f, "WavesOff must never emit waves");

                VoiceAvatarVisuals.ComputeMouthEffects(0.7f, true, true, VoiceAvatarVisuals.WavesAlways, 0.9f, false, false,
                    out float uwWave, out _, out float uwBubShout, out float uwBreath);
                VoiceAvatarVisuals.ComputeMouthEffects(0.7f, false, true, VoiceAvatarVisuals.WavesAlways, 0.9f, false, false,
                    out _, out _, out float uwBubNorm, out _);
                assert(uwWave == 0f && uwBreath == 0f && uwBubShout > uwBubNorm && uwBubNorm > 0f,
                    "underwater speech must suppress waves/cold breath and emit rising bubbles");

                VoiceAvatarVisuals.ComputeMouthEffects(0.7f, false, false, VoiceAvatarVisuals.WavesOff, 0.7f, false, false,
                    out _, out _, out _, out float coldBreath);
                VoiceAvatarVisuals.ComputeMouthEffects(0.7f, false, false, VoiceAvatarVisuals.WavesOff, 0.7f, true, false,
                    out _, out _, out _, out float smokingBreath);
                VoiceAvatarVisuals.ComputeMouthEffects(0.7f, false, false, VoiceAvatarVisuals.WavesOff, 0.1f, false, false,
                    out _, out _, out _, out float warmBreath);
                assert(coldBreath > 0f && smokingBreath == 0f && warmBreath == 0f,
                    "cold speech vapor mismatch (cold=" + coldBreath + ", smoking=" + smokingBreath + ", warm=" + warmBreath + ")");

                VoiceAvatarVisuals.ComputeMouthEffects(0.03f, true, true, VoiceAvatarVisuals.WavesAlways, 0.9f, false, false,
                    out float silW, out _, out float silBub, out float silBreath);
                assert(silW == 0f && silBub == 0f && silBreath == 0f, "below-threshold envelope must not emit particles");

                VoiceAvatarVisuals.ComputeMouthEffects(float.NaN, true, false, VoiceAvatarVisuals.WavesAlways, float.NaN, false, false,
                    out float nanW, out _, out float nanBub, out float nanBreath);
                assert(nanW == 0f && nanBub == 0f && nanBreath == 0f, "NaN inputs to ComputeMouthEffects must produce zero emission");

                VoiceAvatarVisuals.ComputeMouthEffects(0.8f, false, false, VoiceAvatarVisuals.WavesAlways, 0.9f, false, true,
                    out _, out _, out _, out float lyingBreath);
                assert(lyingBreath == 0f, "lying must suppress cold speech vapor");
            });

            test("VoiceAvatarVisuals: AdvanceState clears shout on normal speech, preserves underwater tail, and resets when muted", () =>
            {
                // 1) Shout -> continuous normal speech: ShoutOnly waves & cupped hand must drop promptly without latching.
                var st = default(VoiceAvatarVisuals.VoiceVisualState);
                for (int i = 0; i < 4; i++)
                {
                    VoiceAvatarVisuals.AdvanceState(ref st, true, 0.6f, true, false, 0.02f, out bool vs, out bool vu);
                    assert(vs && !vu && st.ShoutCupHold > 0.4f, "expected shout visuals active");
                }
                VoiceAvatarVisuals.AdvanceState(ref st, true, 0.6f, false, false, 0.02f, out bool vsNorm, out _);
                assert(!vsNorm, "continuing with normal speech must clear visualShout immediately");
                VoiceAvatarVisuals.ComputeMouthEffects(st.Envelope, vsNorm, false, VoiceAvatarVisuals.WavesShoutOnly, 0f, false, false,
                    out float shoutOnlyRate, out _, out _, out _);
                assert(shoutOnlyRate == 0f, "ShoutOnly mode must stop wave emission on switch to normal speech");
                assert(st.ShoutCupHold <= 0.12f, "ShoutCupHold must clamp <= 0.12s when shout clears, got " + st.ShoutCupHold);
                for (int i = 0; i < 6; i++)
                    VoiceAvatarVisuals.AdvanceState(ref st, true, 0.6f, false, false, 0.025f, out _, out _);
                assert(st.ShoutCupHold == 0f, "ShoutCupHold must finish dropping within 0.15s of normal speech, got " + st.ShoutCupHold);

                // 2) Underwater utterance -> _speakingHoldUntil silence tail: rawUnderwater drops with LatestFlags=0 while level==0.
                var uw = default(VoiceAvatarVisuals.VoiceVisualState);
                for (int i = 0; i < 4; i++)
                    VoiceAvatarVisuals.AdvanceState(ref uw, true, 0.7f, false, true, 0.02f, out _, out _);
                for (int i = 0; i < 15; i++)
                {
                    VoiceAvatarVisuals.AdvanceState(ref uw, true, 0f, false, false, 0.02f, out _, out bool tailUw);
                    if (uw.Envelope > 0.001f)
                    {
                        assert(tailUw, "underwater latch dropped before envelope decayed at step " + i + " (env=" + uw.Envelope + ")");
                        VoiceAvatarVisuals.ComputeMouthEffects(uw.Envelope, false, tailUw, VoiceAvatarVisuals.WavesAlways, 0.9f, false, false,
                            out float tailWave, out _, out _, out float tailCold);
                        assert(tailWave == 0f && tailCold == 0f, "underwater tail leaked air waves or cold breath");
                    }
                }
                for (int i = 0; i < 40 && uw.Envelope > 0f; i++)
                    VoiceAvatarVisuals.AdvanceState(ref uw, true, 0f, false, false, 0.03f, out _, out _);
                assert(uw.Envelope == 0f && !uw.LatchUnderwater && !uw.LatchShout, "latch failed to clear after decay");

                // 3) Mute / voice disabled resets state immediately.
                VoiceAvatarVisuals.AdvanceState(ref st, false, 0.8f, true, true, 0.02f, out bool mShout, out bool mUw);
                assert(st.Envelope == 0f && st.ShoutCupHold == 0f && !mShout && !mUw && !st.LatchShout && !st.LatchUnderwater,
                    "voiceAllowed=false must immediately zero all visual state");
            });

            test("CoopSettingsLogic: clamps, cycles, and formats voice visual modes", () =>
            {
                assert(CoopSettingsLogic.ClampVoiceWavesMode(-5) == CoopSettingsLogic.VoiceWavesOff, "Clamp low failed");
                assert(CoopSettingsLogic.ClampVoiceWavesMode(1) == CoopSettingsLogic.VoiceWavesShoutOnly, "Clamp mid failed");
                assert(CoopSettingsLogic.ClampVoiceWavesMode(99) == CoopSettingsLogic.VoiceWavesAlways, "Clamp high failed");
                assert(CoopSettingsLogic.CycleVoiceWavesMode(2, 1) == 0, "Cycle forward wrap failed");
                assert(CoopSettingsLogic.CycleVoiceWavesMode(0, -1) == 2, "Cycle backward wrap failed");
                assert(CoopSettingsLogic.CycleVoiceWavesMode(1, 1) == 2, "Cycle mid->high failed");
                assert(CoopSettingsLogic.FormatVoiceWavesMode(0) == "Off", "Format Off failed");
                assert(CoopSettingsLogic.FormatVoiceWavesMode(1) == "Shout only", "Format Shout only failed");
                assert(CoopSettingsLogic.FormatVoiceWavesMode(2) == "Always", "Format Always failed");
            });

            test("VoiceAvatarVisuals: Pass 2 regressions (inter-word shout pause, yaw cupping, sequence expiry)", () =>
            {
                // 1) Inter-word shout pause (~360 ms) with normalizedLevel=0 but rawShout=true keeps ShoutCupHold bridging and refreshes on word 2.
                var cup = default(VoiceAvatarVisuals.VoiceVisualState);
                for (int i = 0; i < 4; i++)
                    VoiceAvatarVisuals.AdvanceState(ref cup, true, 0.6f, true, false, 0.02f, out _, out _);
                assert(cup.ShoutCupHold >= 0.44f, "expected 0.45s shout hold after word 1");
                for (int i = 0; i < 18; i++)
                {
                    VoiceAvatarVisuals.AdvanceState(ref cup, true, 0f, true, false, 0.02f, out _, out _);
                    assert(cup.ShoutCupHold > 0.08f, "ShoutCupHold dropped prematurely at pause step " + i + " (hold=" + cup.ShoutCupHold + ")");
                }
                VoiceAvatarVisuals.AdvanceState(ref cup, true, 0.55f, true, false, 0.02f, out _, out _);
                assert(Math.Abs(cup.ShoutCupHold - 0.45f) < 1e-4f, "word 2 failed to refresh ShoutCupHold to 0.45s");

                // 2) Yaw-aware shout cup targeting tracks turned head and stays within arm reach.
                assert(VoiceAvatarVisuals.TryGetShoutCupHand(true, false, false, false, false, false, false, 0f,
                    out bool r0, out float x0, out _, out float z0, lookYawDeg: 0f)
                    && r0 && Math.Abs(x0 + 0.18f) < 1e-4f && Math.Abs(z0 - 0.32f) < 1e-4f,
                    "yaw=0 regression failed");
                assert(VoiceAvatarVisuals.TryGetShoutCupHand(true, false, false, false, false, false, false, 0f,
                    out bool rPos, out float xPos, out float yPos, out float zPos, lookYawDeg: 60f)
                    && rPos && xPos > 0f && zPos < 0.20f
                    && Math.Sqrt(xPos * xPos + yPos * yPos + zPos * zPos) < 0.85f,
                    "yaw=+60 right-hand cupping mismatch: " + xPos + "/" + yPos + "/" + zPos);
                assert(VoiceAvatarVisuals.TryGetShoutCupHand(true, false, false, false, false, false, false, 0f,
                    out bool rNeg, out float xNeg, out float yNeg, out float zNeg, lookYawDeg: -60f)
                    && rNeg && xNeg < -0.40f
                    && Math.Sqrt(xNeg * xNeg + yNeg * yNeg + zNeg * zNeg) < 0.85f,
                    "yaw=-60 right-hand cross-body cupping mismatch: " + xNeg + "/" + yNeg + "/" + zNeg);
                assert(VoiceAvatarVisuals.TryGetShoutCupHand(true, false, false, false, false, true, false, 0f,
                    out bool lPos, out float lxPos, out float lyPos, out float lzPos, lookYawDeg: 60f)
                    && !lPos && lxPos < -0.40f
                    && Math.Sqrt(lxPos * lxPos + lyPos * lyPos + lzPos * lzPos) < 0.85f,
                    "yaw=+60 left-hand fallback mismatch: " + lxPos + "/" + lyPos + "/" + lzPos);
                assert(VoiceAvatarVisuals.TryGetShoutCupHand(true, false, false, false, false, false, false, 0f,
                    out _, out float nx, out float ny, out float nz, lookYawDeg: float.NaN)
                    && !float.IsNaN(nx) && !float.IsNaN(ny) && !float.IsNaN(nz),
                    "NaN lookYawDeg must sanitize cleanly");
                assert(VoiceAvatarVisuals.TryGetShoutCupHand(true, false, false, false, false, false, false, 0f,
                    out _, out float ix, out float iy, out float iz, lookYawDeg: float.PositiveInfinity)
                    && !float.IsInfinity(ix) && !float.IsInfinity(iy) && !float.IsInfinity(iz),
                    "+Inf lookYawDeg must sanitize cleanly");

                // 3) Audio sequence tracking handles ushort wraparound, rejects short-window stale packets, and expires on >1s silence.
                assert(VoiceAvatarVisuals.IsAudioSeqNewest(false, 0, 0f, 123, 1f), "first seq must be newest");
                assert(VoiceAvatarVisuals.IsAudioSeqNewest(true, 65535, 10f, 0, 10.02f), "ushort wraparound 65535->0 must be newest");
                assert(!VoiceAvatarVisuals.IsAudioSeqNewest(true, 100, 10f, 98, 10.05f), "stale seq within 1s must be rejected");
                assert(VoiceAvatarVisuals.IsAudioSeqNewest(true, 100, 10f, 45100, 900f),
                    "seq in opposite half after >1s silence must reset instead of wedging");
            });

            test("VoiceNative: stereo 48 kHz music Opus round-trip and PLC", () =>
            {
                VoiceNative.EnsureLoaded();
                assert(VoiceNative.OpusReady, "sailwind_opus.dll failed to load: " + VoiceNative.OpusError);
                assert(VoiceNative.CreateStereoMusicEncoder(out IntPtr enc, out string encErr), "CreateStereoMusicEncoder failed: " + encErr);
                IntPtr dec = IntPtr.Zero;
                try
                {
                    assert(VoiceNative.CreateStereoDecoder(out dec, out string decErr), "CreateStereoDecoder failed: " + decErr);
                    var pcmIn = new float[VoiceNative.StereoFrameFloats];
                    var encoded = new byte[VoiceNative.MaxMusicPacketBytes];
                    var pcmOut = new float[VoiceNative.StereoFrameFloats];
                    double phaseL = 0.0, phaseR = 0.0;
                    double stepL = 2.0 * Math.PI * 440.0 / VoiceNative.SampleRate;
                    double stepR = 2.0 * Math.PI * 660.0 / VoiceNative.SampleRate;
                    double rmsL = 0.0, rmsR = 0.0;

                    for (int f = 0; f < 5; f++)
                    {
                        for (int i = 0; i < VoiceNative.FrameSamples; i++)
                        {
                            pcmIn[i * 2] = 0.35f * (float)Math.Sin(phaseL);
                            pcmIn[i * 2 + 1] = 0.35f * (float)Math.Sin(phaseR);
                            phaseL += stepL;
                            phaseR += stepR;
                        }
                        int pktLen = VoiceNative.EncodeStereoFloat(enc, pcmIn, encoded, VoiceNative.MaxMusicPacketBytes);
                        assert(pktLen > 0 && pktLen <= VoiceNative.MaxMusicPacketBytes, "unexpected stereo Opus packet length: " + pktLen);
                        int decodedFrames = VoiceNative.DecodeStereoFloat(dec, encoded, pktLen, pcmOut, false);
                        assert(decodedFrames == VoiceNative.FrameSamples, "DecodeStereoFloat returned " + decodedFrames);

                        double frameL = 0.0, frameR = 0.0;
                        for (int i = 0; i < VoiceNative.FrameSamples; i++)
                        {
                            float l = pcmOut[i * 2];
                            float r = pcmOut[i * 2 + 1];
                            assert(!float.IsNaN(l) && !float.IsInfinity(l) && !float.IsNaN(r) && !float.IsInfinity(r), "stereo decode non-finite");
                            frameL += l * l;
                            frameR += r * r;
                        }
                        rmsL = Math.Sqrt(frameL / VoiceNative.FrameSamples);
                        rmsR = Math.Sqrt(frameR / VoiceNative.FrameSamples);
                    }

                    assert(rmsL > 0.05 && rmsR > 0.05, "stereo decode RMS too low: L=" + rmsL + ", R=" + rmsR);

                    int plcFrames = VoiceNative.DecodeStereoPlc(dec, pcmOut);
                    assert(plcFrames == VoiceNative.FrameSamples, "DecodeStereoPlc returned " + plcFrames);
                    for (int i = 0; i < pcmOut.Length; i++)
                        assert(!float.IsNaN(pcmOut[i]) && !float.IsInfinity(pcmOut[i]), "stereo PLC produced non-finite float");
                }
                finally
                {
                    if (dec != IntPtr.Zero) VoiceNative.DestroyDecoder(dec);
                    VoiceNative.DestroyEncoder(enc);
                }
            });

            test("RadioAudioWorker: stereo resampling, 20 ms pacing, rate transition, EndOfStream, and loss recovery", () =>
            {
                var decodedEvents = new System.Collections.Generic.List<DecodedRadioFrame>();
                using (var worker = new RadioAudioWorker((rid, pcm, frames, discont, eos) =>
                {
                    if (!eos && pcm != null)
                    {
                        assert(frames == VoiceNative.FrameSamples, "expected 960 decoded frames, got " + frames);
                        for (int i = 0; i < frames * VoiceNative.StereoChannels; i++)
                            assert(!float.IsNaN(pcm[i]) && !float.IsInfinity(pcm[i]), "decoded radio audio contained NaN/Inf");
                    }
                    decodedEvents.Add(new DecodedRadioFrame { radioId = rid, frames = frames, discont = discont, eos = eos });
                }))
                {
                    assert(worker.Ready, "RadioAudioWorker failed native codec init: " + worker.CodecError);

                    const int frames44k = 11025; // 250 ms at 44100 Hz
                    var pcm44k = new float[frames44k * VoiceNative.StereoChannels];
                    for (int i = 0; i < frames44k; i++)
                    {
                        double t = i / 44100.0;
                        pcm44k[i * 2] = 0.28f * (float)Math.Sin(2.0 * Math.PI * 330.0 * t);
                        pcm44k[i * 2 + 1] = 0.28f * (float)Math.Sin(2.0 * Math.PI * 520.0 * t);
                    }
                    worker.SubmitHostTap(10, pcm44k, frames44k, 44100, sampleClock: 50000);

                    var captured = new System.Collections.Generic.List<CapturedRadioPkt>();
                    Action drainTx = () =>
                    {
                        while (worker.TryDequeueTx(out var pkt))
                        {
                            byte[] copy = new byte[pkt.Length];
                            if (pkt.Length > 0) Buffer.BlockCopy(pkt.Buffer, 0, copy, 0, pkt.Length);
                            captured.Add(new CapturedRadioPkt { radioId = pkt.RadioId, seq = pkt.Sequence, flags = pkt.Flags, bytes = copy });
                            worker.RecycleTxPacket(pkt);
                        }
                    };

                    worker.StepOnceForTest(0);
                    drainTx();
                    assert(captured.Count == 5, "expected 5 prime burst packets (80 ms prime lead), got " + captured.Count);
                    assert((captured[0].flags & (byte)RadioAudioFlags.Discontinuity) != 0, "first radio packet missing Discontinuity");
                    for (int i = 1; i < captured.Count; i++)
                        assert(captured[i].flags == 0, "unexpected flags on primed packet " + i + ": " + captured[i].flags);

                    worker.StepOnceForTest(5);
                    assert(!worker.TryDequeueTx(out _), "20 ms TX pacing allowed premature packet at +5 ms");

                    worker.StepOnceForTest(15);
                    drainTx();
                    assert(captured.Count == 6, "expected 1 paced packet after +20 ms total advance, got count=" + captured.Count);

                    // Transition to 48000 Hz with sampleClock reset to 0 on the same radio: must NOT clear buffered TX ring.
                    var pcm48k = new float[VoiceNative.StereoFrameFloats];
                    for (int i = 0; i < VoiceNative.FrameSamples; i++)
                    {
                        double t = i / 48000.0;
                        pcm48k[i * 2] = 0.25f * (float)Math.Sin(2.0 * Math.PI * 440.0 * t);
                        pcm48k[i * 2 + 1] = 0.25f * (float)Math.Sin(2.0 * Math.PI * 660.0 * t);
                    }
                    worker.SubmitHostTap(10, pcm48k, VoiceNative.FrameSamples, 48000, sampleClock: 0);

                    for (int s = 0; s < 16; s++)
                    {
                        worker.StepOnceForTest(20);
                        drainTx();
                    }

                    assert(captured.Count >= 12, "rate/sampleClock transition dropped buffered TX audio; total packets=" + captured.Count);
                    for (int i = 1; i < captured.Count; i++)
                        assert((captured[i].flags & (byte)RadioAudioFlags.Discontinuity) == 0,
                            "sampleClock/rate transition on same radio spuriously set Discontinuity at packet " + i);

                    // RX decode + delta=1 (FEC/PLC) + delta=2 (PLC + FEC) recovery.
                    foreach (int idx in new[] { 0, 1, 3, 4, 7 })
                    {
                        var p = captured[idx];
                        worker.EnqueueRx(p.radioId, p.seq, p.flags, p.bytes, p.bytes.Length);
                    }
                    worker.StepOnceForTest(0);
                    // Expected frames: idx 0 (1), idx 1 (1), idx 3 (1 FEC + 1), idx 4 (1), idx 7 (1 PLC + 1 FEC + 1) => 8 frames.
                    assert(decodedEvents.Count == 8, "expected 8 RX decoded frames with loss recovery, got " + decodedEvents.Count);
                    assert(decodedEvents[0].radioId == 10 && decodedEvents[0].discont && !decodedEvents[0].eos,
                        "first RX decoded frame flags mismatch");
                    for (int i = 1; i < decodedEvents.Count; i++)
                        assert(!decodedEvents[i].eos, "unexpected EndOfStream during active stream");

                    // FlushHostTap(true) -> EndOfStream packet & RX handling.
                    var samplePkt0 = captured[0];
                    var samplePkt1 = captured[1];
                    captured.Clear();
                    decodedEvents.Clear();
                    worker.FlushHostTap(sendEndMarker: true);
                    worker.StepOnceForTest(20);
                    drainTx();
                    assert(captured.Count == 1 && captured[0].bytes.Length == 0 &&
                           (captured[0].flags & (byte)RadioAudioFlags.EndOfStream) != 0,
                        "FlushHostTap(true) did not emit EndOfStream marker");

                    var endPkt = captured[0];
                    worker.EnqueueRx(endPkt.radioId, endPkt.seq, endPkt.flags, endPkt.bytes, 0);
                    worker.StepOnceForTest(0);
                    assert(decodedEvents.Count == 1 && decodedEvents[0].radioId == 10 &&
                           decodedEvents[0].frames == 0 && decodedEvents[0].eos,
                        "RX did not fire EndOfStream callback");

                    // ResetStreams drains queued RX and resets _rxHasSeq on the worker thread via _pendingRxReset.
                    decodedEvents.Clear();
                    worker.EnqueueRx(samplePkt0.radioId, samplePkt0.seq, samplePkt0.flags, samplePkt0.bytes, samplePkt0.bytes.Length);
                    worker.StepOnceForTest(0);
                    assert(decodedEvents.Count == 1, "expected samplePkt0 to prime RX sequence state");
                    decodedEvents.Clear();
                    worker.EnqueueRx(samplePkt1.radioId, samplePkt1.seq, 0, samplePkt1.bytes, samplePkt1.bytes.Length);
                    worker.ResetStreams();
                    worker.StepOnceForTest(0);
                    assert(decodedEvents.Count == 0, "ResetStreams did not drain queued RX packet");

                    worker.EnqueueRx(samplePkt1.radioId, samplePkt1.seq, 0, samplePkt1.bytes, samplePkt1.bytes.Length);
                    worker.StepOnceForTest(0);
                    assert(decodedEvents.Count == 1 && decodedEvents[0].discont && !decodedEvents[0].eos,
                        "ResetStreams did not reset worker-thread RX sequence/decoder state");
                }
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
                    assert(worker.MicGain == VoiceWorker.DefaultMicGain && worker.MicGain == 1.5f,
                        "the worker starts with the same gain as newly created and reset audio profiles");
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

                // Inactive PTT, Mic Off / unfocused (TransmitNetwork=false), and undrained PlaybackRing (AudioListener.volume=0) checks.
                worker.LoopbackEnabled = false;
                worker.ClearRemotePeers(keepLoopback: false);
                worker.ResetTxCapture();
                worker.StepOnceForTest(25);
                while (worker.TryDequeueOutbound(ref seq, out _, pktBuf, out _)) { }

                worker.TransmitNetwork = true;
                worker.PushToTalkMode = true;
                worker.PushToTalkHeld = false;
                worker.ShoutActive = false;
                for (int i = 0; i < 10; i++)
                {
                    worker.PushMicrophoneSamples(speech, speech.Length, 1);
                    worker.StepOnceForTest(20);
                    assert(!worker.TryDequeueOutbound(ref seq, out _, pktBuf, out _),
                        "Inactive PTT must never emit outbound voice packets");
                }

                worker.PushToTalkMode = false;
                worker.NoiseSuppressionEnabled = false;
                worker.VadThreshold = 0.20f;
                worker.TransmitNetwork = false;
                for (int i = 0; i < 10; i++)
                {
                    worker.PushMicrophoneSamples(speech, speech.Length, 1);
                    worker.StepOnceForTest(20);
                    assert(!worker.TryDequeueOutbound(ref seq, out _, pktBuf, out _),
                        "Mic Off / unfocused (TransmitNetwork=false) must never emit outbound voice packets");
                }

                VoicePeerAudio mutedOutPeer = worker.GetOrCreatePeerAudio(7);
                mutedOutPeer.PlaybackEnabled = 1;
                worker.TransmitNetwork = true;
                worker.PushToTalkMode = true;
                worker.PushToTalkHeld = true;
                worker.ShoutActive = true;
                for (int i = 0; i < 6; i++)
                {
                    worker.PushMicrophoneSamples(speech, speech.Length, 1);
                    worker.StepOnceForTest(20);
                    while (worker.TryDequeueOutbound(ref seq, out byte txFlags, pktBuf, out int txLen))
                        worker.EnqueueInbound(7, (ushort)seq, txFlags, pktBuf, txLen);
                }
                for (int i = 0; i < 3; i++)
                    worker.StepOnceForTest(20);
                assert(mutedOutPeer.SpeakingLevel > 0.1f && mutedOutPeer.PlaybackRing.AvailableToRead > 0,
                    "Expected decoded speech level and buffered audio before PTT release (lvl=" + mutedOutPeer.SpeakingLevel + ")");

                worker.ShoutActive = false;
                worker.PushToTalkHeld = false;
                worker.PushMicrophoneSamples(silence, silence.Length, 1);
                worker.StepOnceForTest(20);
                while (worker.TryDequeueOutbound(ref seq, out byte endTxFlags, pktBuf, out int endTxLen))
                    worker.EnqueueInbound(7, (ushort)seq, endTxFlags, pktBuf, endTxLen);
                for (int i = 0; i < 5; i++)
                    worker.StepOnceForTest(20);
                worker.StepOnceForTest(220);
                assert(mutedOutPeer.SpeakingLevel == 0f && mutedOutPeer.LatestFlags == 0 &&
                       !mutedOutPeer.BurstActive && mutedOutPeer.PlaybackRing.AvailableToRead == 0,
                    "Stale SpeakingLevel/LatestFlags lingered on undrained PlaybackRing (lvl=" + mutedOutPeer.SpeakingLevel +
                    ", flags=" + mutedOutPeer.LatestFlags + ", avail=" + mutedOutPeer.PlaybackRing.AvailableToRead + ")");

                // Active consumer playout past 200 ms must NOT be prematurely cleared by ringStalled.
                mutedOutPeer.PlaybackRing.ClearDirect();
                worker.PushToTalkMode = true;
                worker.PushToTalkHeld = true;
                worker.ShoutActive = false;
                for (int i = 0; i < 10; i++)
                {
                    worker.PushMicrophoneSamples(speech, speech.Length, 1);
                    worker.StepOnceForTest(20);
                    while (worker.TryDequeueOutbound(ref seq, out byte f10, pktBuf, out int l10))
                        worker.EnqueueInbound(7, (ushort)seq, f10, pktBuf, l10);
                }
                worker.PushToTalkHeld = false;
                worker.PushMicrophoneSamples(silence, silence.Length, 1);
                worker.StepOnceForTest(20);
                while (worker.TryDequeueOutbound(ref seq, out byte fEnd, pktBuf, out int lEnd))
                    worker.EnqueueInbound(7, (ushort)seq, fEnd, pktBuf, lEnd);
                for (int i = 0; i < 5; i++)
                    worker.StepOnceForTest(20);
                var readScratch = new float[256];
                for (int i = 0; i < 11; i++)
                {
                    mutedOutPeer.PlaybackRing.Read(readScratch, 0, readScratch.Length);
                    worker.StepOnceForTest(20);
                }
                assert(mutedOutPeer.PlaybackRing.AvailableToRead > 0,
                    "ringStalled cleared PlaybackRing while consumer was actively draining past 200 ms");
                worker.StepOnceForTest(220);
                assert(mutedOutPeer.PlaybackRing.AvailableToRead == 0 && mutedOutPeer.SpeakingLevel == 0f,
                    "ringStalled failed to clear PlaybackRing after consumer stopped");

                // Silent PTT/Shout hold in -34 dBFS room noise (Fallback gate ON and NoiseSuppression OFF) settles below visual threshold.
                var roomNoise = new float[VoiceNative.FrameSamples];
                for (int i = 0; i < roomNoise.Length; i++)
                    roomNoise[i] = 0.02828f * (float)Math.Sin(2.0 * Math.PI * 310.0 * i / 48000.0);
                bool prevFallback = VoiceNative.ForceFallbackGate;
                float prevVad = worker.VadThreshold;
                try
                {
                    VoiceNative.ForceFallbackGate = true;
                    worker.VadThreshold = 0.45f;
                    worker.ResetTxCapture();
                    worker.StepOnceForTest(25);
                    while (worker.TryDequeueOutbound(ref seq, out _, pktBuf, out _)) { }

                    worker.TransmitNetwork = true;
                    worker.PushToTalkMode = true;
                    worker.PushToTalkHeld = true;
                    worker.ShoutActive = true;
                    worker.NoiseSuppressionEnabled = true;
                    for (int i = 0; i < 20; i++)
                    {
                        worker.PushMicrophoneSamples(roomNoise, roomNoise.Length, 1);
                        worker.StepOnceForTest(20);
                        while (worker.TryDequeueOutbound(ref seq, out byte fn1, pktBuf, out int ln1))
                            worker.EnqueueInbound(7, (ushort)seq, fn1, pktBuf, ln1);
                    }
                    float normGateNoise = VoiceAvatarVisuals.NormalizeSpeakingLevel(mutedOutPeer.SpeakingLevel);
                    assert(normGateNoise <= 0.04f,
                        "Silent PTT in room noise with fallback gate triggered visual level (" + normGateNoise + ")");

                    worker.NoiseSuppressionEnabled = false;
                    for (int i = 0; i < 24; i++)
                    {
                        worker.PushMicrophoneSamples(roomNoise, roomNoise.Length, 1);
                        worker.StepOnceForTest(20);
                        while (worker.TryDequeueOutbound(ref seq, out byte fn2, pktBuf, out int ln2))
                            worker.EnqueueInbound(7, (ushort)seq, fn2, pktBuf, ln2);
                    }
                    float normOffNoise = VoiceAvatarVisuals.NormalizeSpeakingLevel(mutedOutPeer.SpeakingLevel);
                    assert(normOffNoise <= 0.04f,
                        "Silent PTT in room noise with NoiseSuppression OFF triggered visual level (" + normOffNoise + ")");
                }
                finally
                {
                    VoiceNative.ForceFallbackGate = prevFallback;
                    worker.VadThreshold = prevVad;
                }

                // Focus loss / TransmitNetwork=false clears partial _txAccum speech so refocus in silence emits 0 packets.
                worker.PushToTalkHeld = false;
                worker.ShoutActive = false;
                worker.ResetTxCapture();
                worker.StepOnceForTest(25);
                while (worker.TryDequeueOutbound(ref seq, out _, pktBuf, out _)) { }
                worker.PushToTalkMode = false;
                worker.NoiseSuppressionEnabled = false;
                worker.VadThreshold = 0.20f;
                worker.TransmitNetwork = true;
                var partialSpeech = new float[750];
                Array.Copy(speech, partialSpeech, partialSpeech.Length);
                worker.PushMicrophoneSamples(partialSpeech, partialSpeech.Length, 1);
                worker.StepOnceForTest(20);
                worker.TransmitNetwork = false;
                worker.StepOnceForTest(20);
                assert(worker.LastInputLevel == 0f && worker.LastVadProb == 0f,
                    "Pipeline deactivation did not clear LastInputLevel/LastVadProb");
                while (worker.TryDequeueOutbound(ref seq, out _, pktBuf, out _)) { }
                worker.TransmitNetwork = true;
                var partialSilence = new float[300];
                worker.PushMicrophoneSamples(partialSilence, partialSilence.Length, 1);
                worker.StepOnceForTest(20);
                assert(!worker.TryDequeueOutbound(ref seq, out _, pktBuf, out _),
                    "Stale partial _txAccum speech leaked a phantom packet after TransmitNetwork toggled back on");
                worker.PushToTalkMode = true;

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

        private static void RunQuietVoiceAndPreRollTests(Action<bool, string> assert)
        {
            // 1. Quiet-mic Open-Mic + RNNoise capture at VadThreshold = 0.45f, MicGain = 1.0f (-44 dBFS raw input).
            VoiceNative.ForceFallbackGate = false;
            using (var worker = new VoiceWorker())
            {
                assert(worker.Ready, "VoiceWorker encoder not ready");
                worker.TransmitNetwork = true;
                worker.PushToTalkMode = false;
                worker.NoiseSuppressionEnabled = true;
                worker.VadThreshold = 0.45f;
                worker.MicGain = 1.0f;

                VoicePeerAudio peer = worker.GetOrCreatePeerAudio(2);
                peer.PlaybackEnabled = 1;

                var rng = new Random(42);
                var hiss = new float[VoiceNative.FrameSamples];
                byte[] pktBuf = new byte[VoiceNative.MaxPacketBytes];
                uint seq = 0;

                for (int step = 0; step < 10; step++)
                {
                    for (int i = 0; i < hiss.Length; i++)
                        hiss[i] = (float)((rng.NextDouble() * 2.0 - 1.0) * 0.0010);
                    worker.PushMicrophoneSamples(hiss, hiss.Length, 1);
                    worker.StepOnceForTest(20);
                    while (worker.TryDequeueOutbound(ref seq, out byte f, pktBuf, out int l))
                        worker.EnqueueInbound(2, (ushort)seq, f, pktBuf, l);
                }

                var quietFrame = new float[VoiceNative.FrameSamples];
                int sampleIdx = 0;
                float maxNormLevel = 0f;
                for (int step = 0; step < 20; step++)
                {
                    for (int i = 0; i < quietFrame.Length; i++)
                    {
                        double t = sampleIdx++ / 48000.0;
                        double s = 0.0;
                        for (int k = 1; k <= 8; k++)
                            s += (1.0 / k) * Math.Sin(2.0 * Math.PI * 155.0 * k * t);
                        // Scale harmonic wave (~0.89 unit RMS) down to ~0.006 RMS (-44 dBFS).
                        quietFrame[i] = (float)(0.0068 * s);
                    }
                    worker.PushMicrophoneSamples(quietFrame, quietFrame.Length, 1);
                    worker.StepOnceForTest(20);
                    while (worker.TryDequeueOutbound(ref seq, out byte f, pktBuf, out int l))
                        worker.EnqueueInbound(2, (ushort)seq, f, pktBuf, l);

                    float norm = VoiceAvatarVisuals.NormalizeSpeakingLevel(peer.SpeakingLevel);
                    if (norm > maxNormLevel) maxNormLevel = norm;
                }

                for (int i = 0; i < 6; i++)
                {
                    worker.StepOnceForTest(20);
                    float norm = VoiceAvatarVisuals.NormalizeSpeakingLevel(peer.SpeakingLevel);
                    if (norm > maxNormLevel) maxNormLevel = norm;
                }

                assert(worker.TxFrames > 0 && worker.RxFrames > 0,
                    "Quiet -44 dBFS Open-Mic voice at VadThreshold=0.45 failed to transmit (tx=" + worker.TxFrames + ", rx=" + worker.RxFrames + ")");
                int avail = peer.PlaybackRing.AvailableToRead;
                assert(avail >= VoiceNative.FrameSamples * 6,
                    "Expected >= 6 decoded frames for quiet speech, got " + avail);

                var decoded = new float[avail];
                int read = peer.PlaybackRing.Read(decoded, 0, decoded.Length);
                int window = Math.Min(VoiceNative.FrameSamples * 4, read);
                double sumSq = 0.0;
                for (int i = read - window; i < read; i++)
                    sumSq += decoded[i] * decoded[i];
                double steadyRms = Math.Sqrt(sumSq / window);
                assert(steadyRms > 0.06,
                    "AGC failed to boost -44 dBFS quiet speech above 0.06 RMS (got " + steadyRms + ")");
                assert(maxNormLevel > 0.05f,
                    "Quiet boosted voice stayed below visual threshold (maxNormLevel=" + maxNormLevel + ")");
            }

            // 2. Open-Mic Pre-Roll onset preservation (emits buffered sub-threshold onset frames once trigger opens).
            using (var worker = new VoiceWorker())
            {
                assert(worker.Ready, "VoiceWorker encoder not ready");
                worker.TransmitNetwork = true;
                worker.PushToTalkMode = false;
                worker.NoiseSuppressionEnabled = false;
                worker.VadThreshold = 0.45f;
                worker.MicGain = 1.0f;

                VoicePeerAudio peer = worker.GetOrCreatePeerAudio(2);
                peer.PlaybackEnabled = 1;

                var silence = new float[VoiceNative.FrameSamples];
                var onset = new float[VoiceNative.FrameSamples];
                var trigger = new float[VoiceNative.FrameSamples];
                for (int i = 0; i < VoiceNative.FrameSamples; i++)
                {
                    double t = i / 48000.0;
                    onset[i] = 0.005f * (float)Math.Sqrt(2.0) * (float)Math.Sin(2.0 * Math.PI * 1000.0 * t);
                    trigger[i] = 0.05f * (float)Math.Sqrt(2.0) * (float)Math.Sin(2.0 * Math.PI * 300.0 * t);
                }

                byte[] pktBuf = new byte[VoiceNative.MaxPacketBytes];
                uint seq = 0;

                for (int i = 0; i < 5; i++)
                {
                    worker.PushMicrophoneSamples(silence, silence.Length, 1);
                    worker.StepOnceForTest(20);
                    assert(!worker.TryDequeueOutbound(ref seq, out _, pktBuf, out _), "silence emitted packet");
                }

                for (int i = 0; i < 2; i++)
                {
                    worker.PushMicrophoneSamples(onset, onset.Length, 1);
                    worker.StepOnceForTest(20);
                    assert(!worker.TryDequeueOutbound(ref seq, out _, pktBuf, out _), "sub-threshold onset emitted prematurely");
                }

                worker.PushMicrophoneSamples(trigger, trigger.Length, 1);
                worker.StepOnceForTest(20);

                var emittedSeqs = new System.Collections.Generic.List<ushort>();
                while (worker.TryDequeueOutbound(ref seq, out byte f, pktBuf, out int l))
                {
                    emittedSeqs.Add((ushort)seq);
                    worker.EnqueueInbound(2, (ushort)seq, f, pktBuf, l);
                }

                assert(emittedSeqs.Count >= 3,
                    "Open-Mic pre-roll did not flush buffered onset frames on trigger (count=" + emittedSeqs.Count + ")");
                for (int i = 1; i < emittedSeqs.Count; i++)
                    assert(emittedSeqs[i] == unchecked((ushort)(emittedSeqs[0] + i)), "pre-roll sequence gap");

                for (int i = 0; i < emittedSeqs.Count + 4; i++)
                    worker.StepOnceForTest(20);

                assert(worker.RxFrames >= 3 && peer.PlaybackRing.AvailableToRead >= VoiceNative.FrameSamples * 3,
                    "Decoded pre-roll frames missing from PlaybackRing (rx=" + worker.RxFrames + ")");
            }
        }

        private static void RunCycle1HardeningTests(Action<bool, string> assert)
        {
            VoiceNative.ForceFallbackGate = false;

            // 1. RNNoise 1-frame VAD alignment: steady room hiss before normal -14 dBFS speech does not calibrate AGC to 6x+ noise.
            using (var worker = new VoiceWorker())
            {
                assert(worker.Ready, "VoiceWorker encoder not ready");
                worker.TransmitNetwork = true;
                worker.PushToTalkMode = false;
                worker.NoiseSuppressionEnabled = true;
                worker.VadThreshold = 0.35f;
                worker.MicGain = 1.0f;
                VoicePeerAudio peer = worker.GetOrCreatePeerAudio(2);
                peer.PlaybackEnabled = 1;

                var rng = new Random(314);
                var noise = new float[VoiceNative.FrameSamples];
                for (int step = 0; step < 25; step++)
                {
                    for (int i = 0; i < noise.Length; i++)
                        noise[i] = (float)((rng.NextDouble() * 2.0 - 1.0) * 0.015);
                    worker.PushMicrophoneSamples(noise, noise.Length, 1);
                    worker.StepOnceForTest(20);
                    uint sq = 0;
                    byte[] pb = new byte[VoiceNative.MaxPacketBytes];
                    while (worker.TryDequeueOutbound(ref sq, out _, pb, out _)) { }
                }

                var normalSpeech = new float[VoiceNative.FrameSamples];
                byte[] pktBuf = new byte[VoiceNative.MaxPacketBytes];
                uint seq = 0;
                int sIdx = 0;
                for (int step = 0; step < 8; step++)
                {
                    for (int i = 0; i < normalSpeech.Length; i++)
                    {
                        double t = sIdx++ / 48000.0;
                        double s = 0.0;
                        for (int k = 1; k <= 6; k++)
                            s += (1.0 / k) * Math.Sin(2.0 * Math.PI * 165.0 * k * t);
                        normalSpeech[i] = (float)(0.20 * s);
                    }
                    worker.PushMicrophoneSamples(normalSpeech, normalSpeech.Length, 1);
                    worker.StepOnceForTest(20);
                    while (worker.TryDequeueOutbound(ref seq, out byte f, pktBuf, out int l))
                        worker.EnqueueInbound(2, (ushort)seq, f, pktBuf, l);
                }
                for (int i = 0; i < 6; i++) worker.StepOnceForTest(20);
                int avail = peer.PlaybackRing.AvailableToRead;
                assert(avail >= VoiceNative.FrameSamples * 4, "Normal -14 dBFS RNNoise aligned speech dropped frames: " + avail);
                var decoded = new float[avail];
                int read = peer.PlaybackRing.Read(decoded, 0, decoded.Length);
                double firstSq = 0.0;
                for (int i = 0; i < VoiceNative.FrameSamples; i++) firstSq += decoded[i] * decoded[i];
                double firstRms = Math.Sqrt(firstSq / VoiceNative.FrameSamples);
                assert(firstRms < 0.25, "Pre-speech noise frame amplified excessively on burst onset (firstRms=" + firstRms + ")");
            }

            // 2. Second Open-Mic utterance +40 ms after Burst 1 hangover ends still emits buffered pre-roll frames.
            using (var worker = new VoiceWorker())
            {
                assert(worker.Ready, "VoiceWorker encoder not ready");
                worker.TransmitNetwork = true;
                worker.PushToTalkMode = false;
                worker.NoiseSuppressionEnabled = false;
                worker.VadThreshold = 0.45f;
                worker.MicGain = 1.0f;

                var silence = new float[VoiceNative.FrameSamples];
                var onset = new float[VoiceNative.FrameSamples];
                var speech = new float[VoiceNative.FrameSamples];
                for (int i = 0; i < VoiceNative.FrameSamples; i++)
                {
                    double t = i / 48000.0;
                    onset[i] = 0.005f * (float)Math.Sqrt(2.0) * (float)Math.Sin(2.0 * Math.PI * 1000.0 * t);
                    speech[i] = 0.08f * (float)Math.Sqrt(2.0) * (float)Math.Sin(2.0 * Math.PI * 240.0 * t);
                }

                byte[] pktBuf = new byte[VoiceNative.MaxPacketBytes];
                uint seq = 0;
                for (int i = 0; i < 2; i++)
                {
                    worker.PushMicrophoneSamples(speech, speech.Length, 1);
                    worker.StepOnceForTest(20);
                    while (worker.TryDequeueOutbound(ref seq, out _, pktBuf, out _)) { }
                }
                for (int i = 0; i < 14; i++)
                {
                    worker.PushMicrophoneSamples(silence, silence.Length, 1);
                    worker.StepOnceForTest(20);
                    while (worker.TryDequeueOutbound(ref seq, out _, pktBuf, out _)) { }
                }
                // Wait +40 ms with 2 sub-threshold onset frames, then trigger burst 2.
                for (int i = 0; i < 2; i++)
                {
                    worker.PushMicrophoneSamples(onset, onset.Length, 1);
                    worker.StepOnceForTest(20);
                    assert(!worker.TryDequeueOutbound(ref seq, out _, pktBuf, out _), "onset emitted prematurely before burst 2");
                }
                worker.PushMicrophoneSamples(speech, speech.Length, 1);
                worker.StepOnceForTest(20);
                int burst2Pkts = 0;
                while (worker.TryDequeueOutbound(ref seq, out _, pktBuf, out _)) burst2Pkts++;
                assert(burst2Pkts >= 3, "Second Open-Mic burst +40 ms after prior hangover clipped pre-roll (pkts=" + burst2Pkts + ")");
            }

            // 3. Live PTT -> Open-Mic switch emits 0 silent hangover packets, and NoiseSuppression OFF->ON clears stale state.
            using (var worker = new VoiceWorker())
            {
                assert(worker.Ready, "VoiceWorker encoder not ready");
                worker.TransmitNetwork = true;
                worker.PushToTalkMode = true;
                worker.PushToTalkHeld = true;
                worker.NoiseSuppressionEnabled = true;

                var speech = new float[VoiceNative.FrameSamples];
                var silence = new float[VoiceNative.FrameSamples];
                for (int i = 0; i < VoiceNative.FrameSamples; i++)
                    speech[i] = 0.20f * (float)Math.Sin(2.0 * Math.PI * 240.0 * i / 48000.0);

                byte[] pktBuf = new byte[VoiceNative.MaxPacketBytes];
                uint seq = 0;
                for (int i = 0; i < 3; i++)
                {
                    worker.PushMicrophoneSamples(speech, speech.Length, 1);
                    worker.StepOnceForTest(20);
                    while (worker.TryDequeueOutbound(ref seq, out _, pktBuf, out _)) { }
                }
                for (int i = 0; i < 3; i++)
                {
                    worker.PushMicrophoneSamples(silence, silence.Length, 1);
                    worker.StepOnceForTest(20);
                    while (worker.TryDequeueOutbound(ref seq, out _, pktBuf, out _)) { }
                }
                worker.PushToTalkHeld = false;
                worker.PushToTalkMode = false;
                worker.VadThreshold = 0.35f;
                worker.PushMicrophoneSamples(silence, silence.Length, 1);
                worker.StepOnceForTest(20);
                int eobOnly = 0;
                while (worker.TryDequeueOutbound(ref seq, out byte f, pktBuf, out int l))
                {
                    assert(l == 0 && (f & (byte)VoiceFlags.EndOfBurst) != 0,
                        "PTT -> Open-Mic switch leaked audio hangover frame (len=" + l + ")");
                    eobOnly++;
                }
                assert(eobOnly == 1, "expected exactly 1 clean EndOfBurst on PTT -> Open-Mic switch, got " + eobOnly);
                worker.StepOnceForTest(25);
                while (worker.TryDequeueOutbound(ref seq, out _, pktBuf, out _)) { }

                // Toggle NoiseSuppression OFF during silence, then back ON: must not trigger phantom RNNoise spike.
                worker.NoiseSuppressionEnabled = false;
                for (int i = 0; i < 4; i++)
                {
                    worker.PushMicrophoneSamples(silence, silence.Length, 1);
                    worker.StepOnceForTest(20);
                }
                worker.NoiseSuppressionEnabled = true;
                worker.PushMicrophoneSamples(silence, silence.Length, 1);
                worker.StepOnceForTest(20);
                assert(!worker.TryDequeueOutbound(ref seq, out _, pktBuf, out _),
                    "Toggling NoiseSuppression OFF -> ON leaked stale frame");
            }

            // 4. Multi-threaded VoiceWorker.Start() + ClearRemotePeers / Dispose stress check.
            using (var worker = new VoiceWorker())
            {
                assert(worker.Ready, "VoiceWorker encoder not ready");
                worker.Start();
                worker.TransmitNetwork = true;
                worker.PushToTalkMode = true;
                worker.PushToTalkHeld = true;

                var frame = new float[VoiceNative.FrameSamples];
                for (int i = 0; i < frame.Length; i++)
                    frame[i] = 0.12f * (float)Math.Sin(2.0 * Math.PI * 260.0 * i / 48000.0);
                byte[] pktBuf = new byte[VoiceNative.MaxPacketBytes];
                uint seq = 0;

                for (int iter = 0; iter < 40; iter++)
                {
                    VoicePeerAudio p = worker.GetOrCreatePeerAudio((uint)(10 + (iter % 3)));
                    p.PlaybackEnabled = 1;
                    worker.PushMicrophoneSamples(frame, frame.Length, 1);
                    while (worker.TryDequeueOutbound(ref seq, out byte f, pktBuf, out int l))
                        worker.EnqueueInbound((uint)(10 + (iter % 3)), (ushort)seq, f, pktBuf, l);
                    if ((iter % 5) == 0)
                        worker.ClearRemotePeers(keepLoopback: false);
                    Thread.Sleep(2);
                }
            }
        }

        private static void RunCycle2HardeningTests(Action<bool, string> assert)
        {
            VoiceNative.ForceFallbackGate = false;

            // 1. FallbackRmsVad stays open for 20 s (1000 frames) at continuous 0.025 and 0.040 RMS speech without upward self-silencing.
            var quietVad = new FallbackRmsVad();
            var medVad = new FallbackRmsVad();
            var quietTone = new float[VoiceNative.FrameSamples];
            var medTone = new float[VoiceNative.FrameSamples];
            for (int i = 0; i < VoiceNative.FrameSamples; i++)
            {
                double ph = 2.0 * Math.PI * 240.0 * i / 48000.0;
                quietTone[i] = 0.025f * (float)Math.Sqrt(2.0) * (float)Math.Sin(ph);
                medTone[i] = 0.040f * (float)Math.Sqrt(2.0) * (float)Math.Sin(ph);
            }
            float lastQProb = 0f;
            float lastMProb = 0f;
            for (int f = 0; f < 1000; f++)
            {
                lastQProb = quietVad.Evaluate(quietTone, quietTone.Length, out _);
                lastMProb = medVad.Evaluate(medTone, medTone.Length, out _);
            }
            assert(lastQProb >= 0.35f && quietVad.NoiseFloor <= 0.0041f,
                "FallbackRmsVad self-gated 20s 0.025 RMS speech (prob=" + lastQProb + ", floor=" + quietVad.NoiseFloor + ")");
            assert(lastMProb >= 0.35f && medVad.NoiseFloor <= 0.0041f,
                "FallbackRmsVad self-gated 20s 0.040 RMS speech (prob=" + lastMProb + ", floor=" + medVad.NoiseFloor + ")");

            // 2. VoiceAgcLimiter.Process ramps _appliedGain upward immediately when peak*_speechGain > 0.92f while peak*_appliedGain <= 0.92f.
            var stallAgc = new VoiceAgcLimiter();
            var trainQuiet = new float[VoiceNative.FrameSamples];
            for (int i = 0; i < trainQuiet.Length; i++)
                trainQuiet[i] = 0.025f * (float)Math.Sqrt(2.0) * (float)Math.Sin(2.0 * Math.PI * 250.0 * i / 48000.0);
            for (int f = 0; f < 12; f++)
            {
                var tmp = (float[])trainQuiet.Clone();
                stallAgc.Process(tmp, tmp.Length, isSpeech: true);
            }
            assert(stallAgc.SpeechGain > 7.8f, "expected trained quiet _speechGain > 7.8, got " + stallAgc.SpeechGain);
            for (int f = 0; f < 60; f++)
                stallAgc.RelaxIdle();
            assert(stallAgc.CurrentGain < 1.15f && stallAgc.SpeechGain > 7.8f,
                "expected relaxed _appliedGain (<1.15) with high _speechGain (>7.8)");
            // Exact rms = 0.03f, peak = 0.12f (60/960 duty * 0.12 -> rms = 0.25 * 0.12 = 0.03f).
            var resumeFrame = new float[VoiceNative.FrameSamples];
            for (int i = 0; i < 60; i++) resumeFrame[i] = 0.12f;
            stallAgc.Process(resumeFrame, resumeFrame.Length, isSpeech: true);
            assert(stallAgc.CurrentGain > 3.0f,
                "VoiceAgcLimiter stalled _appliedGain ramp-up when peak*_speechGain > 0.92 (CurrentGain=" + stallAgc.CurrentGain + ")");

            // 3. PrimeFromSpeechFrame preserves _appliedGain so ApplyCurrentSpeechGain(rampFromCurrent: true) ramps smoothly.
            var primeAgc = new VoiceAgcLimiter();
            var primeSpeech = new float[VoiceNative.FrameSamples];
            for (int i = 0; i < primeSpeech.Length; i++)
                primeSpeech[i] = 0.03f * (float)Math.Sqrt(2.0) * (float)Math.Sin(2.0 * Math.PI * 260.0 * i / 48000.0);
            float preGain = primeAgc.CurrentGain;
            primeAgc.PrimeFromSpeechFrame(primeSpeech, primeSpeech.Length, denoiseActive: true, ambientNoiseFloor: 0.004f);
            assert(Math.Abs(primeAgc.CurrentGain - preGain) < 1e-5f,
                "PrimeFromSpeechFrame overwrote CurrentGain: " + preGain + " -> " + primeAgc.CurrentGain);
            assert(primeAgc.SpeechGain > 3.9f, "PrimeFromSpeechFrame did not raise SpeechGain: " + primeAgc.SpeechGain);
            var rampProbe = new float[VoiceNative.FrameSamples];
            for (int i = 0; i < rampProbe.Length; i++) rampProbe[i] = 0.05f;
            primeAgc.ApplyCurrentSpeechGain(rampProbe, rampProbe.Length, rampFromCurrent: true);
            assert(rampProbe[0] < 0.06f && rampProbe[rampProbe.Length - 1] > 0.19f,
                "ApplyCurrentSpeechGain(rampFromCurrent:true) jumped at sample 0: s0=" + rampProbe[0] + ", sEnd=" + rampProbe[rampProbe.Length - 1]);

            // 4. ProcessCapture must consume _captureDiscontinuity alongside TrimTo on tick 1 without wiping tick 2,
            //    and toggling NoiseSuppressionEnabled true -> false must flush RNNoise pre-roll cleanly.
            using (var worker = new VoiceWorker())
            {
                assert(worker.Ready, "VoiceWorker encoder not ready");
                worker.TransmitNetwork = true;
                worker.PushToTalkMode = false;
                worker.NoiseSuppressionEnabled = false;
                worker.VadThreshold = 0.35f;
                worker.MicGain = 1.0f;

                var onsetBacklog = new float[12960]; // 13.5 frames (> maxKeep 12000) -> 12 frames + 480 in _txAccum
                for (int i = 0; i < onsetBacklog.Length; i++)
                    onsetBacklog[i] = 0.004f * (float)Math.Sqrt(2.0) * (float)Math.Sin(2.0 * Math.PI * 1000.0 * i / 48000.0);
                worker.PushMicrophoneSamples(onsetBacklog, onsetBacklog.Length, 1);
                worker.NotifyCaptureDiscontinuity();
                worker.StepOnceForTest(20);

                uint seq = 0;
                byte[] pktBuf = new byte[VoiceNative.MaxPacketBytes];
                while (worker.TryDequeueOutbound(ref seq, out _, pktBuf, out _)) { }

                var halfSpeech = new float[480];
                for (int i = 0; i < halfSpeech.Length; i++)
                    halfSpeech[i] = 0.08f * (float)Math.Sqrt(2.0) * (float)Math.Sin(2.0 * Math.PI * 240.0 * i / 48000.0);
                worker.PushMicrophoneSamples(halfSpeech, halfSpeech.Length, 1);
                worker.StepOnceForTest(20);

                int tick2Pkts = 0;
                while (worker.TryDequeueOutbound(ref seq, out _, pktBuf, out _))
                    tick2Pkts++;
                assert(tick2Pkts >= 4,
                    "Sticky _captureDiscontinuity wiped tick-2 speech after tick-1 TrimTo (packets=" + tick2Pkts + ")");
            }

            using (var worker = new VoiceWorker())
            {
                assert(worker.Ready, "VoiceWorker encoder not ready");
                worker.TransmitNetwork = true;
                worker.PushToTalkMode = false;
                worker.NoiseSuppressionEnabled = true;
                worker.VadThreshold = 0.35f;
                worker.MicGain = 1.0f;

                var subOnset = new float[VoiceNative.FrameSamples];
                var trig = new float[VoiceNative.FrameSamples];
                for (int i = 0; i < VoiceNative.FrameSamples; i++)
                {
                    double t = i / 48000.0;
                    subOnset[i] = 0.004f * (float)Math.Sqrt(2.0) * (float)Math.Sin(2.0 * Math.PI * 1000.0 * t);
                    trig[i] = 0.08f * (float)Math.Sqrt(2.0) * (float)Math.Sin(2.0 * Math.PI * 240.0 * t);
                }
                uint seq = 0;
                byte[] pktBuf = new byte[VoiceNative.MaxPacketBytes];
                for (int i = 0; i < 3; i++)
                {
                    worker.PushMicrophoneSamples(subOnset, subOnset.Length, 1);
                    worker.StepOnceForTest(20);
                    while (worker.TryDequeueOutbound(ref seq, out _, pktBuf, out _)) { }
                }
                worker.NoiseSuppressionEnabled = false;
                worker.PushMicrophoneSamples(trig, trig.Length, 1);
                worker.StepOnceForTest(20);
                int postTogglePkts = 0;
                while (worker.TryDequeueOutbound(ref seq, out _, pktBuf, out _))
                    postTogglePkts++;
                assert(postTogglePkts == 1,
                    "Toggling NoiseSuppression ON -> OFF kept stale RNNoise pre-roll frames (pkts=" + postTogglePkts + ")");
            }

            // 5. 4-channel downmixer slews smoothly when a second channel becomes active (no step jump).
            var multiRing = new SpscFloatRing(4096);
            var ch4One = new float[960 * 4];
            for (int f = 0; f < 960; f++) ch4One[f * 4 + 0] = 0.40f;
            multiRing.WriteInterleavedToMono(ch4One, 960, 4);
            var multiOut = new float[960];
            multiRing.Read(multiOut, 0, 960);
            float prevSample = multiOut[959];
            assert(Math.Abs(prevSample - 0.40f) < 1e-4f, "4ch single-active initial unity mismatch: " + prevSample);

            var ch4Two = new float[480 * 4];
            for (int f = 0; f < 480; f++)
            {
                ch4Two[f * 4 + 0] = 0.40f;
                ch4Two[f * 4 + 1] = 0.20f;
            }
            float maxDelta = 0f;
            float lastSample = prevSample;
            var chunkOut = new float[480];
            for (int iter = 0; iter < 16; iter++)
            {
                multiRing.WriteInterleavedToMono(ch4Two, 480, 4);
                int n = multiRing.Read(chunkOut, 0, 480);
                for (int i = 0; i < n; i++)
                {
                    float d = Math.Abs(chunkOut[i] - prevSample);
                    if (d > maxDelta) maxDelta = d;
                    prevSample = chunkOut[i];
                    lastSample = chunkOut[i];
                }
            }
            assert(maxDelta > 0.0001f && maxDelta < 0.01f && Math.Abs(lastSample - 0.30f) < 0.01f,
                "4ch downmix slew failed (maxDelta=" + maxDelta + ", last=" + lastSample + ")");

            // 6. Verify sailwind_rnnoise.dll exact 960-sample (2x480) synthesis latency behind its block-1 VAD fire.
            IntPtr rnLat = VoiceNative.CreateDenoise();
            assert(rnLat != IntPtr.Zero, "CreateDenoise failed for latency check");
            try
            {
                var latIn = new float[VoiceNative.RnnoiseFrameSamples];
                var latScr = new float[VoiceNative.RnnoiseFrameSamples];
                for (int k = 0; k < 10; k++)
                {
                    Array.Clear(latIn, 0, latIn.Length);
                    VoiceNative.ProcessDenoiseFrame480(rnLat, latIn, latScr);
                }

                double[] blkRms = new double[4];
                float[] blkVad = new float[4];
                for (int b = 0; b < 4; b++)
                {
                    if (b == 0)
                    {
                        Array.Clear(latIn, 0, latIn.Length);
                    }
                    else
                    {
                        for (int i = 0; i < latIn.Length; i++)
                        {
                            double t = ((b - 1) * latIn.Length + i) / 48000.0;
                            latIn[i] = (float)(0.20 * Math.Sin(2.0 * Math.PI * 220.0 * t)
                                             + 0.12 * Math.Sin(2.0 * Math.PI * 660.0 * t));
                        }
                    }
                    blkVad[b] = VoiceNative.ProcessDenoiseFrame480(rnLat, latIn, latScr);
                    double sq = 0.0;
                    for (int i = 0; i < latIn.Length; i++) sq += latIn[i] * latIn[i];
                    blkRms[b] = Math.Sqrt(sq / latIn.Length);
                }
                assert(blkVad[1] > 0.8f && blkRms[1] < 0.01 && blkRms[2] < 0.01 && blkRms[3] > 0.05,
                    "RNNoise synthesis latency mismatch (vad1=" + blkVad[1] + ", rms1=" + blkRms[1] + ", rms2=" + blkRms[2] + ", rms3=" + blkRms[3] + ")");
            }
            finally
            {
                VoiceNative.DestroyDenoise(rnLat);
            }
        }

        private sealed class DecodedRadioFrame
        {
            public int radioId;
            public int frames;
            public bool discont;
            public bool eos;
        }

        private sealed class CapturedRadioPkt
        {
            public int radioId;
            public ushort seq;
            public byte flags;
            public byte[] bytes;
        }
    }
}
