// ChopUnpack - Zero-temp in-place multi-format archive extractor
// Copyright (c) 2026 1-c - MIT License

using System;
using System.IO;

namespace ChopUnpack.Core
{
    /// <summary>
    /// An LZMA decoder for ZIP entries (method 14): a 4-byte ZIP header, 5 property bytes, then a raw LZMA stream
    /// that either has an end marker or is cut off at the entry's known uncompressed size.
    /// </summary>
    internal sealed class LzmaStream : Stream
    {
        private const int ProbInit = 1024;
        private const int MaxWindow = 512 * 1024 * 1024;

        private readonly Stream _src;
        private readonly long _knownSize;       // -1 when the size is not known (the stream must then end with a marker)
        private readonly byte[] _ib = new byte[1 << 16];
        private int _ip, _il;
        private long _pulled;

        private bool _started, _done;
        private uint _range, _code;

        private int _lc, _lp, _pb;
        private int _dictSize;
        private byte[] _win;
        private int _winMask, _wp;
        private long _totalOut;

        private ushort[] _isMatch, _isRep, _isRepG0, _isRepG1, _isRepG2, _isRep0Long;
        private ushort[] _posSlot, _posDec, _align, _lit;
        private ushort[] _lenChoice = new ushort[2], _lenLow, _lenMid, _lenHigh;
        private ushort[] _repChoice = new ushort[2], _repLow, _repMid, _repHigh;

        private int _state;
        private uint _rep0, _rep1, _rep2, _rep3;
        private int _pLen;

        public LzmaStream(Stream source, long knownUncompressedSize)
        {
            _src = source;
            _knownSize = knownUncompressedSize;
        }

        public long TotalOut { get { return _totalOut; } }
        public bool Finished { get { return _done && _pLen == 0; } }
        public bool HitEndMarker { get; private set; }
        public long BytesConsumed { get { return _pulled; } }

        private static Exception Bad(string what) { return new InvalidDataException("LZMA: " + what); }

        private int NextByte()
        {
            if (_ip == _il)
            {
                _il = _src.Read(_ib, 0, _ib.Length);
                _ip = 0;
                if (_il <= 0) { _il = 0; throw Bad("the data ends early"); }
            }
            _pulled++;
            return _ib[_ip++];
        }

        private void Init()
        {
            NextByte();                       // ZIP: major version
            NextByte();                       // ZIP: minor version
            int propsSize = NextByte() | (NextByte() << 8);
            if (propsSize < 5) throw Bad("invalid properties");
            int d = NextByte();
            if (d >= 9 * 5 * 5) throw Bad("invalid properties");
            _lc = d % 9; d /= 9;
            _lp = d % 5;
            _pb = d / 5;
            uint dict = 0;
            for (int i = 0; i < 4; i++) dict |= (uint)NextByte() << (8 * i);
            for (int i = 5; i < propsSize; i++) NextByte();
            if (dict < 4096) dict = 4096;

            long want = dict;
            if (_knownSize >= 0 && _knownSize < want) want = Math.Max(_knownSize, 4096);
            if (want > MaxWindow) throw new ChopException("This LZMA entry needs a " + Fmt.Bytes(want) + " dictionary, which is more than ChopUnpack will allocate.");
            int size = 1;
            while (size < want) size <<= 1;
            _win = new byte[size];
            _winMask = size - 1;
            _dictSize = (int)Math.Min(dict, (uint)int.MaxValue);

            _isMatch = NewProbs(12 << 4);
            _isRep = NewProbs(12);
            _isRepG0 = NewProbs(12);
            _isRepG1 = NewProbs(12);
            _isRepG2 = NewProbs(12);
            _isRep0Long = NewProbs(12 << 4);
            _posSlot = NewProbs(4 << 6);
            _posDec = NewProbs(115);
            _align = NewProbs(16);
            _lit = NewProbs(0x300 << (_lc + _lp));
            _lenChoice = NewProbs(2); _lenLow = NewProbs(16 << 3); _lenMid = NewProbs(16 << 3); _lenHigh = NewProbs(256);
            _repChoice = NewProbs(2); _repLow = NewProbs(16 << 3); _repMid = NewProbs(16 << 3); _repHigh = NewProbs(256);

            if (NextByte() != 0) throw Bad("invalid range coder start");
            _range = 0xFFFFFFFFu;
            _code = 0;
            for (int i = 0; i < 4; i++) _code = (_code << 8) | (uint)NextByte();
            if (_code == _range) throw Bad("invalid range coder start");
        }

        private static ushort[] NewProbs(int n)
        {
            ushort[] p = new ushort[n];
            for (int i = 0; i < n; i++) p[i] = ProbInit;
            return p;
        }

        private int Bit(ushort[] probs, int i)
        {
            uint p = probs[i];
            uint bound = (_range >> 11) * p;
            int bit;
            if (_code < bound)
            {
                _range = bound;
                probs[i] = (ushort)(p + ((2048 - p) >> 5));
                bit = 0;
            }
            else
            {
                _range -= bound;
                _code -= bound;
                probs[i] = (ushort)(p - (p >> 5));
                bit = 1;
            }
            if (_range < (1u << 24))
            {
                _range <<= 8;
                _code = (_code << 8) | (uint)NextByte();
            }
            return bit;
        }

        private uint Direct(int n)
        {
            uint res = 0;
            for (int i = 0; i < n; i++)
            {
                _range >>= 1;
                _code -= _range;
                uint t = 0u - (_code >> 31);
                _code += _range & t;
                if (_code == _range) throw Bad("corrupt data");
                if (_range < (1u << 24))
                {
                    _range <<= 8;
                    _code = (_code << 8) | (uint)NextByte();
                }
                res = (res << 1) + t + 1;
            }
            return res;
        }

        private int Tree(ushort[] probs, int off, int bits)
        {
            int m = 1;
            for (int i = 0; i < bits; i++) m = (m << 1) + Bit(probs, off + m);
            return m - (1 << bits);
        }

        private int TreeReverse(ushort[] probs, int off, int bits)
        {
            int m = 1, sym = 0;
            for (int i = 0; i < bits; i++)
            {
                int b = Bit(probs, off + m);
                m = (m << 1) + b;
                sym |= b << i;
            }
            return sym;
        }

        private int DecodeLen(ushort[] choice, ushort[] low, ushort[] mid, ushort[] high, int posState)
        {
            if (Bit(choice, 0) == 0) return Tree(low, posState << 3, 3);
            if (Bit(choice, 1) == 0) return 8 + Tree(mid, posState << 3, 3);
            return 16 + Tree(high, 0, 8);
        }

        private byte ByteAt(uint distance)
        {
            return _win[(_wp - (int)distance - 1) & _winMask];
        }

        private void Put(byte b, byte[] buffer, int pos)
        {
            _win[_wp] = b;
            _wp = (_wp + 1) & _winMask;
            buffer[pos] = b;
            _totalOut++;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (!_started)
            {
                _started = true;
                Init();
            }

            int done = 0;
            while (done < count)
            {
                if (_pLen > 0)
                {
                    int n = Math.Min(_pLen, count - done);
                    for (int i = 0; i < n; i++) Put(ByteAt(_rep0), buffer, offset + done++);
                    _pLen -= n;
                    continue;
                }
                if (_done) break;
                if (_knownSize >= 0 && _totalOut >= _knownSize) { _done = true; break; }

                int posState = (int)_totalOut & ((1 << _pb) - 1);
                if (Bit(_isMatch, (_state << 4) + posState) == 0)
                {
                    int prev = _totalOut > 0 ? ByteAt(0) : 0;
                    int litState = (((int)_totalOut & ((1 << _lp) - 1)) << _lc) + (prev >> (8 - _lc));
                    int off = 0x300 * litState;
                    int symbol = 1;
                    if (_state >= 7)
                    {
                        int matchByte = ByteAt(_rep0);
                        do
                        {
                            int matchBit = (matchByte >> 7) & 1;
                            matchByte <<= 1;
                            int bit = Bit(_lit, off + ((1 + matchBit) << 8) + symbol);
                            symbol = (symbol << 1) | bit;
                            if (matchBit != bit) break;
                        } while (symbol < 0x100);
                    }
                    while (symbol < 0x100) symbol = (symbol << 1) | Bit(_lit, off + symbol);
                    Put((byte)(symbol - 0x100), buffer, offset + done++);
                    _state = _state < 4 ? 0 : (_state < 10 ? _state - 3 : _state - 6);
                    continue;
                }

                int len;
                if (Bit(_isRep, _state) == 0)
                {
                    _rep3 = _rep2; _rep2 = _rep1; _rep1 = _rep0;
                    len = DecodeLen(_lenChoice, _lenLow, _lenMid, _lenHigh, posState);
                    _state = _state < 7 ? 7 : 10;

                    int lenState = len < 3 ? len : 3;
                    int slot = Tree(_posSlot, lenState << 6, 6);
                    uint dist;
                    if (slot < 4) dist = (uint)slot;
                    else
                    {
                        int direct = (slot >> 1) - 1;
                        dist = (uint)((2 | (slot & 1)) << direct);
                        if (slot < 14) dist += (uint)TreeReverse(_posDec, (int)(dist - (uint)slot), direct);
                        else
                        {
                            dist += Direct(direct - 4) << 4;
                            dist += (uint)TreeReverse(_align, 0, 4);
                        }
                    }
                    _rep0 = dist;
                    if (_rep0 == 0xFFFFFFFFu)
                    {
                        HitEndMarker = true;
                        _done = true;
                        break;
                    }
                }
                else
                {
                    if (_totalOut == 0) throw Bad("corrupt data");
                    if (Bit(_isRepG0, _state) == 0)
                    {
                        if (Bit(_isRep0Long, (_state << 4) + posState) == 0)
                        {
                            if (_rep0 >= _totalOut || _rep0 >= (uint)_win.Length) throw Bad("corrupt data");
                            _state = _state < 7 ? 9 : 11;
                            Put(ByteAt(_rep0), buffer, offset + done++);
                            continue;
                        }
                    }
                    else
                    {
                        uint dist;
                        if (Bit(_isRepG1, _state) == 0) dist = _rep1;
                        else
                        {
                            if (Bit(_isRepG2, _state) == 0) dist = _rep2;
                            else { dist = _rep3; _rep3 = _rep2; }
                            _rep2 = _rep1;
                        }
                        _rep1 = _rep0;
                        _rep0 = dist;
                    }
                    len = DecodeLen(_repChoice, _repLow, _repMid, _repHigh, posState);
                    _state = _state < 7 ? 8 : 11;
                }
                len += 2;
                if (_rep0 >= _totalOut || _rep0 >= (uint)_win.Length) throw Bad("corrupt data");
                _pLen = len;
            }
            return done;
        }

        /// <summary>Decodes an LZMA entry that ends with an end marker, to find where it ends.</summary>
        public static bool Measure(Stream source, out long compressedSize, out long uncompressedSize, out uint crc)
        {
            compressedSize = uncompressedSize = 0;
            crc = 0;
            try
            {
                LzmaStream s = new LzmaStream(source, -1);
                byte[] buf = new byte[1 << 16];
                uint c = Crc32.Seed;
                while (true)
                {
                    int n = s.Read(buf, 0, buf.Length);
                    if (n <= 0) break;
                    c = Crc32.Update(c, buf, 0, n);
                }
                if (!s.Finished || !s.HitEndMarker) return false;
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
