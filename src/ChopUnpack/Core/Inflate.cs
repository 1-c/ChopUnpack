// ChopUnpack - Zero-temp in-place multi-format archive extractor
// Copyright (c) 2026 1-c - MIT License

using System;
using System.IO;

namespace ChopUnpack.Core
{
    /// <summary>
    /// A small, self-contained Deflate / Deflate64 decoder.
    /// Unlike System.IO.Compression.DeflateStream it can report exactly how many compressed bytes it consumed,
    /// which is what makes stream-written ZIPs (sizes only in data descriptors) safe to cut apart,
    /// and it also understands Deflate64 (ZIP method 9).
    /// </summary>
    internal sealed class InflateStream : Stream
    {
        private const int WinSize = 1 << 16;
        private const int WinMask = WinSize - 1;

        private static readonly int[] LenBase = { 3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31, 35, 43, 51, 59, 67, 83, 99, 115, 131, 163, 195, 227, 258 };
        private static readonly int[] LenExtra = { 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0 };
        private static readonly int[] DistBase = { 1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193, 257, 385, 513, 769, 1025, 1537, 2049, 3073, 4097, 6145, 8193, 12289, 16385, 24577, 32769, 49153 };
        private static readonly int[] DistExtra = { 0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13, 14, 14 };
        private static readonly byte[] ClOrder = { 16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15 };

        private static readonly Huff FixedLit;
        private static readonly Huff FixedDist;

        static InflateStream()
        {
            byte[] l = new byte[288];
            for (int i = 0; i < 144; i++) l[i] = 8;
            for (int i = 144; i < 256; i++) l[i] = 9;
            for (int i = 256; i < 280; i++) l[i] = 7;
            for (int i = 280; i < 288; i++) l[i] = 8;
            FixedLit = new Huff(l, 0, 288);
            byte[] d = new byte[32];
            for (int i = 0; i < 32; i++) d[i] = 5;
            FixedDist = new Huff(d, 0, 32);
        }

        private sealed class Huff
        {
            public const int FastBits = 9;
            public const int FastMask = (1 << FastBits) - 1;
            public readonly short[] Count = new short[16];
            public readonly short[] Symbol;
            public readonly ushort[] Fast = new ushort[1 << FastBits];

            public Huff(byte[] lens, int off, int n)
            {
                Symbol = new short[n];
                for (int i = 0; i < n; i++) Count[lens[off + i]]++;
                int left = 1;
                for (int len = 1; len < 16; len++)
                {
                    left <<= 1;
                    left -= Count[len];
                    if (left < 0) throw new InvalidDataException("Invalid Huffman code lengths.");
                }
                short[] offs = new short[17];
                for (int len = 1; len < 16; len++) offs[len + 1] = (short)(offs[len] + Count[len]);
                for (int sym = 0; sym < n; sym++)
                {
                    int l = lens[off + sym];
                    if (l != 0) Symbol[offs[l]++] = (short)sym;
                }

                // fast lookup for codes of up to FastBits bits
                int[] next = new int[17];
                int code = 0;
                for (int bits = 1; bits < 16; bits++)
                {
                    code = (code + (bits == 1 ? 0 : Count[bits - 1])) << 1;
                    next[bits] = code;
                }
                for (int sym = 0; sym < n; sym++)
                {
                    int l = lens[off + sym];
                    if (l == 0) continue;
                    int c = next[l]++;
                    if (l > FastBits) continue;
                    int rev = 0;
                    for (int b = 0; b < l; b++) { rev = (rev << 1) | (c & 1); c >>= 1; }
                    for (int j = rev; j < (1 << FastBits); j += 1 << l)
                        Fast[j] = (ushort)((l << 9) | sym);
                }
            }
        }

        private enum St { BlockHeader, Stored, Codes, Done }

        private readonly Stream _src;
        private readonly bool _d64;
        private readonly byte[] _ib = new byte[1 << 16];
        private int _ip, _il;
        private long _pulled;
        private ulong _bb;
        private int _bc;

        private readonly byte[] _win = new byte[WinSize];
        private int _wp;
        private long _totalOut;

        private St _st = St.BlockHeader;
        private bool _last;
        private int _storedLeft;
        private Huff _lit, _dist;
        private int _pLen, _pDist;

        public InflateStream(Stream source, bool deflate64)
        {
            _src = source;
            _d64 = deflate64;
        }

        /// <summary>Decoded bytes produced so far.</summary>
        public long TotalOut { get { return _totalOut; } }

        /// <summary>True once the final block has been completely decoded.</summary>
        public bool Finished { get { return _st == St.Done && _pLen == 0; } }

        /// <summary>
        /// Compressed bytes consumed so far. After <see cref="Finished"/> this is the exact size of the compressed stream
        /// (look-ahead bytes that were not needed are given back; the unused bits of the last byte count as consumed).
        /// </summary>
        public long BytesConsumed { get { return _pulled - (_bc >> 3); } }

        private static Exception Eof() { return new InvalidDataException("The compressed data ends early."); }

        private void Refill()
        {
            while (_bc <= 56)
            {
                if (_ip == _il)
                {
                    _il = _src.Read(_ib, 0, _ib.Length);
                    _ip = 0;
                    if (_il <= 0) { _il = 0; return; }
                }
                _bb |= (ulong)_ib[_ip++] << _bc;
                _bc += 8;
                _pulled++;
            }
        }

        private int Bits(int n)
        {
            if (n == 0) return 0;
            if (_bc < n)
            {
                Refill();
                if (_bc < n) throw Eof();
            }
            int v = (int)(_bb & ((1UL << n) - 1));
            _bb >>= n;
            _bc -= n;
            return v;
        }

        private int Decode(Huff h)
        {
            if (_bc < 15) Refill();
            if (_bc == 0) throw Eof();
            int e = h.Fast[(int)(_bb & Huff.FastMask)];
            if (e != 0)
            {
                int l = e >> 9;
                if (l > _bc) throw Eof();
                _bb >>= l;
                _bc -= l;
                return e & 511;
            }
            int code = 0, first = 0, index = 0;
            for (int len = 1; len <= 15; len++)
            {
                if (len > _bc) throw Eof();
                code |= (int)((_bb >> (len - 1)) & 1);
                int count = h.Count[len];
                if (code - count < first)
                {
                    _bb >>= len;
                    _bc -= len;
                    return h.Symbol[index + (code - first)];
                }
                index += count;
                first += count;
                first <<= 1;
                code <<= 1;
            }
            throw new InvalidDataException("Invalid Huffman code in the compressed data.");
        }

        private void ReadDynamicTables()
        {
            int hlit = Bits(5) + 257;
            int hdist = Bits(5) + 1;
            int hclen = Bits(4) + 4;
            if (_d64 ? (hlit > 288 || hdist > 32) : (hlit > 286 || hdist > 30))
                throw new InvalidDataException("Invalid block header in the compressed data.");

            byte[] cl = new byte[19];
            for (int i = 0; i < hclen; i++) cl[ClOrder[i]] = (byte)Bits(3);
            Huff clh = new Huff(cl, 0, 19);

            byte[] lens = new byte[hlit + hdist];
            int idx = 0;
            while (idx < hlit + hdist)
            {
                int sym = Decode(clh);
                if (sym < 16) { lens[idx++] = (byte)sym; continue; }
                int rep;
                byte val = 0;
                if (sym == 16)
                {
                    if (idx == 0) throw new InvalidDataException("Invalid block header in the compressed data.");
                    val = lens[idx - 1];
                    rep = 3 + Bits(2);
                }
                else if (sym == 17) rep = 3 + Bits(3);
                else rep = 11 + Bits(7);
                if (idx + rep > hlit + hdist) throw new InvalidDataException("Invalid block header in the compressed data.");
                while (rep-- > 0) lens[idx++] = val;
            }
            if (lens[256] == 0) throw new InvalidDataException("Invalid block header in the compressed data.");
            _lit = new Huff(lens, 0, hlit);
            _dist = new Huff(lens, hlit, hdist);
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int done = 0;
            while (done < count)
            {
                if (_pLen > 0)
                {
                    int n = Math.Min(_pLen, count - done);
                    for (int i = 0; i < n; i++)
                    {
                        byte b = _win[(_wp - _pDist) & WinMask];
                        _win[_wp] = b;
                        _wp = (_wp + 1) & WinMask;
                        buffer[offset + done++] = b;
                    }
                    _pLen -= n;
                    _totalOut += n;
                    continue;
                }

                if (_st == St.Done) break;

                if (_st == St.BlockHeader)
                {
                    _last = Bits(1) == 1;
                    int type = Bits(2);
                    if (type == 0)
                    {
                        int drop = _bc & 7;
                        _bb >>= drop;
                        _bc -= drop;
                        int len = Bits(16);
                        int nlen = Bits(16);
                        if (len != (~nlen & 0xFFFF)) throw new InvalidDataException("Invalid stored block in the compressed data.");
                        _storedLeft = len;
                        _st = St.Stored;
                    }
                    else if (type == 1)
                    {
                        _lit = FixedLit;
                        _dist = FixedDist;
                        _st = St.Codes;
                    }
                    else if (type == 2)
                    {
                        ReadDynamicTables();
                        _st = St.Codes;
                    }
                    else throw new InvalidDataException("Invalid block type in the compressed data.");
                    continue;
                }

                if (_st == St.Stored)
                {
                    if (_storedLeft == 0)
                    {
                        _st = _last ? St.Done : St.BlockHeader;
                        continue;
                    }
                    if (_bc >= 8)
                    {
                        byte b = (byte)(_bb & 0xFF);
                        _bb >>= 8;
                        _bc -= 8;
                        _win[_wp] = b;
                        _wp = (_wp + 1) & WinMask;
                        buffer[offset + done++] = b;
                        _totalOut++;
                        _storedLeft--;
                        continue;
                    }
                    if (_ip == _il)
                    {
                        _il = _src.Read(_ib, 0, _ib.Length);
                        _ip = 0;
                        if (_il <= 0) { _il = 0; throw Eof(); }
                    }
                    int take = Math.Min(Math.Min(_storedLeft, count - done), _il - _ip);
                    for (int i = 0; i < take; i++)
                    {
                        byte b = _ib[_ip + i];
                        _win[_wp] = b;
                        _wp = (_wp + 1) & WinMask;
                        buffer[offset + done + i] = b;
                    }
                    _ip += take;
                    _pulled += take;
                    done += take;
                    _totalOut += take;
                    _storedLeft -= take;
                    continue;
                }

                // St.Codes
                int sym = Decode(_lit);
                if (sym < 256)
                {
                    byte b = (byte)sym;
                    _win[_wp] = b;
                    _wp = (_wp + 1) & WinMask;
                    buffer[offset + done++] = b;
                    _totalOut++;
                    continue;
                }
                if (sym == 256)
                {
                    _st = _last ? St.Done : St.BlockHeader;
                    continue;
                }
                int li = sym - 257;
                if (li >= 29) throw new InvalidDataException("Invalid length code in the compressed data.");
                int length;
                if (_d64 && li == 28) length = 3 + Bits(16);
                else length = LenBase[li] + Bits(LenExtra[li]);

                int ds = Decode(_dist);
                if (ds >= (_d64 ? 32 : 30)) throw new InvalidDataException("Invalid distance code in the compressed data.");
                int d = DistBase[ds] + Bits(DistExtra[ds]);
                if (d > _totalOut) throw new InvalidDataException("Invalid back-reference in the compressed data.");
                _pLen = length;
                _pDist = d;
            }
            return done;
        }

        /// <summary>
        /// Decodes the Deflate/Deflate64 stream that starts at the current position of <paramref name="source"/> to its end.
        /// Returns false when the data is not a valid stream. The CRC-32 and sizes are of what was found.
        /// </summary>
        public static bool Measure(Stream source, bool deflate64, out long compressedSize, out long uncompressedSize, out uint crc)
        {
            compressedSize = uncompressedSize = 0;
            crc = 0;
            try
            {
                InflateStream s = new InflateStream(source, deflate64);
                byte[] buf = new byte[1 << 16];
                uint c = Crc32.Seed;
                while (true)
                {
                    int n = s.Read(buf, 0, buf.Length);
                    if (n <= 0) break;
                    c = Crc32.Update(c, buf, 0, n);
                }
                if (!s.Finished) return false;
                compressedSize = s.BytesConsumed;
                uncompressedSize = s.TotalOut;
                crc = c ^ 0xFFFFFFFFu;
                return true;
            }
            catch (InvalidDataException)
            {
                return false;
            }
        }

        public override bool CanRead { get { return true; } }
        public override bool CanSeek { get { return false; } }
        public override bool CanWrite { get { return false; } }
        public override long Length { get { throw new NotSupportedException(); } }
        public override long Position
        {
            get { throw new NotSupportedException(); }
            set { throw new NotSupportedException(); }
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
        public override void SetLength(long value) { throw new NotSupportedException(); }
        public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
    }
}
