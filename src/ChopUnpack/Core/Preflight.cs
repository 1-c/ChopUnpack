// ChopUnpack - Zero-temp in-place multi-format archive extractor
// Copyright (c) 2026 1-c - MIT License

using System;
using System.IO;

namespace ChopUnpack.Core
{
    /// <summary>What a look at the archive found, and the warning to show before anything is changed.</summary>
    public sealed class PreflightInfo
    {
        public string Format = "";
        public int Files;
        public long TotalBytes;
        public long LargestFile;

        /// <summary>False when a stopped run could not be continued.</summary>
        public bool CanResume = true;
        public bool Encrypted;

        /// <summary>Set when the archive cannot be handled at all; no warning is needed, the message says why.</summary>
        public string Error;

        /// <summary>The full text for the "archive will be destroyed" dialog (without the final question).</summary>
        public string Warning = "";
    }

    /// <summary>Reads the archive's structure (without changing it) so the warning can match the format.</summary>
    public static class Preflight
    {
        public static PreflightInfo Inspect(string archivePath)
        {
            PreflightInfo info = new PreflightInfo();
            try
            {
                using (FileStream fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    ArchiveMap map = ArchiveParser.Parse(fs);
                    info.Format = map.FormatName;
                    info.Files = map.Blocks.Count;
                    foreach (ArchiveBlock b in map.Blocks)
                    {
                        info.TotalBytes += b.UnpLength;
                        if (b.UnpLength > info.LargestFile) info.LargestFile = b.UnpLength;
                        if (b.EncMode != 0 || b.RarEnc != 0) info.Encrypted = true;
                    }
                    info.CanResume = !map.ResumeBlocked;
                    info.Warning = BuildWarning(info, map, Path.GetFileName(archivePath));
                }
            }
            catch (ChopException ex)
            {
                info.Error = ex.Message;
            }
            catch (IOException ex)
            {
                info.Error = "Cannot read the archive: " + ex.Message;
            }
            catch (UnauthorizedAccessException)
            {
                info.Error = "Cannot read the archive. It may be protected or open in another program.";
            }
            return info;
        }

        private static string BuildWarning(PreflightInfo info, ArchiveMap map, string fileName)
        {
            string fmt = info.Format;
            string what = fmt + (map.StreamWritten ? ", written as a stream" : "") + (info.Encrypted ? ", password-protected" : "")
                + " | " + info.Files + " file(s), " + Fmt.Bytes(info.TotalBytes) + " in total, largest " + Fmt.Bytes(info.LargestFile);

            string text = "Archive: " + fileName + "\n" + what + "\n\n"
                + "ChopUnpack extracts files from the END of the archive and permanently cuts each one off the archive as soon as it has been extracted and verified.\n\n"
                + "The archive file will be destroyed by this process and cannot be restored.\n\n";

            if (!info.CanResume)
            {
                text += "THIS ARCHIVE CANNOT BE RESUMED. It is a password-protected ZIP that was written as a stream: once the first file is cut off, "
                    + "its index is gone and the tool can no longer tell where the next file ends. If you stop part-way, the files already extracted stay in the "
                    + "destination folder, but the rest of the archive can no longer be extracted. Let it run to the end without stopping, and keep enough free space "
                    + "(at least " + Fmt.Bytes(info.LargestFile) + " for the largest file plus your cushion).";
            }
            else
            {
                text += "If you stop part-way, the files already extracted stay in the destination folder and the remaining ones stay in the (shortened) archive; "
                    + "start again with the same archive to continue.";
                if (fmt.StartsWith("ZIP", StringComparison.Ordinal))
                {
                    text += " After the first file is cut off, the ZIP's index is gone, so other programs can no longer open the rest; only ChopUnpack can continue it.";
                    if (map.StreamWritten)
                        text += " This ZIP was written as a stream, so continuing a stopped run re-reads the remaining files once to find where each one ends, which takes longer.";
                }
                else if (fmt.StartsWith("RAR", StringComparison.Ordinal))
                    text += " The shortened RAR is no longer a complete archive, so use ChopUnpack (not WinRAR) to continue.";
                else if (fmt.StartsWith("ISO", StringComparison.Ordinal))
                    text += " A shortened ISO can no longer be mounted; only ChopUnpack can continue it.";
                else if (fmt.StartsWith("TAR", StringComparison.Ordinal))
                    text += " The shortened TAR is missing its end marker, so other programs may complain about it; ChopUnpack can still continue it.";
            }

            if (info.Encrypted)
                text += "\n\nYou will be asked for the password. A wrong password is refused before anything is cut.";
            text += "\n\nFiles with the same names in the destination folder will be overwritten.";
            return text;
        }
    }
}
