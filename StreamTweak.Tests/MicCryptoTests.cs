using System;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace StreamTweak.Tests
{
    public sealed class MicCryptoTests
    {
        private static readonly byte[] VectorKey = Convert.FromHexString(
            "000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f");
        private static readonly byte[] VectorSid = Convert.FromHexString("0102030405060708");
        private static readonly byte[] VectorPlaintext = Encoding.ASCII.GetBytes("opus-frame-test-payload");
        private static readonly string VectorExpectedHeaderHex = "534d0100010203040506070800000001";
        private static readonly string VectorExpectedNonceHex = "4d4943310506070800000001";
        private static readonly string VectorExpectedWireHex =
            "534d01000102030405060708000000018587e4c94c3ae6c41fafce8d4a7ea70fb71bf66703520d3bd95f4e86bd04e800c20bd724b734c1";

        [Fact]
        public void SharedCryptoVector_MatchesBitForBit()
        {
            byte[] nonce = new byte[MicCrypto.NonceSize];
            MicCrypto.DeriveNonce(VectorSid, 1, nonce);
            Assert.Equal(VectorExpectedNonceHex, Convert.ToHexString(nonce).ToLowerInvariant());

            byte[] wire = new byte[MicCrypto.MaxPacketSize];
            int len = MicCrypto.Seal(VectorKey, VectorSid, 1, MicCrypto.FlagOpusFrame, VectorPlaintext, wire);
            Assert.Equal(55, len);
            Assert.Equal(VectorExpectedHeaderHex, Convert.ToHexString(wire, 0, MicCrypto.HeaderSize).ToLowerInvariant());
            Assert.Equal(VectorExpectedWireHex, Convert.ToHexString(wire, 0, len).ToLowerInvariant());

            MicReplayWindow replay = default;
            byte[] decoded = new byte[MicCrypto.MaxCiphertextSize];
            bool ok = MicCrypto.TryOpen(
                VectorKey,
                VectorSid,
                Convert.FromHexString(VectorExpectedWireHex),
                ref replay,
                decoded,
                out byte flags,
                out uint seq,
                out int plainLen);

            Assert.True(ok);
            Assert.Equal(MicCrypto.FlagOpusFrame, flags);
            Assert.Equal(1u, seq);
            Assert.Equal(VectorPlaintext.Length, plainLen);
            Assert.Equal("opus-frame-test-payload", Encoding.ASCII.GetString(decoded, 0, plainLen));
        }

        [Fact]
        public void Keepalive_RoundTripsEmptyPayload_AndRejectsNonEmpty()
        {
            byte[] wire = new byte[MicCrypto.MaxPacketSize];
            int len = MicCrypto.Seal(VectorKey, VectorSid, 5, MicCrypto.FlagKeepalive, ReadOnlySpan<byte>.Empty, wire);
            Assert.Equal(MicCrypto.MinPacketSize, len);

            MicReplayWindow replay = default;
            byte[] decoded = new byte[MicCrypto.MaxCiphertextSize];
            bool ok = MicCrypto.TryOpen(VectorKey, VectorSid, wire.AsSpan(0, len), ref replay, decoded, out byte flags, out uint seq, out int plainLen);
            Assert.True(ok);
            Assert.Equal(MicCrypto.FlagKeepalive, flags);
            Assert.Equal(5u, seq);
            Assert.Equal(0, plainLen);

            // Tamper keepalive with non-empty ciphertext (voice packet header switched to keepalive).
            byte[] nonEmpty = new byte[MicCrypto.MaxPacketSize];
            int voiceLen = MicCrypto.Seal(VectorKey, VectorSid, 6, MicCrypto.FlagOpusFrame, new byte[] { 0x01, 0x02 }, nonEmpty);
            nonEmpty[3] = MicCrypto.FlagKeepalive;
            Assert.False(MicCrypto.TryOpen(VectorKey, VectorSid, nonEmpty.AsSpan(0, voiceLen), ref replay, decoded, out _, out _, out _));

            // Voice frame with empty ciphertext must be rejected.
            byte[] emptyVoice = wire.AsSpan(0, len).ToArray();
            emptyVoice[3] = MicCrypto.FlagOpusFrame;
            Assert.False(MicCrypto.TryOpen(VectorKey, VectorSid, emptyVoice, ref replay, decoded, out _, out _, out _));
        }

        [Fact]
        public void TryOpen_RejectsBadLengthMagicVersionFlagsSidAndTamperedTag()
        {
            byte[] wire = Convert.FromHexString(VectorExpectedWireHex);
            byte[] decoded = new byte[MicCrypto.MaxCiphertextSize];
            MicReplayWindow replay = default;

            // Too short & too long
            Assert.False(MicCrypto.TryOpen(VectorKey, VectorSid, wire.AsSpan(0, 31), ref replay, decoded, out _, out _, out _));
            Assert.False(MicCrypto.TryOpen(VectorKey, VectorSid, new byte[MicCrypto.MaxPacketSize + 1], ref replay, decoded, out _, out _, out _));

            // Wrong magic / version / flags
            var bad = (byte[])wire.Clone();
            bad[0] = 0x00;
            Assert.False(MicCrypto.TryOpen(VectorKey, VectorSid, bad, ref replay, decoded, out _, out _, out _));

            bad = (byte[])wire.Clone();
            bad[2] = 0x02;
            Assert.False(MicCrypto.TryOpen(VectorKey, VectorSid, bad, ref replay, decoded, out _, out _, out _));

            bad = (byte[])wire.Clone();
            bad[3] = 0x02;
            Assert.False(MicCrypto.TryOpen(VectorKey, VectorSid, bad, ref replay, decoded, out _, out _, out _));

            // Wrong session id
            byte[] otherSid = Convert.FromHexString("0102030405060709");
            Assert.False(MicCrypto.TryOpen(VectorKey, otherSid, wire, ref replay, decoded, out _, out _, out _));

            // Tampered GCM tag
            bad = (byte[])wire.Clone();
            bad[^1] ^= 0xFF;
            Assert.False(MicCrypto.TryOpen(VectorKey, VectorSid, bad, ref replay, decoded, out _, out _, out _));

            // Tampered ciphertext
            bad = (byte[])wire.Clone();
            bad[MicCrypto.HeaderSize] ^= 0x01;
            Assert.False(MicCrypto.TryOpen(VectorKey, VectorSid, bad, ref replay, decoded, out _, out _, out _));

            // Valid packet must still pass after all rejected attempts.
            Assert.True(MicCrypto.TryOpen(VectorKey, VectorSid, wire, ref replay, decoded, out _, out _, out _));
        }

        [Fact]
        public void ReplayWindow_EnforcesBoundsDuplicatesOutOfOrderAndAuthBeforeAccept()
        {
            byte[] decoded = new byte[MicCrypto.MaxCiphertextSize];
            byte[] wire = new byte[MicCrypto.MaxPacketSize];
            MicReplayWindow replay = default;

            // seq 0 and >= 0xFFFFFFF0 rejected
            Assert.False(replay.CanAccept(0));
            Assert.False(replay.CanAccept(MicCrypto.MaxSeq));
            Assert.True(replay.CanAccept(MicCrypto.MaxSeq - 1));

            // Forged packet with high seq MUST NOT advance replay window.
            int forgedLen = MicCrypto.Seal(VectorKey, VectorSid, 1000, MicCrypto.FlagOpusFrame, VectorPlaintext, wire);
            wire[forgedLen - 1] ^= 0xAA;
            Assert.False(MicCrypto.TryOpen(VectorKey, VectorSid, wire.AsSpan(0, forgedLen), ref replay, decoded, out _, out _, out _));

            // Valid seq 1..5 out of order still accepted.
            foreach (uint s in new uint[] { 1, 5, 3, 2, 4 })
            {
                int len = MicCrypto.Seal(VectorKey, VectorSid, s, MicCrypto.FlagOpusFrame, VectorPlaintext, wire);
                Assert.True(MicCrypto.TryOpen(VectorKey, VectorSid, wire.AsSpan(0, len), ref replay, decoded, out _, out uint gotSeq, out _));
                Assert.Equal(s, gotSeq);
                // Duplicate immediately rejected.
                Assert.False(MicCrypto.TryOpen(VectorKey, VectorSid, wire.AsSpan(0, len), ref replay, decoded, out _, out _, out _));
            }

            // Advance to 65: seq 2 is diff 63 (accepted), seq 1 is diff 64 (rejected).
            int len65 = MicCrypto.Seal(VectorKey, VectorSid, 65, MicCrypto.FlagOpusFrame, VectorPlaintext, wire);
            Assert.True(MicCrypto.TryOpen(VectorKey, VectorSid, wire.AsSpan(0, len65), ref replay, decoded, out _, out _, out _));
            Assert.True(replay.CanAccept(6));   // diff 59 (not yet seen)
            Assert.False(replay.CanAccept(1));  // diff 64 (outside window)
        }

        [Fact]
        public void MaxSeqBoundary_AcceptsLastValidAndRejectsStopValue()
        {
            byte[] wire = new byte[MicCrypto.MaxPacketSize];
            byte[] decoded = new byte[MicCrypto.MaxCiphertextSize];
            MicReplayWindow replay = default;

            int len = MicCrypto.Seal(VectorKey, VectorSid, MicCrypto.MaxSeq - 1, MicCrypto.FlagOpusFrame, VectorPlaintext, wire);
            Assert.True(MicCrypto.TryOpen(VectorKey, VectorSid, wire.AsSpan(0, len), ref replay, decoded, out _, out uint seq, out _));
            Assert.Equal(MicCrypto.MaxSeq - 1, seq);

            Assert.Throws<ArgumentOutOfRangeException>(() =>
                MicCrypto.Seal(VectorKey, VectorSid, MicCrypto.MaxSeq, MicCrypto.FlagOpusFrame, VectorPlaintext, wire));
        }
    }
}
