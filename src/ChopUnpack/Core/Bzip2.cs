// ChopUnpack - Zero-temp in-place multi-format archive extractor
// Copyright (c) 2026 1-c - MIT License

using System;
using System.IO;

namespace ChopUnpack.Core
{
    /// <summary>
    /// A bzip2 decoder (ZIP method 12). It checks every block's CRC and the stream CRC, and reports exactly
    /// how many compressed bytes it consumed, which is needed to cut stream-written ZIPs apart safely.
    /// </summary>
    internal sealed class Bzip2Stream : Stream
    {
        private static readonly uint[] CrcTable = BuildCrcTable();

        private static uint[] BuildCrcTable()
        {
            uint[] t = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i << 24;
                for (int k = 0; k < 8; k++) c = (c & 0x80000000u) != 0 ? (c << 1) ^ 0x04C11DB7u : c << 1;
                t[i] = c;
            }
            return t;
        }

        private readonly Stream _src;
        private readonly byte[] _ib = new byte[1 << 16];
        private int _ip, _il;
        private long _pulled;
        private ulong _bb;
        private int _bc;

        private int _blockMax;           // 100000 * level
        private int[] _tt;
        private bool _started, _done;

        // current block output state
        private int _left;               // symbols of the BWT block still to emit
        private int _tPos;
        private int _runCh = -1, _runLen;
        private int _repeatLeft, _repByte;
        private uint _blockCrc, _storedBlockCrc, _combined;

        public Bzip2Stream(Stream source)
        {
            _src = source;
        }

        public long TotalOut { get; private set; }
        public bool Finished { get { return _done; } }
        public long BytesConsumed { get { return _pulled - (_bc >> 3); } }

        private static Exception Bad(string what) { return new InvalidDataException("bzip2: " + what); }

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
                _bb = (_bb << 8) | _ib[_ip++];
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
                if (_bc < n) throw Bad("the data ends early");
            }
            int v = (int)((_bb >> (_bc - n)) & ((1UL << n) - 1));
            _bc -= n;
            return v;
        }

        private int Bit() { return Bits(1); }

        private sealed class Table
        {
            public int Min, Max;
            public readonly int[] Limit = new int[22];
            public readonly int[] Base = new int[22];
            public readonly int[] Perm = new int[258];

            public Table(byte[] len, int n)
            {
                Min = 32; Max = 0;
                for (int i = 0; i < n; i++)
                {
                    if (len[i] > Max) Max = len[i];
                    if (len[i] < Min) Min = len[i];
                }
                int pp = 0;
                for (int l = Min; l <= Max; l++)
                    for (int i = 0; i < n; i++)
                        if (len[i] == l) Perm[pp++] = i;
                int[] cnt = new int[23];
                for (int i = 0; i < n; i++) cnt[len[i] + 1]++;
                for (int i = 1; i < 23; i++) cnt[i] += cnt[i - 1];
                int code = 0, index = 0;
                for (int l = Min; l <= Max; l++)
                {
                    int count = cnt[l + 1] - cnt[l];
                    Base[l] = code - index;
                    Limit[l] = code + count - 1;
                    code = (code + count) << 1;
                    index += count;
                }
            }
        }

        // ---------------------------------------------------------------- block decoding

        private bool ReadBlockHeader()
        {
            // 48-bit magic: block (0x314159265359) or end of stream (0x177245385090)
            long hi = Bits(24);
            long lo = Bits(24);
            long magic = (hi << 24) | lo;
            if (magic == 0x177245385090L)
            {
                uint stored = (uint)Bits(16) << 16;
                stored |= (uint)Bits(16);
                if (stored != _combined) throw Bad("the stream CRC does not match");
                int drop = _bc & 7;      // padding to a byte boundary
                _bc -= drop;
                _done = true;
                return false;
            }
            if (magic != 0x314159265359L) throw Bad("not a valid block header");

            uint sc = (uint)Bits(16) << 16;
            sc |= (uint)Bits(16);
            _storedBlockCrc = sc;
            if (Bit() != 0) throw Bad("randomised blocks are not supported");
            int origPtr = Bits(24);

            // symbol map
            int used16 = Bits(16);
            byte[] seqToUnseq = new byte[256];
            int nInUse = 0;
            for (int i = 0; i < 16; i++)
            {
                if ((used16 & (0x8000 >> i)) == 0) continue;
                int u = Bits(16);
                for (int j = 0; j < 16; j++)
                    if ((u & (0x8000 >> j)) != 0) seqToUnseq[nInUse++] = (byte)(i * 16 + j);
            }
            if (nInUse == 0) throw Bad("empty symbol map");
            int alphaSize = nInUse + 2;

            int nGroups = Bits(3);
            if (nGroups < 2 || nGroups > 6) throw Bad("invalid table count");
            int nSelectors = Bits(15);
            if (nSelectors < 1) throw Bad("invalid selector count");
            byte[] selectors = new byte[nSelectors];
            byte[] mtf = new byte[6];
            for (int i = 0; i < nGroups; i++) mtf[i] = (byte)i;
            for (int i = 0; i < nSelectors; i++)
            {
                int j = 0;
                while (Bit() == 1)
                {
                    j++;
                    if (j >= nGroups) throw Bad("invalid selector");
                }
                byte v = mtf[j];
                for (; j > 0; j--) mtf[j] = mtf[j - 1];
                mtf[0] = v;
                selectors[i] = v;
            }

            Table[] tables = new Table[nGroups];
            for (int t = 0; t < nGroups; t++)
            {
                byte[] len = new byte[258];
                int curr = Bits(5);
                for (int i = 0; i < alphaSize; i++)
                {
                    while (true)
                    {
                        if (curr < 1 || curr > 20) throw Bad("invalid code length");
                        if (Bit() == 0) break;
                        if (Bit() == 0) curr++; else curr--;
                    }
                    len[i] = (byte)curr;
                }
                tables[t] = new Table(len, alphaSize);
            }

            // MTF + RLE2 decode into tt (low 8 bits = byte)
            if (_tt == null || _tt.Length < _blockMax) _tt = new int[_blockMax];
            int[] tt = _tt;
            int[] unzftab = new int[256];
            byte[] mtfList = new byte[256];
            for (int i = 0; i < 256; i++) mtfList[i] = (byte)i;
            int nblock = 0;
            int eob = nInUse + 1;
            int groupNo = -1, groupPos = 0;
            Table cur = null;
            int runLen = 0, runBit = 1;
            while (true)
            {
                if (groupPos == 0)
                {
                    groupNo++;
                    if (groupNo >= nSelectors) throw Bad("ran out of selectors");
                    groupPos = 50;
                    cur = tables[selectors[groupNo]];
                }
                groupPos--;
                int zn = cur.Min;
                int zvec = Bits(zn);
                while (zvec > cur.Limit[zn])
                {
                    zn++;
                    if (zn > cur.Max) throw Bad("invalid Huffman code");
                    zvec = (zvec << 1) | Bit();
                }
                int idx = zvec - cur.Base[zn];
                if (idx < 0 || idx >= 258) throw Bad("invalid Huffman code");
                int sym = cur.Perm[idx];

                if (sym <= 1)
                {
                    // RUNA / RUNB
                    runLen += runBit << sym;
                    runBit <<= 1;
                    if (runLen > _blockMax) throw Bad("run is too long");
                    continue;
                }
                if (runLen > 0)
                {
                    if (nblock + runLen > _blockMax) throw Bad("block is too large");
                    byte ch = seqToUnseq[mtfList[0]];
                    unzftab[ch] += runLen;
                    for (int k = 0; k < runLen; k++) tt[nblock++] = ch;
                    runLen = 0;
                    runBit = 1;
                }
                if (sym == eob) break;
                if (nblock >= _blockMax) throw Bad("block is too large");
                int pos = sym - 1;
                byte m = mtfList[pos];
                Array.Copy(mtfList, 0, mtfList, 1, pos);
                mtfList[0] = m;
                byte outCh = seqToUnseq[m];
                unzftab[outCh]++;
                tt[nblock++] = outCh;
            }
            if (origPtr >= nblock && nblock > 0) throw Bad("invalid start pointer");
            if (nblock == 0) throw Bad("empty block");

            // inverse BWT
            int[] cftab = new int[257];
            for (int i = 0; i < 256; i++) cftab[i + 1] = cftab[i] + unzftab[i];
            for (int i = 0; i < nblock; i++)
            {
                int ch = tt[i] & 0xFF;
                tt[cftab[ch]++] |= i << 8;
            }
            _tPos = tt[origPtr] >> 8;
            _left = nblock;
            _runCh = -1;
            _runLen = 0;
            _repeatLeft = 0;
            _blockCrc = 0xFFFFFFFFu;
            return true;
        }

        private void FinishBlock()
        {
            uint crc = ~_blockCrc;
            if (crc != _storedBlockCrc) throw Bad("a block CRC does not match");
            _combined = ((_combined << 1) | (_combined >> 31)) ^ crc;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (!_started)
            {
                _started = true;
                if (Bits(8) != 'B' || Bits(8) != 'Z' || Bits(8) != 'h') throw Bad("missing header");
                int level = Bits(8) - '0';
                if (level < 1 || level > 9) throw Bad("invalid block size");
                _blockMax = level * 100000;
                if (!ReadBlockHeader()) return 0;
            }

            int done = 0;
            uint crc = _blockCrc;
            while (done < count)
            {
                if (_repeatLeft > 0)
                {
                    byte rb = (byte)_repByte;
                    buffer[offset + done++] = rb;
                    crc = (crc << 8) ^ CrcTable[(crc >> 24) ^ rb];
                    _repeatLeft--;
                    continue;
                }
                if (_left == 0)
                {
                    _blockCrc = crc;
                    FinishBlock();
                    if (_done) break;
                    if (!ReadBlockHeader()) break;
                    crc = _blockCrc;
                    continue;
                }
                int e = _tt[_tPos];
                int ch = e & 0xFF;
                _tPos = e >> 8;
                _left--;
                if (_runLen == 4)
                {
                    _repeatLeft = ch;
                    _runLen = 0;
                    _runCh = -1;
                    continue;
                }
                if (ch == _runCh) _runLen++;
                else { _runCh = ch; _runLen = 1; }
                _repByte = ch;
                buffer[offset + done++] = (byte)ch;
                crc = (crc << 8) ^ CrcTable[(crc >> 24) ^ (uint)ch];
            }
            _blockCrc = crc;
            TotalOut += done;
            return done;
        }

        /// <summary>Decodes the bzip2 stream at the current position to its end (used to find where a stream-written entry ends).</summary>
        public static bool Measure(Stream source, out long compressedSize, out long uncompressedSize, out uint crc)
        {
            compressedSize = uncompressedSize = 0;
            crc = 0;
            try
            {
                Bzip2Stream s = new Bzip2Stream(source);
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
