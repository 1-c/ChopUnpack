// ChopUnpack - Zero-temp in-place multi-format archive extractor
// Copyright (c) 2026 1-c - MIT License

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace ChopUnpack.Core
{
    /// <summary>
    /// Reads an archive's structure (headers only) and reports where every file's data lives.
    /// Supports RAR 4.x / 5.0 (Store only), ZIP / ZIP64 (Store and Deflate), TAR and ISO 9660.
    /// </summary>
    public static class ArchiveParser
    {
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        static ArchiveParser()
        {
#if NETCOREAPP
            // Modern .NET only knows Unicode encodings until the legacy code pages (437, OEM) used by old ZIP/RAR names are registered.
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
#endif
        }

        public static ArchiveMap Parse(Stream fs)
        {
            long len = fs.Length;
            if (len < 8) throw new ChopException("File is too small to be a valid archive.");

            fs.Position = 0;
            int headLen = (int)Math.Min(32776L, len);
            byte[] head = new byte[headLen];
            ReadFully(fs, head, headLen);

            ArchiveMap map = new ArchiveMap();
            try
            {
                if (Starts(head, 0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00))
                {
                    map.FormatName = "RAR 5.0";
                    ParseRar5(fs, map);
                }
                else if (Starts(head, 0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x00))
                {
                    map.FormatName = "RAR 4.x";
                    ParseRar4(fs, map);
                }
                else if (Starts(head, 0x50, 0x4B, 0x03, 0x04))
                {
                    map.FormatName = "ZIP / ZIP64";
                    ParseZip(fs, map);
                }
                else if (headLen >= 32776 && Encoding.ASCII.GetString(head, 32769, 5) == "CD001")
                {
                    map.FormatName = "ISO 9660";
                    ParseIso(fs, map);
                }
                else if (LooksLikeTar(head))
                {
                    map.FormatName = "TAR";
                    ParseTar(fs, map);
                }
                else
                {
                    throw new ChopException(DescribeUnsupported(head));
                }
            }
            catch (EndOfStreamException)
            {
                map.CleanEnd = false;
            }
            return map;
        }

        // ------------------------------------------------------------------ helpers

        private static void ReadFully(Stream s, byte[] buf, int count)
        {
            int got = 0;
            while (got < count)
            {
                int n = s.Read(buf, got, count - got);
                if (n <= 0) throw new EndOfStreamException();
                got += n;
            }
        }

        private static bool Starts(byte[] data, params byte[] sig)
        {
            if (data.Length < sig.Length) return false;
            for (int i = 0; i < sig.Length; i++)
                if (data[i] != sig[i]) return false;
            return true;
        }

        private static string DescribeUnsupported(byte[] head)
        {
            string what = null;
            if (Starts(head, 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C)) what = "7-Zip";
            else if (Starts(head, 0x1F, 0x8B)) what = "gzip";
            else if (Starts(head, 0x42, 0x5A, 0x68)) what = "bzip2";
            else if (Starts(head, 0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00)) what = "xz";
            else if (Starts(head, 0x28, 0xB5, 0x2F, 0xFD)) what = "zstd";
            else if (Starts(head, 0x50, 0x4B, 0x05, 0x06)) return "This ZIP archive is empty.";
            if (what != null)
                return "This is a " + what + " file. Its contents are compressed as one stream, so they cannot be cut off one by one. "
                     + "ChopUnpack supports RAR 4.x/5.0 (Store only), ZIP/ZIP64 (Store & Deflate), TAR and ISO 9660.";
            return "Unsupported or unrecognized archive format. "
                 + "ChopUnpack supports RAR 4.x/5.0 (Store only), ZIP/ZIP64 (Store & Deflate), TAR and ISO 9660.";
        }

        /// <summary>Strict UTF-8 when the bytes are valid UTF-8 (which includes plain ASCII), otherwise the fallback code page.</summary>
        private static string DecodeName(byte[] bytes, int index, int count, Encoding fallback)
        {
            try { return StrictUtf8.GetString(bytes, index, count); }
            catch (ArgumentException) { return fallback.GetString(bytes, index, count); }
        }

        private static Encoding Cp437()
        {
            try { return Encoding.GetEncoding(437); }
            catch (Exception) { return Encoding.GetEncoding("iso-8859-1"); }
        }

        private static Encoding OemCodePage()
        {
            try { return Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage); }
            catch (Exception) { return Cp437(); }
        }

        // ------------------------------------------------------------------ RAR 5.0

        private static long ReadVint(BinaryReader br)
        {
            Stream s = br.BaseStream;
            ulong val = 0;
            int shift = 0;
            while (true)
            {
                if (s.Position >= s.Length) return -1;
                int b = br.ReadByte();
                val |= ((ulong)(b & 0x7F)) << shift;
                if ((b & 0x80) == 0) break;
                shift += 7;
                if (shift > 63) return -1;
            }
            if (val > (ulong)long.MaxValue) return -1;
            return (long)val;
        }

        private static long NeedVint(BinaryReader br)
        {
            long v = ReadVint(br);
            if (v < 0) throw new EndOfStreamException();
            return v;
        }

        private static void ParseRar5(Stream fs, ArchiveMap map)
        {
            long len = fs.Length;
            BinaryReader br = new BinaryReader(fs);
            long pos = 8;
            while (true)
            {
                if (pos == len) { map.CleanEnd = true; break; }
                if (pos + 7 > len) break;

                fs.Position = pos;
                br.ReadUInt32(); // header CRC
                long headSize = ReadVint(br);
                if (headSize <= 0) break;
                long headerStart = fs.Position;
                long headerEnd = headerStart + headSize;
                if (headerEnd > len) break;

                long headType = ReadVint(br);
                long headFlags = ReadVint(br);
                if (headType < 0 || headFlags < 0) break;

                long extraSize = 0;
                if ((headFlags & 0x0001) != 0)
                {
                    extraSize = ReadVint(br);
                    if (extraSize < 0) break;
                }
                long dataSize = 0;
                if ((headFlags & 0x0002) != 0)
                {
                    dataSize = ReadVint(br);
                    if (dataSize < 0) break;
                }
                if (headerEnd + dataSize > len) break;

                if (headType == 5) { map.CleanEnd = true; break; } // end of archive
                if (headType == 4)
                    throw new ChopException("This RAR archive has encrypted headers (even the file names are hidden), which is not supported.");

                if (headType == 2)
                {
                    if ((headFlags & 0x0018) != 0)
                        throw new ChopException("This RAR archive is split across several volumes. Multi-volume archives are not supported.");

                    long fileFlags = NeedVint(br);
                    long unpSize = NeedVint(br);
                    NeedVint(br); // attributes
                    if ((fileFlags & 0x0002) != 0) br.ReadUInt32(); // mtime
                    uint crc = 0;
                    bool hasCrc = (fileFlags & 0x0004) != 0;
                    if (hasCrc) crc = br.ReadUInt32();
                    long compInfo = NeedVint(br);
                    NeedVint(br); // host OS
                    long nameLen = NeedVint(br);
                    if (nameLen <= 0 || nameLen > 65535 || fs.Position + nameLen > headerEnd) break;
                    byte[] nameBytes = br.ReadBytes((int)nameLen);
                    string name = DecodeName(nameBytes, 0, nameBytes.Length, OemCodePage());

                    bool isDir = (fileFlags & 0x0001) != 0;
                    if (isDir)
                    {
                        map.Directories.Add(name);
                    }
                    else
                    {
                        bool encrypted = false, redirect = false;
                        byte[] encSalt = null, encIv = null, encCheck = null;
                        int encKdf = 0;
                        bool encTweaked = false;
                        long ep = headerEnd - extraSize;
                        while (extraSize > 0 && ep < headerEnd)
                        {
                            fs.Position = ep;
                            long recSize = ReadVint(br);
                            long recStart = fs.Position;
                            long recType = ReadVint(br);
                            if (recSize <= 0 || recType < 0) break;
                            if (recType == 1)
                            {
                                encrypted = true;
                                long algo = NeedVint(br);
                                long eflags = NeedVint(br);
                                if (algo != 0)
                                    throw new ChopException("This RAR archive uses an encryption method ChopUnpack does not know.");
                                encKdf = br.ReadByte();
                                encSalt = br.ReadBytes(16);
                                encIv = br.ReadBytes(16);
                                if ((eflags & 0x01) != 0) encCheck = br.ReadBytes(12);
                                encTweaked = (eflags & 0x02) != 0;
                                if (encSalt.Length != 16 || encIv.Length != 16 || (encCheck != null && encCheck.Length != 12))
                                    throw new ChopException("The encryption record of RAR entry \"" + name + "\" is damaged.");
                                if (encKdf > 24)
                                    throw new ChopException("This RAR archive asks for an unusually expensive password check; refusing it.");
                            }
                            if (recType == 5) redirect = true;
                            ep = recStart + recSize;
                        }
                        if (redirect)
                        {
                            map.Warnings.Add("Skipped link entry: " + name);
                        }
                        else
                        {
                            if ((fileFlags & 0x0008) != 0)
                                throw new ChopException("RAR entry \"" + name + "\" has an unknown unpacked size, which is not supported.");
                            int compMethod = (int)((compInfo >> 7) & 0x07);
                            if (compMethod != 0)
                                throw new ChopException("This RAR 5.0 archive uses compression (method " + compMethod
                                    + "). Only Store (-m0) RAR archives are supported.");
                            if (encrypted)
                            {
                                if (!hasCrc)
                                    throw new ChopException("RAR entry \"" + name + "\" is encrypted and has no CRC-32 to check it with (it only has a BLAKE2 hash), which is not supported.");
                                if (dataSize % 16 != 0 || dataSize < unpSize || dataSize - unpSize > 16)
                                    throw new ChopException("RAR entry \"" + name + "\" is inconsistent (stored size differs from its real size).");
                            }
                            else if (unpSize != dataSize)
                                throw new ChopException("This RAR 5.0 archive uses compression (method " + compMethod
                                    + "). Only Store (-m0) RAR archives are supported.");
                            ArchiveBlock b = new ArchiveBlock();
                            if (encrypted)
                            {
                                b.RarEnc = 5;
                                b.RarSalt = encSalt;
                                b.RarIv = encIv;
                                b.RarKdfLog2 = encKdf;
                                b.RarCheck = encCheck;
                                b.RarTweaked = encTweaked;
                            }
                            b.Name = name;
                            b.BlockStart = pos;
                            b.DataStart = headerEnd;
                            b.DataLength = dataSize;
                            b.UnpLength = unpSize;
                            b.HasCrc = hasCrc;
                            b.Crc = crc;
                            map.Blocks.Add(b);
                        }
                    }
                }
                pos = headerEnd + dataSize;
            }
        }

        // ------------------------------------------------------------------ RAR 4.x

        private static void ParseRar4(Stream fs, ArchiveMap map)
        {
            long len = fs.Length;
            BinaryReader br = new BinaryReader(fs);
            long pos = 7;
            while (true)
            {
                if (pos == len) { map.CleanEnd = true; break; }
                if (pos + 7 > len) break;

                fs.Position = pos;
                br.ReadUInt16(); // header CRC
                int headType = br.ReadByte();
                int headFlags = br.ReadUInt16();
                long headSize = br.ReadUInt16();
                if (headSize < 7) break;

                if (headType == 0x7B) { map.CleanEnd = true; break; } // end of archive

                long addSize = 0;
                if (headType == 0x74 || ((headFlags & 0x8000) != 0 && headType != 0x73))
                {
                    if (pos + 11 > len) break;
                    addSize = br.ReadUInt32();
                }

                if (headType == 0x73)
                {
                    if ((headFlags & 0x0001) != 0)
                        throw new ChopException("This RAR archive is part of a multi-volume set. Multi-volume archives are not supported.");
                    if ((headFlags & 0x0080) != 0)
                        throw new ChopException("This RAR archive has encrypted headers (even the file names are hidden), which is not supported.");
                }

                if (headType == 0x74)
                {
                    if (headSize < 32 || pos + headSize > len) break;

                    // fields continue right after PACK_SIZE (offset 7..10)
                    long unpLow = br.ReadUInt32();               // 11
                    int hostOs = br.ReadByte();                  // 15
                    uint crc = br.ReadUInt32();                  // 16
                    br.ReadUInt32();                             // 20 file time
                    int unpVer = br.ReadByte();                  // 24 unpack version
                    int method = br.ReadByte();                  // 25
                    int nameSize = br.ReadUInt16();              // 26
                    uint attr = br.ReadUInt32();                 // 28

                    long unpSize = unpLow;
                    int nameOffset = 32;
                    if ((headFlags & 0x0100) != 0)
                    {
                        if (headSize < 40) break;
                        long highPack = br.ReadUInt32();         // 32
                        long highUnp = br.ReadUInt32();          // 36
                        addSize |= highPack << 32;
                        unpSize |= highUnp << 32;
                        nameOffset = 40;
                    }
                    if (pos + nameOffset + nameSize > pos + headSize) break;

                    byte[] nameBytes = br.ReadBytes(nameSize);
                    byte[] salt4 = null;
                    if ((headFlags & 0x0400) != 0 && pos + nameOffset + nameSize + 8 <= pos + headSize)
                        salt4 = br.ReadBytes(8);
                    string name;
                    int nul = Array.IndexOf(nameBytes, (byte)0);
                    if ((headFlags & 0x0200) != 0 && nul >= 0 && nul + 1 < nameBytes.Length)
                        name = DecodeRarUnicodeName(nameBytes, nul);
                    else
                        name = DecodeName(nameBytes, 0, nul >= 0 ? nul : nameBytes.Length, OemCodePage());

                    bool isWinDir = ((headFlags & 0x00E0) == 0x00E0)
                                    || ((hostOs == 0 || hostOs == 1 || hostOs == 2) && (attr & 0x10) != 0);
                    bool isUnixDir = (hostOs >= 3 && hostOs <= 5) && (attr & 0xF000) == 0x4000;

                    if (isWinDir || isUnixDir)
                    {
                        map.Directories.Add(name);
                    }
                    else
                    {
                        if ((headFlags & 0x0003) != 0)
                            throw new ChopException("This RAR archive is split across several volumes. Multi-volume archives are not supported.");
                        bool enc4 = (headFlags & 0x0004) != 0;
                        if (enc4 && unpVer < 29)
                            throw new ChopException("This RAR archive uses the old RAR 1.x/2.x encryption, which is not supported.");
                        if (method != 0x30)
                            throw new ChopException("This RAR 4.x archive uses compression. Only Store (-m0) RAR archives are supported.");
                        if (enc4)
                        {
                            if (addSize % 16 != 0 || addSize < unpSize || addSize - unpSize > 16)
                                throw new ChopException("RAR entry \"" + name + "\" is inconsistent (stored size differs from its real size).");
                        }
                        else if (unpSize != addSize)
                            throw new ChopException("RAR entry \"" + name + "\" is inconsistent (stored size differs from its real size).");

                        ArchiveBlock b = new ArchiveBlock();
                        b.Name = name;
                        b.BlockStart = pos;
                        b.DataStart = pos + headSize;
                        b.DataLength = addSize;
                        b.UnpLength = unpSize;
                        b.HasCrc = true;
                        b.Crc = crc;
                        if (enc4)
                        {
                            b.RarEnc = 3;
                            b.RarSalt = salt4;
                        }
                        map.Blocks.Add(b);
                    }
                }

                long blockTotal = headSize + addSize;
                if (pos + blockTotal > len) break;
                pos += blockTotal;
            }
        }

        /// <summary>Decodes RAR 3/4 "encoded unicode" names (ASCII part, NUL, then a compact UTF-16 description).</summary>
        private static string DecodeRarUnicodeName(byte[] b, int stdLen)
        {
            int encPos = stdLen + 1;
            int encSize = b.Length;
            StringBuilder sb = new StringBuilder();
            if (encPos >= encSize) return Encoding.ASCII.GetString(b, 0, stdLen);

            int highByte = b[encPos++];
            int flags = 0, flagBits = 0;
            while (encPos < encSize)
            {
                if (flagBits == 0)
                {
                    flags = b[encPos++];
                    flagBits = 8;
                    if (encPos >= encSize) break;
                }
                int mode = (flags >> 6) & 3;
                switch (mode)
                {
                    case 0:
                        sb.Append((char)b[encPos++]);
                        break;
                    case 1:
                        sb.Append((char)(b[encPos++] + (highByte << 8)));
                        break;
                    case 2:
                        if (encPos + 1 >= encSize) { encPos = encSize; break; }
                        sb.Append((char)(b[encPos] + (b[encPos + 1] << 8)));
                        encPos += 2;
                        break;
                    default:
                        {
                            int length = b[encPos++];
                            if ((length & 0x80) != 0)
                            {
                                if (encPos >= encSize) { encPos = encSize; break; }
                                int correction = b[encPos++];
                                for (length = (length & 0x7F) + 2; length > 0; length--)
                                {
                                    int d = sb.Length;
                                    int stdChar = d < stdLen ? b[d] : 0;
                                    sb.Append((char)(((stdChar + correction) & 0xFF) + (highByte << 8)));
                                }
                            }
                            else
                            {
                                for (length += 2; length > 0; length--)
                                {
                                    int d = sb.Length;
                                    sb.Append(d < stdLen ? (char)b[d] : '\0');
                                }
                            }
                        }
                        break;
                }
                flags = (flags << 2) & 0xFF;
                flagBits -= 2;
            }
            return sb.ToString().Replace("\0", "");
        }

        // ------------------------------------------------------------------ ZIP / ZIP64


        private sealed class CdEntry
        {
            public string Name;
            public int Flags, Method;
            public uint Crc;
            public long Comp, Unc;
        }

        /// <summary>
        /// Reads the ZIP central directory (the index at the end of the archive) when it is still there.
        /// Returns local-header-offset -> entry, or null when there is no usable index
        /// (for example after an earlier run already cut it off the archive).
        /// </summary>
        private static Dictionary<long, CdEntry> ReadZipCentral(Stream fs, long len, Encoding cp437)
        {
            try
            {
                if (len < 22) return null;
                int tail = (int)Math.Min(len, 22 + 65535 + 20);
                fs.Position = len - tail;
                byte[] buf = ReadFully(fs, tail);
                int e = -1;
                for (int i = tail - 22; i >= 0; i--)
                {
                    if (buf[i] == 0x50 && buf[i + 1] == 0x4B && buf[i + 2] == 0x05 && buf[i + 3] == 0x06
                        && i + 22 + (buf[i + 20] | (buf[i + 21] << 8)) == tail) { e = i; break; }
                }
                if (e < 0) return null;

                long cdSize = BitConverter.ToUInt32(buf, e + 12);
                long cdOff = BitConverter.ToUInt32(buf, e + 16);
                if (cdSize == 0xFFFFFFFFL || cdOff == 0xFFFFFFFFL || BitConverter.ToUInt16(buf, e + 10) == 0xFFFF)
                {
                    if (e < 20 || BitConverter.ToUInt32(buf, e - 20) != 0x07064B50) return null;
                    long z64 = BitConverter.ToInt64(buf, e - 20 + 8);
                    if (z64 < 0 || z64 + 56 > len) return null;
                    fs.Position = z64;
                    byte[] zb = ReadFully(fs, 56);
                    if (BitConverter.ToUInt32(zb, 0) != 0x06064B50) return null;
                    cdSize = BitConverter.ToInt64(zb, 40);
                    cdOff = BitConverter.ToInt64(zb, 48);
                }
                if (cdOff < 0 || cdSize <= 0 || cdSize > int.MaxValue || cdOff + cdSize > len) return null;

                fs.Position = cdOff;
                byte[] cd = ReadFully(fs, (int)cdSize);
                Dictionary<long, CdEntry> map = new Dictionary<long, CdEntry>();
                int p = 0;
                while (p + 46 <= cd.Length)
                {
                    if (BitConverter.ToUInt32(cd, p) != 0x02014B50) break;
                    CdEntry ce = new CdEntry();
                    ce.Flags = BitConverter.ToUInt16(cd, p + 8);
                    ce.Method = BitConverter.ToUInt16(cd, p + 10);
                    ce.Crc = BitConverter.ToUInt32(cd, p + 16);
                    uint comp32 = BitConverter.ToUInt32(cd, p + 20);
                    uint unc32 = BitConverter.ToUInt32(cd, p + 24);
                    int nl = BitConverter.ToUInt16(cd, p + 28);
                    int xl = BitConverter.ToUInt16(cd, p + 30);
                    int cl = BitConverter.ToUInt16(cd, p + 32);
                    uint off32 = BitConverter.ToUInt32(cd, p + 42);
                    if (p + 46 + nl + xl + cl > cd.Length) return null;
                    ce.Comp = comp32;
                    ce.Unc = unc32;
                    long local = off32;
                    ce.Name = (ce.Flags & 0x0800) != 0
                        ? Encoding.UTF8.GetString(cd, p + 46, nl)
                        : DecodeName(cd, p + 46, nl, cp437);

                    int ep = p + 46 + nl;
                    int eend = ep + xl;
                    while (ep + 4 <= eend)
                    {
                        int id = cd[ep] | (cd[ep + 1] << 8);
                        int sz = cd[ep + 2] | (cd[ep + 3] << 8);
                        if (id == 0x0001)
                        {
                            int q = ep + 4;
                            int lim = Math.Min(eend, ep + 4 + sz);
                            if (unc32 == 0xFFFFFFFFu && q + 8 <= lim) { ce.Unc = BitConverter.ToInt64(cd, q); q += 8; }
                            if (comp32 == 0xFFFFFFFFu && q + 8 <= lim) { ce.Comp = BitConverter.ToInt64(cd, q); q += 8; }
                            if (off32 == 0xFFFFFFFFu && q + 8 <= lim) { local = BitConverter.ToInt64(cd, q); }
                            break;
                        }
                        ep += 4 + sz;
                    }
                    if (!map.ContainsKey(local)) map[local] = ce;
                    p += 46 + nl + xl + cl;
                }
                return map.Count == 0 ? null : map;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static byte[] ReadFully(Stream s, int count)
        {
            byte[] b = new byte[count];
            int got = 0;
            while (got < count)
            {
                int n = s.Read(b, got, count - got);
                if (n <= 0) throw new EndOfStreamException();
                got += n;
            }
            return b;
        }

        private static bool IsZipSignature(uint v)
        {
            return v == 0x04034B50 || v == 0x02014B50 || v == 0x06054B50 || v == 0x06064B50 || v == 0x08064B50 || v == 0x05054B50;
        }

        /// <summary>
        /// Checks for a data descriptor at <paramref name="at"/> that carries exactly these values.
        /// A descriptor with 4-byte sizes and one with 8-byte sizes can look alike when a size is small, so the form
        /// that is followed by the next ZIP record (or the end of the file) wins.
        /// </summary>
        private static bool MatchDescriptor(Stream fs, long at, long len, uint crc, long comp, long unc, bool zip64Hint, out long descLen)
        {
            descLen = 0;
            if (at + 12 > len) return false;
            fs.Position = at;
            byte[] d = new byte[(int)Math.Min(32, len - at)];
            int got = 0;
            while (got < d.Length)
            {
                int n = fs.Read(d, got, d.Length - got);
                if (n <= 0) break;
                got += n;
            }
            bool sig = got >= 4 && BitConverter.ToUInt32(d, 0) == 0x08074B50;
            List<int> cands = new List<int>();   // candidate descriptor lengths
            int[] starts = sig ? new int[] { 4, 0 } : new int[] { 0 };
            foreach (int s0 in starts)
            {
                bool m32 = got >= s0 + 12 && BitConverter.ToUInt32(d, s0) == crc
                    && BitConverter.ToUInt32(d, s0 + 4) == comp && BitConverter.ToUInt32(d, s0 + 8) == unc;
                bool m64 = got >= s0 + 20 && BitConverter.ToUInt32(d, s0) == crc
                    && BitConverter.ToInt64(d, s0 + 4) == comp && BitConverter.ToInt64(d, s0 + 12) == unc;
                if (zip64Hint)
                {
                    if (m64) cands.Add(s0 + 20);
                    if (m32) cands.Add(s0 + 12);
                }
                else
                {
                    if (m32) cands.Add(s0 + 12);
                    if (m64) cands.Add(s0 + 20);
                }
            }
            if (cands.Count == 0) return false;
            foreach (int c in cands)
            {
                long end = at + c;
                if (end == len) { descLen = c; return true; }
                if (end + 4 <= len)
                {
                    fs.Position = end;
                    byte[] nb = new byte[4];
                    if (fs.Read(nb, 0, 4) == 4 && IsZipSignature(BitConverter.ToUInt32(nb, 0))) { descLen = c; return true; }
                }
            }
            descLen = cands[0];
            return true;
        }

        /// <summary>
        /// Finds the end of a Stored entry whose size is only in its data descriptor, by looking for a descriptor
        /// that carries a size equal to the distance and a CRC-32 that matches the bytes in between.
        /// </summary>
        private static bool ScanStoredDescriptor(Stream fs, long dataStart, long len, out long size, out uint crc)
        {
            size = 0;
            crc = 0;
            const int chunk = 1 << 20;
            byte[] buf = new byte[chunk + 24];
            long pos = dataStart;
            uint running = Crc32.Seed;     // CRC of [dataStart, crcPos)
            long crcPos = dataStart;
            while (pos + 16 <= len)
            {
                fs.Position = pos;
                int want = (int)Math.Min(buf.Length, len - pos);
                int got = 0;
                while (got < want)
                {
                    int n = fs.Read(buf, got, want - got);
                    if (n <= 0) break;
                    got += n;
                }
                for (int i = 0; i + 4 <= got; i++)
                {
                    if (buf[i] != 0x50 || buf[i + 1] != 0x4B || buf[i + 2] != 0x07 || buf[i + 3] != 0x08) continue;
                    long cand = pos + i;
                    long dist = cand - dataStart;
                    if (i + 16 > got) break; // not enough bytes in this window; re-read from here next round
                    uint dcrc = BitConverter.ToUInt32(buf, i + 4);
                    long dcomp = BitConverter.ToUInt32(buf, i + 8);
                    long dunc = BitConverter.ToUInt32(buf, i + 12);
                    bool sizesOk = dcomp == dist && dunc == dist;
                    if (!sizesOk && i + 24 <= got)
                    {
                        dcomp = BitConverter.ToInt64(buf, i + 8);
                        dunc = BitConverter.ToInt64(buf, i + 16);
                        sizesOk = dcomp == dist && dunc == dist;
                    }
                    if (!sizesOk) continue;

                    // bring the running CRC up to the candidate and compare
                    fs.Position = crcPos;
                    byte[] cb = new byte[1 << 16];
                    long left = cand - crcPos;
                    while (left > 0)
                    {
                        int n = fs.Read(cb, 0, (int)Math.Min(cb.Length, left));
                        if (n <= 0) return false;
                        running = Crc32.Update(running, cb, 0, n);
                        left -= n;
                    }
                    crcPos = cand;
                    if ((running ^ 0xFFFFFFFFu) == dcrc)
                    {
                        size = dist;
                        crc = dcrc;
                        return true;
                    }
                }
                if (got < want) break;
                pos += Math.Max(1, got - 24);
            }
            return false;
        }

        private static void ParseZip(Stream fs, ArchiveMap map)
        {
            long len = fs.Length;
            BinaryReader br = new BinaryReader(fs);
            Encoding cp437 = Cp437();
            Dictionary<long, CdEntry> cd = ReadZipCentral(fs, len, cp437);
            long pos = 0;
            while (true)
            {
                if (pos == len) { map.CleanEnd = true; break; }
                if (pos + 4 > len) break;

                fs.Position = pos;
                uint sig = br.ReadUInt32();
                if (sig == 0x02014B50 || sig == 0x06054B50 || sig == 0x06064B50 || sig == 0x08064B50 || sig == 0x05054B50)
                {
                    map.CleanEnd = true; // central directory / end records
                    break;
                }
                if (sig != 0x04034B50 || pos + 30 > len) break;

                br.ReadUInt16(); // version needed
                int flags = br.ReadUInt16();
                int method = br.ReadUInt16();
                uint dosDateTime = br.ReadUInt32(); // time (low 16 bits) + date
                uint headerCrc = br.ReadUInt32();
                uint comp32 = br.ReadUInt32();
                uint unc32 = br.ReadUInt32();
                int nameLen = br.ReadUInt16();
                int extraLen = br.ReadUInt16();

                long dataStart = pos + 30 + nameLen + extraLen;
                if (dataStart > len) break;

                byte[] nameBytes = br.ReadBytes(nameLen);
                byte[] extra = br.ReadBytes(extraLen);
                string name = (flags & 0x0800) != 0
                    ? Encoding.UTF8.GetString(nameBytes)
                    : DecodeName(nameBytes, 0, nameBytes.Length, cp437);

                long compSize = comp32;
                long uncompSize = unc32;
                bool zip64 = false;

                int ep = 0;
                while (ep + 4 <= extra.Length)
                {
                    int id = extra[ep] | (extra[ep + 1] << 8);
                    int sz = extra[ep + 2] | (extra[ep + 3] << 8);
                    if (id == 0x0001)
                    {
                        int p = ep + 4;
                        int limit = Math.Min(extra.Length, ep + 4 + sz);
                        if (unc32 == 0xFFFFFFFFu && p + 8 <= limit)
                        {
                            uncompSize = BitConverter.ToInt64(extra, p);
                            p += 8;
                            zip64 = true;
                        }
                        if (comp32 == 0xFFFFFFFFu && p + 8 <= limit)
                        {
                            compSize = BitConverter.ToInt64(extra, p);
                            zip64 = true;
                        }
                        break;
                    }
                    ep += 4 + sz;
                }
                if (compSize < 0 || uncompSize < 0 || (comp32 == 0xFFFFFFFFu && !zip64))
                    throw new ChopException("ZIP entry \"" + name + "\" has inconsistent ZIP64 sizes.");

                bool isDir = name.EndsWith("/", StringComparison.Ordinal) || name.EndsWith("\\", StringComparison.Ordinal);
                bool hasDescriptor = (flags & 0x0008) != 0;
                uint crc = headerCrc;
                long next;

                int actualMethod = method;     // the compression method once encryption is peeled off
                int encMode = 0, aesStrength = 0, aesVersion = 0;
                if (!isDir)
                {
                    if ((flags & 0x0040) != 0 || (flags & 0x2000) != 0)
                        throw new ChopException("This ZIP archive uses PKWARE strong encryption, which is not supported.");
                    if ((flags & 0x0001) != 0)
                    {
                        if (method == 99)
                        {
                            bool found = false;
                            int xp = 0;
                            while (xp + 4 <= extra.Length)
                            {
                                int xid = extra[xp] | (extra[xp + 1] << 8);
                                int xsz = extra[xp + 2] | (extra[xp + 3] << 8);
                                if (xid == 0x9901 && xsz >= 7 && xp + 4 + 7 <= extra.Length)
                                {
                                    aesVersion = extra[xp + 4] | (extra[xp + 5] << 8);
                                    aesStrength = extra[xp + 8];
                                    actualMethod = extra[xp + 9] | (extra[xp + 10] << 8);
                                    found = true;
                                    break;
                                }
                                xp += 4 + xsz;
                            }
                            if (!found || (aesVersion != 1 && aesVersion != 2) || aesStrength < 1 || aesStrength > 3)
                                throw new ChopException("This ZIP archive has an AES-encrypted entry in a form ChopUnpack does not understand.");
                            encMode = 2;
                        }
                        else encMode = 1;
                    }
                    if (!ZipMethods.IsSupported(actualMethod))
                        throw new ChopException("This ZIP archive uses an unsupported compression method (" + actualMethod
                            + "). Supported ZIP methods: " + ZipMethods.SupportedList + ".");
                }

                if (hasDescriptor && !isDir)
                {
                    // Sizes and CRC live after the data ("stream-written" ZIP, for example made by macOS Compress).
                    // Never trust a guess: every value must be confirmed twice before any byte is cut.
                    bool headerHasSizes = compSize != 0 && !(method == 8 && uncompSize == 0 && compSize > 2);
                    CdEntry cde = null;
                    if (cd != null) cd.TryGetValue(pos, out cde);
                    long descLen;

                    map.StreamWritten = true;
                    if (cde != null && encMode != 0) map.ResumeBlocked = true;
                    if (cde != null)
                    {
                        if (!string.Equals(cde.Name, name, StringComparison.Ordinal) || cde.Method != method)
                            throw new ChopException("ZIP entry \"" + name + "\" does not match the archive's index. Stopping without touching the archive.");
                        compSize = cde.Comp;
                        uncompSize = cde.Unc;
                        crc = cde.Crc;
                        if (dataStart + compSize > len) break;
                        if (!MatchDescriptor(fs, dataStart + compSize, len, crc, compSize, uncompSize, zip64, out descLen))
                            throw new ChopException("ZIP entry \"" + name + "\" has a size or CRC that disagrees with its data descriptor. Stopping without touching the archive.");
                        next = dataStart + compSize + descLen;
                    }
                    else if (headerHasSizes)
                    {
                        if (dataStart + compSize > len) break;
                        // sizes are in the header; the CRC comes from the descriptor, which must agree with the header's sizes
                        long at = dataStart + compSize;
                        if (at + 12 > len) break;
                        fs.Position = at;
                        uint first = br.ReadUInt32();
                        uint second = br.ReadUInt32();
                        crc = first == 0x08074B50 ? second : first;
                        if (!MatchDescriptor(fs, at, len, crc, compSize, uncompSize, zip64, out descLen))
                            throw new ChopException("ZIP entry \"" + name + "\" has sizes that disagree with its data descriptor. Stopping without touching the archive.");
                        next = at + descLen;
                        if (actualMethod == 0 && uncompSize + ZipCrypt.Overhead(encMode, aesStrength) != compSize)
                            throw new ChopException("ZIP entry \"" + name + "\" is inconsistent (stored size differs from its real size).");
                    }
                    else
                    {
                        // No index to ask (an earlier run already cut it off): find the end of the data by reading it.
                        if (encMode != 0)
                            throw new ChopException("ZIP entry \"" + name + "\" is encrypted and stream-written, and its index is gone, "
                                + "so its end cannot be confirmed safely. Stopping without touching the archive.");
                        long mc, mu;
                        uint mcrc;
                        bool found;
                        if (method == 0)
                        {
                            found = ScanStoredDescriptor(fs, dataStart, len, out mc, out mcrc);
                            mu = mc;
                        }
                        else
                        {
                            found = ZipMethods.Measure(method, fs, dataStart, len, out mc, out mu, out mcrc);
                        }
                        if (!found || dataStart + mc > len || !MatchDescriptor(fs, dataStart + mc, len, mcrc, mc, mu, zip64, out descLen))
                            throw new ChopException("ZIP entry \"" + name + "\" is stream-written and its end could not be confirmed, "
                                + "so file boundaries cannot be determined safely. Stopping without touching the archive.");
                        compSize = mc;
                        uncompSize = mu;
                        crc = mcrc;
                        next = dataStart + mc + descLen;
                    }
                }
                else
                {
                    if (dataStart + compSize > len) break;
                    next = dataStart + compSize;
                    if (hasDescriptor)
                    {
                        // directory entries: skip an all-zero descriptor when one is present
                        long dl;
                        if (MatchDescriptor(fs, next, len, 0, 0, 0, zip64, out dl)) next += dl;
                    }
                    if (!isDir && actualMethod == 0 && uncompSize + ZipCrypt.Overhead(encMode, aesStrength) != compSize)
                        throw new ChopException("ZIP entry \"" + name + "\" is inconsistent (stored size differs from its real size).");
                }

                if (isDir)
                {
                    map.Directories.Add(name);
                }
                else
                {
                    ArchiveBlock b = new ArchiveBlock();
                    b.Name = name;
                    b.BlockStart = pos;
                    b.DataStart = dataStart;
                    b.DataLength = compSize;
                    b.UnpLength = uncompSize;
                    b.IsDeflate = actualMethod == 8;
                    b.Method = actualMethod;
                    b.EncMode = encMode;
                    b.AesStrength = aesStrength;
                    b.DosTime = (ushort)(dosDateTime & 0xFFFF);
                    b.HasCrc = !(encMode == 2 && aesVersion == 2);   // AE-2 stores no CRC; its HMAC protects the data instead
                    b.Crc = crc;
                    map.Blocks.Add(b);
                }
                pos = next;
            }
        }

        // ------------------------------------------------------------------ ISO 9660

        private static void ParseIso(Stream fs, ArchiveMap map)
        {
            long len = fs.Length;
            BinaryReader br = new BinaryReader(fs);
            map.CleanEnd = true;

            long rootLba = -1, rootSize = 0;
            long jolietLba = -1, jolietSize = 0;
            for (long vd = 16L * 2048; vd + 2048 <= len; vd += 2048)
            {
                fs.Position = vd;
                byte[] sector = br.ReadBytes(2048);
                if (sector.Length < 2048 || Encoding.ASCII.GetString(sector, 1, 5) != "CD001") break;
                int type = sector[0];
                if (type == 255) break;
                if (type == 1 && rootLba < 0)
                {
                    rootLba = BitConverter.ToUInt32(sector, 156 + 2);
                    rootSize = BitConverter.ToUInt32(sector, 156 + 10);
                }
                else if (type == 2 && jolietLba < 0 && sector[88] == (byte)'%' && sector[89] == (byte)'/'
                         && (sector[90] == (byte)'@' || sector[90] == (byte)'C' || sector[90] == (byte)'E'))
                {
                    jolietLba = BitConverter.ToUInt32(sector, 156 + 2);
                    jolietSize = BitConverter.ToUInt32(sector, 156 + 10);
                }
            }
            if (rootLba < 0 && jolietLba < 0) throw new ChopException("ISO image has no usable volume descriptor.");

            bool useJoliet = jolietLba >= 0;
            if (useJoliet) { rootLba = jolietLba; rootSize = jolietSize; }
            map.FormatName = useJoliet ? "ISO 9660 (Joliet)" : "ISO 9660";

            Queue<IsoDir> queue = new Queue<IsoDir>();
            queue.Enqueue(new IsoDir { Lba = rootLba, Size = rootSize, Path = "" });
            int beyond = 0;

            while (queue.Count > 0)
            {
                IsoDir dir = queue.Dequeue();
                long dirStart = dir.Lba * 2048;
                long dirEnd = dirStart + dir.Size;
                if (dirEnd > len) { beyond++; continue; }

                long dPos = dirStart;
                while (dPos < dirEnd)
                {
                    fs.Position = dPos;
                    int recLen = br.ReadByte();
                    if (recLen == 0)
                    {
                        dPos = (dPos / 2048 + 1) * 2048;
                        continue;
                    }
                    if (dPos + recLen > dirEnd || recLen < 34) break;

                    fs.Position = dPos;
                    byte[] rec = br.ReadBytes(recLen);
                    long extLba = BitConverter.ToUInt32(rec, 2);
                    long extSize = BitConverter.ToUInt32(rec, 10);
                    int fileFlags = rec[25];
                    int idLen = rec[32];
                    if (33 + idLen > recLen) break;

                    if (idLen == 1 && (rec[33] == 0 || rec[33] == 1))
                    {
                        dPos += recLen;
                        continue;
                    }

                    string entryName = useJoliet
                        ? Encoding.BigEndianUnicode.GetString(rec, 33, idLen)
                        : Encoding.ASCII.GetString(rec, 33, idLen);
                    int semi = entryName.LastIndexOf(';');
                    if (semi > 0) entryName = entryName.Substring(0, semi);
                    if (!useJoliet) entryName = entryName.TrimEnd('.');
                    string fullPath = dir.Path.Length == 0 ? entryName : dir.Path + "\\" + entryName;

                    if ((fileFlags & 0x02) != 0)
                    {
                        map.Directories.Add(fullPath);
                        queue.Enqueue(new IsoDir { Lba = extLba, Size = extSize, Path = fullPath });
                    }
                    else
                    {
                        if ((fileFlags & 0x80) != 0)
                            throw new ChopException("ISO file \"" + fullPath + "\" is stored in several extents, which is not supported.");
                        long dataStart = extLba * 2048;
                        if (dataStart + extSize <= len)
                        {
                            ArchiveBlock b = new ArchiveBlock();
                            b.Name = fullPath;
                            b.BlockStart = dataStart;
                            b.DataStart = dataStart;
                            b.DataLength = extSize;
                            b.UnpLength = extSize;
                            map.Blocks.Add(b);
                        }
                        else
                        {
                            beyond++;
                        }
                    }
                    dPos += recLen;
                }
            }
            if (beyond > 0)
                map.Warnings.Add(beyond + " entr" + (beyond == 1 ? "y lies" : "ies lie")
                    + " beyond the end of the image (already extracted by an earlier run, or the image is truncated).");
        }

        private sealed class IsoDir
        {
            public long Lba;
            public long Size;
            public string Path;
        }

        // ------------------------------------------------------------------ TAR

        private static bool LooksLikeTar(byte[] head)
        {
            return head.Length >= 512 && TarChecksumOk(head, 0);
        }

        private static bool TarChecksumOk(byte[] hdr, int off)
        {
            string stored = Encoding.ASCII.GetString(hdr, off + 148, 8).Trim('\0', ' ');
            if (stored.Length == 0) return false;
            long want;
            try { want = Convert.ToInt64(stored, 8); }
            catch (Exception) { return false; }
            long unsignedSum = 0, signedSum = 0;
            for (int i = 0; i < 512; i++)
            {
                byte c = (i >= 148 && i < 156) ? (byte)' ' : hdr[off + i];
                unsignedSum += c;
                signedSum += (sbyte)c;
            }
            return want == unsignedSum || want == signedSum;
        }

        private static long ParseTarSize(byte[] hdr)
        {
            if ((hdr[124] & 0x80) != 0)
            {
                if (hdr[124] == 0xFF) return -1; // negative
                long v = hdr[124] & 0x7F;
                for (int i = 125; i < 136; i++)
                {
                    if (v > (long.MaxValue >> 8)) return -1;
                    v = (v << 8) | hdr[i];
                }
                return v;
            }
            string s = Encoding.ASCII.GetString(hdr, 124, 12).Trim('\0', ' ');
            if (s.Length == 0) return 0;
            long r = 0;
            foreach (char c in s)
            {
                if (c < '0' || c > '7') return -1;
                r = (r << 3) + (long)(c - '0');
            }
            return r;
        }

        private static string TarString(byte[] hdr, int off, int count)
        {
            int n = 0;
            while (n < count && hdr[off + n] != 0) n++;
            return DecodeName(hdr, off, n, Encoding.GetEncoding("iso-8859-1"));
        }

        private static void ParseTar(Stream fs, ArchiveMap map)
        {
            long len = fs.Length;
            BinaryReader br = new BinaryReader(fs);
            long pos = 0;
            long groupStart = -1;
            string longName = null, paxPath = null;
            long paxSize = -1;

            while (true)
            {
                if (pos == len) { map.CleanEnd = true; break; }
                if (pos + 512 > len) break;

                fs.Position = pos;
                byte[] hdr = br.ReadBytes(512);
                bool allZero = true;
                for (int i = 0; i < 512; i++)
                    if (hdr[i] != 0) { allZero = false; break; }
                if (allZero) { map.CleanEnd = true; break; }
                if (!TarChecksumOk(hdr, 0)) break;

                char typeFlag = (char)hdr[156];
                long size = ParseTarSize(hdr);
                if (size < 0) break;
                bool isMeta = typeFlag == 'L' || typeFlag == 'K' || typeFlag == 'x' || typeFlag == 'g';
                if (!isMeta && paxSize >= 0) size = paxSize;

                long dataStart = pos + 512;
                if (dataStart + size > len) break;
                long padded = (size + 511) / 512 * 512;
                long next = dataStart + padded;
                if (next > len) next = len; // last entry written without its padding

                if (groupStart < 0) groupStart = pos;

                if (isMeta)
                {
                    if (size > 1024 * 1024) break;
                    byte[] data = new byte[(int)size];
                    fs.Position = dataStart;
                    if (size > 0) ReadFully(fs, data, (int)size);
                    if (typeFlag == 'L')
                    {
                        int n = 0;
                        while (n < data.Length && data[n] != 0) n++;
                        longName = DecodeName(data, 0, n, Encoding.GetEncoding("iso-8859-1"));
                    }
                    else if (typeFlag == 'x')
                    {
                        ParsePax(data, ref paxPath, ref paxSize);
                    }
                    pos = next;
                    continue;
                }

                string name = TarString(hdr, 0, 100);
                bool ustar = hdr[257] == (byte)'u' && hdr[258] == (byte)'s' && hdr[259] == (byte)'t'
                             && hdr[260] == (byte)'a' && hdr[261] == (byte)'r' && hdr[262] == 0;
                if (ustar)
                {
                    string prefix = TarString(hdr, 345, 155);
                    if (prefix.Length > 0) name = prefix + "/" + name;
                }
                if (paxPath != null) name = paxPath;
                if (longName != null) name = longName;

                if (typeFlag == '0' || typeFlag == '\0' || typeFlag == '7')
                {
                    if (name.EndsWith("/", StringComparison.Ordinal))
                    {
                        map.Directories.Add(name.TrimEnd('/'));
                    }
                    else
                    {
                        ArchiveBlock b = new ArchiveBlock();
                        b.Name = name;
                        b.BlockStart = groupStart;
                        b.DataStart = dataStart;
                        b.DataLength = size;
                        b.UnpLength = size;
                        map.Blocks.Add(b);
                    }
                }
                else if (typeFlag == '5')
                {
                    map.Directories.Add(name.TrimEnd('/'));
                }
                else
                {
                    map.Warnings.Add("Skipped link/special entry: " + name);
                }

                longName = null;
                paxPath = null;
                paxSize = -1;
                groupStart = -1;
                pos = next;
            }
        }

        private static void ParsePax(byte[] data, ref string path, ref long size)
        {
            int p = 0;
            while (p < data.Length)
            {
                int sp = p;
                long recLen = 0;
                while (sp < data.Length && data[sp] >= (byte)'0' && data[sp] <= (byte)'9')
                {
                    recLen = recLen * 10 + (data[sp] - (byte)'0');
                    sp++;
                }
                if (sp >= data.Length || data[sp] != (byte)' ' || recLen <= 0 || p + recLen > data.Length) break;
                int kvStart = sp + 1;
                int kvEnd = (int)(p + recLen);
                if (kvEnd > kvStart && data[kvEnd - 1] == (byte)'\n') kvEnd--;
                int eq = Array.IndexOf(data, (byte)'=', kvStart, kvEnd - kvStart);
                if (eq > 0)
                {
                    string key = Encoding.ASCII.GetString(data, kvStart, eq - kvStart);
                    string val = Encoding.UTF8.GetString(data, eq + 1, kvEnd - eq - 1);
                    if (key == "path") path = val;
                    else if (key == "size")
                    {
                        long v;
                        if (long.TryParse(val, NumberStyles.None, CultureInfo.InvariantCulture, out v)) size = v;
                    }
                }
                p += (int)recLen;
            }
        }
    }
}
