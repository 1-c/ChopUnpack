// ChopUnpack - Zero-temp in-place multi-format archive extractor
// Copyright (c) 2026 1-c - MIT License

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace ChopUnpack.Core
{
    /// <summary>A stream whose finished CRC-32 has to be transformed before it is compared with the archive's value.</summary>
    internal interface ICrcTransform
    {
        uint Transform(uint plainCrc);
    }

    /// <summary>
    /// Password handling for Store-mode RAR files whose data (not file names) is encrypted:
    /// RAR 5 (AES-256-CBC, PBKDF2-HMAC-SHA256) and RAR 3/4 (AES-128-CBC, SHA-1 based key derivation).
    /// </summary>
    internal static class RarCrypt
    {
        private const int MaxPasswordChars = 128;
        private static readonly Dictionary<string, byte[][]> Cache = new Dictionary<string, byte[][]>();

        public static Stream Open(ArchiveBlock b, Stream encrypted, string password)
        {
            if (string.IsNullOrEmpty(password)) throw new PasswordRequiredException();
            if (password.Length > MaxPasswordChars) password = password.Substring(0, MaxPasswordChars);

            if (b.RarEnc == 5)
            {
                byte[][] k = Rar5Keys(password, b.RarSalt, b.RarKdfLog2);
                if (b.RarCheck != null && b.RarCheck.Length == 12)
                {
                    byte[] fold = new byte[8];
                    for (int i = 0; i < 32; i++) fold[i & 7] ^= k[2][i];
                    byte[] sum;
                    using (SHA256 sha = SHA256.Create()) sum = sha.ComputeHash(b.RarCheck, 0, 8);
                    bool sumOk = sum[0] == b.RarCheck[8] && sum[1] == b.RarCheck[9] && sum[2] == b.RarCheck[10] && sum[3] == b.RarCheck[11];
                    if (sumOk)
                    {
                        bool same = true;
                        for (int i = 0; i < 8; i++) if (fold[i] != b.RarCheck[i]) same = false;
                        if (!same) throw new WrongPasswordException();
                    }
                }
                return new RarAesStream(encrypted, b.UnpLength, k[0], b.RarIv, b.RarTweaked ? k[1] : null);
            }

            byte[][] k3 = Rar3Keys(password, b.RarSalt);
            return new RarAesStream(encrypted, b.UnpLength, k3[0], k3[1], null);
        }

        // ------------------------------------------------------------------ RAR 5

        /// <summary>Returns { AES key, checksum key, password-check value }, all 32 bytes.</summary>
        internal static byte[][] Rar5Keys(string password, byte[] salt, int log2Count)
        {
            string ck = "5|" + password + "|" + Convert.ToBase64String(salt) + "|" + log2Count;
            lock (Cache)
            {
                byte[][] hit;
                if (Cache.TryGetValue(ck, out hit)) return hit;
            }

            byte[] pw = Encoding.UTF8.GetBytes(password);
            long count = 1L << log2Count;
            byte[] key, v1, v2;
            using (HMACSHA256 hmac = new HMACSHA256(pw))
            {
                byte[] saltData = new byte[salt.Length + 4];
                Array.Copy(salt, saltData, salt.Length);
                saltData[saltData.Length - 1] = 1;
                byte[] u = hmac.ComputeHash(saltData);
                byte[] fn = (byte[])u.Clone();
                long[] steps = { count - 1, 16, 16 };
                byte[][] outv = new byte[3][];
                for (int s = 0; s < 3; s++)
                {
                    for (long j = 0; j < steps[s]; j++)
                    {
                        u = hmac.ComputeHash(u);
                        for (int i = 0; i < 32; i++) fn[i] ^= u[i];
                    }
                    outv[s] = (byte[])fn.Clone();
                }
                key = outv[0]; v1 = outv[1]; v2 = outv[2];
            }

            byte[][] res = { key, v1, v2 };
            lock (Cache) { if (Cache.Count > 64) Cache.Clear(); Cache[ck] = res; }
            return res;
        }

        /// <summary>RAR 5 "tweaked" checksums: the stored CRC-32 is a keyed digest of the real one.</summary>
        internal static uint TweakCrc(uint crc, byte[] hashKey)
        {
            byte[] raw = { (byte)crc, (byte)(crc >> 8), (byte)(crc >> 16), (byte)(crc >> 24) };
            byte[] d;
            using (HMACSHA256 h = new HMACSHA256(hashKey)) d = h.ComputeHash(raw);
            uint r = 0;
            for (int i = 0; i < 32; i++) r ^= (uint)d[i] << ((i & 3) * 8);
            return r;
        }

        // ------------------------------------------------------------------ RAR 3 / 4

        /// <summary>Returns { AES key (16 bytes), IV (16 bytes) }.</summary>
        internal static byte[][] Rar3Keys(string password, byte[] salt)
        {
            string ck = "3|" + password + "|" + (salt == null ? "" : Convert.ToBase64String(salt));
            lock (Cache)
            {
                byte[][] hit;
                if (Cache.TryGetValue(ck, out hit)) return hit;
            }

            byte[] pw = Encoding.Unicode.GetBytes(password);
            int saltLen = salt == null ? 0 : salt.Length;
            byte[] seed = new byte[pw.Length + saltLen];
            Array.Copy(pw, seed, pw.Length);
            if (saltLen > 0) Array.Copy(salt, 0, seed, pw.Length, saltLen);

            Sha1 sha = new Sha1();
            byte[] iv = new byte[16];
            byte[] num = new byte[3];
            const int rounds = 0x40000;
            for (int i = 0; i < rounds; i++)
            {
                sha.UpdateRar29(seed, 0, seed.Length);
                num[0] = (byte)i; num[1] = (byte)(i >> 8); num[2] = (byte)(i >> 16);
                sha.Update(num, 0, 3);
                if (i % (rounds / 16) == 0)
                {
                    byte[] peek = sha.PeekDigest();
                    iv[i / (rounds / 16)] = peek[19];
                }
            }
            byte[] dig = sha.PeekDigest();
            byte[] key = new byte[16];
            for (int w = 0; w < 4; w++)
                for (int j = 0; j < 4; j++)
                    key[w * 4 + j] = dig[w * 4 + (3 - j)]; // each 32-bit word, least significant byte first

            byte[][] res = { key, iv };
            lock (Cache) { if (Cache.Count > 64) Cache.Clear(); Cache[ck] = res; }
            return res;
        }
    }

    /// <summary>SHA-1 with a copyable state, plus the in-place buffer quirk RAR 3 has in its key derivation.</summary>
    internal sealed class Sha1
    {
        private readonly uint[] _h = { 0x67452301, 0xEFCDAB89, 0x98BADCFE, 0x10325476, 0xC3D2E1F0 };
        private readonly byte[] _buf = new byte[64];
        private readonly uint[] _w = new uint[16];
        private long _count;

        public void Update(byte[] data, int off, int len) { Process(data, off, len, false); }

        /// <summary>Like Update, but writes the message schedule back over full blocks of <paramref name="data"/> (RAR 3 does this).</summary>
        public void UpdateRar29(byte[] data, int off, int len) { Process(data, off, len, true); }

        private void Process(byte[] data, int off, int len, bool rar29)
        {
            int j = (int)(_count & 63);
            _count += len;
            int i;
            if (j + len > 63)
            {
                i = 64 - j;
                Buffer.BlockCopy(data, off, _buf, j, i);
                Transform(_buf, 0, false);
                for (; i + 63 < len; i += 64)
                    Transform(data, off + i, rar29);
                j = 0;
            }
            else i = 0;
            if (len > i) Buffer.BlockCopy(data, off + i, _buf, j, len - i);
        }

        public byte[] PeekDigest()
        {
            Sha1 c = new Sha1();
            Array.Copy(_h, c._h, 5);
            Buffer.BlockCopy(_buf, 0, c._buf, 0, 64);
            c._count = _count;
            long bits = c._count * 8;
            int j = (int)(c._count & 63);
            byte[] pad = new byte[(j < 56 ? 56 - j : 120 - j) + 8];
            pad[0] = 0x80;
            for (int k = 0; k < 8; k++) pad[pad.Length - 1 - k] = (byte)(bits >> (8 * k));
            c.Process(pad, 0, pad.Length, false);
            byte[] r = new byte[20];
            for (int k = 0; k < 5; k++)
            {
                r[k * 4] = (byte)(c._h[k] >> 24); r[k * 4 + 1] = (byte)(c._h[k] >> 16);
                r[k * 4 + 2] = (byte)(c._h[k] >> 8); r[k * 4 + 3] = (byte)c._h[k];
            }
            return r;
        }

        private static uint Rol(uint v, int n) { return (v << n) | (v >> (32 - n)); }

        private void Transform(byte[] blk, int off, bool writeBack)
        {
            uint[] w = _w;
            for (int i = 0; i < 16; i++)
                w[i] = (uint)(blk[off + i * 4] << 24 | blk[off + i * 4 + 1] << 16 | blk[off + i * 4 + 2] << 8 | blk[off + i * 4 + 3]);
            uint a = _h[0], b = _h[1], c = _h[2], d = _h[3], e = _h[4];
            for (int t = 0; t < 80; t++)
            {
                if (t >= 16) w[t & 15] = Rol(w[(t - 3) & 15] ^ w[(t - 8) & 15] ^ w[(t - 14) & 15] ^ w[t & 15], 1);
                uint f, k;
                if (t < 20) { f = (b & c) | (~b & d); k = 0x5A827999; }
                else if (t < 40) { f = b ^ c ^ d; k = 0x6ED9EBA1; }
                else if (t < 60) { f = (b & c) | (b & d) | (c & d); k = 0x8F1BBCDC; }
                else { f = b ^ c ^ d; k = 0xCA62C1D6; }
                uint tmp = Rol(a, 5) + f + e + k + w[t & 15];
                e = d; d = c; c = Rol(b, 30); b = a; a = tmp;
            }
            _h[0] += a; _h[1] += b; _h[2] += c; _h[3] += d; _h[4] += e;
            if (writeBack)
                for (int i = 0; i < 16; i++)
                {
                    blk[off + i * 4] = (byte)w[i]; blk[off + i * 4 + 1] = (byte)(w[i] >> 8);
                    blk[off + i * 4 + 2] = (byte)(w[i] >> 16); blk[off + i * 4 + 3] = (byte)(w[i] >> 24);
                }
        }
    }

    /// <summary>AES-CBC decryption of a RAR entry's data; stops after the real (unpadded) length.</summary>
    internal sealed class RarAesStream : Stream, IEntryVerifier, ICrcTransform
    {
        private readonly Stream _src;
        private readonly Aes _aes;
        private readonly ICryptoTransform _dec;
        private readonly byte[] _hashKey;
        private readonly byte[] _in = new byte[1 << 16];
        private readonly byte[] _out = new byte[1 << 16];
        private readonly byte[] _prev = new byte[16];
        private int _outPos, _outLen;
        private long _left;

        public RarAesStream(Stream encrypted, long plainLength, byte[] key, byte[] iv, byte[] hashKey)
        {
            _src = encrypted;
            _left = plainLength;
            _hashKey = hashKey;
            Array.Copy(iv, _prev, 16);
            _aes = Aes.Create();
            _aes.Mode = CipherMode.ECB;
            _aes.Padding = PaddingMode.None;
            _aes.Key = key;
            _dec = _aes.CreateDecryptor();
        }

        public void Verify() { }

        public uint Transform(uint plainCrc)
        {
            return _hashKey == null ? plainCrc : RarCrypt.TweakCrc(plainCrc, _hashKey);
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_left <= 0 || count <= 0) return 0;
            if (_outPos >= _outLen && !Refill()) return 0;
            int n = Math.Min(Math.Min(count, _outLen - _outPos), (int)Math.Min(_left, int.MaxValue));
            Buffer.BlockCopy(_out, _outPos, buffer, offset, n);
            _outPos += n;
            _left -= n;
            return n;
        }

        private bool Refill()
        {
            int got = 0;
            while (got < _in.Length)
            {
                int n = _src.Read(_in, got, _in.Length - got);
                if (n <= 0) break;
                got += n;
            }
            if (got == 0) return false;
            if ((got & 15) != 0) throw new ChopException("The encrypted data of this RAR entry is cut off or damaged.");
            _dec.TransformBlock(_in, 0, got, _out, 0);
            for (int i = 0; i < 16; i++) _out[i] ^= _prev[i];
            for (int i = 16; i < got; i++) _out[i] ^= _in[i - 16];
            Array.Copy(_in, got - 16, _prev, 0, 16);
            _outPos = 0;
            _outLen = got;
            return true;
        }

        public override bool CanRead { get { return true; } }
        public override bool CanSeek { get { return false; } }
        public override bool CanWrite { get { return false; } }
        public override long Length { get { throw new NotSupportedException(); } }
        public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
        public override void SetLength(long value) { throw new NotSupportedException(); }
        public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _dec.Dispose();
                _aes.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
