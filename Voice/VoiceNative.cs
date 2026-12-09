using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace SailwindCoop.Voice
{
    /// <summary>
    /// Explicit LoadLibraryW preload + P/Invoke wrappers for native win-x64 /MT voice libraries
    /// (native\sailwind_opus.dll and native\sailwind_rnnoise.dll). Missing or blocked RNNoise
    /// degrades gracefully to pure-C# DSP gating without breaking voice or co-op.
    /// </summary>
    internal static class VoiceNative
    {
        public const int SampleRate = 48000;
        public const int Channels = 1;
        public const int StereoChannels = 2;
        public const int FrameSamples = 960;
        public const int StereoFrameFloats = FrameSamples * StereoChannels;
        public const int RnnoiseFrameSamples = 480;
        public const int MaxPacketBytes = 240;
        public const int MaxMusicPacketBytes = 400;
        public const float RnnoiseScale = 32768f;
        public const float RnnoiseInvScale = 1f / 32768f;

        private const int OpusApplicationVoip = 2048;
        private const int OpusApplicationAudio = 2049;
        private const int OpusSetBitrateRequest = 4002;
        private const int OpusSetMaxBandwidthRequest = 4004;
        private const int OpusSetVbrRequest = 4006;
        private const int OpusSetComplexityRequest = 4010;
        private const int OpusSetInbandFecRequest = 4012;
        private const int OpusSetPacketLossPercRequest = 4014;
        private const int OpusSetSignalRequest = 4024;
        private const int OpusResetState = 4028;
        private const int OpusBandwidthFullband = 1105;
        private const int OpusSignalVoice = 3001;
        private const int OpusSignalMusic = 3002;
        private const int OpusBitrateBps = 48000;
        private const int OpusMusicBitrateBps = 64000;
        private const int OpusComplexity = 10;
        private const int OpusExpectedLossPerc = 8;
        private const int OpusMusicExpectedLossPerc = 5;

        private static readonly object LoadLock = new object();
        private static bool _opusAttempted;
        private static bool _rnnoiseAttempted;
        private static string _lastExplicitDir = "";
        private static IntPtr _opusHandle;
        private static IntPtr _rnnoiseHandle;

        private static int _forceFallbackGate;
        private static int _opusReady;
        private static int _rnnoiseReady;

        /// <summary>Unit-test seam forcing the pure-C# gate/VAD fallback even when RNNoise is loaded.</summary>
        internal static bool ForceFallbackGate
        {
            get => Volatile.Read(ref _forceFallbackGate) != 0;
            set => Volatile.Write(ref _forceFallbackGate, value ? 1 : 0);
        }

        public static bool OpusReady => Volatile.Read(ref _opusReady) != 0;
        public static bool RnnoiseReady => Volatile.Read(ref _rnnoiseReady) != 0;
        public static string OpusError { get; private set; } = "";
        public static string RnnoiseError { get; private set; } = "";

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryW(string path);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FreeLibrary(IntPtr hModule);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true, BestFitMapping = false, ThrowOnUnmappableChar = true)]
        private static extern IntPtr GetProcAddress(IntPtr module, string procName);

        private static string NormalizeDir(string dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return "";
            string trimmed = dir.Trim();
            try { return Path.GetFullPath(trimmed).TrimEnd('\\', '/'); }
            catch { return trimmed.TrimEnd('\\', '/'); }
        }

        public static void EnsureLoaded(string explicitNativeDir = null)
        {
            string normalizedExplicit = NormalizeDir(explicitNativeDir);
            lock (LoadLock)
            {
                bool explicitChanged = normalizedExplicit.Length > 0 &&
                                       !string.Equals(normalizedExplicit, _lastExplicitDir, StringComparison.Ordinal);

                if (!OpusReady && (!_opusAttempted || explicitChanged))
                {
                    _opusAttempted = true;
                    _opusHandle = TryLoadNative("sailwind_opus.dll", "opus_encode_float",
                        normalizedExplicit, out string err);
                    bool ready = _opusHandle != IntPtr.Zero;
                    OpusError = ready ? "" : err;
                    Volatile.Write(ref _opusReady, ready ? 1 : 0);
                }

                if (!RnnoiseReady && (!_rnnoiseAttempted || explicitChanged))
                {
                    _rnnoiseAttempted = true;
                    _rnnoiseHandle = TryLoadNative("sailwind_rnnoise.dll", "rnnoise_process_frame",
                        normalizedExplicit, out string err);
                    bool ready = _rnnoiseHandle != IntPtr.Zero;
                    RnnoiseError = ready ? "" : err;
                    Volatile.Write(ref _rnnoiseReady, ready ? 1 : 0);
                }

                if (normalizedExplicit.Length > 0)
                    _lastExplicitDir = normalizedExplicit;
            }
        }

        private static IntPtr TryLoadNative(
            string fileName,
            string requiredExport,
            string explicitDir,
            out string error)
        {
            error = "";
            string asmDir = Path.GetDirectoryName(typeof(VoiceNative).Assembly.Location) ?? "";
            string defaultNativeDir = string.IsNullOrEmpty(asmDir) ? "" : Path.Combine(asmDir, "native");
            string found = FindCandidate(fileName, explicitDir, defaultNativeDir, asmDir);
            if (found == null)
            {
                error = "native\\" + fileName + " was not found";
                return IntPtr.Zero;
            }

            try
            {
                IntPtr handle = LoadLibraryW(found);
                if (handle == IntPtr.Zero)
                {
                    int win32 = Marshal.GetLastWin32Error();
                    error = "Failed to load " + fileName + " (Win32 error " + win32 + ")";
                    return IntPtr.Zero;
                }
                if (GetProcAddress(handle, requiredExport) == IntPtr.Zero)
                {
                    FreeLibrary(handle);
                    error = fileName + " is missing export " + requiredExport;
                    return IntPtr.Zero;
                }
                return handle;
            }
            catch (Exception e)
            {
                error = fileName + ": " + e.GetType().Name + ": " + e.Message;
                return IntPtr.Zero;
            }
        }

        private static string FindCandidate(string fileName, string explicitDir, string defaultNativeDir, string asmDir)
        {
            if (!string.IsNullOrEmpty(explicitDir))
            {
                string p = Path.Combine(explicitDir, fileName);
                if (File.Exists(p))
                {
                    try { return Path.GetFullPath(p); } catch { return p; }
                }
            }
            if (!string.IsNullOrEmpty(defaultNativeDir))
            {
                string p = Path.Combine(defaultNativeDir, fileName);
                if (File.Exists(p))
                {
                    try { return Path.GetFullPath(p); } catch { return p; }
                }
            }
            if (!string.IsNullOrEmpty(asmDir))
            {
                string p = Path.Combine(asmDir, fileName);
                if (File.Exists(p))
                {
                    try { return Path.GetFullPath(p); } catch { return p; }
                }
            }
            return null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool CreateEncoder(out IntPtr encoder, out string error)
        {
            encoder = IntPtr.Zero;
            EnsureLoaded();
            if (!OpusReady)
            {
                error = OpusError;
                return false;
            }
            try
            {
                IntPtr ptr = NativeOpus.opus_encoder_create(SampleRate, Channels, OpusApplicationVoip, out int errCode);
                if (ptr == IntPtr.Zero || errCode != 0)
                {
                    if (ptr != IntPtr.Zero) NativeOpus.opus_encoder_destroy(ptr);
                    error = "opus_encoder_create failed (" + errCode + ")";
                    return false;
                }

                NativeOpus.opus_encoder_ctl_int(ptr, OpusSetSignalRequest, OpusSignalVoice);
                NativeOpus.opus_encoder_ctl_int(ptr, OpusSetMaxBandwidthRequest, OpusBandwidthFullband);
                NativeOpus.opus_encoder_ctl_int(ptr, OpusSetVbrRequest, 1);
                NativeOpus.opus_encoder_ctl_int(ptr, OpusSetBitrateRequest, OpusBitrateBps);
                NativeOpus.opus_encoder_ctl_int(ptr, OpusSetComplexityRequest, OpusComplexity);
                NativeOpus.opus_encoder_ctl_int(ptr, OpusSetInbandFecRequest, 1);
                NativeOpus.opus_encoder_ctl_int(ptr, OpusSetPacketLossPercRequest, OpusExpectedLossPerc);
                encoder = ptr;
                error = "";
                return true;
            }
            catch (Exception e)
            {
                error = "Opus encoder init failed: " + e.Message;
                return false;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static int EncodeFloat(IntPtr encoder, float[] pcm960, byte[] dst, int maxBytes)
        {
            if (!OpusReady || encoder == IntPtr.Zero) return -1;
            if (pcm960 == null || pcm960.Length < FrameSamples || dst == null || maxBytes <= 0 || maxBytes > dst.Length)
                return -1;
            for (int i = 0; i < FrameSamples; i++)
            {
                float s = pcm960[i];
                if (float.IsNaN(s) || float.IsInfinity(s))
                    pcm960[i] = 0f;
                else if (s > 4f)
                    pcm960[i] = 4f;
                else if (s < -4f)
                    pcm960[i] = -4f;
            }
            return NativeOpus.opus_encode_float(encoder, pcm960, FrameSamples, dst, maxBytes);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void ResetEncoder(IntPtr encoder)
        {
            if (!OpusReady || encoder == IntPtr.Zero) return;
            try { NativeOpus.opus_encoder_ctl_void(encoder, OpusResetState); }
            catch { }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void DestroyEncoder(IntPtr encoder)
        {
            if (!OpusReady || encoder == IntPtr.Zero) return;
            try { NativeOpus.opus_encoder_destroy(encoder); }
            catch { }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool CreateDecoder(out IntPtr decoder, out string error)
        {
            decoder = IntPtr.Zero;
            EnsureLoaded();
            if (!OpusReady)
            {
                error = OpusError;
                return false;
            }
            try
            {
                IntPtr ptr = NativeOpus.opus_decoder_create(SampleRate, Channels, out int errCode);
                if (ptr == IntPtr.Zero || errCode != 0)
                {
                    if (ptr != IntPtr.Zero) NativeOpus.opus_decoder_destroy(ptr);
                    error = "opus_decoder_create failed (" + errCode + ")";
                    return false;
                }
                decoder = ptr;
                error = "";
                return true;
            }
            catch (Exception e)
            {
                error = "Opus decoder init failed: " + e.Message;
                return false;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static int DecodeFloat(IntPtr decoder, byte[] data, int len, float[] pcm960, bool fec)
        {
            if (!OpusReady || decoder == IntPtr.Zero) return -1;
            if (pcm960 == null || pcm960.Length < FrameSamples || len < 0 || (len > 0 && (data == null || len > data.Length)))
                return -1;
            return NativeOpus.opus_decode_float(decoder, data, len, pcm960, FrameSamples, fec ? 1 : 0);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static int DecodePlc(IntPtr decoder, float[] pcm960)
        {
            if (!OpusReady || decoder == IntPtr.Zero) return -1;
            if (pcm960 == null || pcm960.Length < FrameSamples) return -1;
            return NativeOpus.opus_decode_float_raw(decoder, IntPtr.Zero, 0, pcm960, FrameSamples, 0);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void ResetDecoder(IntPtr decoder)
        {
            if (!OpusReady || decoder == IntPtr.Zero) return;
            try { NativeOpus.opus_decoder_ctl_void(decoder, OpusResetState); }
            catch { }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void DestroyDecoder(IntPtr decoder)
        {
            if (!OpusReady || decoder == IntPtr.Zero) return;
            try { NativeOpus.opus_decoder_destroy(decoder); }
            catch { }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool CreateStereoMusicEncoder(out IntPtr encoder, out string error)
        {
            encoder = IntPtr.Zero;
            EnsureLoaded();
            if (!OpusReady)
            {
                error = OpusError;
                return false;
            }
            try
            {
                IntPtr ptr = NativeOpus.opus_encoder_create(SampleRate, StereoChannels, OpusApplicationAudio, out int errCode);
                if (ptr == IntPtr.Zero || errCode != 0)
                {
                    if (ptr != IntPtr.Zero) NativeOpus.opus_encoder_destroy(ptr);
                    error = "opus_encoder_create (stereo) failed (" + errCode + ")";
                    return false;
                }

                NativeOpus.opus_encoder_ctl_int(ptr, OpusSetSignalRequest, OpusSignalMusic);
                NativeOpus.opus_encoder_ctl_int(ptr, OpusSetBitrateRequest, OpusMusicBitrateBps);
                NativeOpus.opus_encoder_ctl_int(ptr, OpusSetComplexityRequest, OpusComplexity);
                NativeOpus.opus_encoder_ctl_int(ptr, OpusSetInbandFecRequest, 1);
                NativeOpus.opus_encoder_ctl_int(ptr, OpusSetPacketLossPercRequest, OpusMusicExpectedLossPerc);
                encoder = ptr;
                error = "";
                return true;
            }
            catch (Exception e)
            {
                error = "Stereo Opus encoder init failed: " + e.Message;
                return false;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static int EncodeStereoFloat(IntPtr encoder, float[] pcm1920, byte[] dst, int maxBytes)
        {
            if (!OpusReady || encoder == IntPtr.Zero) return -1;
            if (pcm1920 == null || pcm1920.Length < StereoFrameFloats || dst == null || maxBytes <= 0 || maxBytes > dst.Length)
                return -1;
            for (int i = 0; i < StereoFrameFloats; i++)
            {
                float s = pcm1920[i];
                if (float.IsNaN(s) || float.IsInfinity(s))
                    pcm1920[i] = 0f;
                else if (s > 4f)
                    pcm1920[i] = 4f;
                else if (s < -4f)
                    pcm1920[i] = -4f;
            }
            return NativeOpus.opus_encode_float(encoder, pcm1920, FrameSamples, dst, maxBytes);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool CreateStereoDecoder(out IntPtr decoder, out string error)
        {
            decoder = IntPtr.Zero;
            EnsureLoaded();
            if (!OpusReady)
            {
                error = OpusError;
                return false;
            }
            try
            {
                IntPtr ptr = NativeOpus.opus_decoder_create(SampleRate, StereoChannels, out int errCode);
                if (ptr == IntPtr.Zero || errCode != 0)
                {
                    if (ptr != IntPtr.Zero) NativeOpus.opus_decoder_destroy(ptr);
                    error = "opus_decoder_create (stereo) failed (" + errCode + ")";
                    return false;
                }
                decoder = ptr;
                error = "";
                return true;
            }
            catch (Exception e)
            {
                error = "Stereo Opus decoder init failed: " + e.Message;
                return false;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static int DecodeStereoFloat(IntPtr decoder, byte[] data, int len, float[] pcm1920, bool fec)
        {
            if (!OpusReady || decoder == IntPtr.Zero) return -1;
            if (pcm1920 == null || pcm1920.Length < StereoFrameFloats || len < 0 || (len > 0 && (data == null || len > data.Length)))
                return -1;
            return NativeOpus.opus_decode_float(decoder, data, len, pcm1920, FrameSamples, fec ? 1 : 0);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static int DecodeStereoPlc(IntPtr decoder, float[] pcm1920)
        {
            if (!OpusReady || decoder == IntPtr.Zero) return -1;
            if (pcm1920 == null || pcm1920.Length < StereoFrameFloats) return -1;
            return NativeOpus.opus_decode_float_raw(decoder, IntPtr.Zero, 0, pcm1920, FrameSamples, 0);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static IntPtr CreateDenoise()
        {
            EnsureLoaded();
            if (!RnnoiseReady) return IntPtr.Zero;
            try { return NativeRnnoise.rnnoise_create(IntPtr.Zero); }
            catch { return IntPtr.Zero; }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void ResetDenoise(IntPtr state)
        {
            if (!RnnoiseReady || state == IntPtr.Zero) return;
            try { NativeRnnoise.rnnoise_init(state, IntPtr.Zero); }
            catch { }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void DestroyDenoise(IntPtr state)
        {
            if (!RnnoiseReady || state == IntPtr.Zero) return;
            try { NativeRnnoise.rnnoise_destroy(state); }
            catch { }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static int RnnoiseFrameSize()
        {
            EnsureLoaded();
            if (!RnnoiseReady) return RnnoiseFrameSamples;
            try { return NativeRnnoise.rnnoise_get_frame_size(); }
            catch { return RnnoiseFrameSamples; }
        }

        /// <summary>
        /// Processes 480 normalized [-1..+1] samples in <paramref name="inout480"/> using
        /// <paramref name="scratch480"/> as a pre-scaled [-32768..+32767] input copy and returns
        /// RNNoise voice probability [0..1]. Sanitizes NaN/Inf on input and resets state on non-finite output.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static float ProcessDenoiseFrame480(IntPtr state, float[] inout480, float[] scratch480)
            => ProcessDenoiseFrame480(state, inout480, scratch480, out _);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static float ProcessDenoiseFrame480(IntPtr state, float[] inout480, float[] scratch480, out bool stateReset)
        {
            stateReset = false;
            if (!RnnoiseReady || state == IntPtr.Zero) return 0f;
            if (inout480 == null || inout480.Length < RnnoiseFrameSamples ||
                scratch480 == null || scratch480.Length < RnnoiseFrameSamples)
                return 0f;

            for (int i = 0; i < RnnoiseFrameSamples; i++)
            {
                float x = inout480[i];
                if (!(x >= -1f && x <= 1f))
                    x = float.IsNaN(x) ? 0f : (x > 1f ? 1f : -1f);
                scratch480[i] = x * RnnoiseScale;
            }

            float vad = NativeRnnoise.rnnoise_process_frame(state, inout480, scratch480);

            bool corrupted = float.IsNaN(vad) || float.IsInfinity(vad);
            for (int i = 0; i < RnnoiseFrameSamples; i++)
            {
                float s = inout480[i] * RnnoiseInvScale;
                if (float.IsNaN(s) || float.IsInfinity(s))
                {
                    corrupted = true;
                    break;
                }
                if (s > 1f) s = 1f;
                else if (s < -1f) s = -1f;
                inout480[i] = s;
            }

            if (corrupted)
            {
                ResetDenoise(state);
                Array.Clear(inout480, 0, RnnoiseFrameSamples);
                stateReset = true;
                return 0f;
            }

            return vad < 0f ? 0f : (vad > 1f ? 1f : vad);
        }

        private static class NativeOpus
        {
            [DllImport("sailwind_opus", CallingConvention = CallingConvention.Cdecl)]
            public static extern IntPtr opus_encoder_create(int fs, int channels, int application, out int error);

            [DllImport("sailwind_opus", EntryPoint = "opus_encoder_ctl", CallingConvention = CallingConvention.Cdecl)]
            public static extern int opus_encoder_ctl_int(IntPtr st, int request, int value);

            [DllImport("sailwind_opus", EntryPoint = "opus_encoder_ctl", CallingConvention = CallingConvention.Cdecl)]
            public static extern int opus_encoder_ctl_void(IntPtr st, int request);

            [DllImport("sailwind_opus", CallingConvention = CallingConvention.Cdecl)]
            public static extern int opus_encode_float(IntPtr st, float[] pcm, int frameSize, byte[] data, int maxDataBytes);

            [DllImport("sailwind_opus", CallingConvention = CallingConvention.Cdecl)]
            public static extern void opus_encoder_destroy(IntPtr st);

            [DllImport("sailwind_opus", CallingConvention = CallingConvention.Cdecl)]
            public static extern IntPtr opus_decoder_create(int fs, int channels, out int error);

            [DllImport("sailwind_opus", CallingConvention = CallingConvention.Cdecl)]
            public static extern int opus_decode_float(IntPtr st, byte[] data, int len, float[] pcm, int frameSize, int decodeFec);

            [DllImport("sailwind_opus", EntryPoint = "opus_decode_float", CallingConvention = CallingConvention.Cdecl)]
            public static extern int opus_decode_float_raw(IntPtr st, IntPtr data, int len, float[] pcm, int frameSize, int decodeFec);

            [DllImport("sailwind_opus", EntryPoint = "opus_decoder_ctl", CallingConvention = CallingConvention.Cdecl)]
            public static extern int opus_decoder_ctl_void(IntPtr st, int request);

            [DllImport("sailwind_opus", CallingConvention = CallingConvention.Cdecl)]
            public static extern void opus_decoder_destroy(IntPtr st);
        }

        private static class NativeRnnoise
        {
            [DllImport("sailwind_rnnoise", CallingConvention = CallingConvention.Cdecl)]
            public static extern int rnnoise_get_frame_size();

            [DllImport("sailwind_rnnoise", CallingConvention = CallingConvention.Cdecl)]
            public static extern int rnnoise_init(IntPtr st, IntPtr model);

            [DllImport("sailwind_rnnoise", CallingConvention = CallingConvention.Cdecl)]
            public static extern IntPtr rnnoise_create(IntPtr model);

            [DllImport("sailwind_rnnoise", CallingConvention = CallingConvention.Cdecl)]
            public static extern void rnnoise_destroy(IntPtr st);

            [DllImport("sailwind_rnnoise", CallingConvention = CallingConvention.Cdecl)]
            public static extern float rnnoise_process_frame(IntPtr st, float[] output, float[] input);
        }
    }
}
