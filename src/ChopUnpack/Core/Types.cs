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
    }

    /// <summary>An expected, user-presentable failure (unsupported format, no space, ...).</summary>
    public class ChopException : Exception
    {
        public ChopException(string message) : base(message) { }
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
    }

    public sealed class ExtractionResult
    {
        public ExtractOutcome Outcome = ExtractOutcome.Stopped;
        public int Extracted;
        public int Total;
        public bool ArchiveDeleted;
        public string Message = "";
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
