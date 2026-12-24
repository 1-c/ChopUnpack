// ChopUnpack - Zero-temp in-place multi-format archive extractor
// Copyright (c) 2026 1-c - MIT License

using System;
using System.IO;

namespace ChopUnpack.Core
{
    /// <summary>
    /// A Zstandard decoder (ZIP method 93, RFC 8878): one frame, no dictionaries.
    /// It reports exactly how many compressed bytes it consumed, so stream-written entries can be measured.
    /// </summary>
    internal sealed class ZstdStream : Stream
    {
        private const int MaxBlock = 1 << 17;
        private const long MaxWindow = 512L * 1024 * 1024;

        // ------------------------------------------------------------------ tables

        private sealed class Fse
        {
            public int Al;
            public byte[] Sym;
            public byte[] Nb;
            public int[] Base;
        }

        private sealed class Huf
        {
            public int Bits;
            public byte[] Sym;
            public byte[] Nb;
        }

        private static readonly int[] LlBase = { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 18, 20, 22, 24, 28, 32, 40, 48, 64, 128, 256, 512, 1024, 2048, 4096, 8192, 16384, 32768, 65536 };
        private static readonly int[] LlBits = { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 3, 3, 4, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 };
        private static readonly int[] MlBase = { 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32, 33, 34, 35, 37, 39, 41, 43, 47, 51, 59, 67, 83, 99, 131, 259, 515, 1027, 2051, 4099, 8195, 16387, 32771, 65539 };
        private static readonly int[] MlBits = { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 3, 3, 4, 4, 5, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 };

        private static readonly short[] LlDefault = { 4, 3, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 1, 1, 1, 2, 2, 2, 2, 2, 2, 2, 2, 2, 3, 2, 1, 1, 1, 1, 1, -1, -1, -1, -1 };
        private static readonly short[] OfDefault = { 1, 1, 1, 1, 1, 1, 2, 2, 2, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, -1, -1, -1, -1, -1 };
        private static readonly short[] MlDefault = MakeMlDefault();

        private static short[] MakeMlDefault()
        {
            short[] t = new short[53];
            t[0] = 1; t[1] = 4; t[2] = 3;
            for (int i = 3; i <= 8; i++) t[i] = 2;
            for (int i = 9; i <= 45; i++) t[i] = 1;
            for (int i = 46; i <= 52; i++) t[i] = -1;
            return t;
        }

        private static Fse _llFixed, _ofFixed, _mlFixed;

        private static Fse BuildFse(short[] norm, int nsym, int al)
        {
            int size = 1 << al;
            Fse t = new Fse { Al = al, Sym = new byte[size], Nb = new byte[size], Base = new int[size] };
            int[] next = new int[nsym + 1];
            int high = size - 1;
            for (int s = 0; s < nsym; s++)
            {
                if (norm[s] == -1)
                {
                    t.Sym[high--] = (byte)s;
                    next[s] = 1;
                }
                else next[s] = norm[s];
            }
            int step = (size >> 1) + (size >> 3) + 3;
            int mask = size - 1;
            int pos = 0;
            for (int s = 0; s < nsym; s++)
            {
                for (int i = 0; i < norm[s]; i++)
                {
                    t.Sym[pos] = (byte)s;
                    pos = (pos + step) & mask;
                    while (pos > high) pos = (pos + step) & mask;
                }
            }
            if (pos != 0) throw Bad("invalid FSE table");
            for (int u = 0; u < size; u++)
            {
                int s = t.Sym[u];
                int ns = next[s]++;
                int hb = 31 - NumLeadingZeros((uint)ns);
                int nb = al - hb;
                t.Nb[u] = (byte)nb;
                t.Base[u] = (ns << nb) - size;
            }
            return t;
        }

        private static Fse RleFse(byte sym)
        {
            return new Fse { Al = 0, Sym = new byte[] { sym }, Nb = new byte[] { 0 }, Base = new int[] { 0 } };
        }

        private static int NumLeadingZeros(uint v)
        {
            if (v == 0) return 32;
            int n = 0;
            if ((v & 0xFFFF0000u) == 0) { n += 16; v <<= 16; }
            if ((v & 0xFF000000u) == 0) { n += 8; v <<= 8; }
            if ((v & 0xF0000000u) == 0) { n += 4; v <<= 4; }
            if ((v & 0xC0000000u) == 0) { n += 2; v <<= 2; }
            if ((v & 0x80000000u) == 0) n += 1;
            return n;
        }

        private static int HighBit(uint v) { return 31 - NumLeadingZeros(v); }

        private static Exception Bad(string what) { return new InvalidDataException("Zstandard: " + what); }

        // ------------------------------------------------------------------ bit readers

        /// <summary>Reads FSE table descriptions: bits little-endian, low bits first.</summary>
        private sealed class Fwd
        {
            private readonly byte[] _d;
            private readonly int _start, _end;
            public long BitPos;

            public Fwd(byte[] d, int start, int end) { _d = d; _start = start; _end = end; }

            public uint Peek(int n)
            {
                uint v = 0;
                for (int i = 0; i < n; i++)
                {
                    long p = BitPos + i;
                    int idx = _start + (int)(p >> 3);
                    if (idx >= _end) continue;
                    v |= (uint)((_d[idx] >> (int)(p & 7)) & 1) << i;
                }
                return v;
            }

            public uint Read(int n) { uint v = Peek(n); BitPos += n; return v; }
            public int BytesUsed { get { return (int)((BitPos + 7) >> 3); } }
            public bool Overrun { get { return _start + ((BitPos + 7) >> 3) > _end; } }
        }

        /// <summary>Reads Zstandard's backward bitstreams: starts at the last byte's top marker bit and reads downwards.</summary>
        private sealed class Rev
        {
            private readonly byte[] _d;
            private readonly int _low;
            private int _pos;
            private ulong _buf;
            private int _cnt;
            public long Over;

            public Rev(byte[] d, int start, int len)
            {
                if (len <= 0) throw Bad("empty bitstream");
                _d = d;
                _low = start;
                int last = start + len - 1;
                int b = d[last];
                if (b == 0) throw Bad("invalid bitstream end marker");
                int hb = HighBit((uint)b);
                _buf = (ulong)(b & ((1 << hb) - 1));
                _cnt = hb;
                _pos = last - 1;
            }

            private void Refill()
            {
                while (_cnt <= 56 && _pos >= _low)
                {
                    _buf = (_buf << 8) | _d[_pos--];
                    _cnt += 8;
                }
            }

            public uint Read(int n)
            {
                if (n == 0) return 0;
                if (_cnt < n) Refill();
                if (_cnt >= n)
                {
                    uint v = (uint)((_buf >> (_cnt - n)) & ((1UL << n) - 1));
                    _cnt -= n;
                    return v;
                }
                uint z = (uint)((_buf << (n - _cnt)) & ((1UL << n) - 1));
                Over += n - _cnt;
                _cnt = 0;
                _buf = 0;
                return z;
            }

            public int Peek(int n)
            {
                if (_cnt < n) Refill();
                if (_cnt >= n) return (int)((_buf >> (_cnt - n)) & ((1UL << n) - 1));
                return (int)((_buf << (n - _cnt)) & ((1UL << n) - 1));
            }

            public void Skip(int n)
            {
                if (_cnt < n) Refill();
                if (_cnt >= n) _cnt -= n;
                else { Over += n - _cnt; _cnt = 0; _buf = 0; }
            }
        }

        // ------------------------------------------------------------------ state

        private readonly Stream _src;
        private long _consumed;
        private bool _headerRead, _frameDone;
        private long _windowSize, _contentSize = -1;
        private bool _hasChecksum;

        private byte[] _ring;
        private int _mask, _wp;
        private long _totalOut;
        private int _pendStart, _pendLen;

        private readonly byte[] _block = new byte[MaxBlock + 16];
        private readonly byte[] _lits = new byte[MaxBlock + 64];
        private int _litLen;

        private long _rep0 = 1, _rep1 = 4, _rep2 = 8;
        private Huf _huf;
        private Fse _ll, _of, _ml;

        public ZstdStream(Stream source)
        {
            _src = source;
        }

        public long TotalOut { get { return _totalOut; } }
        public bool Finished { get { return _frameDone && _pendLen == 0; } }
        public long BytesConsumed { get { return _consumed; } }

        private byte[] ReadExactly(byte[] dst, int off, int n)
        {
            int got = 0;
            while (got < n)
            {
                int r = _src.Read(dst, off + got, n - got);
                if (r <= 0) throw Bad("the data ends early");
                got += r;
            }
            _consumed += n;
            return dst;
        }

        private void ReadFrameHeader()
        {
            byte[] h = new byte[4];
            ReadExactly(h, 0, 4);
            if (h[0] != 0x28 || h[1] != 0xB5 || h[2] != 0x2F || h[3] != 0xFD) throw Bad("not a Zstandard frame");
            byte[] one = new byte[8];
            ReadExactly(one, 0, 1);
            int fhd = one[0];
            int fcsFlag = fhd >> 6;
            bool single = (fhd & 0x20) != 0;
            if ((fhd & 0x08) != 0) throw Bad("reserved bit set");
            _hasChecksum = (fhd & 0x04) != 0;
            int dictFlag = fhd & 3;

            long window = 0;
            if (!single)
            {
                ReadExactly(one, 0, 1);
                int wd = one[0];
                int exponent = wd >> 3, mantissa = wd & 7;
                long baseSize = 1L << (10 + exponent);
                window = baseSize + (baseSize / 8) * mantissa;
            }
            if (dictFlag != 0)
            {
                int dsz = dictFlag == 1 ? 1 : (dictFlag == 2 ? 2 : 4);
                ReadExactly(one, 0, dsz);
                long id = 0;
                for (int i = 0; i < dsz; i++) id |= (long)one[i] << (8 * i);
                if (id != 0) throw new ChopException("This Zstandard entry needs a dictionary, which is not supported.");
            }
            int fcsSize = fcsFlag == 0 ? (single ? 1 : 0) : (fcsFlag == 1 ? 2 : (fcsFlag == 2 ? 4 : 8));
            if (fcsSize > 0)
            {
                ReadExactly(one, 0, fcsSize);
                long v = 0;
                for (int i = 0; i < fcsSize; i++) v |= (long)one[i] << (8 * i);
                if (fcsFlag == 1) v += 256;
                _contentSize = v;
            }
            if (single) window = _contentSize;
            if (window < 1024) window = 1024;
            if (window > MaxWindow)
                throw new ChopException("This Zstandard entry needs a " + Fmt.Bytes(window) + " window, which is more than ChopUnpack will allocate.");
            _windowSize = window;

            long want = Math.Max(window, MaxBlock);
            int size = 1;
            while (size < want) size <<= 1;
            _ring = new byte[size];
            _mask = size - 1;
            _headerRead = true;
        }

        // ------------------------------------------------------------------ blocks

        private void DecodeNextBlock()
        {
            if (!_headerRead) ReadFrameHeader();

            byte[] bh = new byte[3];
            ReadExactly(bh, 0, 3);
            int hdr = bh[0] | (bh[1] << 8) | (bh[2] << 16);
            bool last = (hdr & 1) != 0;
            int type = (hdr >> 1) & 3;
            int size = hdr >> 3;

            _pendStart = _wp;
            _pendLen = 0;
            if (type == 0)
            {
                if (size > MaxBlock) throw Bad("block is too large");
                ReadExactly(_block, 0, size);
                for (int i = 0; i < size; i++) { _ring[_wp] = _block[i]; _wp = (_wp + 1) & _mask; }
                _pendLen = size;
            }
            else if (type == 1)
            {
                if (size > MaxBlock) throw Bad("block is too large");
                ReadExactly(_block, 0, 1);
                byte v = _block[0];
                for (int i = 0; i < size; i++) { _ring[_wp] = v; _wp = (_wp + 1) & _mask; }
                _pendLen = size;
            }
            else if (type == 2)
            {
                if (size > MaxBlock) throw Bad("block is too large");
                ReadExactly(_block, 0, size);
                _pendLen = DecodeCompressedBlock(size);
            }
            else throw Bad("reserved block type");

            _totalOut += _pendLen;
            if (last)
            {
                _frameDone = true;
                if (_hasChecksum) ReadExactly(new byte[4], 0, 4);
                if (_contentSize >= 0 && _totalOut != _contentSize) throw Bad("the content size does not match");
            }
        }

        private int DecodeCompressedBlock(int size)
        {
            int p = 0;
            DecodeLiterals(ref p, size);

            // sequences
            if (p >= size) throw Bad("block ends early");
            int nSeq = _block[p++];
            if (nSeq >= 128)
            {
                if (nSeq == 255)
                {
                    if (p + 2 > size) throw Bad("block ends early");
                    nSeq = _block[p] + (_block[p + 1] << 8) + 0x7F00;
                    p += 2;
                }
                else
                {
                    if (p >= size) throw Bad("block ends early");
                    nSeq = ((nSeq - 128) << 8) + _block[p++];
                }
            }

            long start = _totalOut;       // history before this block
            int produced = 0;

            if (nSeq == 0)
            {
                for (int i = 0; i < _litLen; i++) { _ring[_wp] = _lits[i]; _wp = (_wp + 1) & _mask; }
                return _litLen;
            }

            if (p >= size) throw Bad("block ends early");
            int modes = _block[p++];
            if ((modes & 3) != 0) throw Bad("reserved bits set");
            _ll = ReadSeqTable((modes >> 6) & 3, _ll, ref p, size, 35, 9, LlDefault, ref _llFixed);
            _of = ReadSeqTable((modes >> 4) & 3, _of, ref p, size, 31, 8, OfDefault, ref _ofFixed);
            _ml = ReadSeqTable((modes >> 2) & 3, _ml, ref p, size, 52, 9, MlDefault, ref _mlFixed);

            Rev r = new Rev(_block, p, size - p);
            int sl = (int)r.Read(_ll.Al);
            int so = (int)r.Read(_of.Al);
            int sm = (int)r.Read(_ml.Al);

            int litPos = 0;
            for (int i = 0; i < nSeq; i++)
            {
                int ofCode = _of.Sym[so];
                int mlCode = _ml.Sym[sm];
                int llCode = _ll.Sym[sl];
                if (ofCode > 31 || mlCode > 52 || llCode > 35) throw Bad("invalid sequence code");

                long ofValue = (1L << ofCode) + r.Read(ofCode);
                int ml = MlBase[mlCode] + (int)r.Read(MlBits[mlCode]);
                int ll = LlBase[llCode] + (int)r.Read(LlBits[llCode]);

                long offset;
                if (ofValue > 3)
                {
                    offset = ofValue - 3;
                    _rep2 = _rep1; _rep1 = _rep0; _rep0 = offset;
                }
                else
                {
                    int idx = (int)ofValue;
                    if (ll == 0) idx++;
                    if (idx == 1) offset = _rep0;
                    else if (idx == 2) { offset = _rep1; _rep1 = _rep0; _rep0 = offset; }
                    else if (idx == 3) { offset = _rep2; _rep2 = _rep1; _rep1 = _rep0; _rep0 = offset; }
                    else
                    {
                        offset = _rep0 - 1;
                        if (offset <= 0) throw Bad("invalid repeated offset");
                        _rep2 = _rep1; _rep1 = _rep0; _rep0 = offset;
                    }
                }

                if (litPos + ll > _litLen) throw Bad("literals run out");
                for (int k = 0; k < ll; k++) { _ring[_wp] = _lits[litPos++]; _wp = (_wp + 1) & _mask; }
                produced += ll;

                if (offset > start + produced || offset > _ring.Length) throw Bad("match offset is out of range");
                int off = (int)offset;
                for (int k = 0; k < ml; k++)
                {
                    _ring[_wp] = _ring[(_wp - off) & _mask];
                    _wp = (_wp + 1) & _mask;
                }
                produced += ml;
                if (produced > MaxBlock) throw Bad("block is too large");

                if (i + 1 < nSeq)
                {
                    sl = _ll.Base[sl] + (int)r.Read(_ll.Nb[sl]);
                    sm = _ml.Base[sm] + (int)r.Read(_ml.Nb[sm]);
                    so = _of.Base[so] + (int)r.Read(_of.Nb[so]);
                }
            }
            if (r.Over > 0) throw Bad("sequence data ends early");

            int rest = _litLen - litPos;
            for (int k = 0; k < rest; k++) { _ring[_wp] = _lits[litPos++]; _wp = (_wp + 1) & _mask; }
            produced += rest;
            if (produced > MaxBlock) throw Bad("block is too large");
            return produced;
        }

        private Fse ReadSeqTable(int mode, Fse previous, ref int p, int size, int maxSym, int maxAl, short[] dflt, ref Fse fixedCache)
        {
            switch (mode)
            {
                case 0:
                    if (fixedCache == null) fixedCache = BuildFse(dflt, dflt.Length, maxAl == 8 ? 5 : 6);
                    return fixedCache;
                case 1:
                    if (p >= size) throw Bad("block ends early");
                    byte sym = _block[p++];
                    if (sym > maxSym) throw Bad("invalid symbol");
                    return RleFse(sym);
                case 2:
                {
                    Fwd f = new Fwd(_block, p, size);
                    short[] norm = new short[maxSym + 2];
                    int al;
                    int n = ReadNCount(f, norm, maxSym, maxAl, out al);
                    if (f.Overrun) throw Bad("table description ends early");
                    p += f.BytesUsed;
                    return BuildFse(norm, n, al);
                }
                default:
                    if (previous == null) throw Bad("repeated table without a previous one");
                    return previous;
            }
        }

        /// <summary>Reads a normalized FSE distribution; returns the number of symbols.</summary>
        private static int ReadNCount(Fwd f, short[] norm, int maxSym, int maxAl, out int accuracyLog)
        {
            int al = (int)f.Read(4) + 5;
            if (al > maxAl) throw Bad("accuracy log is too large");
            accuracyLog = al;
            int remaining = (1 << al) + 1;
            int threshold = 1 << al;
            int nbBits = al + 1;
            int sym = 0;
            bool previous0 = false;
            while (remaining > 1 && sym <= maxSym)
            {
                if (previous0)
                {
                    int n0 = sym;
                    while (f.Peek(16) == 0xFFFF) { n0 += 24; f.BitPos += 16; if (f.Overrun) throw Bad("table description ends early"); }
                    while (f.Peek(2) == 3) { n0 += 3; f.BitPos += 2; }
                    n0 += (int)f.Read(2);
                    if (n0 > maxSym + 1) throw Bad("too many symbols");
                    while (sym < n0) norm[sym++] = 0;
                    if (sym > maxSym) break;
                }
                int max = (2 * threshold - 1) - remaining;
                int count;
                uint bits = f.Peek(nbBits);
                if ((int)(bits & (uint)(threshold - 1)) < max)
                {
                    count = (int)(bits & (uint)(threshold - 1));
                    f.BitPos += nbBits - 1;
                }
                else
                {
                    count = (int)(bits & (uint)(2 * threshold - 1));
                    if (count >= threshold) count -= max;
                    f.BitPos += nbBits;
                }
                count--;
                remaining -= count < 0 ? -count : count;
                norm[sym++] = (short)count;
                previous0 = count == 0;
                while (remaining < threshold) { nbBits--; threshold >>= 1; }
                if (f.Overrun) throw Bad("table description ends early");
            }
            if (remaining != 1) throw Bad("invalid table description");
            return sym;
        }

        // ------------------------------------------------------------------ literals

        private void DecodeLiterals(ref int p, int size)
        {
            if (p >= size) throw Bad("block ends early");
            int b0 = _block[p];
            int type = b0 & 3;
            int sf = (b0 >> 2) & 3;

            if (type == 0 || type == 1)
            {
                int regen;
                if (sf == 0 || sf == 2) { regen = b0 >> 3; p += 1; }
                else if (sf == 1)
                {
                    if (p + 2 > size) throw Bad("block ends early");
                    regen = (b0 >> 4) + (_block[p + 1] << 4);
                    p += 2;
                }
                else
                {
                    if (p + 3 > size) throw Bad("block ends early");
                    regen = (b0 >> 4) + (_block[p + 1] << 4) + (_block[p + 2] << 12);
                    p += 3;
                }
                if (regen > MaxBlock) throw Bad("literals are too large");
                if (type == 0)
                {
                    if (p + regen > size) throw Bad("block ends early");
                    Array.Copy(_block, p, _lits, 0, regen);
                    p += regen;
                }
                else
                {
                    if (p >= size) throw Bad("block ends early");
                    byte v = _block[p++];
                    for (int i = 0; i < regen; i++) _lits[i] = v;
                }
                _litLen = regen;
                return;
            }

            int regenSize, compSize, streams;
            if (sf == 0 || sf == 1)
            {
                if (p + 3 > size) throw Bad("block ends early");
                uint v = (uint)(_block[p] | (_block[p + 1] << 8) | (_block[p + 2] << 16));
                regenSize = (int)((v >> 4) & 0x3FF);
                compSize = (int)((v >> 14) & 0x3FF);
                streams = sf == 0 ? 1 : 4;
                p += 3;
            }
            else if (sf == 2)
            {
                if (p + 4 > size) throw Bad("block ends early");
                uint v = (uint)(_block[p] | (_block[p + 1] << 8) | (_block[p + 2] << 16)) | ((uint)_block[p + 3] << 24);
                regenSize = (int)((v >> 4) & 0x3FFF);
                compSize = (int)(v >> 18);
                streams = 4;
                p += 4;
            }
            else
            {
                if (p + 5 > size) throw Bad("block ends early");
                ulong v = (ulong)_block[p] | ((ulong)_block[p + 1] << 8) | ((ulong)_block[p + 2] << 16) | ((ulong)_block[p + 3] << 24) | ((ulong)_block[p + 4] << 32);
                regenSize = (int)((v >> 4) & 0x3FFFF);
                compSize = (int)(v >> 22);
                streams = 4;
                p += 5;
            }
            if (regenSize > MaxBlock) throw Bad("literals are too large");
            if (p + compSize > size) throw Bad("block ends early");
            int end = p + compSize;

            if (type == 2) _huf = ReadHuffmanTree(ref p, end);
            else if (_huf == null) throw Bad("treeless literals without a previous tree");

            if (streams == 1)
            {
                DecodeHufStream(_block, p, end - p, regenSize, 0);
            }
            else
            {
                if (p + 6 > end) throw Bad("literal streams end early");
                int s1 = _block[p] | (_block[p + 1] << 8);
                int s2 = _block[p + 2] | (_block[p + 3] << 8);
                int s3 = _block[p + 4] | (_block[p + 5] << 8);
                int q = p + 6;
                int s4 = end - q - s1 - s2 - s3;
                if (s4 <= 0) throw Bad("literal streams end early");
                int seg = (regenSize + 3) / 4;
                int last = regenSize - 3 * seg;
                if (last < 0) throw Bad("invalid literal sizes");
                DecodeHufStream(_block, q, s1, seg, 0);
                DecodeHufStream(_block, q + s1, s2, seg, seg);
                DecodeHufStream(_block, q + s1 + s2, s3, seg, 2 * seg);
                DecodeHufStream(_block, q + s1 + s2 + s3, s4, last, 3 * seg);
            }
            _litLen = regenSize;
            p = end;
        }

        private void DecodeHufStream(byte[] data, int start, int len, int count, int outPos)
        {
            if (count == 0) return;
            Rev r = new Rev(data, start, len);
            Huf h = _huf;
            int bits = h.Bits;
            for (int i = 0; i < count; i++)
            {
                int idx = r.Peek(bits);
                _lits[outPos + i] = h.Sym[idx];
                r.Skip(h.Nb[idx]);
            }
            if (r.Over > 0) throw Bad("literal data ends early");
        }

        private Huf ReadHuffmanTree(ref int p, int end)
        {
            if (p >= end) throw Bad("block ends early");
            int hb = _block[p++];
            byte[] weights = new byte[256];
            int nw;
            if (hb >= 128)
            {
                nw = hb - 127;
                int nbytes = (nw + 1) / 2;
                if (p + nbytes > end || nw > 255) throw Bad("block ends early");
                for (int i = 0; i < nw; i++)
                {
                    int b = _block[p + i / 2];
                    weights[i] = (byte)((i & 1) == 0 ? b >> 4 : b & 15);
                }
                p += nbytes;
            }
            else
            {
                int csize = hb;
                if (csize == 0 || p + csize > end) throw Bad("block ends early");
                Fwd f = new Fwd(_block, p, p + csize);
                short[] norm = new short[256];
                int al;
                int n = ReadNCount(f, norm, 255, 6, out al);
                if (f.Overrun) throw Bad("weight table ends early");
                Fse t = BuildFse(norm, n, al);
                int dataStart = p + f.BytesUsed;
                Rev r = new Rev(_block, dataStart, p + csize - dataStart);
                int s1 = (int)r.Read(al);
                int s2 = (int)r.Read(al);
                nw = 0;
                while (true)
                {
                    if (nw >= 255) throw Bad("too many weights");
                    weights[nw++] = t.Sym[s1];
                    s1 = t.Base[s1] + (int)r.Read(t.Nb[s1]);
                    if (r.Over > 0) { if (nw >= 255) throw Bad("too many weights"); weights[nw++] = t.Sym[s2]; break; }
                    if (nw >= 255) throw Bad("too many weights");
                    weights[nw++] = t.Sym[s2];
                    s2 = t.Base[s2] + (int)r.Read(t.Nb[s2]);
                    if (r.Over > 0) { if (nw >= 255) throw Bad("too many weights"); weights[nw++] = t.Sym[s1]; break; }
                }
                p += csize;
            }

            long sum = 0;
            for (int i = 0; i < nw; i++)
            {
                if (weights[i] > 12) throw Bad("invalid weight");
                if (weights[i] > 0) sum += 1L << (weights[i] - 1);
            }
            if (sum == 0) throw Bad("invalid weights");
            int maxBits = HighBit((uint)sum) + 1;
            if (maxBits > 12) throw Bad("Huffman table is too large");
            long rest = (1L << maxBits) - sum;
            if (rest <= 0 || (rest & (rest - 1)) != 0) throw Bad("invalid weights");
            weights[nw] = (byte)(HighBit((uint)rest) + 1);
            int nsym = nw + 1;

            int size = 1 << maxBits;
            Huf h = new Huf { Bits = maxBits, Sym = new byte[size], Nb = new byte[size] };
            int pos = 0;
            for (int w = 1; w <= maxBits; w++)
            {
                int span = 1 << (w - 1);
                for (int s = 0; s < nsym; s++)
                {
                    if (weights[s] != w) continue;
                    for (int k = 0; k < span; k++)
                    {
                        h.Sym[pos + k] = (byte)s;
                        h.Nb[pos + k] = (byte)(maxBits + 1 - w);
                    }
                    pos += span;
                }
            }
            if (pos != size) throw Bad("invalid Huffman table");
            return h;
        }

        // ------------------------------------------------------------------ Stream

        public override int Read(byte[] buffer, int offset, int count)
        {
            int done = 0;
            while (done < count)
            {
                if (_pendLen == 0)
                {
                    if (_frameDone) break;
                    DecodeNextBlock();
                    continue;
                }
                int n = Math.Min(_pendLen, count - done);
                for (int i = 0; i < n; i++)
                {
                    buffer[offset + done + i] = _ring[_pendStart];
                    _pendStart = (_pendStart + 1) & _mask;
                }
                _pendLen -= n;
                done += n;
            }
            return done;
        }

        /// <summary>Decodes the Zstandard frame at the current position to its end.</summary>
        public static bool Measure(Stream source, out long compressedSize, out long uncompressedSize, out uint crc)
        {
            compressedSize = uncompressedSize = 0;
            crc = 0;
            try
            {
                ZstdStream s = new ZstdStream(source);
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
