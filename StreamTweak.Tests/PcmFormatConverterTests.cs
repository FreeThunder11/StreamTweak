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
