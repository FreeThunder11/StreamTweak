using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace StreamTweak
{
    public readonly record struct MicAudioEndpoint(string Id, string Name);

    public sealed record DefaultCaptureSnapshot(string? ConsoleId, string? MultimediaId, string? CommunicationsId);

    public readonly record struct DefaultCaptureState(MicAudioEndpoint? Console, MicAudioEndpoint? Communications);

    public readonly record struct AudioVolumeLevel(bool? Muted, float? Scalar, float? Db);

    public sealed record EndpointDiagnosticSnapshot(
        string Id,
        string Name,
        AudioEndpointFormat? Format,
        bool? ExclusiveAllowed,
        AudioVolumeLevel Volume);

    public sealed record VirtualMicVolumeReport(
        bool SkippedNonVirtual,
        AudioVolumeLevel RenderBefore,
        AudioVolumeLevel RenderAfter,
        AudioVolumeLevel? CaptureBefore,
        AudioVolumeLevel? CaptureAfter);

    public enum LoopbackTestStatus
    {
        Passed,
        Silent,
        RejectedActiveSession,
        RejectedNonVirtual,
        MissingVirtualMic,
        MissingPairedCapture,
        Failed,
    }

    public sealed record LoopbackTestResult(
        LoopbackTestStatus Status,
        string RenderDeviceName,
        string CaptureDeviceName,
        float PeakNormalized,
        double? PeakDb,
        long CapturedFrames,
        string Message);

    public readonly record struct AudioEndpointFormat(
        int Channels,
        int SampleRate,
        int BitsPerSample,
        bool IsPcm,
        uint ChannelMask)
    {
        public bool MatchesSteamMicTarget =>
            Channels == 2 && SampleRate == WasapiMicBackend.PcmSampleRate && BitsPerSample == 32 && IsPcm;

        public override string ToString() =>
            $"{Channels}ch {SampleRate}Hz {BitsPerSample}-bit{(IsPcm ? " PCM" : "")}";
    }

    public sealed record SteamMicConfigState(
        string RenderId,
        string RenderName,
        string CaptureId,
        string CaptureName,
        AudioEndpointFormat? RenderFormat,
        AudioEndpointFormat? CaptureFormat,
        bool RenderExclusiveAllowed,
        bool CaptureExclusiveAllowed,
        float? CaptureGainDb)
    {
        public bool RenderFormatNeedsFix => RenderFormat == null || !RenderFormat.Value.MatchesSteamMicTarget;
        public bool CaptureFormatNeedsFix => CaptureFormat == null || !CaptureFormat.Value.MatchesSteamMicTarget;
        public bool AnyFormatNeedsFix => RenderFormatNeedsFix || CaptureFormatNeedsFix;
        public bool ExclusiveNeedsFix => RenderExclusiveAllowed || CaptureExclusiveAllowed;
        public bool CaptureGainNeedsFix => CaptureGainDb is > 1.0f;
        public bool NeedsConfiguration => AnyFormatNeedsFix || ExclusiveNeedsFix || CaptureGainNeedsFix;
    }

    internal enum PcmSampleFormat
    {
        Unknown = 0,
        Int16,
        Int24Packed,
        Int32,
        Float32,
    }

    internal readonly record struct ParsedWaveFormat(
        PcmSampleFormat SampleFormat,
        int Channels,
        int SampleRate,
        int BitsPerSample,
        int ValidBitsPerSample,
        int BlockAlign,
        uint ChannelMask,
        ushort FormatTag,
        Guid SubFormat)
    {
        public bool IsSupportedNative48k =>
            SampleRate == WasapiMicBackend.PcmSampleRate
            && Channels is >= 1 and <= 8
            && SampleFormat != PcmSampleFormat.Unknown
            && BitsPerSample > 0
            && BlockAlign == Channels * (BitsPerSample / 8);

        public AudioEndpointFormat ToEndpointFormat() =>
            new(Channels, SampleRate, BitsPerSample,
                SampleFormat is PcmSampleFormat.Int16 or PcmSampleFormat.Int24Packed or PcmSampleFormat.Int32,
                ChannelMask);
    }

    public static class PcmFormatConverter
    {
        internal const ushort WaveFormatPcm = 0x0001;
        internal const ushort WaveFormatIeeeFloat = 0x0003;
        internal const ushort WaveFormatExtensible = 0xFFFE;

        internal static readonly Guid SubFormatPcm = new("00000001-0000-0010-8000-00AA00389B71");
        internal static readonly Guid SubFormatIeeeFloat = new("00000003-0000-0010-8000-00AA00389B71");

        internal static ParsedWaveFormat ParseWaveFormat(ReadOnlySpan<byte> data)
        {
            if (data.Length < 18)
                return default;

            ushort formatTag = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(0, 2));
            ushort channels = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(2, 2));
            uint sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4));
            ushort blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(12, 2));
            ushort bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(14, 2));
            ushort cbSize = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(16, 2));

            int validBits = bitsPerSample;
            uint channelMask = 0;
            Guid subFormat = Guid.Empty;
            PcmSampleFormat sampleFormat = PcmSampleFormat.Unknown;

            if (formatTag == WaveFormatExtensible)
            {
                if (cbSize < 22 || data.Length < 40)
                    return new ParsedWaveFormat(PcmSampleFormat.Unknown, channels, (int)sampleRate, bitsPerSample, validBits, blockAlign, channelMask, formatTag, subFormat);

                validBits = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(18, 2));
                channelMask = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(20, 4));
                subFormat = new Guid(data.Slice(24, 16));

                if (subFormat == SubFormatIeeeFloat && bitsPerSample == 32)
                    sampleFormat = PcmSampleFormat.Float32;
                else if (subFormat == SubFormatPcm && bitsPerSample == 32)
                    sampleFormat = PcmSampleFormat.Int32;
                else if (subFormat == SubFormatPcm && bitsPerSample == 24)
                    sampleFormat = PcmSampleFormat.Int24Packed;
                else if (subFormat == SubFormatPcm && bitsPerSample == 16)
                    sampleFormat = PcmSampleFormat.Int16;
            }
            else if (formatTag == WaveFormatIeeeFloat && bitsPerSample == 32)
            {
                sampleFormat = PcmSampleFormat.Float32;
            }
            else if (formatTag == WaveFormatPcm)
            {
                sampleFormat = bitsPerSample switch
                {
                    32 => PcmSampleFormat.Int32,
                    24 => PcmSampleFormat.Int24Packed,
                    16 => PcmSampleFormat.Int16,
                    _ => PcmSampleFormat.Unknown,
                };
            }

            return new ParsedWaveFormat(
                sampleFormat,
                channels,
                (int)sampleRate,
                bitsPerSample,
                validBits,
                blockAlign,
                channelMask,
                formatTag,
                subFormat);
        }

        internal static WasapiMicBackend.WaveFormatExtensible BuildWaveFormatExtensiblePcm(
            int channels,
            int sampleRate,
            int bitsPerSample,
            uint channelMask)
        {
            ushort blockAlign = (ushort)(channels * (bitsPerSample / 8));
            return new WasapiMicBackend.WaveFormatExtensible
            {
                Format = new WasapiMicBackend.WaveFormatEx
                {
                    wFormatTag = WaveFormatExtensible,
                    nChannels = (ushort)channels,
                    nSamplesPerSec = (uint)sampleRate,
                    nAvgBytesPerSec = (uint)sampleRate * blockAlign,
                    nBlockAlign = blockAlign,
                    wBitsPerSample = (ushort)bitsPerSample,
                    cbSize = 22,
                },
                wValidBitsPerSample = (ushort)bitsPerSample,
                dwChannelMask = channelMask,
                SubFormat = SubFormatPcm,
            };
        }

        public static void Mono16ToFloat32(ReadOnlySpan<short> mono, Span<byte> dst, int channels)
        {
            int frameBytes = ValidateArgs(mono.Length, dst.Length, channels, bytesPerSample: 4);
            for (int i = 0; i < mono.Length; i++)
            {
                int frameOffset = i * frameBytes;
                float f = mono[i] * (1.0f / 32768.0f);
                int bits = BitConverter.SingleToInt32Bits(f);
                BinaryPrimitives.WriteInt32LittleEndian(dst.Slice(frameOffset, 4), bits);
                if (channels >= 2)
                    BinaryPrimitives.WriteInt32LittleEndian(dst.Slice(frameOffset + 4, 4), bits);
                if (channels > 2)
                    dst.Slice(frameOffset + 8, frameBytes - 8).Clear();
            }
        }

        public static void Mono16ToInt32(ReadOnlySpan<short> mono, Span<byte> dst, int channels)
        {
            int frameBytes = ValidateArgs(mono.Length, dst.Length, channels, bytesPerSample: 4);
            for (int i = 0; i < mono.Length; i++)
            {
                int frameOffset = i * frameBytes;
                int v = mono[i] << 16;
                BinaryPrimitives.WriteInt32LittleEndian(dst.Slice(frameOffset, 4), v);
                if (channels >= 2)
                    BinaryPrimitives.WriteInt32LittleEndian(dst.Slice(frameOffset + 4, 4), v);
                if (channels > 2)
                    dst.Slice(frameOffset + 8, frameBytes - 8).Clear();
            }
        }

        public static void Mono16ToInt24Packed(ReadOnlySpan<short> mono, Span<byte> dst, int channels)
        {
            int frameBytes = ValidateArgs(mono.Length, dst.Length, channels, bytesPerSample: 3);
            for (int i = 0; i < mono.Length; i++)
            {
                int frameOffset = i * frameBytes;
                short s = mono[i];
                byte b1 = (byte)(s & 0xFF);
                byte b2 = (byte)((s >> 8) & 0xFF);
                dst[frameOffset] = 0;
                dst[frameOffset + 1] = b1;
                dst[frameOffset + 2] = b2;
                if (channels >= 2)
                {
                    dst[frameOffset + 3] = 0;
                    dst[frameOffset + 4] = b1;
                    dst[frameOffset + 5] = b2;
                }
                if (channels > 2)
                    dst.Slice(frameOffset + 6, frameBytes - 6).Clear();
            }
        }

        public static void Mono16ToInt16(ReadOnlySpan<short> mono, Span<byte> dst, int channels)
        {
            int frameBytes = ValidateArgs(mono.Length, dst.Length, channels, bytesPerSample: 2);
            for (int i = 0; i < mono.Length; i++)
            {
                int frameOffset = i * frameBytes;
                short s = mono[i];
                BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(frameOffset, 2), s);
                if (channels >= 2)
                    BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(frameOffset + 2, 2), s);
                if (channels > 2)
                    dst.Slice(frameOffset + 4, frameBytes - 4).Clear();
            }
        }

        internal static void ConvertMono16(ReadOnlySpan<short> mono, Span<byte> dst, PcmSampleFormat format, int channels)
        {
            switch (format)
            {
                case PcmSampleFormat.Float32:
                    Mono16ToFloat32(mono, dst, channels);
                    break;
                case PcmSampleFormat.Int32:
                    Mono16ToInt32(mono, dst, channels);
                    break;
                case PcmSampleFormat.Int24Packed:
                    Mono16ToInt24Packed(mono, dst, channels);
                    break;
                case PcmSampleFormat.Int16:
                    Mono16ToInt16(mono, dst, channels);
                    break;
                default:
                    throw new NotSupportedException($"Unsupported PCM sample format: {format}");
            }
        }

        public static void GenerateSineToneMono16(
            Span<short> dst,
            int startSample,
            int sampleRate = WasapiMicBackend.PcmSampleRate,
            double frequencyHz = 1000.0,
            double dbfs = -12.0)
        {
            if (dst.IsEmpty || sampleRate <= 0) return;
            double amplitude = 32767.0 * Math.Pow(10.0, dbfs / 20.0);
            double phaseStep = 2.0 * Math.PI * frequencyHz / sampleRate;
            for (int i = 0; i < dst.Length; i++)
            {
                double v = Math.Sin(phaseStep * (startSample + i)) * amplitude;
                dst[i] = (short)Math.Clamp(Math.Round(v), short.MinValue, short.MaxValue);
            }
        }

        public static (int PeakAbs, int RmsAbs) ComputePeakAndRmsAbs(ReadOnlySpan<short> pcm)
        {
            if (pcm.IsEmpty) return (0, 0);
            int max = 0;
            long sumSq = 0;
            for (int i = 0; i < pcm.Length; i++)
            {
                short s = pcm[i];
                int a = s == short.MinValue ? 32767 : Math.Abs((int)s);
                if (a > max) max = a;
                sumSq += (long)a * a;
            }
            int rms = Math.Clamp((int)Math.Round(Math.Sqrt((double)sumSq / pcm.Length)), 0, 32767);
            return (max, rms);
        }

        internal static float MeasurePeakNormalized(ReadOnlySpan<byte> data, PcmSampleFormat format, int channels, int frames)
        {
            if (channels < 1 || frames <= 0 || format == PcmSampleFormat.Unknown) return 0f;
            int bytesPerSample = format switch
            {
                PcmSampleFormat.Float32 => 4,
                PcmSampleFormat.Int32 => 4,
                PcmSampleFormat.Int24Packed => 3,
                PcmSampleFormat.Int16 => 2,
                _ => 0,
            };
            if (bytesPerSample == 0) return 0f;

            int maxSamples = data.Length / bytesPerSample;
            int requested = (int)Math.Min((long)frames * channels, maxSamples);
            double max = 0.0;

            switch (format)
            {
                case PcmSampleFormat.Float32:
                    for (int i = 0; i < requested; i++)
                    {
                        float v = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(data.Slice(i * 4, 4)));
                        if (!float.IsFinite(v)) continue;
                        double a = Math.Abs((double)v);
                        if (a > max) max = a;
                    }
                    break;
                case PcmSampleFormat.Int32:
                    for (int i = 0; i < requested; i++)
                    {
                        int v = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(i * 4, 4));
                        double a = v == int.MinValue ? 1.0 : Math.Abs((double)v) / 2147483648.0;
                        if (a > max) max = a;
                    }
                    break;
                case PcmSampleFormat.Int24Packed:
                    for (int i = 0; i < requested; i++)
                    {
                        int o = i * 3;
                        int v = data[o] | (data[o + 1] << 8) | (data[o + 2] << 16);
                        if ((v & 0x800000) != 0) v |= unchecked((int)0xFF000000);
                        double a = Math.Abs((double)v) / 8388608.0;
                        if (a > max) max = a;
                    }
                    break;
                case PcmSampleFormat.Int16:
                    for (int i = 0; i < requested; i++)
                    {
                        short v = BinaryPrimitives.ReadInt16LittleEndian(data.Slice(i * 2, 2));
                        double a = v == short.MinValue ? 1.0 : Math.Abs((double)v) / 32768.0;
                        if (a > max) max = a;
                    }
                    break;
            }

            return (float)Math.Clamp(max, 0.0, 1.0);
        }

        private static int ValidateArgs(int monoLen, int dstLen, int channels, int bytesPerSample)
        {
            if (channels < 1)
                throw new ArgumentOutOfRangeException(nameof(channels), "Channel count must be at least 1.");
            int frameBytes = checked(channels * bytesPerSample);
            int required = checked(monoLen * frameBytes);
            if (dstLen < required)
                throw new ArgumentException($"Destination buffer too small ({dstLen} < {required} bytes).", "dst");
            return frameBytes;
        }
    }

    public interface IMicAudioBackend
    {
        IReadOnlyList<MicAudioEndpoint> ListRenderEndpoints();
        IReadOnlyList<MicAudioEndpoint> ListCaptureEndpoints();
        int TryEnableDisabledVirtualMic();
        IDisposable? OpenRenderSink(MicAudioEndpoint endpoint, Func<Span<short>, bool> fillPcmFrame, Action<string> onFault, out string? error);
        DefaultCaptureSnapshot? SwitchDefaultCaptureTo(string captureDeviceId);
        void RestoreDefaultCapture(DefaultCaptureSnapshot snapshot);
        SteamMicConfigState? InspectSteamStreamingMicrophone();
        bool TrySetEndpointDeviceFormat(string deviceId, int channels, int sampleRate, int bitsPerSample, uint channelMask, out string error);
        bool TryDisableExclusiveMode(string deviceId, out string error);
        bool TrySetCaptureGainDb(string captureDeviceId, float targetDb, out float? previousDb, out string error);
        VirtualMicVolumeReport EnsureVirtualMicLevels(MicAudioEndpoint renderEndpoint, MicAudioEndpoint? captureEndpoint);
        EndpointDiagnosticSnapshot? InspectEndpoint(string deviceId);
        float? ReadEndpointPeak(string deviceId);
        DefaultCaptureState GetDefaultCaptureState();
        bool IsSonarRunning();
        LoopbackTestResult RunLoopbackTest(MicAudioEndpoint renderEndpoint, MicAudioEndpoint captureEndpoint);
    }

    /// <summary>
    /// Direct Windows Core Audio / WASAPI COM backend for microphone passthrough.
    /// No external native DLLs — uses inbox MMDevice, AudioClient, AudioEndpointVolume, and PolicyConfig COM classes.
    /// Never logs audio samples.
    /// </summary>
    public sealed class WasapiMicBackend : IMicAudioBackend
    {
        internal const int PcmSampleRate = 48000;
        internal const int PcmChannels = 1;
        internal const int PcmFrameSamples = 960;

        private const int ERender = 0;
        private const int ECapture = 1;
        private const uint DeviceStateActive = 0x00000001;
        private const uint DeviceStateDisabled = 0x00000002;
        private const uint ClsCtxAll = 0x00000017;
        private const uint StgmRead = 0;
        private const uint StgmReadWrite = 2;

        private const ushort VtEmpty = 0;
        private const ushort VtBool = 11;
        private const ushort VtI4 = 3;
        private const ushort VtUi4 = 19;
        private const ushort VtLpwstr = 31;
        private const ushort VtBlob = 65;

        private const int AudClntShareModeShared = 0;
        private const uint AudClntStreamFlagsEventCallback = 0x00040000;
        private const uint AudClntStreamFlagsAutoConvertPcm = 0x80000000;
        private const uint AudClntStreamFlagsSrcDefaultQuality = 0x08000000;
        private const uint AudClntBufferFlagsSilent = 0x2;

        internal const float RenderMinScalar = 0.95f;
        internal const float SessionMinScalar = 0.99f;
        internal const float CaptureTargetDb = 0.0f;
        internal const float CaptureToleranceDb = 1.0f;
        internal const float LoopbackPassPeakThreshold = 0.01f;

        // 60 ms render buffer in 100-ns units (3 x 20 ms Opus frames).
        private const long RenderBufferDurationHns = 600_000;
        private const long CaptureBufferDurationHns = 2_000_000;

        private static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
        private static readonly Guid ClsidCPolicyConfigClient = new("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9");
        private static readonly Guid IidIAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
        private static readonly Guid IidIAudioRenderClient = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
        private static readonly Guid IidIAudioCaptureClient = new("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
        private static readonly Guid IidIAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");
        private static readonly Guid IidISimpleAudioVolume = new("87CE5498-68D6-44E5-9215-6DA47EF883D8");
        private static readonly Guid IidIAudioMeterInformation = new("C02216F6-8C67-4B5B-9D00-D008E73E0064");

        private static readonly PropertyKey PkeyDeviceFriendlyName = new()
        {
            fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
            pid = 14,
        };

        private static readonly PropertyKey PkeyAudioEngineDeviceFormat = new()
        {
            fmtid = new Guid("F19F064D-082C-4E27-BC73-6882A1BB8E4C"),
            pid = 0,
        };

        private static readonly PropertyKey PkeyExclusiveAllow = new()
        {
            fmtid = new Guid("B3F8FA53-0004-438E-9003-51A46E139BFC"),
            pid = 3,
        };

        private static readonly PropertyKey PkeyExclusivePriority = new()
        {
            fmtid = new Guid("B3F8FA53-0004-438E-9003-51A46E139BFC"),
            pid = 4,
        };

        private readonly Action<string>? _log;

        public WasapiMicBackend(Action<string>? log = null) => _log = log;

        private void Log(string message) => _log?.Invoke(message);

        public IReadOnlyList<MicAudioEndpoint> ListRenderEndpoints() => ListEndpoints(ERender, DeviceStateActive);

        public IReadOnlyList<MicAudioEndpoint> ListCaptureEndpoints() => ListEndpoints(ECapture, DeviceStateActive);

        internal static bool IsKnownVirtualMicEndpointName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            return name.Contains("Steam Streaming Microphone", StringComparison.OrdinalIgnoreCase)
                || name.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase)
                || name.Contains("CABLE Output", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsVbCableRenderName(string? name) =>
            !string.IsNullOrWhiteSpace(name) && name.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase);

        internal static bool IsVbCableCaptureName(string? name) =>
            !string.IsNullOrWhiteSpace(name) && name.Contains("CABLE Output", StringComparison.OrdinalIgnoreCase);

        internal static bool IsKnownVirtualMicPair(string? renderName, string? captureName) =>
            IsKnownVirtualMicEndpointName(renderName) && IsKnownVirtualMicEndpointName(captureName);

        internal static bool ShouldRaiseRenderScalar(float scalar) =>
            float.IsFinite(scalar) && scalar < RenderMinScalar;

        internal static bool ShouldNormalizeCaptureDb(float currentDb, float? minDb, float? maxDb, out float targetDb)
        {
            targetDb = minDb.HasValue && maxDb.HasValue && minDb.Value <= maxDb.Value
                ? Math.Clamp(CaptureTargetDb, minDb.Value, maxDb.Value)
                : CaptureTargetDb;
            if (!float.IsFinite(currentDb)) return false;
            return currentDb > targetDb + CaptureToleranceDb || currentDb < targetDb - CaptureToleranceDb;
        }

        internal static string FormatVolumeLevel(AudioVolumeLevel level) =>
            $"mute={level.Muted?.ToString() ?? "?"}, scalar={level.Scalar?.ToString("0.00", CultureInfo.InvariantCulture) ?? "?"}, dB={level.Db?.ToString("0.0", CultureInfo.InvariantCulture) ?? "?"}";

        internal static MicAudioEndpoint? FindKnownVirtualMicRenderEndpoint(
            IReadOnlyList<MicAudioEndpoint> renderEndpoints,
            IReadOnlyList<MicAudioEndpoint>? captureEndpoints = null)
        {
            var steam = renderEndpoints.FirstOrDefault(e =>
                e.Name.Contains("Steam Streaming Microphone", StringComparison.OrdinalIgnoreCase)
                && (captureEndpoints == null || FindPairedCaptureEndpoint(e.Name, captureEndpoints) != null));
            if (!string.IsNullOrEmpty(steam.Id)) return steam;

            var cable = renderEndpoints.FirstOrDefault(e =>
                e.Name.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase)
                && (captureEndpoints == null || FindPairedCaptureEndpoint(e.Name, captureEndpoints) != null));
            return string.IsNullOrEmpty(cable.Id) ? null : cable;
        }

        public int TryEnableDisabledVirtualMic()
        {
            var candidates = new List<MicAudioEndpoint>();
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var ep in ListEndpoints(ERender, DeviceStateDisabled))
            {
                if (IsKnownVirtualMicEndpointName(ep.Name) && seenIds.Add(ep.Id))
                    candidates.Add(ep);
            }
            foreach (var ep in ListEndpoints(ECapture, DeviceStateDisabled))
            {
                if (IsKnownVirtualMicEndpointName(ep.Name) && seenIds.Add(ep.Id))
                    candidates.Add(ep);
            }

            if (candidates.Count == 0) return 0;

            int enabled = 0;
            object? policyObj = null;
            try
            {
                policyObj = CreateComInstance(ClsidCPolicyConfigClient);
                if (policyObj is not IPolicyConfig policy) return 0;

                foreach (var ep in candidates)
                {
                    int hr = policy.SetEndpointVisibility(ep.Id, 1);
                    if (hr >= 0)
                    {
                        enabled++;
                        Log($"MicShare: enabled disabled virtual endpoint '{ep.Name}'");
                    }
                    else
                    {
                        Log($"MicShare: SetEndpointVisibility failed for '{ep.Name}' (0x{hr:X8})");
                    }
                }
            }
            catch (Exception ex)
            {
                Log($"MicShare: TryEnableDisabledVirtualMic failed: {ex.Message}");
            }
            finally
            {
                ReleaseCom(policyObj);
            }
            return enabled;
        }

        public IDisposable? OpenRenderSink(
            MicAudioEndpoint endpoint,
            Func<Span<short>, bool> fillPcmFrame,
            Action<string> onFault,
            out string? error)
        {
            var sink = new WasapiRenderSink(endpoint, fillPcmFrame, onFault, _log);
            if (!sink.Start())
            {
                error = sink.InitError ?? "audio sink init failed";
                sink.Dispose();
                return null;
            }
            error = null;
            return sink;
        }

        public SteamMicConfigState? InspectSteamStreamingMicrophone()
        {
            var render = ListRenderEndpoints().FirstOrDefault(e =>
                e.Name.Contains("Steam Streaming Microphone", StringComparison.OrdinalIgnoreCase));
            var capture = ListCaptureEndpoints().FirstOrDefault(e =>
                e.Name.Contains("Steam Streaming Microphone", StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrEmpty(render.Id) || string.IsNullOrEmpty(capture.Id))
                return null;

            object? enumObj = null;
            object? policyObj = null;
            try
            {
                enumObj = CreateComInstance(ClsidMMDeviceEnumerator);
                if (enumObj is not IMMDeviceEnumerator enumerator) return null;

                policyObj = CreateComInstance(ClsidCPolicyConfigClient);
                IPolicyConfig? policy = policyObj as IPolicyConfig;

                var (renderFmt, renderExcl) = ReadEndpointConfig(enumerator, policy, render.Id);
                var (captureFmt, captureExcl) = ReadEndpointConfig(enumerator, policy, capture.Id);
                float? captureGainDb = ReadCaptureGainDb(enumerator, capture.Id);

                return new SteamMicConfigState(
                    render.Id,
                    render.Name,
                    capture.Id,
                    capture.Name,
                    renderFmt,
                    captureFmt,
                    renderExcl,
                    captureExcl,
                    captureGainDb);
            }
            catch (Exception ex)
            {
                Log($"MicShare: InspectSteamStreamingMicrophone failed: {ex.Message}");
                return null;
            }
            finally
            {
                ReleaseCom(policyObj);
                ReleaseCom(enumObj);
            }
        }

        public bool TrySetEndpointDeviceFormat(
            string deviceId,
            int channels,
            int sampleRate,
            int bitsPerSample,
            uint channelMask,
            out string error)
        {
            error = "";
            if (string.IsNullOrWhiteSpace(deviceId))
            {
                error = "Endpoint ID is empty.";
                return false;
            }

            object? policyObj = null;
            IntPtr endpointFmtPtr = IntPtr.Zero;
            IntPtr mixFmtPtr = IntPtr.Zero;
            try
            {
                policyObj = CreateComInstance(ClsidCPolicyConfigClient);
                if (policyObj is not IPolicyConfig policy)
                {
                    error = "IPolicyConfig unavailable.";
                    return false;
                }

                var fmt = PcmFormatConverter.BuildWaveFormatExtensiblePcm(channels, sampleRate, bitsPerSample, channelMask);
                int size = Marshal.SizeOf<WaveFormatExtensible>();
                endpointFmtPtr = Marshal.AllocCoTaskMem(size);
                mixFmtPtr = Marshal.AllocCoTaskMem(size);
                Marshal.StructureToPtr(fmt, endpointFmtPtr, fDeleteOld: false);
                Marshal.StructureToPtr(fmt, mixFmtPtr, fDeleteOld: false);

                int hr = policy.SetDeviceFormat(deviceId, endpointFmtPtr, mixFmtPtr);
                if (hr < 0)
                {
                    error = $"SetDeviceFormat failed (0x{hr:X8})";
                    Log($"MicShare: {error} for '{deviceId}'");
                    return false;
                }

                Log($"MicShare: SetDeviceFormat applied ({channels}ch {sampleRate}Hz {bitsPerSample}-bit PCM) on '{deviceId}'");
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Log($"MicShare: TrySetEndpointDeviceFormat failed: {ex.Message}");
                return false;
            }
            finally
            {
                if (mixFmtPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(mixFmtPtr);
                if (endpointFmtPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(endpointFmtPtr);
                ReleaseCom(policyObj);
            }
        }

        public bool TryDisableExclusiveMode(string deviceId, out string error)
        {
            error = "";
            if (string.IsNullOrWhiteSpace(deviceId))
            {
                error = "Endpoint ID is empty.";
                return false;
            }

            // Primary path: IMMDevice.OpenPropertyStore(STGM_READWRITE) updates both live policy and persisted value.
            object? enumObj = null;
            IMMDevice? dev = null;
            IPropertyStore? store = null;
            int storeHr = -1;
            try
            {
                enumObj = CreateComInstance(ClsidMMDeviceEnumerator);
                if (enumObj is IMMDeviceEnumerator enumerator)
                {
                    storeHr = enumerator.GetDevice(deviceId, out dev);
                    if (storeHr >= 0 && dev != null)
                    {
                        storeHr = dev.OpenPropertyStore(StgmReadWrite, out store);
                        if (storeHr >= 0 && store != null)
                        {
                            var kAllow = PkeyExclusiveAllow;
                            var kPrio = PkeyExclusivePriority;
                            var pv = new PropVariant { vt = VtUi4, uintVal = 0 };
                            storeHr = store.SetValue(ref kAllow, ref pv);
                            if (storeHr >= 0) storeHr = store.SetValue(ref kPrio, ref pv);
                            if (storeHr >= 0) storeHr = store.Commit();
                            if (storeHr >= 0)
                            {
                                Log($"MicShare: disabled exclusive mode via IPropertyStore on '{deviceId}'");
                                return true;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                storeHr = ex.HResult != 0 ? ex.HResult : -1;
                Log($"MicShare: IPropertyStore exclusive-mode update failed: {ex.Message}");
            }
            finally
            {
                ReleaseCom(store);
                ReleaseCom(dev);
                ReleaseCom(enumObj);
            }

            // Fallback path: IPolicyConfig.SetPropertyValue (bFxStore = 0).
            object? policyObj = null;
            try
            {
                policyObj = CreateComInstance(ClsidCPolicyConfigClient);
                if (policyObj is not IPolicyConfig policy)
                {
                    error = $"Disable exclusive mode failed (IPropertyStore 0x{storeHr:X8}; IPolicyConfig unavailable)";
                    return false;
                }

                var kAllow = PkeyExclusiveAllow;
                var kPrio = PkeyExclusivePriority;
                var pv = new PropVariant { vt = VtUi4, uintVal = 0 };
                int hr = policy.SetPropertyValue(deviceId, bFxStore: 0, ref kAllow, ref pv);
                if (hr >= 0) hr = policy.SetPropertyValue(deviceId, bFxStore: 0, ref kPrio, ref pv);
                if (hr < 0)
                {
                    error = $"Disable exclusive mode failed (IPropertyStore 0x{storeHr:X8}; SetPropertyValue 0x{hr:X8})";
                    Log($"MicShare: {error}");
                    return false;
                }

                Log($"MicShare: disabled exclusive mode via IPolicyConfig on '{deviceId}'");
                return true;
            }
            catch (Exception ex)
            {
                error = $"Disable exclusive mode failed: {ex.Message}";
                Log($"MicShare: {error}");
                return false;
            }
            finally
            {
                ReleaseCom(policyObj);
            }
        }

        public bool TrySetCaptureGainDb(string captureDeviceId, float targetDb, out float? previousDb, out string error)
        {
            previousDb = null;
            error = "";
            if (string.IsNullOrWhiteSpace(captureDeviceId))
            {
                error = "Capture endpoint ID is empty.";
                return false;
            }

            object? enumObj = null;
            IMMDevice? dev = null;
            object? volObj = null;
            try
            {
                enumObj = CreateComInstance(ClsidMMDeviceEnumerator);
                if (enumObj is not IMMDeviceEnumerator enumerator)
                {
                    error = "MMDeviceEnumerator unavailable.";
                    return false;
                }

                int hr = enumerator.GetDevice(captureDeviceId, out dev);
                if (hr < 0 || dev == null)
                {
                    error = $"GetDevice failed (0x{hr:X8})";
                    return false;
                }

                Guid iidVol = IidIAudioEndpointVolume;
                hr = dev.Activate(ref iidVol, ClsCtxAll, IntPtr.Zero, out volObj);
                if (hr < 0 || volObj is not IAudioEndpointVolume vol)
                {
                    error = $"Activate IAudioEndpointVolume failed (0x{hr:X8})";
                    return false;
                }

                hr = vol.GetMasterVolumeLevel(out float before);
                if (hr < 0)
                {
                    error = $"GetMasterVolumeLevel failed (0x{hr:X8})";
                    return false;
                }

                previousDb = before;
                if (before <= 1.0f)
                    return true;

                float clamped = targetDb;
                if (vol.GetVolumeRange(out float minDb, out float maxDb, out _) >= 0)
                    clamped = Math.Clamp(targetDb, minDb, maxDb);

                hr = vol.SetMasterVolumeLevel(clamped, IntPtr.Zero);
                if (hr < 0)
                {
                    error = $"SetMasterVolumeLevel failed (0x{hr:X8})";
                    Log($"MicShare: {error}");
                    return false;
                }

                Log($"MicShare: capture gain adjusted {before:0.0} dB -> {clamped:0.0} dB");
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Log($"MicShare: TrySetCaptureGainDb failed: {ex.Message}");
                return false;
            }
            finally
            {
                ReleaseCom(volObj);
                ReleaseCom(dev);
                ReleaseCom(enumObj);
            }
        }

        public VirtualMicVolumeReport EnsureVirtualMicLevels(MicAudioEndpoint renderEndpoint, MicAudioEndpoint? captureEndpoint)
        {
            if (!IsKnownVirtualMicEndpointName(renderEndpoint.Name))
            {
                Log($"MicShare: skipped auto-unmute/volume for non-virtual render '{renderEndpoint.Name}'");
                return new VirtualMicVolumeReport(SkippedNonVirtual: true, default, default, null, null);
            }

            AudioVolumeLevel renderBefore = default;
            AudioVolumeLevel renderAfter = default;
            AudioVolumeLevel? captureBefore = null;
            AudioVolumeLevel? captureAfter = null;

            object? enumObj = null;
            try
            {
                enumObj = CreateComInstance(ClsidMMDeviceEnumerator);
                if (enumObj is not IMMDeviceEnumerator enumerator)
                    return new VirtualMicVolumeReport(false, renderBefore, renderAfter, captureBefore, captureAfter);

                (renderBefore, renderAfter) = EnsureRenderEndpointVolume(enumerator, renderEndpoint);

                if (captureEndpoint != null)
                {
                    if (IsKnownVirtualMicEndpointName(captureEndpoint.Value.Name))
                    {
                        var (cb, ca) = EnsureCaptureEndpointVolume(enumerator, captureEndpoint.Value);
                        captureBefore = cb;
                        captureAfter = ca;
                    }
                    else
                    {
                        Log($"MicShare: skipped auto-unmute/volume for non-virtual capture '{captureEndpoint.Value.Name}'");
                    }
                }
            }
            catch (Exception ex)
            {
                Log($"MicShare: EnsureVirtualMicLevels failed: {ex.Message}");
            }
            finally
            {
                ReleaseCom(enumObj);
            }

            return new VirtualMicVolumeReport(false, renderBefore, renderAfter, captureBefore, captureAfter);
        }

        private (AudioVolumeLevel Before, AudioVolumeLevel After) EnsureRenderEndpointVolume(
            IMMDeviceEnumerator enumerator,
            MicAudioEndpoint endpoint)
        {
            AudioVolumeLevel before = default;
            AudioVolumeLevel after = default;
            IMMDevice? dev = null;
            object? volObj = null;
            try
            {
                if (enumerator.GetDevice(endpoint.Id, out dev) < 0 || dev == null)
                    return (before, after);

                Guid iidVol = IidIAudioEndpointVolume;
                if (dev.Activate(ref iidVol, ClsCtxAll, IntPtr.Zero, out volObj) < 0 || volObj is not IAudioEndpointVolume vol)
                    return (before, after);

                before = ReadVolumeLevel(vol);
                if (before.Muted == true)
                {
                    int hr = vol.SetMute(false, IntPtr.Zero);
                    if (hr < 0) Log($"MicShare: render SetMute(false) failed for '{endpoint.Name}' (0x{hr:X8})");
                }
                if (before.Scalar.HasValue && ShouldRaiseRenderScalar(before.Scalar.Value))
                {
                    int hr = vol.SetMasterVolumeLevelScalar(1.0f, IntPtr.Zero);
                    if (hr < 0) Log($"MicShare: render SetMasterVolumeLevelScalar(1.0) failed for '{endpoint.Name}' (0x{hr:X8})");
                }

                after = ReadVolumeLevel(vol);
                Log($"MicShare: render volume '{endpoint.Name}' before({FormatVolumeLevel(before)}) -> after({FormatVolumeLevel(after)})");
            }
            catch (Exception ex)
            {
                Log($"MicShare: EnsureRenderEndpointVolume failed for '{endpoint.Name}': {ex.Message}");
            }
            finally
            {
                ReleaseCom(volObj);
                ReleaseCom(dev);
            }
            return (before, after);
        }

        private (AudioVolumeLevel Before, AudioVolumeLevel After) EnsureCaptureEndpointVolume(
            IMMDeviceEnumerator enumerator,
            MicAudioEndpoint endpoint)
        {
            AudioVolumeLevel before = default;
            AudioVolumeLevel after = default;
            IMMDevice? dev = null;
            object? volObj = null;
            try
            {
                if (enumerator.GetDevice(endpoint.Id, out dev) < 0 || dev == null)
                    return (before, after);

                Guid iidVol = IidIAudioEndpointVolume;
                if (dev.Activate(ref iidVol, ClsCtxAll, IntPtr.Zero, out volObj) < 0 || volObj is not IAudioEndpointVolume vol)
                    return (before, after);

                before = ReadVolumeLevel(vol);
                float? minDb = null;
                float? maxDb = null;
                if (vol.GetVolumeRange(out float rMin, out float rMax, out _) >= 0 &&
                    float.IsFinite(rMin) && float.IsFinite(rMax))
                {
                    minDb = rMin;
                    maxDb = rMax;
                }

                if (before.Muted == true)
                {
                    int hr = vol.SetMute(false, IntPtr.Zero);
                    if (hr < 0) Log($"MicShare: capture SetMute(false) failed for '{endpoint.Name}' (0x{hr:X8})");
                }

                // Normalize capture strictly in dB when available: scalar 1.0 can equal +30 dB clipping.
                if (before.Db.HasValue)
                {
                    if (ShouldNormalizeCaptureDb(before.Db.Value, minDb, maxDb, out float targetDb))
                    {
                        int hr = vol.SetMasterVolumeLevel(targetDb, IntPtr.Zero);
                        if (hr < 0)
                            Log($"MicShare: capture SetMasterVolumeLevel({targetDb:0.0} dB) failed for '{endpoint.Name}' (0x{hr:X8})");
                    }
                }
                else if (before.Scalar.HasValue && ShouldRaiseRenderScalar(before.Scalar.Value))
                {
                    int hr = vol.SetMasterVolumeLevelScalar(1.0f, IntPtr.Zero);
                    if (hr < 0)
                        Log($"MicShare: capture SetMasterVolumeLevelScalar(1.0) failed for '{endpoint.Name}' (0x{hr:X8})");
                }

                after = ReadVolumeLevel(vol);
                Log($"MicShare: capture volume '{endpoint.Name}' before({FormatVolumeLevel(before)}) -> after({FormatVolumeLevel(after)})");
            }
            catch (Exception ex)
            {
                Log($"MicShare: EnsureCaptureEndpointVolume failed for '{endpoint.Name}': {ex.Message}");
            }
            finally
            {
                ReleaseCom(volObj);
                ReleaseCom(dev);
            }
            return (before, after);
        }

        public EndpointDiagnosticSnapshot? InspectEndpoint(string deviceId)
        {
            if (string.IsNullOrWhiteSpace(deviceId)) return null;
            object? enumObj = null;
            object? policyObj = null;
            try
            {
                enumObj = CreateComInstance(ClsidMMDeviceEnumerator);
                if (enumObj is not IMMDeviceEnumerator enumerator) return null;

                policyObj = CreateComInstance(ClsidCPolicyConfigClient);
                IPolicyConfig? policy = policyObj as IPolicyConfig;

                string name = GetEndpointFriendlyName(enumerator, deviceId);
                var (fmt, excl) = ReadEndpointConfig(enumerator, policy, deviceId);
                var vol = ReadEndpointVolume(enumerator, deviceId);
                return new EndpointDiagnosticSnapshot(deviceId, name, fmt, excl, vol);
            }
            catch (Exception ex)
            {
                Log($"MicShare: InspectEndpoint failed for '{deviceId}': {ex.Message}");
                return null;
            }
            finally
            {
                ReleaseCom(policyObj);
                ReleaseCom(enumObj);
            }
        }

        public float? ReadEndpointPeak(string deviceId)
        {
            if (string.IsNullOrWhiteSpace(deviceId)) return null;
            object? enumObj = null;
            IMMDevice? dev = null;
            object? meterObj = null;
            try
            {
                enumObj = CreateComInstance(ClsidMMDeviceEnumerator);
                if (enumObj is not IMMDeviceEnumerator enumerator) return null;
                if (enumerator.GetDevice(deviceId, out dev) < 0 || dev == null) return null;

                Guid iidMeter = IidIAudioMeterInformation;
                if (dev.Activate(ref iidMeter, ClsCtxAll, IntPtr.Zero, out meterObj) < 0 || meterObj is not IAudioMeterInformation meter)
                    return null;

                if (meter.GetPeakValue(out float peak) < 0 || !float.IsFinite(peak))
                    return null;
                return Math.Clamp(peak, 0f, 1f);
            }
            catch
            {
                return null;
            }
            finally
            {
                ReleaseCom(meterObj);
                ReleaseCom(dev);
                ReleaseCom(enumObj);
            }
        }

        public DefaultCaptureState GetDefaultCaptureState()
        {
            object? enumObj = null;
            try
            {
                enumObj = CreateComInstance(ClsidMMDeviceEnumerator);
                if (enumObj is not IMMDeviceEnumerator enumerator) return default;

                MicAudioEndpoint? consoleEp = ReadDefaultEndpoint(enumerator, ECapture, ERole.Console);
                MicAudioEndpoint? commEp = ReadDefaultEndpoint(enumerator, ECapture, ERole.Communications);
                return new DefaultCaptureState(consoleEp, commEp);
            }
            catch
            {
                return default;
            }
            finally
            {
                ReleaseCom(enumObj);
            }
        }

        public bool IsSonarRunning()
        {
            Process[]? procs = null;
            try
            {
                procs = Process.GetProcessesByName("SteelSeriesSonar");
                return procs.Length > 0;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (procs != null)
                {
                    foreach (var p in procs)
                    {
                        try { p.Dispose(); } catch { }
                    }
                }
            }
        }

        public LoopbackTestResult RunLoopbackTest(MicAudioEndpoint renderEndpoint, MicAudioEndpoint captureEndpoint)
        {
            if (!IsKnownVirtualMicPair(renderEndpoint.Name, captureEndpoint.Name))
            {
                Log($"MicShare: loopback self-test rejected for non-virtual pair '{renderEndpoint.Name}' -> '{captureEndpoint.Name}'");
                return new LoopbackTestResult(
                    LoopbackTestStatus.RejectedNonVirtual,
                    renderEndpoint.Name,
                    captureEndpoint.Name,
                    0f,
                    null,
                    0,
                    "Loopback test is only allowed for known virtual microphones (Steam Streaming Microphone or VB-CABLE).");
            }

            EnsureVirtualMicLevels(renderEndpoint, captureEndpoint);

            int stopFlag = 0;
            float maxCapturePeak = 0f;
            long capturedFrames = 0;
            float? renderMeter = null;
            float? captureMeter = null;
            string? threadError = null;

            var thread = new Thread(() =>
            {
                object? enumObj = null;
                IMMDevice? renderDev = null;
                IMMDevice? captureDev = null;
                object? renderClientObj = null;
                IAudioClient? renderAudioClient = null;
                object? captureClientObj = null;
                IAudioClient? captureAudioClient = null;
                object? renderSvcObj = null;
                IAudioRenderClient? renderSvc = null;
                object? captureSvcObj = null;
                IAudioCaptureClient? captureSvc = null;
                IntPtr renderMixPtr = IntPtr.Zero;
                IntPtr captureMixPtr = IntPtr.Zero;
                IntPtr fallbackFmtPtr = IntPtr.Zero;
                bool renderStarted = false;
                bool captureStarted = false;

                IAudioClient ActivateClient(IMMDevice dev, ref object? objSlot, ref IAudioClient? clientSlot)
                {
                    ReleaseCom(clientSlot);
                    ReleaseCom(objSlot);
                    clientSlot = null;
                    objSlot = null;

                    Guid iid = IidIAudioClient;
                    int actHr = dev.Activate(ref iid, ClsCtxAll, IntPtr.Zero, out objSlot);
                    if (actHr < 0 || objSlot is not IAudioClient ac)
                        throw new COMException($"Activate IAudioClient failed (0x{actHr:X8})", actHr);
                    clientSlot = ac;
                    return ac;
                }

                try
                {
                    enumObj = CreateComInstance(ClsidMMDeviceEnumerator);
                    if (enumObj is not IMMDeviceEnumerator enumerator)
                        throw new InvalidOperationException("MMDeviceEnumerator unavailable");

                    int hr = enumerator.GetDevice(captureEndpoint.Id, out captureDev);
                    if (hr < 0 || captureDev == null)
                        throw new COMException($"Capture GetDevice failed (0x{hr:X8})", hr);

                    hr = enumerator.GetDevice(renderEndpoint.Id, out renderDev);
                    if (hr < 0 || renderDev == null)
                        throw new COMException($"Render GetDevice failed (0x{hr:X8})", hr);

                    var fbFmt = new WaveFormatEx
                    {
                        wFormatTag = PcmFormatConverter.WaveFormatPcm,
                        nChannels = PcmChannels,
                        nSamplesPerSec = PcmSampleRate,
                        wBitsPerSample = 16,
                        nBlockAlign = PcmChannels * 2,
                        nAvgBytesPerSec = PcmSampleRate * PcmChannels * 2,
                        cbSize = 0,
                    };
                    fallbackFmtPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<WaveFormatEx>());
                    Marshal.StructureToPtr(fbFmt, fallbackFmtPtr, fDeleteOld: false);

                    var fbParsed = new ParsedWaveFormat(
                        PcmSampleFormat.Int16,
                        PcmChannels,
                        PcmSampleRate,
                        16,
                        16,
                        PcmChannels * 2,
                        0,
                        PcmFormatConverter.WaveFormatPcm,
                        Guid.Empty);
                    uint fbFlags = AudClntStreamFlagsAutoConvertPcm | AudClntStreamFlagsSrcDefaultQuality;

                    // Open capture first so it never misses the start of the test tone.
                    captureAudioClient = ActivateClient(captureDev, ref captureClientObj, ref captureAudioClient);
                    ParsedWaveFormat activeCaptureFmt = default;
                    bool captureInited = false;
                    if (captureAudioClient.GetMixFormat(out captureMixPtr) >= 0 && captureMixPtr != IntPtr.Zero)
                    {
                        var cm = ParseWaveFormatFromPtr(captureMixPtr);
                        if (cm.SampleFormat != PcmSampleFormat.Unknown &&
                            cm.SampleRate > 0 &&
                            cm.Channels is >= 1 and <= 8 &&
                            cm.BitsPerSample > 0 &&
                            cm.BlockAlign == cm.Channels * (cm.BitsPerSample / 8))
                        {
                            if (captureAudioClient.Initialize(AudClntShareModeShared, 0, CaptureBufferDurationHns, 0, captureMixPtr, IntPtr.Zero) >= 0)
                            {
                                activeCaptureFmt = cm;
                                captureInited = true;
                            }
                            else
                            {
                                captureAudioClient = ActivateClient(captureDev, ref captureClientObj, ref captureAudioClient);
                            }
                        }
                    }

                    if (!captureInited)
                    {
                        hr = captureAudioClient.Initialize(AudClntShareModeShared, fbFlags, CaptureBufferDurationHns, 0, fallbackFmtPtr, IntPtr.Zero);
                        if (hr < 0)
                            throw new COMException($"Capture Initialize failed (0x{hr:X8})", hr);
                        activeCaptureFmt = fbParsed;
                    }

                    Guid iidCap = IidIAudioCaptureClient;
                    hr = captureAudioClient.GetService(ref iidCap, out captureSvcObj);
                    if (hr < 0 || captureSvcObj is not IAudioCaptureClient cc)
                        throw new COMException($"GetService IAudioCaptureClient failed (0x{hr:X8})", hr);
                    captureSvc = cc;

                    hr = captureAudioClient.Start();
                    if (hr < 0)
                        throw new COMException($"Capture Start failed (0x{hr:X8})", hr);
                    captureStarted = true;

                    // Open virtual render endpoint and force session volume unmuted at 1.0.
                    renderAudioClient = ActivateClient(renderDev, ref renderClientObj, ref renderAudioClient);
                    ParsedWaveFormat activeRenderFmt = default;
                    bool renderInited = false;
                    if (renderAudioClient.GetMixFormat(out renderMixPtr) >= 0 && renderMixPtr != IntPtr.Zero)
                    {
                        var rm = ParseWaveFormatFromPtr(renderMixPtr);
                        if (rm.IsSupportedNative48k)
                        {
                            if (renderAudioClient.Initialize(AudClntShareModeShared, 0, RenderBufferDurationHns, 0, renderMixPtr, IntPtr.Zero) >= 0)
                            {
                                activeRenderFmt = rm;
                                renderInited = true;
                            }
                            else
                            {
                                renderAudioClient = ActivateClient(renderDev, ref renderClientObj, ref renderAudioClient);
                            }
                        }
                    }

                    if (!renderInited)
                    {
                        hr = renderAudioClient.Initialize(AudClntShareModeShared, fbFlags, RenderBufferDurationHns, 0, fallbackFmtPtr, IntPtr.Zero);
                        if (hr < 0)
                            throw new COMException($"Render Initialize failed (0x{hr:X8})", hr);
                        activeRenderFmt = fbParsed;
                    }

                    EnsureSessionVolume(renderAudioClient, renderEndpoint.Name, _log);

                    hr = renderAudioClient.GetBufferSize(out uint renderBufFrames);
                    if (hr < 0 || renderBufFrames == 0)
                        throw new COMException($"Render GetBufferSize failed (0x{hr:X8})", hr);

                    Guid iidRen = IidIAudioRenderClient;
                    hr = renderAudioClient.GetService(ref iidRen, out renderSvcObj);
                    if (hr < 0 || renderSvcObj is not IAudioRenderClient rc)
                        throw new COMException($"GetService IAudioRenderClient failed (0x{hr:X8})", hr);
                    renderSvc = rc;

                    hr = renderSvc.GetBuffer(renderBufFrames, out _);
                    if (hr < 0)
                        throw new COMException($"Render initial GetBuffer failed (0x{hr:X8})", hr);
                    hr = renderSvc.ReleaseBuffer(renderBufFrames, AudClntBufferFlagsSilent);
                    if (hr < 0)
                        throw new COMException($"Render initial ReleaseBuffer failed (0x{hr:X8})", hr);

                    hr = renderAudioClient.Start();
                    if (hr < 0)
                        throw new COMException($"Render Start failed (0x{hr:X8})", hr);
                    renderStarted = true;

                    const int toneFramesTotal = (PcmSampleRate * 300) / 1000; // 300 ms
                    const long testDurationMs = 420;
                    int renderFramesSent = 0;
                    short[] toneBuf = new short[checked((int)renderBufFrames)];
                    byte[] renderOutBuf = new byte[checked((int)renderBufFrames * activeRenderFmt.BlockAlign)];
                    byte[] captureCopyBuf = new byte[Math.Max(activeCaptureFmt.BlockAlign * 2048, 8192)];

                    var sw = Stopwatch.StartNew();
                    while (sw.ElapsedMilliseconds < testDurationMs && Volatile.Read(ref stopFlag) == 0)
                    {
                        if (renderAudioClient.GetCurrentPadding(out uint padding) >= 0)
                        {
                            uint available = renderBufFrames > padding ? renderBufFrames - padding : 0;
                            if (available > 0)
                            {
                                int count = (int)available;
                                hr = renderSvc.GetBuffer(available, out IntPtr rData);
                                if (hr >= 0 && rData != IntPtr.Zero)
                                {
                                    bool hasTone = false;
                                    try
                                    {
                                        int toneCount = Math.Clamp(toneFramesTotal - renderFramesSent, 0, count);
                                        if (toneCount > 0)
                                        {
                                            hasTone = true;
                                            PcmFormatConverter.GenerateSineToneMono16(
                                                toneBuf.AsSpan(0, toneCount),
                                                renderFramesSent,
                                                PcmSampleRate,
                                                frequencyHz: 1000.0,
                                                dbfs: -12.0);
                                            if (toneCount < count)
                                                toneBuf.AsSpan(toneCount, count - toneCount).Clear();
                                            PcmFormatConverter.ConvertMono16(
                                                toneBuf.AsSpan(0, count),
                                                renderOutBuf.AsSpan(0, count * activeRenderFmt.BlockAlign),
                                                activeRenderFmt.SampleFormat,
                                                activeRenderFmt.Channels);
                                            Marshal.Copy(renderOutBuf, 0, rData, count * activeRenderFmt.BlockAlign);
                                        }
                                        renderFramesSent += count;
                                    }
                                    finally
                                    {
                                        renderSvc.ReleaseBuffer(available, hasTone ? 0u : AudClntBufferFlagsSilent);
                                    }
                                }
                            }
                        }

                        while (captureSvc.GetNextPacketSize(out uint nextFrames) >= 0 && nextFrames > 0)
                        {
                            int cHr = captureSvc.GetBuffer(out IntPtr cData, out uint numFrames, out uint cFlags, out _, out _);
                            if (cHr != 0 || numFrames == 0)
                                break;
                            try
                            {
                                capturedFrames += numFrames;
                                if ((cFlags & AudClntBufferFlagsSilent) == 0 && cData != IntPtr.Zero)
                                {
                                    int bytes = checked((int)numFrames * activeCaptureFmt.BlockAlign);
                                    if (captureCopyBuf.Length < bytes)
                                        captureCopyBuf = new byte[bytes];
                                    Marshal.Copy(cData, captureCopyBuf, 0, bytes);
                                    float peak = PcmFormatConverter.MeasurePeakNormalized(
                                        captureCopyBuf.AsSpan(0, bytes),
                                        activeCaptureFmt.SampleFormat,
                                        activeCaptureFmt.Channels,
                                        (int)numFrames);
                                    if (peak > maxCapturePeak) maxCapturePeak = peak;
                                }
                            }
                            finally
                            {
                                captureSvc.ReleaseBuffer(numFrames);
                            }
                        }

                        if (!renderMeter.HasValue && sw.ElapsedMilliseconds >= 150)
                        {
                            renderMeter = ReadEndpointPeak(renderEndpoint.Id);
                            captureMeter = ReadEndpointPeak(captureEndpoint.Id);
                        }

                        Thread.Sleep(5);
                    }

                    float? finalRenderMeter = ReadEndpointPeak(renderEndpoint.Id);
                    float? finalCaptureMeter = ReadEndpointPeak(captureEndpoint.Id);
                    if (finalRenderMeter.HasValue && (!renderMeter.HasValue || finalRenderMeter.Value > renderMeter.Value))
                        renderMeter = finalRenderMeter;
                    if (finalCaptureMeter.HasValue && (!captureMeter.HasValue || finalCaptureMeter.Value > captureMeter.Value))
                        captureMeter = finalCaptureMeter;
                }
                catch (COMException ex)
                {
                    threadError = $"{ex.Message} (0x{ex.ErrorCode:X8})";
                }
                catch (Exception ex)
                {
                    threadError = ex.Message;
                }
                finally
                {
                    if (renderStarted && renderAudioClient != null)
                    {
                        try { renderAudioClient.Stop(); } catch { }
                    }
                    if (captureStarted && captureAudioClient != null)
                    {
                        try { captureAudioClient.Stop(); } catch { }
                    }
                    if (renderMixPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(renderMixPtr);
                    if (captureMixPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(captureMixPtr);
                    if (fallbackFmtPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(fallbackFmtPtr);
                    ReleaseCom(renderSvc);
                    ReleaseCom(renderSvcObj);
                    ReleaseCom(captureSvc);
                    ReleaseCom(captureSvcObj);
                    ReleaseCom(renderAudioClient);
                    ReleaseCom(renderClientObj);
                    ReleaseCom(captureAudioClient);
                    ReleaseCom(captureClientObj);
                    ReleaseCom(renderDev);
                    ReleaseCom(captureDev);
                    ReleaseCom(enumObj);
                }
            })
            {
                IsBackground = true,
                Name = "MicLoopbackTest",
            };
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();

            if (!thread.Join(3000))
            {
                Interlocked.Exchange(ref stopFlag, 1);
                Log($"MicShare: loopback self-test timed out for '{renderEndpoint.Name}' -> '{captureEndpoint.Name}'");
                return new LoopbackTestResult(
                    LoopbackTestStatus.Failed,
                    renderEndpoint.Name,
                    captureEndpoint.Name,
                    0f,
                    null,
                    0,
                    "Loopback test timed out.");
            }

            if (threadError != null)
            {
                Log($"MicShare: loopback self-test failed for '{renderEndpoint.Name}' -> '{captureEndpoint.Name}': {threadError}");
                return new LoopbackTestResult(
                    LoopbackTestStatus.Failed,
                    renderEndpoint.Name,
                    captureEndpoint.Name,
                    maxCapturePeak,
                    maxCapturePeak > 0f ? 20.0 * Math.Log10(maxCapturePeak) : null,
                    capturedFrames,
                    $"Loopback test failed: {threadError}");
            }

            double? peakDb = maxCapturePeak > 0f ? 20.0 * Math.Log10(maxCapturePeak) : null;
            bool passed = maxCapturePeak >= LoopbackPassPeakThreshold;
            LoopbackTestStatus status = passed ? LoopbackTestStatus.Passed : LoopbackTestStatus.Silent;
            string peakDbText = peakDb.HasValue ? $"{peakDb.Value.ToString("0.0", CultureInfo.InvariantCulture)} dB" : "-inf dB";
            string rMeter = renderMeter?.ToString("0.000", CultureInfo.InvariantCulture) ?? "n/a";
            string cMeter = captureMeter?.ToString("0.000", CultureInfo.InvariantCulture) ?? "n/a";
            string message = passed
                ? $"Loopback OK ({peakDb!.Value.ToString("0.0", CultureInfo.InvariantCulture)} dB)"
                : "Loopback SILENT — try VB-CABLE";

            Log($"MicShare: loopback self-test '{renderEndpoint.Name}' -> '{captureEndpoint.Name}': frames={capturedFrames}, capturePeak={maxCapturePeak.ToString("0.000", CultureInfo.InvariantCulture)} ({peakDbText}), renderMeter={rMeter}, captureMeter={cMeter}, status={status}");

            return new LoopbackTestResult(
                status,
                renderEndpoint.Name,
                captureEndpoint.Name,
                maxCapturePeak,
                peakDb,
                capturedFrames,
                message);
        }

        public DefaultCaptureSnapshot? SwitchDefaultCaptureTo(string captureDeviceId)
        {
            if (string.IsNullOrWhiteSpace(captureDeviceId)) return null;
            object? enumObj = null;
            object? policyObj = null;
            try
            {
                enumObj = CreateComInstance(ClsidMMDeviceEnumerator);
                if (enumObj is not IMMDeviceEnumerator enumerator) return null;

                string? prevConsole = GetDefaultEndpointId(enumerator, ECapture, ERole.Console);
                string? prevMultimedia = GetDefaultEndpointId(enumerator, ECapture, ERole.Multimedia);
                string? prevComm = GetDefaultEndpointId(enumerator, ECapture, ERole.Communications);

                if (string.Equals(prevConsole, captureDeviceId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(prevMultimedia, captureDeviceId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(prevComm, captureDeviceId, StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                string prevConsoleName = GetEndpointFriendlyName(enumerator, prevConsole);
                string prevCommName = GetEndpointFriendlyName(enumerator, prevComm);
                string targetName = GetEndpointFriendlyName(enumerator, captureDeviceId);

                policyObj = CreateComInstance(ClsidCPolicyConfigClient);
                if (policyObj is not IPolicyConfig policy) return null;

                int hrConsole = policy.SetDefaultEndpoint(captureDeviceId, ERole.Console);
                int hrMulti = policy.SetDefaultEndpoint(captureDeviceId, ERole.Multimedia);
                int hrComm = policy.SetDefaultEndpoint(captureDeviceId, ERole.Communications);

                if (hrConsole < 0 && hrMulti < 0 && hrComm < 0)
                {
                    Log($"MicShare: SetDefaultEndpoint failed for '{targetName}' (0x{hrConsole:X8})");
                    return null;
                }

                Log($"MicShare: default capture switched '{prevConsoleName}' (comm='{prevCommName}') -> '{targetName}' (console=0x{hrConsole:X8}, comm=0x{hrComm:X8})");
                return new DefaultCaptureSnapshot(prevConsole, prevMultimedia, prevComm);
            }
            catch (Exception ex)
            {
                Log($"MicShare: SwitchDefaultCaptureTo failed: {ex.Message}");
                return null;
            }
            finally
            {
                ReleaseCom(policyObj);
                ReleaseCom(enumObj);
            }
        }

        public void RestoreDefaultCapture(DefaultCaptureSnapshot snapshot)
        {
            object? policyObj = null;
            object? enumObj = null;
            try
            {
                policyObj = CreateComInstance(ClsidCPolicyConfigClient);
                if (policyObj is not IPolicyConfig policy) return;

                if (!string.IsNullOrWhiteSpace(snapshot.ConsoleId))
                    policy.SetDefaultEndpoint(snapshot.ConsoleId, ERole.Console);
                if (!string.IsNullOrWhiteSpace(snapshot.MultimediaId))
                    policy.SetDefaultEndpoint(snapshot.MultimediaId, ERole.Multimedia);
                if (!string.IsNullOrWhiteSpace(snapshot.CommunicationsId))
                    policy.SetDefaultEndpoint(snapshot.CommunicationsId, ERole.Communications);

                string restoredName = snapshot.ConsoleId ?? snapshot.MultimediaId ?? snapshot.CommunicationsId ?? "none";
                enumObj = CreateComInstance(ClsidMMDeviceEnumerator);
                if (enumObj is IMMDeviceEnumerator enumerator)
                    restoredName = GetEndpointFriendlyName(enumerator, snapshot.ConsoleId ?? snapshot.MultimediaId ?? snapshot.CommunicationsId);

                Log($"MicShare: default capture restored -> '{restoredName}'");
            }
            catch (Exception ex)
            {
                Log($"MicShare: RestoreDefaultCapture failed: {ex.Message}");
            }
            finally
            {
                ReleaseCom(enumObj);
                ReleaseCom(policyObj);
            }
        }

        public static MicAudioEndpoint? FindPairedCaptureEndpoint(string renderName, IReadOnlyList<MicAudioEndpoint> captureEndpoints)
        {
            if (string.IsNullOrWhiteSpace(renderName) || captureEndpoints.Count == 0) return null;

            if (renderName.Contains("Steam Streaming Microphone", StringComparison.OrdinalIgnoreCase))
            {
                var steam = captureEndpoints.FirstOrDefault(d =>
                    d.Name.Contains("Steam Streaming Microphone", StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrEmpty(steam.Id)) return steam;
            }

            if (renderName.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase))
            {
                var cable = captureEndpoints.FirstOrDefault(d =>
                    d.Name.Contains("CABLE Output", StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrEmpty(cable.Id)) return cable;
            }

            int inputIdx = renderName.IndexOf("Input", StringComparison.OrdinalIgnoreCase);
            if (inputIdx >= 0)
            {
                string swapped = string.Concat(renderName.AsSpan(0, inputIdx), "Output", renderName.AsSpan(inputIdx + 5));
                var match = captureEndpoints.FirstOrDefault(d =>
                    string.Equals(d.Name, swapped, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrEmpty(match.Id)) return match;
            }

            int lp = renderName.IndexOf('(');
            int rp = lp >= 0 ? renderName.IndexOf(')', lp + 1) : -1;
            if (lp >= 0 && rp > lp + 1)
            {
                string tag = renderName.Substring(lp, rp - lp + 1);
                var byTag = captureEndpoints.FirstOrDefault(d =>
                    d.Name.Contains(tag, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrEmpty(byTag.Id)) return byTag;
            }

            var sub = captureEndpoints.FirstOrDefault(d =>
                d.Name.Contains(renderName, StringComparison.OrdinalIgnoreCase) ||
                renderName.Contains(d.Name, StringComparison.OrdinalIgnoreCase));
            return string.IsNullOrEmpty(sub.Id) ? null : sub;
        }

        private (AudioEndpointFormat? Format, bool ExclusiveAllowed) ReadEndpointConfig(
            IMMDeviceEnumerator enumerator,
            IPolicyConfig? policy,
            string deviceId)
        {
            AudioEndpointFormat? format = null;
            bool allowExclusive = true;
            bool priorityExclusive = true;

            IMMDevice? dev = null;
            IPropertyStore? store = null;
            try
            {
                if (enumerator.GetDevice(deviceId, out dev) >= 0 && dev != null &&
                    dev.OpenPropertyStore(StgmRead, out store) >= 0 && store != null)
                {
                    var keyFmt = PkeyAudioEngineDeviceFormat;
                    var propFmt = default(PropVariant);
                    try
                    {
                        if (store.GetValue(ref keyFmt, out propFmt) >= 0 &&
                            propFmt.vt == VtBlob &&
                            propFmt.uintVal >= 18 &&
                            propFmt.blobData != IntPtr.Zero)
                        {
                            int len = (int)Math.Min(propFmt.uintVal, 256u);
                            byte[] raw = new byte[len];
                            Marshal.Copy(propFmt.blobData, raw, 0, len);
                            var parsed = PcmFormatConverter.ParseWaveFormat(raw);
                            if (parsed.Channels > 0 && parsed.SampleRate > 0)
                                format = parsed.ToEndpointFormat();
                        }
                    }
                    finally
                    {
                        PropVariantClear(ref propFmt);
                    }

                    allowExclusive = ReadExclusiveFlag(store, PkeyExclusiveAllow);
                    priorityExclusive = ReadExclusiveFlag(store, PkeyExclusivePriority);
                }
            }
            catch (Exception ex)
            {
                Log($"MicShare: ReadEndpointConfig failed for '{deviceId}': {ex.Message}");
            }
            finally
            {
                ReleaseCom(store);
                ReleaseCom(dev);
            }

            if (format == null && policy != null)
            {
                IntPtr fmtPtr = IntPtr.Zero;
                try
                {
                    if (policy.GetDeviceFormat(deviceId, bDefault: 0, out fmtPtr) >= 0 && fmtPtr != IntPtr.Zero)
                    {
                        var parsed = ParseWaveFormatFromPtr(fmtPtr);
                        if (parsed.Channels > 0 && parsed.SampleRate > 0)
                            format = parsed.ToEndpointFormat();
                    }
                }
                catch { }
                finally
                {
                    if (fmtPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(fmtPtr);
                }
            }

            return (format, allowExclusive || priorityExclusive);
        }

        private static bool ReadExclusiveFlag(IPropertyStore store, PropertyKey key)
        {
            var prop = default(PropVariant);
            try
            {
                if (store.GetValue(ref key, out prop) < 0 || prop.vt == VtEmpty)
                    return true; // Missing property means Windows default ("allowed").

                return prop.vt switch
                {
                    VtUi4 => prop.uintVal != 0,
                    VtI4 => prop.intVal != 0,
                    VtBool => (short)(prop.intVal & 0xFFFF) != 0,
                    _ => true,
                };
            }
            finally
            {
                PropVariantClear(ref prop);
            }
        }

        private static float? ReadCaptureGainDb(IMMDeviceEnumerator enumerator, string captureDeviceId)
        {
            IMMDevice? dev = null;
            object? volObj = null;
            try
            {
                if (enumerator.GetDevice(captureDeviceId, out dev) < 0 || dev == null)
                    return null;
                Guid iidVol = IidIAudioEndpointVolume;
                if (dev.Activate(ref iidVol, ClsCtxAll, IntPtr.Zero, out volObj) < 0 || volObj is not IAudioEndpointVolume vol)
                    return null;
                return vol.GetMasterVolumeLevel(out float db) >= 0 ? db : null;
            }
            catch
            {
                return null;
            }
            finally
            {
                ReleaseCom(volObj);
                ReleaseCom(dev);
            }
        }

        private static ParsedWaveFormat ParseWaveFormatFromPtr(IntPtr ptr)
        {
            byte[] header = new byte[18];
            Marshal.Copy(ptr, header, 0, 18);
            ushort formatTag = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(0, 2));
            ushort cbSize = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(16, 2));
            if (formatTag == PcmFormatConverter.WaveFormatExtensible && cbSize >= 22)
            {
                byte[] full = new byte[40];
                Marshal.Copy(ptr, full, 0, 40);
                return PcmFormatConverter.ParseWaveFormat(full);
            }
            return PcmFormatConverter.ParseWaveFormat(header);
        }

        private List<MicAudioEndpoint> ListEndpoints(int dataFlow, uint stateMask)
        {
            var result = new List<MicAudioEndpoint>();
            object? enumObj = null;
            IMMDeviceCollection? collection = null;
            try
            {
                enumObj = CreateComInstance(ClsidMMDeviceEnumerator);
                if (enumObj is not IMMDeviceEnumerator enumerator) return result;

                int hr = enumerator.EnumAudioEndpoints(dataFlow, stateMask, out collection);
                if (hr < 0 || collection == null) return result;

                if (collection.GetCount(out uint count) < 0) return result;
                for (uint i = 0; i < count; i++)
                {
                    IMMDevice? device = null;
                    IPropertyStore? store = null;
                    try
                    {
                        if (collection.Item(i, out device) < 0 || device == null) continue;
                        if (device.GetId(out string id) < 0 || string.IsNullOrEmpty(id)) continue;

                        string name = id;
                        if (device.OpenPropertyStore(StgmRead, out store) >= 0 && store != null)
                        {
                            var key = PkeyDeviceFriendlyName;
                            var prop = default(PropVariant);
                            try
                            {
                                if (store.GetValue(ref key, out prop) >= 0 && prop.vt == VtLpwstr && prop.ptr != IntPtr.Zero)
                                    name = Marshal.PtrToStringUni(prop.ptr) ?? id;
                            }
                            finally
                            {
                                PropVariantClear(ref prop);
                            }
                        }

                        result.Add(new MicAudioEndpoint(id, name));
                    }
                    finally
                    {
                        ReleaseCom(store);
                        ReleaseCom(device);
                    }
                }
            }
            catch (Exception ex)
            {
                Log($"MicShare: ListEndpoints({dataFlow}, 0x{stateMask:X}) failed: {ex.Message}");
            }
            finally
            {
                ReleaseCom(collection);
                ReleaseCom(enumObj);
            }
            return result;
        }

        private static AudioVolumeLevel ReadVolumeLevel(IAudioEndpointVolume vol)
        {
            bool? muted = vol.GetMute(out bool m) >= 0 ? m : null;
            float? scalar = vol.GetMasterVolumeLevelScalar(out float s) >= 0 && float.IsFinite(s) ? s : null;
            float? db = vol.GetMasterVolumeLevel(out float d) >= 0 && float.IsFinite(d) ? d : null;
            return new AudioVolumeLevel(muted, scalar, db);
        }

        private static AudioVolumeLevel ReadEndpointVolume(IMMDeviceEnumerator enumerator, string deviceId)
        {
            IMMDevice? dev = null;
            object? volObj = null;
            try
            {
                if (enumerator.GetDevice(deviceId, out dev) < 0 || dev == null)
                    return default;
                Guid iidVol = IidIAudioEndpointVolume;
                if (dev.Activate(ref iidVol, ClsCtxAll, IntPtr.Zero, out volObj) < 0 || volObj is not IAudioEndpointVolume vol)
                    return default;
                return ReadVolumeLevel(vol);
            }
            catch
            {
                return default;
            }
            finally
            {
                ReleaseCom(volObj);
                ReleaseCom(dev);
            }
        }

        private static void EnsureSessionVolume(IAudioClient audioClient, string endpointName, Action<string>? log)
        {
            if (!IsKnownVirtualMicEndpointName(endpointName))
                return;

            object? volObj = null;
            try
            {
                Guid iidSimpleVol = IidISimpleAudioVolume;
                int hr = audioClient.GetService(ref iidSimpleVol, out volObj);
                if (hr < 0 || volObj is not ISimpleAudioVolume vol)
                {
                    log?.Invoke($"MicShare: GetService ISimpleAudioVolume failed for '{endpointName}' (0x{hr:X8})");
                    return;
                }

                bool? beforeMute = vol.GetMute(out bool bm) >= 0 ? bm : null;
                float? beforeScalar = vol.GetMasterVolume(out float bs) >= 0 && float.IsFinite(bs) ? bs : null;

                if (beforeMute == true)
                {
                    int mHr = vol.SetMute(false, IntPtr.Zero);
                    if (mHr < 0) log?.Invoke($"MicShare: session SetMute(false) failed for '{endpointName}' (0x{mHr:X8})");
                }
                if (beforeScalar.HasValue && beforeScalar.Value < SessionMinScalar)
                {
                    int vHr = vol.SetMasterVolume(1.0f, IntPtr.Zero);
                    if (vHr < 0) log?.Invoke($"MicShare: session SetMasterVolume(1.0) failed for '{endpointName}' (0x{vHr:X8})");
                }

                bool? afterMute = vol.GetMute(out bool am) >= 0 ? am : null;
                float? afterScalar = vol.GetMasterVolume(out float @as) >= 0 && float.IsFinite(@as) ? @as : null;
                log?.Invoke(
                    $"MicShare: session volume '{endpointName}' before(mute={beforeMute?.ToString() ?? "?"}, scalar={beforeScalar?.ToString("0.00", CultureInfo.InvariantCulture) ?? "?"}) -> " +
                    $"after(mute={afterMute?.ToString() ?? "?"}, scalar={afterScalar?.ToString("0.00", CultureInfo.InvariantCulture) ?? "?"})");
            }
            catch (Exception ex)
            {
                log?.Invoke($"MicShare: EnsureSessionVolume failed for '{endpointName}': {ex.Message}");
            }
            finally
            {
                ReleaseCom(volObj);
            }
        }

        private static string GetEndpointFriendlyName(IMMDeviceEnumerator enumerator, string? deviceId)
        {
            if (string.IsNullOrWhiteSpace(deviceId)) return "none";
            IMMDevice? device = null;
            IPropertyStore? store = null;
            try
            {
                if (enumerator.GetDevice(deviceId, out device) < 0 || device == null)
                    return deviceId;
                if (device.OpenPropertyStore(StgmRead, out store) >= 0 && store != null)
                {
                    var key = PkeyDeviceFriendlyName;
                    var prop = default(PropVariant);
                    try
                    {
                        if (store.GetValue(ref key, out prop) >= 0 && prop.vt == VtLpwstr && prop.ptr != IntPtr.Zero)
                            return Marshal.PtrToStringUni(prop.ptr) ?? deviceId;
                    }
                    finally
                    {
                        PropVariantClear(ref prop);
                    }
                }
            }
            catch { }
            finally
            {
                ReleaseCom(store);
                ReleaseCom(device);
            }
            return deviceId;
        }

        private static MicAudioEndpoint? ReadDefaultEndpoint(IMMDeviceEnumerator enumerator, int dataFlow, ERole role)
        {
            string? id = GetDefaultEndpointId(enumerator, dataFlow, role);
            if (string.IsNullOrWhiteSpace(id)) return null;
            return new MicAudioEndpoint(id, GetEndpointFriendlyName(enumerator, id));
        }

        private static string? GetDefaultEndpointId(IMMDeviceEnumerator enumerator, int dataFlow, ERole role)
        {
            IMMDevice? dev = null;
            try
            {
                if (enumerator.GetDefaultAudioEndpoint(dataFlow, role, out dev) < 0 || dev == null)
                    return null;
                return dev.GetId(out string id) >= 0 ? id : null;
            }
            finally
            {
                ReleaseCom(dev);
            }
        }

        private static object? CreateComInstance(Guid clsid)
        {
            Type? type = Type.GetTypeFromCLSID(clsid, throwOnError: false);
            return type == null ? null : Activator.CreateInstance(type);
        }

        private static void ReleaseCom(object? obj)
        {
            if (obj == null) return;
            try
            {
                if (Marshal.IsComObject(obj))
                    Marshal.FinalReleaseComObject(obj);
            }
            catch { }
        }

        // ── Render thread ─────────────────────────────────────────────────────

        private sealed class WasapiRenderSink : IDisposable
        {
            private readonly MicAudioEndpoint _endpoint;
            private readonly Func<Span<short>, bool> _fillPcmFrame;
            private readonly Action<string> _onFault;
            private readonly Action<string>? _log;
            private readonly ManualResetEvent _stopEvent = new(false);
            private readonly ManualResetEventSlim _initDone = new(false);
            private readonly Thread _thread;
            private volatile bool _initOk;
            private volatile string? _initError;
            private int _disposed;
            // Both Run() and Dispose() touch wait handles; the last one to finish disposes them.
            private int _handleUsers = 2;

            public string? InitError => _initError;

            public WasapiRenderSink(MicAudioEndpoint endpoint, Func<Span<short>, bool> fillPcmFrame, Action<string> onFault, Action<string>? log)
            {
                _endpoint = endpoint;
                _fillPcmFrame = fillPcmFrame;
                _onFault = onFault;
                _log = log;
                _thread = new Thread(Run)
                {
                    IsBackground = true,
                    Name = "MicShareRender",
                    Priority = ThreadPriority.AboveNormal,
                };
                _thread.SetApartmentState(ApartmentState.MTA);
            }

            public bool Start()
            {
                _thread.Start();
                if (!_initDone.Wait(3000))
                {
                    _initError = "WASAPI init timed out";
                    _log?.Invoke($"MicShare: WASAPI init timed out for '{_endpoint.Name}'");
                    return false;
                }
                return _initOk;
            }

            private void Run()
            {
                object? enumObj = null;
                IMMDevice? device = null;
                object? clientObj = null;
                IAudioClient? audioClient = null;
                object? renderObj = null;
                IAudioRenderClient? renderClient = null;
                AutoResetEvent? bufferReady = null;
                IntPtr mixPtr = IntPtr.Zero;
                IntPtr fallbackFmtPtr = IntPtr.Zero;
                bool started = false;
                bool faulted = false;
                string faultReason = "";

                bool clientUsed = false;

                IAudioClient ActivateFreshClient()
                {
                    ReleaseCom(audioClient);
                    ReleaseCom(clientObj);
                    audioClient = null;
                    clientObj = null;
                    clientUsed = false;

                    Guid iidClient = IidIAudioClient;
                    int actHr = device!.Activate(ref iidClient, ClsCtxAll, IntPtr.Zero, out clientObj);
                    if (actHr < 0 || clientObj is not IAudioClient ac)
                        throw new COMException($"Activate IAudioClient failed (0x{actHr:X8})", actHr);
                    audioClient = ac;
                    return ac;
                }

                (bool Ok, int Hr) TryInitAttempt(IntPtr fmtPtr, uint flags, bool wantEvent)
                {
                    // Never call Initialize twice on one IAudioClient instance per WASAPI contract.
                    IAudioClient ac = (!clientUsed && audioClient != null) ? audioClient : ActivateFreshClient();
                    clientUsed = true;
                    int initHr = ac.Initialize(AudClntShareModeShared, flags, RenderBufferDurationHns, 0, fmtPtr, IntPtr.Zero);
                    if (initHr < 0)
                        return (false, initHr);

                    if (!wantEvent)
                        return (true, initHr);

                    var evt = new AutoResetEvent(false);
                    int evHr = ac.SetEventHandle(evt.SafeWaitHandle.DangerousGetHandle());
                    if (evHr < 0)
                    {
                        evt.Dispose();
                        return (false, evHr);
                    }

                    bufferReady = evt;
                    return (true, initHr);
                }

                bool TryInitEventOrPoll(IntPtr fmtPtr, uint baseFlags, string modeLabel, out bool isEventDriven, out int hrOut)
                {
                    var evAttempt = TryInitAttempt(fmtPtr, baseFlags | AudClntStreamFlagsEventCallback, wantEvent: true);
                    hrOut = evAttempt.Hr;
                    if (evAttempt.Ok)
                    {
                        isEventDriven = true;
                        return true;
                    }

                    _log?.Invoke(
                        $"MicShare: {modeLabel} event init failed for '{_endpoint.Name}' (0x{evAttempt.Hr:X8}); trying polling");
                    var pollAttempt = TryInitAttempt(fmtPtr, baseFlags, wantEvent: false);
                    hrOut = pollAttempt.Hr;
                    isEventDriven = false;
                    return pollAttempt.Ok;
                }

                try
                {
                    enumObj = CreateComInstance(ClsidMMDeviceEnumerator);
                    if (enumObj is not IMMDeviceEnumerator enumerator)
                        throw new InvalidOperationException("MMDeviceEnumerator unavailable");

                    int hr = enumerator.GetDevice(_endpoint.Id, out device);
                    if (hr < 0 || device == null)
                        throw new COMException($"GetDevice failed (0x{hr:X8})", hr);

                    audioClient = ActivateFreshClient();

                    ParsedWaveFormat mixFmt = default;
                    int mixHr = audioClient.GetMixFormat(out mixPtr);
                    if (mixHr >= 0 && mixPtr != IntPtr.Zero)
                    {
                        mixFmt = ParseWaveFormatFromPtr(mixPtr);
                        _log?.Invoke(
                            $"MicShare: mix format for '{_endpoint.Name}': {mixFmt.Channels}ch {mixFmt.SampleRate}Hz " +
                            $"{mixFmt.BitsPerSample}-bit (valid={mixFmt.ValidBitsPerSample}, fmt={mixFmt.SampleFormat}, tag=0x{mixFmt.FormatTag:X4})");
                    }
                    else
                    {
                        _log?.Invoke($"MicShare: GetMixFormat failed for '{_endpoint.Name}' (0x{mixHr:X8}) — using AUTOCONVERTPCM fallback");
                    }

                    bool eventDriven = false;
                    bool initialized = false;
                    ParsedWaveFormat activeFormat = default;
                    int lastHr = mixHr;

                    // Prefer native 48 kHz mix format without AUTOCONVERTPCM so Steam Streaming Microphone receives clean frames.
                    if (mixPtr != IntPtr.Zero && mixFmt.IsSupportedNative48k)
                    {
                        if (TryInitEventOrPoll(mixPtr, baseFlags: 0, "native", out eventDriven, out lastHr))
                        {
                            initialized = true;
                            activeFormat = mixFmt;
                        }
                        else
                        {
                            _log?.Invoke(
                                $"MicShare: native init failed for '{_endpoint.Name}' (0x{lastHr:X8}, " +
                                $"{mixFmt.Channels}ch {mixFmt.SampleRate}Hz {mixFmt.BitsPerSample}-bit); falling back to AUTOCONVERTPCM");
                        }
                    }
                    else if (mixPtr != IntPtr.Zero)
                    {
                        _log?.Invoke(
                            $"MicShare: mix format unsupported for direct 48kHz path ({mixFmt.Channels}ch {mixFmt.SampleRate}Hz " +
                            $"{mixFmt.BitsPerSample}-bit, fmt={mixFmt.SampleFormat}, tag=0x{mixFmt.FormatTag:X4}) — falling back to AUTOCONVERTPCM");
                    }

                    if (!initialized)
                    {
                        var fmt = new WaveFormatEx
                        {
                            wFormatTag = PcmFormatConverter.WaveFormatPcm,
                            nChannels = PcmChannels,
                            nSamplesPerSec = PcmSampleRate,
                            wBitsPerSample = 16,
                            nBlockAlign = PcmChannels * 2,
                            nAvgBytesPerSec = PcmSampleRate * PcmChannels * 2,
                            cbSize = 0,
                        };
                        fallbackFmtPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<WaveFormatEx>());
                        Marshal.StructureToPtr(fmt, fallbackFmtPtr, fDeleteOld: false);

                        uint fbFlags = AudClntStreamFlagsAutoConvertPcm | AudClntStreamFlagsSrcDefaultQuality;
                        if (!TryInitEventOrPoll(fallbackFmtPtr, fbFlags, "AUTOCONVERTPCM", out eventDriven, out lastHr))
                        {
                            throw new COMException(
                                $"IAudioClient.Initialize failed (0x{lastHr:X8}; mix={mixFmt.Channels}ch {mixFmt.SampleRate}Hz {mixFmt.BitsPerSample}-bit)",
                                lastHr);
                        }

                        activeFormat = new ParsedWaveFormat(
                            PcmSampleFormat.Int16,
                            PcmChannels,
                            PcmSampleRate,
                            16,
                            16,
                            PcmChannels * 2,
                            0,
                            PcmFormatConverter.WaveFormatPcm,
                            Guid.Empty);
                    }

                    if (IsKnownVirtualMicEndpointName(_endpoint.Name))
                        EnsureSessionVolume(audioClient, _endpoint.Name, _log);

                    hr = audioClient.GetBufferSize(out uint bufferFrames);
                    if (hr < 0 || bufferFrames == 0)
                        throw new COMException($"GetBufferSize failed (0x{hr:X8})", hr);

                    Guid iidRender = IidIAudioRenderClient;
                    hr = audioClient.GetService(ref iidRender, out renderObj);
                    if (hr < 0 || renderObj is not IAudioRenderClient rc)
                        throw new COMException($"GetService IAudioRenderClient failed (0x{hr:X8})", hr);
                    renderClient = rc;

                    // Pre-fill initial buffer with silence before starting playback.
                    hr = renderClient.GetBuffer(bufferFrames, out _);
                    if (hr < 0)
                        throw new COMException($"Initial GetBuffer failed (0x{hr:X8})", hr);
                    hr = renderClient.ReleaseBuffer(bufferFrames, AudClntBufferFlagsSilent);
                    if (hr < 0)
                        throw new COMException($"Initial ReleaseBuffer failed (0x{hr:X8})", hr);

                    hr = audioClient.Start();
                    if (hr < 0)
                        throw new COMException($"IAudioClient.Start failed (0x{hr:X8})", hr);
                    started = true;

                    _log?.Invoke(
                        $"MicShare: WASAPI render started on '{_endpoint.Name}' " +
                        $"({activeFormat.Channels}ch {activeFormat.SampleRate}Hz {activeFormat.SampleFormat}, event={eventDriven}, frames={bufferFrames})");

                    _initOk = true;
                    _initDone.Set();

                    short[] pcmBuf = new short[PcmFrameSamples];
                    int blockAlign = activeFormat.BlockAlign;
                    byte[] outBuf = new byte[checked((int)bufferFrames * blockAlign)];
                    int pcmOffset = 0;
                    int pcmRemaining = 0;
                    bool pcmActive = false;

                    WaitHandle[] waits = bufferReady != null
                        ? new WaitHandle[] { _stopEvent, bufferReady }
                        : Array.Empty<WaitHandle>();

                    while (!_stopEvent.WaitOne(0))
                    {
                        if (eventDriven)
                        {
                            int idx = WaitHandle.WaitAny(waits, 50);
                            if (idx == 0) break;
                        }
                        else
                        {
                            if (_stopEvent.WaitOne(10)) break;
                        }

                        hr = audioClient.GetCurrentPadding(out uint padding);
                        if (hr < 0)
                        {
                            faulted = true;
                            faultReason = $"audio device lost (0x{hr:X8})";
                            break;
                        }

                        uint available = bufferFrames > padding ? bufferFrames - padding : 0;
                        if (available == 0) continue;

                        hr = renderClient.GetBuffer(available, out IntPtr dataPtr);
                        if (hr < 0)
                        {
                            faulted = true;
                            faultReason = $"GetBuffer failed (0x{hr:X8})";
                            break;
                        }

                        int written = 0;
                        bool anyNonSilent = false;
                        while (written < (int)available)
                        {
                            if (pcmRemaining == 0)
                            {
                                pcmActive = _fillPcmFrame(pcmBuf);
                                pcmOffset = 0;
                                pcmRemaining = pcmBuf.Length;
                            }

                            int chunk = Math.Min((int)available - written, pcmRemaining);
                            Span<byte> dstSlice = outBuf.AsSpan(written * blockAlign, chunk * blockAlign);
                            if (pcmActive)
                                PcmFormatConverter.ConvertMono16(pcmBuf.AsSpan(pcmOffset, chunk), dstSlice, activeFormat.SampleFormat, activeFormat.Channels);
                            else
                                dstSlice.Clear();

                            anyNonSilent |= pcmActive;
                            pcmOffset += chunk;
                            pcmRemaining -= chunk;
                            written += chunk;
                        }

                        Marshal.Copy(outBuf, 0, dataPtr, (int)available * blockAlign);
                        uint releaseFlags = anyNonSilent ? 0u : AudClntBufferFlagsSilent;
                        hr = renderClient.ReleaseBuffer(available, releaseFlags);
                        if (hr < 0)
                        {
                            faulted = true;
                            faultReason = $"ReleaseBuffer failed (0x{hr:X8})";
                            break;
                        }
                    }
                }
                catch (COMException ex)
                {
                    if (!_initOk)
                    {
                        _initError = $"0x{ex.ErrorCode:X8}";
                        _log?.Invoke($"MicShare: WASAPI render init failed for '{_endpoint.Name}': {ex.Message} (0x{ex.ErrorCode:X8})");
                    }
                    else
                    {
                        faulted = true;
                        faultReason = $"{ex.Message} (0x{ex.ErrorCode:X8})";
                    }
                }
                catch (Exception ex)
                {
                    if (!_initOk)
                    {
                        _initError = ex.Message;
                        _log?.Invoke($"MicShare: WASAPI render init failed for '{_endpoint.Name}': {ex.Message}");
                    }
                    else
                    {
                        faulted = true;
                        faultReason = ex.Message;
                    }
                }
                finally
                {
                    if (!_initDone.IsSet) _initDone.Set();
                    if (started && audioClient != null)
                    {
                        try { audioClient.Stop(); } catch { }
                    }
                    if (mixPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(mixPtr);
                    if (fallbackFmtPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(fallbackFmtPtr);
                    bufferReady?.Dispose();
                    ReleaseCom(renderClient);
                    ReleaseCom(renderObj);
                    ReleaseCom(audioClient);
                    ReleaseCom(clientObj);
                    ReleaseCom(device);
                    ReleaseCom(enumObj);
                    ReleaseHandles();
                }

                if (faulted && Volatile.Read(ref _disposed) == 0)
                    _onFault(faultReason);
            }

            private void ReleaseHandles()
            {
                if (Interlocked.Decrement(ref _handleUsers) != 0) return;
                try { _stopEvent.Dispose(); } catch { }
                try { _initDone.Dispose(); } catch { }
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                try { _stopEvent.Set(); } catch { }
                if (_thread.IsAlive && Thread.CurrentThread != _thread)
                    _thread.Join(1500);
                ReleaseHandles();
            }
        }

        // ── COM interop definitions ───────────────────────────────────────────

        private enum ERole : uint
        {
            Console = 0,
            Multimedia = 1,
            Communications = 2,
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct PropertyKey
        {
            public Guid fmtid;
            public uint pid;
        }

        [StructLayout(LayoutKind.Explicit, Size = 24)]
        internal struct PropVariant
        {
            [FieldOffset(0)] public ushort vt;
            [FieldOffset(2)] public ushort wReserved1;
            [FieldOffset(4)] public ushort wReserved2;
            [FieldOffset(6)] public ushort wReserved3;
            [FieldOffset(8)] public IntPtr ptr;
            [FieldOffset(8)] public uint uintVal;
            [FieldOffset(8)] public int intVal;
            [FieldOffset(16)] public IntPtr blobData;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        internal struct WaveFormatEx
        {
            public ushort wFormatTag;
            public ushort nChannels;
            public uint nSamplesPerSec;
            public uint nAvgBytesPerSec;
            public ushort nBlockAlign;
            public ushort wBitsPerSample;
            public ushort cbSize;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        internal struct WaveFormatExtensible
        {
            public WaveFormatEx Format;
            public ushort wValidBitsPerSample;
            public uint dwChannelMask;
            public Guid SubFormat;
        }

        [DllImport("ole32.dll")]
        private static extern int PropVariantClear(ref PropVariant pvar);

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int dataFlow, uint dwStateMask, out IMMDeviceCollection? ppDevices);
            [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, ERole role, out IMMDevice? ppEndpoint);
            [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice? ppDevice);
            [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr pClient);
            [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr pClient);
        }

        [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceCollection
        {
            [PreserveSig] int GetCount(out uint pcDevices);
            [PreserveSig] int Item(uint nDevice, out IMMDevice? ppDevice);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object? ppInterface);
            [PreserveSig] int OpenPropertyStore(uint stgmAccess, out IPropertyStore? ppProperties);
            [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
            [PreserveSig] int GetState(out uint pdwState);
        }

        [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyStore
        {
            [PreserveSig] int GetCount(out uint cProps);
            [PreserveSig] int GetAt(uint iProp, out PropertyKey pkey);
            [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant pv);
            [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant propvar);
            [PreserveSig] int Commit();
        }

        [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioClient
        {
            [PreserveSig] int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr audioSessionGuid);
            [PreserveSig] int GetBufferSize(out uint pNumBufferFrames);
            [PreserveSig] int GetStreamLatency(out long phnsLatency);
            [PreserveSig] int GetCurrentPadding(out uint pNumPaddingFrames);
            [PreserveSig] int IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
            [PreserveSig] int GetMixFormat(out IntPtr ppDeviceFormat);
            [PreserveSig] int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
            [PreserveSig] int Start();
            [PreserveSig] int Stop();
            [PreserveSig] int Reset();
            [PreserveSig] int SetEventHandle(IntPtr eventHandle);
            [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object? ppv);
        }

        [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioRenderClient
        {
            [PreserveSig] int GetBuffer(uint numFramesRequested, out IntPtr ppData);
            [PreserveSig] int ReleaseBuffer(uint numFramesWritten, uint dwFlags);
        }

        [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioCaptureClient
        {
            [PreserveSig] int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);
            [PreserveSig] int ReleaseBuffer(uint numFramesRead);
            [PreserveSig] int GetNextPacketSize(out uint pNumFramesInNextPacket);
        }

        [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ISimpleAudioVolume
        {
            [PreserveSig] int SetMasterVolume(float fLevel, IntPtr EventContext);
            [PreserveSig] int GetMasterVolume(out float pfLevel);
            [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, IntPtr EventContext);
            [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
        }

        [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioMeterInformation
        {
            [PreserveSig] int GetPeakValue(out float pfPeak);
            [PreserveSig] int GetMeteringChannelCount(out uint pnChannelCount);
            [PreserveSig] int GetChannelsPeakValues(uint u32ChannelCount, IntPtr afPeakValues);
            [PreserveSig] int QueryHardwareSupport(out uint pdwHardwareSupportMask);
        }

        [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioEndpointVolume
        {
            [PreserveSig] int RegisterControlChangeNotify(IntPtr pNotify);
            [PreserveSig] int UnregisterControlChangeNotify(IntPtr pNotify);
            [PreserveSig] int GetChannelCount(out uint pnChannelCount);
            [PreserveSig] int SetMasterVolumeLevel(float fLevelDB, IntPtr pguidEventContext);
            [PreserveSig] int SetMasterVolumeLevelScalar(float fLevel, IntPtr pguidEventContext);
            [PreserveSig] int GetMasterVolumeLevel(out float pfLevelDB);
            [PreserveSig] int GetMasterVolumeLevelScalar(out float pfLevel);
            [PreserveSig] int SetChannelVolumeLevel(uint nChannel, float fLevelDB, IntPtr pguidEventContext);
            [PreserveSig] int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, IntPtr pguidEventContext);
            [PreserveSig] int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
            [PreserveSig] int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
            [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, IntPtr pguidEventContext);
            [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
            [PreserveSig] int GetVolumeStepInfo(out uint pnStep, out uint pnStepCount);
            [PreserveSig] int VolumeStepUp(IntPtr pguidEventContext);
            [PreserveSig] int VolumeStepDown(IntPtr pguidEventContext);
            [PreserveSig] int QueryHardwareSupport(out uint pdwHardwareSupportMask);
            [PreserveSig] int GetVolumeRange(out float pfLevelMinDB, out float pfLevelMaxDB, out float pfLevelIncrementDB);
        }

        // Vtable verified against Windows Core Audio / SoundSwitch / Vanara / Sunshine PolicyConfig.h (slots 3..14).
        [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPolicyConfig
        {
            [PreserveSig] int GetMixFormat([In, MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, out IntPtr ppFormat);
            [PreserveSig] int GetDeviceFormat([In, MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, [In] int bDefault, out IntPtr ppFormat);
            [PreserveSig] int ResetDeviceFormat([In, MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName);
            [PreserveSig] int SetDeviceFormat([In, MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, [In] IntPtr pEndpointFormat, [In] IntPtr pMixFormat);
            [PreserveSig] int GetProcessingPeriod([In, MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, [In] int bDefault, out long pmftDefaultPeriod, out long pmftMinimumPeriod);
            [PreserveSig] int SetProcessingPeriod([In, MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, [In] ref long pmftPeriod);
            [PreserveSig] int GetShareMode([In, MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, IntPtr pMode);
            [PreserveSig] int SetShareMode([In, MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, IntPtr pMode);
            [PreserveSig] int GetPropertyValue([In, MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, [In] int bFxStore, [In] ref PropertyKey key, out PropVariant pv);
            [PreserveSig] int SetPropertyValue([In, MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, [In] int bFxStore, [In] ref PropertyKey key, [In] ref PropVariant pv);
            [PreserveSig] int SetDefaultEndpoint([In, MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId, [In, MarshalAs(UnmanagedType.U4)] ERole role);
            [PreserveSig] int SetEndpointVisibility([In, MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId, [In] int bVisible);
        }
    }
}
