// ChopUnpack - Zero-temp in-place multi-format archive extractor
// Copyright (c) 2026 1-c - MIT License

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace ChopUnpack.Core
{
    /// <summary>Read-only view of a section of another stream; keeps a decompressor from reading past its entry.</summary>
    internal sealed class BoundedStream : Stream
    {
        private readonly Stream _inner;
        private long _remaining;

        public BoundedStream(Stream inner, long start, long length)
        {
            _inner = inner;
            _inner.Position = start;
            _remaining = length;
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

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_remaining <= 0) return 0;
            if (count > _remaining) count = (int)_remaining;
            int n = _inner.Read(buffer, offset, count);
            if (n > 0) _remaining -= n;
            return n;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
        public override void SetLength(long value) { throw new NotSupportedException(); }
        public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
    }

    internal static class DiskSpace
    {
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool GetDiskFreeSpaceEx(
            string lpDirectoryName,
            out ulong lpFreeBytesAvailable,
            out ulong lpTotalNumberOfBytes,
            out ulong lpTotalNumberOfFreeBytes);

        /// <summary>Free bytes available to the current user on the volume that holds <paramref name="path"/>.</summary>
        public static long GetFreeBytes(string path)
        {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT)
            {
                try
                {
                    ulong free, total, totalFree;
                    string dir = path;
                    if (!dir.EndsWith("\\")) dir += "\\";
                    if (GetDiskFreeSpaceEx(dir, out free, out total, out totalFree))
                        return (long)free;
                }
                catch (EntryPointNotFoundException) { }
                catch (DllNotFoundException) { }
            }
            return new DriveInfo(MountPointOf(path)).AvailableFreeSpace;
        }

        /// <summary>
        /// The drive (Windows) or mount point (macOS/Linux) that holds <paramref name="path"/>.
        /// On Unix every path starts at "/", so the root alone says nothing about which volume is meant;
        /// the longest matching mount point is used instead (e.g. /Volumes/External).
        /// </summary>
        public static string MountPointOf(string path)
        {
            string full = Path.GetFullPath(path);
            if (Path.DirectorySeparatorChar == '\\') return Path.GetPathRoot(full) ?? "";

            string best = "/";
            int bestLen = 1;
            try
            {
                foreach (DriveInfo d in DriveInfo.GetDrives())
                {
                    string root = d.RootDirectory.FullName;
                    string trimmed = root.TrimEnd('/');
                    if (trimmed.Length <= bestLen) continue;
                    if (full.Equals(trimmed, StringComparison.Ordinal) || full.StartsWith(trimmed + "/", StringComparison.Ordinal))
                    {
                        best = root;
                        bestLen = trimmed.Length;
                    }
                }
            }
            catch (Exception) { }
            return best;
        }
    }

    internal static class PathSafety
    {
        private static readonly bool IsWindows = Path.DirectorySeparatorChar == '\\';

        private static readonly string[] Reserved =
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        };

        private static readonly bool IsMac = DetectMac();

        private static bool DetectMac()
        {
            try { return System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.OSX); }
            catch (Exception) { return false; }
        }

        public static StringComparison PathComparison
        {
            get { return IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal; }
        }

        /// <summary>
        /// Finds out whether the folder is on a case-insensitive file system (default on Windows and macOS, but both can be configured
        /// either way per volume or folder) by creating a probe file and looking for it under a differently-cased name.
        /// </summary>
        public static bool IsCaseInsensitive(string dir)
        {
            try
            {
                string name = ".chopunpack-probe-" + Guid.NewGuid().ToString("N").ToUpperInvariant();
                string probe = Path.Combine(dir, name);
                using (File.Create(LongPath(probe))) { }
                try
                {
                    return File.Exists(LongPath(Path.Combine(dir, name.ToLowerInvariant())));
                }
                finally
                {
                    try { File.Delete(LongPath(probe)); } catch (Exception) { }
                }
            }
            catch (Exception)
            {
                return IsWindows || IsMac; // safe default: assume names that differ only in case collide
            }
        }

        /// <summary>
        /// Key under which two target paths are the same file on this volume.
        /// macOS also treats differently-composed Unicode (é as one character or as e + accent) as the same name.
        /// </summary>
        public static string CollisionKey(string path, bool caseInsensitive)
        {
            string p = path;
            if (IsMac)
            {
                try { p = p.Normalize(NormalizationForm.FormC); } catch (ArgumentException) { }
            }
            return caseInsensitive ? p.ToUpperInvariant() : p;
        }

        /// <summary>
        /// Maps an archive entry name to a full path inside <paramref name="destRoot"/>.
        /// Rejects anything that would escape the destination ("..").
        /// On Windows, characters that cannot appear in file names are replaced (reported through <paramref name="renamed"/>).
        /// </summary>
        public static string ResolveTarget(string destRoot, string entryName, out bool renamed)
        {
            renamed = false;
            string[] parts = entryName.Replace('\\', '/').Split('/');
            List<string> clean = new List<string>();
            foreach (string raw in parts)
            {
                if (raw.Length == 0 || raw == ".") continue;
                if (raw == "..")
                    throw new ChopException("Unsafe path in archive (contains \"..\"): " + entryName);
                string seg = IsWindows ? SanitizeWindowsSegment(raw) : raw.Replace('\0', '_');
                if (!string.Equals(seg, raw, StringComparison.Ordinal)) renamed = true;
                clean.Add(seg);
            }
            if (clean.Count == 0)
                throw new ChopException("Archive contains an entry with an empty name.");

            string full = Path.GetFullPath(Path.Combine(destRoot, string.Join(Path.DirectorySeparatorChar.ToString(), clean.ToArray())));
            if (!full.StartsWith(destRoot, PathComparison))
                throw new ChopException("Unsafe path in archive (escapes the destination folder): " + entryName);
            return full;
        }

        private static string SanitizeWindowsSegment(string seg)
        {
            StringBuilder sb = new StringBuilder(seg.Length);
            foreach (char c in seg)
            {
                if (c < 32 || c == '<' || c == '>' || c == ':' || c == '"' || c == '|' || c == '?' || c == '*')
                    sb.Append('_');
                else
                    sb.Append(c);
            }
            string s = sb.ToString().TrimEnd(' ', '.');
            if (s.Length == 0) s = "_";
            int dot = s.IndexOf('.');
            string stem = dot >= 0 ? s.Substring(0, dot) : s;
            if (Array.IndexOf(Reserved, stem.TrimEnd(' ').ToUpperInvariant()) >= 0) s = "_" + s;
            return s;
        }

        /// <summary>Adds the \\?\ prefix on Windows so paths longer than 260 characters work.</summary>
        public static string LongPath(string fullPath)
        {
            if (!IsWindows) return fullPath;
            if (fullPath.StartsWith(@"\\?\", StringComparison.Ordinal)) return fullPath;
            if (fullPath.StartsWith(@"\\", StringComparison.Ordinal)) return @"\\?\UNC\" + fullPath.Substring(2);
            return @"\\?\" + fullPath;
        }
    }
}
