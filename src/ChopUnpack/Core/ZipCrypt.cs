// ChopUnpack - Zero-temp in-place multi-format archive extractor
// Copyright (c) 2026 1-c - MIT License

using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace ChopUnpack.Core
{
    /// <summary>A decrypting stream that has something to check once all of the entry has been read.</summary>
    internal interface IEntryVerifier
    {
        /// <summary>Finishes reading the entry and throws when its authentication code does not match.</summary>
        void Verify();
    }

    /// <summary>Password handling for ZIP entries: traditional ZipCrypto and WinZip AES (AE-1 / AE-2).</summary>
    internal static class ZipCrypt
    {
        public const int AesMacLength = 10;

        public static int AesSaltLength(int strength)
        {
            switch (strength) { case 1: return 8; case 2: return 12; case 3: return 16; default: throw new ChopException("Unsupported AES strength in this ZIP archive."); }
        }

        public static int AesKeyLength(int strength)
        {
            switch (strength) { case 1: return 16; case 2: return 24; case 3: return 32; default: throw new ChopException("Unsupported AES strength in this ZIP archive."); }
        }

        /// <summary>Bytes that encryption adds around an entry's data.</summary>
        public static long Overhead(int encMode, int aesStrength)
        {
            if (encMode == 1) return 12;
            if (encMode == 2) return AesSaltLength(aesStrength) + 2 + AesMacLength;
            return 0;
        }

        public static Stream Open(ArchiveBlock b, Stream encrypted, string password, out IEntryVerifier verifier)
        {
            verifier = null;
            if (string.IsNullOrEmpty(password)) throw new PasswordRequiredException();
            byte[] pw = Encoding.UTF8.GetBytes(password);
            if (b.EncMode == 1)
                return new ZipCryptoStream(encrypted, pw, (byte)(b.Crc >> 24), (byte)(b.DosTime >> 8));
            AesZipStream a = new AesZipStream(encrypted, b.DataLength, pw, b.AesStrength);
            verifier = a;
            return a;
        }
    }

    internal sealed class ZipCryptoStream : Stream
    {
        private static readonly uint[] T = Table();

        private static uint[] Table()
        {
            uint[] t = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? (c >> 1) ^ 0xEDB88320u : c >> 1;
                t[i] = c;
            }
            return t;
        }

        private readonly Stream _src;
        private uint _k0 = 0x12345678, _k1 = 0x23456789, _k2 = 0x34567890;

        public ZipCryptoStream(Stream source, byte[] password, byte checkFromCrc, byte checkFromTime)
        {
            _src = source;
            foreach (byte p in password) Update(p);
            byte[] header = new byte[12];
            int got = 0;
            while (got < 12)
            {
                int n = _src.Read(header, got, 12 - got);
                if (n <= 0) throw new ChopException("The encrypted data of this entry is too short.");
                got += n;
            }
            for (int i = 0; i < 12; i++) header[i] = Decrypt(header[i]);
            // one check byte: roughly 1 in 128 wrong passwords get through here, and the CRC-32 catches those afterwards
            if (header[11] != checkFromCrc && header[11] != checkFromTime) throw new WrongPasswordException();
        }

        private void Update(byte c)
        {
            _k0 = (_k0 >> 8) ^ T[(_k0 ^ c) & 0xFF];
            _k1 = (_k1 + (_k0 & 0xFF)) * 134775813u + 1;
            _k2 = (_k2 >> 8) ^ T[(_k2 ^ (_k1 >> 24)) & 0xFF];
        }

        private byte Decrypt(byte c)
        {
            uint temp = (_k2 | 2) & 0xFFFF;
            byte p = (byte)(c ^ (byte)((temp * (temp ^ 1)) >> 8));
            Update(p);
            return p;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = _src.Read(buffer, offset, count);
            for (int i = 0; i < n; i++) buffer[offset + i] = Decrypt(buffer[offset + i]);
            return n;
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

    /// <summary>WinZip AES: salt, 2-byte password check, AES-CTR data, 10-byte HMAC-SHA1 of the encrypted data.</summary>
    internal sealed class AesZipStream : Stream, IEntryVerifier
    {
        private readonly Stream _src;
        private readonly HMACSHA1 _hmac;
        private readonly ICryptoTransform _ecb;
        private readonly byte[] _counter = new byte[16];
        private readonly byte[] _ks = new byte[16];
        private int _ksPos = 16;
        private long _left;
        private bool _verified;

        public AesZipStream(Stream source, long totalLength, byte[] password, int strength)
        {
            _src = source;
            int saltLen = ZipCrypt.AesSaltLength(strength);
            int keyLen = ZipCrypt.AesKeyLength(strength);
            _left = totalLength - saltLen - 2 - ZipCrypt.AesMacLength;
            if (_left < 0) throw new ChopException("The encrypted data of this entry is too short.");

            byte[] head = ReadExactly(saltLen + 2);
            byte[] salt = new byte[saltLen];
            Array.Copy(head, salt, saltLen);
            byte[] derived = Pbkdf2Sha1(password, salt, 1000, 2 * keyLen + 2);
            if (derived[2 * keyLen] != head[saltLen] || derived[2 * keyLen + 1] != head[saltLen + 1])
                throw new WrongPasswordException();

            byte[] encKey = new byte[keyLen];
            byte[] authKey = new byte[keyLen];
            Array.Copy(derived, 0, encKey, 0, keyLen);
            Array.Copy(derived, keyLen, authKey, 0, keyLen);
            _hmac = new HMACSHA1(authKey);
            Aes aes = Aes.Create();
            aes.Mode = CipherMode.ECB;
            aes.Padding = PaddingMode.None;
            aes.Key = encKey;
            _ecb = aes.CreateEncryptor();
        }

        private byte[] ReadExactly(int n)
        {
            byte[] b = new byte[n];
            int got = 0;
            while (got < n)
            {
                int r = _src.Read(b, got, n - got);
                if (r <= 0) throw new ChopException("The encrypted data of this entry ends early.");
                got += r;
            }
            return b;
        }

        internal static byte[] Pbkdf2Sha1(byte[] password, byte[] salt, int iterations, int length)
        {
            byte[] result = new byte[length];
            using (HMACSHA1 h = new HMACSHA1(password))
            {
                int pos = 0;
                for (uint block = 1; pos < length; block++)
                {
                    byte[] s = new byte[salt.Length + 4];
                    Array.Copy(salt, s, salt.Length);
                    s[salt.Length] = (byte)(block >> 24);
                    s[salt.Length + 1] = (byte)(block >> 16);
                    s[salt.Length + 2] = (byte)(block >> 8);
                    s[salt.Length + 3] = (byte)block;
                    byte[] u = h.ComputeHash(s);
                    byte[] t = (byte[])u.Clone();
                    for (int i = 1; i < iterations; i++)
                    {
                        u = h.ComputeHash(u);
                        for (int k = 0; k < t.Length; k++) t[k] ^= u[k];
                    }
                    int take = Math.Min(t.Length, length - pos);
                    Array.Copy(t, 0, result, pos, take);
                    pos += take;
                }
            }
            return result;
        }

        private void NextKeystream()
        {
            for (int i = 0; i < 16; i++)
            {
                if (++_counter[i] != 0) break;      // little-endian counter, first block uses 1
            }
            _ecb.TransformBlock(_counter, 0, 16, _ks, 0);
            _ksPos = 0;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_left <= 0 || count <= 0) return 0;
            int want = (int)Math.Min(count, _left);
            int n = _src.Read(buffer, offset, want);
            if (n <= 0) return 0;
            _hmac.TransformBlock(buffer, offset, n, null, 0);
            for (int i = 0; i < n; i++)
            {
                if (_ksPos == 16) NextKeystream();
                buffer[offset + i] ^= _ks[_ksPos++];
            }
            _left -= n;
            return n;
        }

        public void Verify()
        {
            if (_verified) return;
            byte[] scratch = new byte[1 << 16];
            while (_left > 0)
            {
                int n = _src.Read(scratch, 0, (int)Math.Min(scratch.Length, _left));
                if (n <= 0) throw new ChopException("The encrypted data of this entry ends early.");
                _hmac.TransformBlock(scratch, 0, n, null, 0);
                _left -= n;
            }
            _hmac.TransformFinalBlock(new byte[0], 0, 0);
            byte[] mac = ReadExactly(ZipCrypt.AesMacLength);
            byte[] want = _hmac.Hash;
            int diff = 0;
            for (int i = 0; i < ZipCrypt.AesMacLength; i++) diff |= mac[i] ^ want[i];
            if (diff != 0)
                throw new ChopException("The authentication code of an encrypted entry does not match (the data is damaged). Nothing was cut off for this file.");
            _verified = true;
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
