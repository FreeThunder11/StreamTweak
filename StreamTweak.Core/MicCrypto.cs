using System;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace StreamTweak
{
    /// <summary>
    /// 64-bit sliding anti-replay window for UDP microphone sequence numbers.
    /// Rejects seq == 0, seq &gt;= <see cref="MicCrypto.MaxSeq"/>, duplicates, and
    /// packets older than 63 frames behind the highest authenticated sequence number.
    /// Call <see cref="Accept"/> only after AES-GCM authentication succeeds.
    /// </summary>
    public struct MicReplayWindow
    {
        private uint _maxSeq;
        private ulong _bitmap;

        public readonly bool CanAccept(uint seq)
        {
            if (seq == 0 || seq >= MicCrypto.MaxSeq) return false;
            if (_maxSeq == 0 || seq > _maxSeq) return true;
            uint diff = _maxSeq - seq;
            if (diff >= 64) return false;
            return (_bitmap & (1UL << (int)diff)) == 0;
        }

        public void Accept(uint seq)
        {
            if (seq == 0 || seq >= MicCrypto.MaxSeq) return;
            if (_maxSeq == 0)
            {
                _maxSeq = seq;
                _bitmap = 1UL;
                return;
            }
            if (seq > _maxSeq)
            {
                uint shift = seq - _maxSeq;
                _bitmap = shift >= 64 ? 1UL : ((_bitmap << (int)shift) | 1UL);
                _maxSeq = seq;
            }
            else
            {
                uint diff = _maxSeq - seq;
                if (diff < 64)
                    _bitmap |= 1UL << (int)diff;
            }
        }

        public void Reset()
        {
            _maxSeq = 0;
            _bitmap = 0;
        }
    }

    /// <summary>
    /// Wire framing and AES-256-GCM authenticated encryption for encrypted microphone passthrough
    /// over UDP 47997. Matches StreamLight's protocol bit-for-bit:
    /// Header/AAD (16 B): "SM" | ver(0x01) | flags(0x00 voice / 0x01 keepalive) | sid(8 B) | seq(4 B BE)
    /// Nonce (12 B):      "MIC1" | sid[4..8] | seq(4 B BE)
    /// Body:              ciphertext(0..1024 B) | GCM tag(16 B)
    /// </summary>
    public static class MicCrypto
    {
        public const byte Magic0 = 0x53; // 'S'
        public const byte Magic1 = 0x4D; // 'M'
        public const byte ProtocolVersion = 0x01;

        public const byte FlagOpusFrame = 0x00;
        public const byte FlagKeepalive = 0x01;

        public const int HeaderSize = 16;
        public const int SessionIdSize = 8;
        public const int NonceSize = 12;
        public const int TagSize = 16;
        public const int KeySize = 32;

        public const int MaxCiphertextSize = 1024;
        public const int MinPacketSize = HeaderSize + TagSize;                     // 32
        public const int MaxPacketSize = HeaderSize + MaxCiphertextSize + TagSize; // 1056

        public const uint MaxSeq = 0xFFFFFFF0u;

        // "MIC1"
        private const byte NoncePrefix0 = 0x4D;
        private const byte NoncePrefix1 = 0x49;
        private const byte NoncePrefix2 = 0x43;
        private const byte NoncePrefix3 = 0x31;

        public static void DeriveNonce(ReadOnlySpan<byte> sessionId, uint seq, Span<byte> nonceOut)
        {
            if (sessionId.Length != SessionIdSize)
                throw new ArgumentException($"Session ID must be {SessionIdSize} bytes.", nameof(sessionId));
            if (nonceOut.Length < NonceSize)
                throw new ArgumentException($"Nonce buffer must be at least {NonceSize} bytes.", nameof(nonceOut));

            nonceOut[0] = NoncePrefix0;
            nonceOut[1] = NoncePrefix1;
            nonceOut[2] = NoncePrefix2;
            nonceOut[3] = NoncePrefix3;
            sessionId.Slice(4, 4).CopyTo(nonceOut.Slice(4, 4));
            BinaryPrimitives.WriteUInt32BigEndian(nonceOut.Slice(8, 4), seq);
        }

        public static int Seal(
            ReadOnlySpan<byte> key,
            ReadOnlySpan<byte> sessionId,
            uint seq,
            byte flags,
            ReadOnlySpan<byte> plaintext,
            Span<byte> wireOut)
        {
            if (key.Length != KeySize)
                throw new ArgumentException($"Key must be {KeySize} bytes.", nameof(key));
            if (sessionId.Length != SessionIdSize)
                throw new ArgumentException($"Session ID must be {SessionIdSize} bytes.", nameof(sessionId));
            if (seq == 0 || seq >= MaxSeq)
                throw new ArgumentOutOfRangeException(nameof(seq), "Sequence number must be in [1, 0xFFFFFFEF].");

            if (flags == FlagOpusFrame)
            {
                if (plaintext.Length == 0 || plaintext.Length > MaxCiphertextSize)
                    throw new ArgumentException($"Opus frame length must be 1..{MaxCiphertextSize} bytes.", nameof(plaintext));
            }
            else if (flags == FlagKeepalive)
            {
                if (plaintext.Length != 0)
                    throw new ArgumentException("Keepalive packet must have empty plaintext.", nameof(plaintext));
            }
            else
            {
                throw new ArgumentOutOfRangeException(nameof(flags), "Unsupported packet flags.");
            }

            int totalLength = HeaderSize + plaintext.Length + TagSize;
            if (wireOut.Length < totalLength)
                throw new ArgumentException($"Output buffer must be at least {totalLength} bytes.", nameof(wireOut));

            Span<byte> header = wireOut.Slice(0, HeaderSize);
            header[0] = Magic0;
            header[1] = Magic1;
            header[2] = ProtocolVersion;
            header[3] = flags;
            sessionId.CopyTo(header.Slice(4, SessionIdSize));
            BinaryPrimitives.WriteUInt32BigEndian(header.Slice(12, 4), seq);

            Span<byte> nonce = stackalloc byte[NonceSize];
            DeriveNonce(sessionId, seq, nonce);

            Span<byte> ciphertext = wireOut.Slice(HeaderSize, plaintext.Length);
            Span<byte> tag = wireOut.Slice(HeaderSize + plaintext.Length, TagSize);

            using var gcm = new AesGcm(key, TagSize);
            gcm.Encrypt(nonce, plaintext, ciphertext, tag, header);
            return totalLength;
        }

        public static bool TryOpen(
            ReadOnlySpan<byte> key,
            ReadOnlySpan<byte> expectedSessionId,
            ReadOnlySpan<byte> wire,
            ref MicReplayWindow replay,
            Span<byte> plaintextOut,
            out byte flags,
            out uint seq,
            out int plaintextLength)
        {
            if (key.Length != KeySize)
            {
                flags = 0;
                seq = 0;
                plaintextLength = 0;
                return false;
            }
            using var gcm = new AesGcm(key, TagSize);
            return TryOpen(gcm, expectedSessionId, wire, ref replay, plaintextOut, out flags, out seq, out plaintextLength);
        }

        public static bool TryOpen(
            AesGcm gcm,
            ReadOnlySpan<byte> expectedSessionId,
            ReadOnlySpan<byte> wire,
            ref MicReplayWindow replay,
            Span<byte> plaintextOut,
            out byte flags,
            out uint seq,
            out int plaintextLength)
        {
            flags = 0;
            seq = 0;
            plaintextLength = 0;

            if (expectedSessionId.Length != SessionIdSize) return false;
            if (wire.Length < MinPacketSize || wire.Length > MaxPacketSize) return false;
            if (wire[0] != Magic0 || wire[1] != Magic1 || wire[2] != ProtocolVersion) return false;

            byte pktFlags = wire[3];
            if (pktFlags != FlagOpusFrame && pktFlags != FlagKeepalive) return false;

            int ctLen = wire.Length - HeaderSize - TagSize;
            if (pktFlags == FlagKeepalive && ctLen != 0) return false;
            if (pktFlags == FlagOpusFrame && ctLen == 0) return false;
            if (plaintextOut.Length < ctLen) return false;

            if (!CryptographicOperations.FixedTimeEquals(wire.Slice(4, SessionIdSize), expectedSessionId))
                return false;

            uint pktSeq = BinaryPrimitives.ReadUInt32BigEndian(wire.Slice(12, 4));
            if (!replay.CanAccept(pktSeq)) return false;

            Span<byte> nonce = stackalloc byte[NonceSize];
            DeriveNonce(expectedSessionId, pktSeq, nonce);

            ReadOnlySpan<byte> header = wire.Slice(0, HeaderSize);
            ReadOnlySpan<byte> ciphertext = wire.Slice(HeaderSize, ctLen);
            ReadOnlySpan<byte> tag = wire.Slice(HeaderSize + ctLen, TagSize);
            Span<byte> dest = plaintextOut.Slice(0, ctLen);

            try
            {
                gcm.Decrypt(nonce, ciphertext, tag, dest, header);
            }
            catch (CryptographicException)
            {
                return false;
            }

            // Update replay window only after GCM tag authentication succeeds.
            replay.Accept(pktSeq);
            flags = pktFlags;
            seq = pktSeq;
            plaintextLength = ctLen;
            return true;
        }
    }
}
