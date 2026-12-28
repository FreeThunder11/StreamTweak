using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Xunit;

namespace StreamTweak.Tests
{
    public sealed class PcmFormatConverterTests
    {
        [Fact]
        public void Mono16ToFloat32_DuplicatesStereo_AndZeroesExtraChannels()
        {
            short[] mono = { 0, 16384, -32768, 32767 };

            // 1 ch
            byte[] dst1 = new byte[mono.Length * 4];
            PcmFormatConverter.Mono16ToFloat32(mono, dst1, channels: 1);
            Assert.Equal(0f, ReadF32(dst1, 0, 0, 1));
            Assert.Equal(0.5f, ReadF32(dst1, 1, 0, 1), 6);
            Assert.Equal(-1.0f, ReadF32(dst1, 2, 0, 1), 6);
            Assert.Equal(32767f / 32768f, ReadF32(dst1, 3, 0, 1), 6);

            // 2 ch
            byte[] dst2 = new byte[mono.Length * 2 * 4];
            PcmFormatConverter.Mono16ToFloat32(mono, dst2, channels: 2);
            for (int i = 0; i < mono.Length; i++)
            {
                Assert.Equal(ReadF32(dst2, i, 0, 2), ReadF32(dst2, i, 1, 2));
            }
            Assert.Equal(0.5f, ReadF32(dst2, 1, 0, 2), 6);
            Assert.Equal(-1.0f, ReadF32(dst2, 2, 1, 2), 6);

            // 8 ch (channels 2..7 must be strictly 0 even when destination starts dirty)
            byte[] dst8 = new byte[mono.Length * 8 * 4];
            Array.Fill(dst8, (byte)0xAA);
            PcmFormatConverter.Mono16ToFloat32(mono, dst8, channels: 8);
            for (int i = 0; i < mono.Length; i++)
            {
                float expected = mono[i] * (1.0f / 32768.0f);
                Assert.Equal(expected, ReadF32(dst8, i, 0, 8), 6);
                Assert.Equal(expected, ReadF32(dst8, i, 1, 8), 6);
                for (int ch = 2; ch < 8; ch++)
                    Assert.Equal(0, ReadI32(dst8, i, ch, 8));
            }
        }

        [Fact]
        public void Mono16ToInt32_DuplicatesStereo_AndZeroesExtraChannels()
        {
            short[] mono = { 0, 16384, -32768, 1234 };

            // 1 ch
            byte[] dst1 = new byte[mono.Length * 4];
            PcmFormatConverter.Mono16ToInt32(mono, dst1, channels: 1);
            Assert.Equal(16384 << 16, ReadI32(dst1, 1, 0, 1));
            Assert.Equal(-32768 << 16, ReadI32(dst1, 2, 0, 1));

            // 2 ch
            byte[] dst2 = new byte[mono.Length * 2 * 4];
            PcmFormatConverter.Mono16ToInt32(mono, dst2, channels: 2);
            for (int i = 0; i < mono.Length; i++)
            {
                int expected = mono[i] << 16;
                Assert.Equal(expected, ReadI32(dst2, i, 0, 2));
                Assert.Equal(expected, ReadI32(dst2, i, 1, 2));
            }

            // 8 ch
            byte[] dst8 = new byte[mono.Length * 8 * 4];
            Array.Fill(dst8, (byte)0xFF);
            PcmFormatConverter.Mono16ToInt32(mono, dst8, channels: 8);
            for (int i = 0; i < mono.Length; i++)
            {
                int expected = mono[i] << 16;
                Assert.Equal(expected, ReadI32(dst8, i, 0, 8));
                Assert.Equal(expected, ReadI32(dst8, i, 1, 8));
                for (int ch = 2; ch < 8; ch++)
                    Assert.Equal(0, ReadI32(dst8, i, ch, 8));
            }
        }

        [Fact]
        public void Mono16ToInt24Packed_DuplicatesStereo_AndZeroesExtraChannels()
        {
            short[] mono = { 0x1234, -32768 };
            byte[] dst4 = new byte[mono.Length * 4 * 3];
            Array.Fill(dst4, (byte)0x77);
            PcmFormatConverter.Mono16ToInt24Packed(mono, dst4, channels: 4);

            // Frame 0: 0x1234 -> [0x00, 0x34, 0x12] on ch0 and ch1, zeros on ch2 and ch3
            Assert.Equal(new byte[] { 0x00, 0x34, 0x12 }, dst4.AsSpan(0, 3).ToArray());
            Assert.Equal(new byte[] { 0x00, 0x34, 0x12 }, dst4.AsSpan(3, 3).ToArray());
            Assert.Equal(new byte[] { 0x00, 0x00, 0x00 }, dst4.AsSpan(6, 3).ToArray());
            Assert.Equal(new byte[] { 0x00, 0x00, 0x00 }, dst4.AsSpan(9, 3).ToArray());

            // Frame 1: -32768 (0x8000) -> [0x00, 0x00, 0x80]
            Assert.Equal(new byte[] { 0x00, 0x00, 0x80 }, dst4.AsSpan(12, 3).ToArray());
            Assert.Equal(new byte[] { 0x00, 0x00, 0x80 }, dst4.AsSpan(15, 3).ToArray());
            Assert.Equal(new byte[] { 0x00, 0x00, 0x00 }, dst4.AsSpan(18, 3).ToArray());
            Assert.Equal(new byte[] { 0x00, 0x00, 0x00 }, dst4.AsSpan(21, 3).ToArray());
        }

        [Fact]
        public void Mono16ToInt16_DuplicatesStereo_AndZeroesExtraChannels()
        {
            short[] mono = { 0, -12345, 32767 };

            byte[] dst1 = new byte[mono.Length * 2];
            PcmFormatConverter.Mono16ToInt16(mono, dst1, channels: 1);
            Assert.Equal((short)-12345, BinaryPrimitives.ReadInt16LittleEndian(dst1.AsSpan(2, 2)));

            byte[] dst2 = new byte[mono.Length * 4];
            PcmFormatConverter.Mono16ToInt16(mono, dst2, channels: 2);
            for (int i = 0; i < mono.Length; i++)
            {
                Assert.Equal(mono[i], BinaryPrimitives.ReadInt16LittleEndian(dst2.AsSpan(i * 4, 2)));
                Assert.Equal(mono[i], BinaryPrimitives.ReadInt16LittleEndian(dst2.AsSpan(i * 4 + 2, 2)));
            }

            byte[] dst4 = new byte[mono.Length * 8];
            Array.Fill(dst4, (byte)0xEE);
            PcmFormatConverter.Mono16ToInt16(mono, dst4, channels: 4);
            for (int i = 0; i < mono.Length; i++)
            {
                Assert.Equal(mono[i], BinaryPrimitives.ReadInt16LittleEndian(dst4.AsSpan(i * 8, 2)));
                Assert.Equal(mono[i], BinaryPrimitives.ReadInt16LittleEndian(dst4.AsSpan(i * 8 + 2, 2)));
                Assert.Equal((short)0, BinaryPrimitives.ReadInt16LittleEndian(dst4.AsSpan(i * 8 + 4, 2)));
                Assert.Equal((short)0, BinaryPrimitives.ReadInt16LittleEndian(dst4.AsSpan(i * 8 + 6, 2)));
            }
        }

        [Fact]
        public void ParseWaveFormat_HandlesAllCommonAndInvalidFormats()
        {
            // 16-bit PCM (tag 1)
            byte[] pcm16 = BuildWaveFormatEx(PcmFormatConverter.WaveFormatPcm, 2, 48000, 16);
            var parsed16 = PcmFormatConverter.ParseWaveFormat(pcm16);
            Assert.Equal(PcmSampleFormat.Int16, parsed16.SampleFormat);
            Assert.True(parsed16.IsSupportedNative48k);
            Assert.False(parsed16.ToEndpointFormat().MatchesSteamMicTarget);

            // 32-bit IEEE_FLOAT (tag 3)
            byte[] float32 = BuildWaveFormatEx(PcmFormatConverter.WaveFormatIeeeFloat, 2, 48000, 32);
            var parsedF32 = PcmFormatConverter.ParseWaveFormat(float32);
            Assert.Equal(PcmSampleFormat.Float32, parsedF32.SampleFormat);
            Assert.True(parsedF32.IsSupportedNative48k);
            Assert.False(parsedF32.ToEndpointFormat().MatchesSteamMicTarget);

            // 24-in-32 EXTENSIBLE PCM
            byte[] pcm24in32 = BuildWaveFormatExtensible(2, 48000, 32, 24, 0x3, PcmFormatConverter.SubFormatPcm);
            var parsed24in32 = PcmFormatConverter.ParseWaveFormat(pcm24in32);
            Assert.Equal(PcmSampleFormat.Int32, parsed24in32.SampleFormat);
            Assert.Equal(24, parsed24in32.ValidBitsPerSample);
            Assert.True(parsed24in32.IsSupportedNative48k);
            Assert.True(parsed24in32.ToEndpointFormat().MatchesSteamMicTarget);

            // 32-bit EXTENSIBLE float
            byte[] extF32 = BuildWaveFormatExtensible(2, 48000, 32, 32, 0x3, PcmFormatConverter.SubFormatIeeeFloat);
            var parsedExtF32 = PcmFormatConverter.ParseWaveFormat(extF32);
            Assert.Equal(PcmSampleFormat.Float32, parsedExtF32.SampleFormat);
            Assert.True(parsedExtF32.IsSupportedNative48k);

            // 8-ch EXTENSIBLE float at 48 kHz
            byte[] ext8ch = BuildWaveFormatExtensible(8, 48000, 32, 32, 0x63F, PcmFormatConverter.SubFormatIeeeFloat);
            var parsed8 = PcmFormatConverter.ParseWaveFormat(ext8ch);
            Assert.Equal(8, parsed8.Channels);
            Assert.True(parsed8.IsSupportedNative48k);
            Assert.False(parsed8.ToEndpointFormat().MatchesSteamMicTarget);

            // 44.1 kHz is not supported for direct 48 kHz native path
            byte[] rate441 = BuildWaveFormatEx(PcmFormatConverter.WaveFormatIeeeFloat, 2, 44100, 32);
            Assert.False(PcmFormatConverter.ParseWaveFormat(rate441).IsSupportedNative48k);

            // Unknown SubFormat
            byte[] unknownSub = BuildWaveFormatExtensible(2, 48000, 32, 32, 0x3, new Guid("12345678-1234-1234-1234-1234567890AB"));
            Assert.Equal(PcmSampleFormat.Unknown, PcmFormatConverter.ParseWaveFormat(unknownSub).SampleFormat);

            // Truncated buffer
            Assert.Equal(PcmSampleFormat.Unknown, PcmFormatConverter.ParseWaveFormat(new byte[10]).SampleFormat);
            Assert.Equal(PcmSampleFormat.Unknown, PcmFormatConverter.ParseWaveFormat(extF32.AsSpan(0, 28)).SampleFormat);
        }

        [Fact]
        public void ComAndScmStructs_HaveExpectedX64Sizes()
        {
            if (RuntimeInformation.ProcessArchitecture != Architecture.X64) return;
            Assert.Equal(18, Marshal.SizeOf<WasapiMicBackend.WaveFormatEx>());
            Assert.Equal(40, Marshal.SizeOf<WasapiMicBackend.WaveFormatExtensible>());
            Assert.Equal(20, Marshal.SizeOf<WasapiMicBackend.PropertyKey>());
            Assert.Equal(24, Marshal.SizeOf<WasapiMicBackend.PropVariant>());
            Assert.Equal(28, Marshal.SizeOf<WindowsVirtualMicPlatform.SERVICE_STATUS>());
            Assert.Equal(48, Marshal.SizeOf<WindowsVirtualMicPlatform.ENUM_SERVICE_STATUSW>());
        }

        [Fact]
        public void GenerateSineToneMono16_AndComputePeakAndRmsAbs_HandlesInt16MinAndMinus12Dbfs()
        {
            short[] tone = new short[WasapiMicBackend.PcmFrameSamples];
            PcmFormatConverter.GenerateSineToneMono16(tone, startSample: 0, WasapiMicBackend.PcmSampleRate, 1000.0, -12.0);
            var (peak, rms) = PcmFormatConverter.ComputePeakAndRmsAbs(tone);

            double expectedAmp = 32767.0 * Math.Pow(10.0, -12.0 / 20.0);
            Assert.InRange(peak, expectedAmp - 20, expectedAmp + 20);
            Assert.InRange(rms, expectedAmp / Math.Sqrt(2.0) - 40, expectedAmp / Math.Sqrt(2.0) + 40);

            // Must not throw OverflowException on short.MinValue.
            short[] extreme = { short.MinValue, 0, short.MaxValue };
            var (extPeak, extRms) = PcmFormatConverter.ComputePeakAndRmsAbs(extreme);
            Assert.Equal(32767, extPeak);
            Assert.InRange(extRms, 26700, 26800);

            // Silence returns (0, 0).
            var (silPeak, silRms) = PcmFormatConverter.ComputePeakAndRmsAbs(new short[32]);
            Assert.Equal(0, silPeak);
            Assert.Equal(0, silRms);
        }

        [Fact]
        public void MeasurePeakNormalized_HandlesAllFormatsRoundTripAndIgnoresNonFinite()
        {
            short[] tone = new short[480];
            PcmFormatConverter.GenerateSineToneMono16(tone, 0, WasapiMicBackend.PcmSampleRate, 1000.0, -12.0);
            double expected = Math.Pow(10.0, -12.0 / 20.0);

            byte[] f32 = new byte[tone.Length * 2 * 4];
            PcmFormatConverter.Mono16ToFloat32(tone, f32, channels: 2);
            Assert.InRange(PcmFormatConverter.MeasurePeakNormalized(f32, PcmSampleFormat.Float32, 2, tone.Length), expected - 0.01, expected + 0.01);

            byte[] i32 = new byte[tone.Length * 2 * 4];
            PcmFormatConverter.Mono16ToInt32(tone, i32, channels: 2);
            Assert.InRange(PcmFormatConverter.MeasurePeakNormalized(i32, PcmSampleFormat.Int32, 2, tone.Length), expected - 0.01, expected + 0.01);

            byte[] i24 = new byte[tone.Length * 2 * 3];
            PcmFormatConverter.Mono16ToInt24Packed(tone, i24, channels: 2);
            Assert.InRange(PcmFormatConverter.MeasurePeakNormalized(i24, PcmSampleFormat.Int24Packed, 2, tone.Length), expected - 0.01, expected + 0.01);

            byte[] i16 = new byte[tone.Length * 2 * 2];
            PcmFormatConverter.Mono16ToInt16(tone, i16, channels: 2);
            Assert.InRange(PcmFormatConverter.MeasurePeakNormalized(i16, PcmSampleFormat.Int16, 2, tone.Length), expected - 0.01, expected + 0.01);

            // NaN / Infinity in Float32 must be ignored instead of poisoning the peak.
            byte[] nonFinite = new byte[8];
            BinaryPrimitives.WriteInt32LittleEndian(nonFinite.AsSpan(0, 4), BitConverter.SingleToInt32Bits(float.NaN));
            BinaryPrimitives.WriteInt32LittleEndian(nonFinite.AsSpan(4, 4), BitConverter.SingleToInt32Bits(float.PositiveInfinity));
            Assert.Equal(0f, PcmFormatConverter.MeasurePeakNormalized(nonFinite, PcmSampleFormat.Float32, 1, 2));

            // Negative full-scale Int16/Int32/Int24 map cleanly to 1.0.
            byte[] minI16 = new byte[2];
            BinaryPrimitives.WriteInt16LittleEndian(minI16, short.MinValue);
            Assert.Equal(1.0f, PcmFormatConverter.MeasurePeakNormalized(minI16, PcmSampleFormat.Int16, 1, 1));
            byte[] minI32 = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(minI32, int.MinValue);
            Assert.Equal(1.0f, PcmFormatConverter.MeasurePeakNormalized(minI32, PcmSampleFormat.Int32, 1, 1));
            byte[] minI24 = { 0x00, 0x00, 0x80 };
            Assert.Equal(1.0f, PcmFormatConverter.MeasurePeakNormalized(minI24, PcmSampleFormat.Int24Packed, 1, 1));
        }

        [Fact]
        public void VirtualMicVolumeHelpers_EnforceThresholds_AndBackendRefusesPhysicalSpeakers()
        {
            Assert.True(WasapiMicBackend.ShouldRaiseRenderScalar(0.50f));
            Assert.True(WasapiMicBackend.ShouldRaiseRenderScalar(0.94f));
            Assert.False(WasapiMicBackend.ShouldRaiseRenderScalar(0.95f));
            Assert.False(WasapiMicBackend.ShouldRaiseRenderScalar(1.00f));
            Assert.False(WasapiMicBackend.ShouldRaiseRenderScalar(float.NaN));

            Assert.True(WasapiMicBackend.ShouldNormalizeCaptureDb(30.0f, -60f, 30f, out float tBoost));
            Assert.Equal(0.0f, tBoost);

            Assert.True(WasapiMicBackend.ShouldNormalizeCaptureDb(-60.0f, -60f, 30f, out float tLow));
            Assert.Equal(0.0f, tLow);

            Assert.False(WasapiMicBackend.ShouldNormalizeCaptureDb(0.5f, -60f, 30f, out _));
            Assert.False(WasapiMicBackend.ShouldNormalizeCaptureDb(-0.5f, -60f, 30f, out _));

            // Narrow range below 0 dB clamps target to maxDb (-3 dB).
            Assert.True(WasapiMicBackend.ShouldNormalizeCaptureDb(-20.0f, -60f, -3f, out float tNarrow));
            Assert.Equal(-3.0f, tNarrow);

            // Real backend refuses non-virtual speakers before touching COM.
            var backend = new WasapiMicBackend();
            var speakers = new MicAudioEndpoint("r-realtek", "Realtek Speakers");
            var headset = new MicAudioEndpoint("c-headset", "Microphone (USB Headset)");
            var volReport = backend.EnsureVirtualMicLevels(speakers, headset);
            Assert.True(volReport.SkippedNonVirtual);

            var loopRes = backend.RunLoopbackTest(speakers, headset);
            Assert.Equal(LoopbackTestStatus.RejectedNonVirtual, loopRes.Status);

            // Cross-driver and reversed virtual pairs must be rejected before touching COM.
            var steamRender = new MicAudioEndpoint("r-steam", "Speakers (Steam Streaming Microphone)");
            var steamCapture = new MicAudioEndpoint("c-steam", "Microphone (Steam Streaming Microphone)");
            var cableRender = new MicAudioEndpoint("r-cable", "CABLE Input (VB-Audio Virtual Cable)");
            var cableCapture = new MicAudioEndpoint("c-cable", "CABLE Output (VB-Audio Virtual Cable)");

            Assert.True(WasapiMicBackend.IsKnownVirtualMicPair(steamRender.Name, steamCapture.Name));
            Assert.True(WasapiMicBackend.IsKnownVirtualMicPair(cableRender.Name, cableCapture.Name));
            Assert.False(WasapiMicBackend.IsKnownVirtualMicPair(steamRender.Name, cableCapture.Name));
            Assert.False(WasapiMicBackend.IsKnownVirtualMicPair(cableCapture.Name, cableRender.Name));
            Assert.Equal(LoopbackTestStatus.RejectedNonVirtual, backend.RunLoopbackTest(steamRender, cableCapture).Status);
            Assert.Equal(LoopbackTestStatus.RejectedNonVirtual, backend.RunLoopbackTest(cableCapture, cableRender).Status);
        }

        private static byte[] BuildWaveFormatEx(ushort tag, ushort channels, uint rate, ushort bits)
        {
            byte[] buf = new byte[18];
            ushort blockAlign = (ushort)(channels * (bits / 8));
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0, 2), tag);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(2, 2), channels);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), rate);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), rate * blockAlign);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(12, 2), blockAlign);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(14, 2), bits);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(16, 2), 0);
            return buf;
        }

        private static byte[] BuildWaveFormatExtensible(ushort channels, uint rate, ushort bits, ushort validBits, uint mask, Guid subFormat)
        {
            byte[] buf = new byte[40];
            ushort blockAlign = (ushort)(channels * (bits / 8));
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0, 2), PcmFormatConverter.WaveFormatExtensible);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(2, 2), channels);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), rate);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), rate * blockAlign);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(12, 2), blockAlign);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(14, 2), bits);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(16, 2), 22);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(18, 2), validBits);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(20, 4), mask);
            subFormat.TryWriteBytes(buf.AsSpan(24, 16));
            return buf;
        }

        private static float ReadF32(byte[] buf, int frame, int ch, int totalChannels)
            => BitConverter.Int32BitsToSingle(ReadI32(buf, frame, ch, totalChannels));

        private static int ReadI32(byte[] buf, int frame, int ch, int totalChannels)
            => BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan((frame * totalChannels + ch) * 4, 4));
    }
}
