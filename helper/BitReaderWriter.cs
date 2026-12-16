using System;
using System.Collections.Generic;

namespace DvBridge
{
    /// <summary>
    /// Bit-exact HEVC / Dolby Vision RPU / SMPTE ST 2094-40 bit reader, bit writer,
    /// emulation-prevention byte (EPB 0x00 0x00 0x03) codec, and MPEG-2 CRC32.
    /// </summary>
    internal struct HevcBitReader
    {
        private readonly byte[] _data;
        private readonly int _bitLength;
        private int _bitPos;

        public HevcBitReader(byte[] data, int byteOffset = 0, int byteLength = -1)
        {
            _data = data;
            int len = byteLength < 0 ? (data.Length - byteOffset) : byteLength;
            _bitPos = byteOffset * 8;
            _bitLength = (byteOffset + len) * 8;
        }

        public int BitPosition => _bitPos;
        public int BitsRemaining => _bitLength - _bitPos;

        public uint ReadBits(int count)
        {
            if (count <= 0) return 0;
            if (count > 32) throw new ArgumentOutOfRangeException(nameof(count));
            if (_bitPos + count > _bitLength)
                throw new InvalidOperationException($"BitReader EOF: need {count} bits, remaining {BitsRemaining}");

            uint val = 0;
            int rem = count;
            while (rem > 0)
            {
                int byteIdx = _bitPos >> 3;
                int bitInByte = _bitPos & 7;
                int take = Math.Min(rem, 8 - bitInByte);
                int shift = 8 - bitInByte - take;
                uint mask = (1u << take) - 1u;
                uint chunk = (uint)((_data[byteIdx] >> shift) & mask);
                val = (val << take) | chunk;
                _bitPos += take;
                rem -= take;
            }
            return val;
        }

        public bool ReadBool() => ReadBits(1) != 0;

        public void SkipBits(int count)
        {
            if (count < 0 || _bitPos + count > _bitLength)
                throw new InvalidOperationException($"BitReader skip EOF: skip {count}, remaining {BitsRemaining}");
            _bitPos += count;
        }

        public void AlignToByte()
        {
            int mod = _bitPos & 7;
            if (mod != 0) SkipBits(8 - mod);
        }

        public uint ReadUe()
        {
            int zeros = 0;
            while (BitsRemaining > 0 && !ReadBool())
            {
                zeros++;
                if (zeros > 31) throw new InvalidOperationException("Exp-Golomb ue(v) overflow");
            }
            if (zeros == 0) return 0;
            return ((1u << zeros) - 1u) + ReadBits(zeros);
        }

        public int ReadSe()
        {
            uint u = ReadUe();
            int mag = (int)((u + 1u) >> 1);
            return (u & 1u) != 0 ? mag : -mag;
        }
    }

    internal sealed class HevcBitWriter
    {
        private readonly List<byte> _bytes = new List<byte>(96);
        private byte _cur;
        private int _bitsUsed;

        public int BitLength => _bytes.Count * 8 + _bitsUsed;

        public void WriteBits(uint value, int count)
        {
            for (int i = count - 1; i >= 0; i--)
            {
                _cur = (byte)((uint)(_cur << 1) | ((value >> i) & 1u));
                _bitsUsed++;
                if (_bitsUsed == 8)
                {
                    _bytes.Add(_cur);
                    _cur = 0;
                    _bitsUsed = 0;
                }
            }
        }

        public void WriteBool(bool value) => WriteBits(value ? 1u : 0u, 1);

        public void WriteUe(uint value)
        {
            uint codeNum = value + 1u;
            int bits = 0;
            uint tmp = codeNum;
            while (tmp > 0) { bits++; tmp >>= 1; }
            int zeros = bits - 1;
            if (zeros > 0) WriteBits(0, zeros);
            WriteBits(codeNum, bits);
        }

        public void WriteSe(int value)
        {
            uint codeNum = value <= 0 ? (uint)(-2 * value) : (uint)(2 * value - 1);
            WriteUe(codeNum);
        }

        public void AlignZero()
        {
            if (_bitsUsed > 0)
            {
                _cur <<= (8 - _bitsUsed);
                _bytes.Add(_cur);
                _cur = 0;
                _bitsUsed = 0;
            }
        }

        public void WriteRbspTrailingBits()
        {
            WriteBool(true);
            AlignZero();
        }

        public byte[] ToArray()
        {
            if (_bitsUsed == 0) return _bytes.ToArray();
            var res = new byte[_bytes.Count + 1];
            _bytes.CopyTo(res, 0);
            res[_bytes.Count] = (byte)(_cur << (8 - _bitsUsed));
            return res;
        }
    }

    internal static class HevcCodecUtils
    {
        private static readonly uint[] Crc32Mpeg2Table = BuildMpeg2CrcTable();

        private static uint[] BuildMpeg2CrcTable()
        {
            var table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i << 24;
                for (int j = 0; j < 8; j++)
                    c = (c & 0x80000000u) != 0 ? (c << 1) ^ 0x04C11DB7u : (c << 1);
                table[i] = c;
            }
            return table;
        }

        /// <summary>MPEG-2 CRC32 (poly 0x04C11DB7, init 0xFFFFFFFF, no reflection, no final XOR) used by Dolby Vision RPU.</summary>
        public static uint ComputeCrc32Mpeg2(byte[] data, int offset, int length)
        {
            uint crc = 0xFFFFFFFFu;
            int end = offset + length;
            for (int i = offset; i < end; i++)
            {
                crc = (crc << 8) ^ Crc32Mpeg2Table[((crc >> 24) ^ data[i]) & 0xFF];
            }
            return crc;
        }

        /// <summary>Removes HEVC emulation-prevention bytes (0x00 0x00 0x03 -> 0x00 0x00).</summary>
        public static byte[] RemoveEpb(byte[] src, int offset, int length)
        {
            var outBuf = new byte[length];
            int o = 0;
            int zeros = 0;
            int end = offset + length;
            for (int i = offset; i < end; i++)
            {
                byte b = src[i];
                if (zeros >= 2 && b == 0x03)
                {
                    zeros = 0;
                    continue;
                }
                outBuf[o++] = b;
                zeros = b == 0x00 ? zeros + 1 : 0;
            }
            if (o == length) return outBuf;
            var trimmed = new byte[o];
            Buffer.BlockCopy(outBuf, 0, trimmed, 0, o);
            return trimmed;
        }

        /// <summary>Inserts HEVC emulation-prevention bytes (0x00 0x00 {0x00..0x03} -> 0x00 0x00 0x03 {b}).</summary>
        public static byte[] InsertEpb(byte[] src, int offset = 0, int length = -1)
        {
            if (length < 0) length = src.Length - offset;
            var list = new List<byte>(length + 8);
            int zeros = 0;
            int end = offset + length;
            for (int i = offset; i < end; i++)
            {
                byte b = src[i];
                if (zeros >= 2 && b <= 0x03)
                {
                    list.Add(0x03);
                    zeros = 0;
                }
                list.Add(b);
                zeros = b == 0x00 ? zeros + 1 : 0;
            }
            return list.ToArray();
        }
    }
}
