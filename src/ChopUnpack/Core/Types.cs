// ChopUnpack - Zero-temp in-place multi-format archive extractor
// Copyright (c) 2026 1-c - MIT License

using System;
using System.Collections.Generic;

namespace ChopUnpack.Core
{
    /// <summary>One extractable file stored inside an archive.</summary>
    public sealed class ArchiveBlock
    {
        /// <summary>Entry name exactly as stored in the archive.</summary>
        public string Name;

        /// <summary>Offset of the first byte that belongs to this entry (its header, or its data for ISO).</summary>
        public long BlockStart;

        /// <summary>Offset of the entry's data.</summary>
        public long DataStart;

        /// <summary>Number of bytes the entry occupies inside the archive.</summary>
        public long DataLength;

        /// <summary>Number of bytes after extraction.</summary>
        public long UnpLength;

        public bool IsDeflate;

        /// <summary>ZIP compression method (0 = Store, 8 = Deflate, ...). Unused for other formats.</summary>
        public int Method;

        public bool HasCrc;
        public uint Crc;

        /// <summary>0 = not encrypted, 1 = ZipCrypto (traditional ZIP password), 2 = WinZip AES.</summary>
        public int EncMode;

        /// <summary>WinZip AES strength: 1 = AES-128, 2 = AES-192, 3 = AES-256.</summary>
        public int AesStrength;

        /// <summary>ZIP DOS time of the entry (used by the ZipCrypto password check).</summary>
        public ushort DosTime;

        /// <summary>RAR data encryption: 0 = none, 3 = RAR 3/4 (AES-128), 5 = RAR 5 (AES-256).</summary>
        public int RarEnc;

        /// <summary>RAR key-derivation salt (8 bytes for RAR 3/4, 16 for RAR 5; null when the entry has none).</summary>
        public byte[] RarSalt;

        /// <summary>RAR 5 initialisation vector (16 bytes).</summary>
        public byte[] RarIv;

        /// <summary>RAR 5 key-derivation cost, as a power of two.</summary>
        public int RarKdfLog2;

        /// <summary>RAR 5 password check value (12 bytes), or null.</summary>
        public byte[] RarCheck;

        /// <summary>RAR 5: the stored CRC-32 is a keyed digest of the real one.</summary>
        public bool RarTweaked;

        /// <summary>First offset after the entry's data.</summary>
        public long End { get { return DataStart + DataLength; } }
    }

    /// <summary>Result of scanning an archive's structure.</summary>
    public sealed class ArchiveMap
    {
        public string FormatName = "UNKNOWN";
        public readonly List<ArchiveBlock> Blocks = new List<ArchiveBlock>();
        public readonly List<string> Directories = new List<string>();
        public readonly List<string> Warnings = new List<string>();

        /// <summary>
        /// True when scanning reached the real end of the archive (end marker or end of file).
        /// When false, some trailing bytes could not be understood and the archive is never deleted automatically.
        /// </summary>
        public bool CleanEnd;

        /// <summary>At least one ZIP entry keeps its size and CRC after its data (a "stream-written" ZIP).</summary>
        public bool StreamWritten;

        /// <summary>
        /// A stopped run could not be continued: the archive needs its index (which the first cut removes)
        /// to find where encrypted, stream-written entries end.
        /// </summary>
        public bool ResumeBlocked;

        /// <summary>At least one file in the archive needs a password.</summary>
        public bool Encrypted;
    }

    /// <summary>An expected, user-presentable failure (unsupported format, no space, ...).</summary>
    public class ChopException : Exception
    {
        public ChopException(string message) : base(message) { }
    }

    /// <summary>The archive has encrypted files and no password was given.</summary>
    public sealed class PasswordRequiredException : ChopException
    {
        public PasswordRequiredException() : base("This archive is password-protected. Enter the password and start again.") { }
    }

    /// <summary>The password given does not open the archive's encrypted files.</summary>
    public sealed class WrongPasswordException : ChopException
    {
        public WrongPasswordException() : base("The password is wrong for this archive. Nothing was changed for that file.") { }
        public WrongPasswordException(string message) : base(message) { }
    }

    public enum LogLevel
    {
        Info,
        Success,
        Warning,
        Error
    }

    public enum ExtractOutcome
    {
        Completed,
        Cancelled,
        Stopped,
        NothingToDo
    }

    public sealed class ExtractOptions
    {
        public string Archive;
        public string Dest;

        /// <summary>Free space that must remain on the destination drive after each file.</summary>
        public long BufferBytes = 5L * 1024 * 1024 * 1024;

        /// <summary>Compare the CRC-32 of every extracted file with the archive's before cutting it off.</summary>
        public bool VerifyCrc = true;

        /// <summary>Delete the (empty) archive once every file has been extracted.</summary>
        public bool DeleteArchiveWhenDone = true;

        /// <summary>Password for encrypted ZIP entries (null or empty when there is none).</summary>
        public string Password;
    }

    public sealed class ExtractionResult
    {
        public ExtractOutcome Outcome = ExtractOutcome.Stopped;
        public int Extracted;
        public int Total;
        public bool ArchiveDeleted;
        public string Message = "";

        /// <summary>The archive is password-protected and no password was supplied.</summary>
        public bool NeedsPassword;

        /// <summary>A password was supplied but it does not fit.</summary>
        public bool WrongPassword;
    }

    internal static class Fmt
    {
        public static string Bytes(long b)
        {
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double v = b;
            int u = 0;
            while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
            return u == 0
                ? b.ToString(System.Globalization.CultureInfo.InvariantCulture) + " B"
                : v.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + " " + units[u];
        }
    }
}
