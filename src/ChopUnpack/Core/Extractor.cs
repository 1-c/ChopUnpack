// ChopUnpack - Zero-temp in-place multi-format archive extractor
// Copyright (c) 2026 1-c - MIT License

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Threading;

namespace ChopUnpack.Core
{
    /// <summary>
    /// Extracts files from the END of an archive towards its start and truncates the archive
    /// after each verified file, so only the single largest file needs free space.
    /// </summary>
    public sealed class Extractor
    {
        public event Action<LogLevel, string> Log;

        /// <summary>index (1-based), total, entry name, unpacked size.</summary>
        public event Action<int, int, string, long> FileStarted;

        /// <summary>bytes written so far for the current file, current file size.</summary>
        public event Action<long, long> FileProgress;

        /// <summary>unpacked bytes finished so far, unpacked bytes in total.</summary>
        public event Action<long, long> OverallProgress;

        /// <summary>Replaceable for tests; returns free bytes on the volume that holds the given path.</summary>
        public Func<string, long> FreeSpaceProvider = DiskSpace.GetFreeBytes;

        private string _password;

        private void Say(LogLevel level, string message)
        {
            Action<LogLevel, string> h = Log;
            if (h != null) h(level, message);
        }

        private sealed class PlanItem
        {
            public ArchiveBlock Block;
            public string Target;
            public long ChopTo;
            public bool Skip;
        }

        public ExtractionResult Run(ExtractOptions options, CancellationToken ct)
        {
            ExtractionResult res = new ExtractionResult();
            try
            {
                RunCore(options, ct, res);
            }
            catch (OperationCanceledException)
            {
                res.Outcome = ExtractOutcome.Cancelled;
                res.Message = "Stopped. " + res.Extracted + " of " + res.Total
                    + " files were extracted; the rest are still inside the (shortened) archive. Run again to continue.";
                Say(LogLevel.Warning, res.Message);
            }
            catch (PasswordRequiredException ex)
            {
                res.Outcome = ExtractOutcome.Stopped;
                res.NeedsPassword = true;
                res.Message = ex.Message;
                Say(LogLevel.Warning, ex.Message);
            }
            catch (WrongPasswordException ex)
            {
                res.Outcome = ExtractOutcome.Stopped;
                res.WrongPassword = true;
                res.Message = ex.Message;
                Say(LogLevel.Error, ex.Message);
            }
            catch (ChopException ex)
            {
                res.Outcome = ExtractOutcome.Stopped;
                res.Message = ex.Message;
                Say(LogLevel.Error, ex.Message);
            }
            catch (Exception ex)
            {
                res.Outcome = ExtractOutcome.Stopped;
                res.Message = ex.Message;
                Say(LogLevel.Error, "Stopped: " + ex.Message);
            }
            return res;
        }

        private void RunCore(ExtractOptions o, CancellationToken ct, ExtractionResult res)
        {
            if (o == null || string.IsNullOrWhiteSpace(o.Archive)) throw new ChopException("No archive selected.");
            if (string.IsNullOrWhiteSpace(o.Dest)) throw new ChopException("No destination folder selected.");

            string archivePath = Path.GetFullPath(o.Archive.Trim().Trim('"'));
            if (!File.Exists(archivePath)) throw new ChopException("Archive not found: " + archivePath);

            string sep = Path.DirectorySeparatorChar.ToString();
            string destFull = Path.GetFullPath(o.Dest.Trim().Trim('"'));
            string destRoot = destFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + sep;
            Directory.CreateDirectory(PathSafety.LongPath(destRoot));

            FileStream fs = OpenArchive(archivePath);
            ArchiveMap map = null;
            bool finished = false;
            try
            {
                map = ArchiveParser.Parse(fs);
                _password = o.Password;
                if (string.IsNullOrEmpty(o.Password))
                    foreach (ArchiveBlock eb in map.Blocks)
                        if (eb.EncMode != 0 || eb.RarEnc != 0) throw new PasswordRequiredException();
                Say(LogLevel.Info, "Format: " + map.FormatName + " | " + map.Blocks.Count + " file(s) mapped.");
                int shown = 0;
                foreach (string w in map.Warnings)
                {
                    if (shown++ >= 20) { Say(LogLevel.Warning, "(more warnings hidden)"); break; }
                    Say(LogLevel.Warning, w);
                }

                // Folders first (also keeps empty folders).
                foreach (string d in map.Directories)
                {
                    bool ren;
                    string dir = PathSafety.ResolveTarget(destRoot, d, out ren);
                    Directory.CreateDirectory(PathSafety.LongPath(dir));
                }

                if (map.Blocks.Count == 0)
                {
                    if (!map.CleanEnd)
                        throw new ChopException("The archive could not be read (damaged or truncated?). Nothing was changed.");
                    res.Outcome = ExtractOutcome.NothingToDo;
                    res.Message = "No extractable files found inside the archive (it may already be completely extracted).";
                    Say(LogLevel.Warning, res.Message);
                    return;
                }

                bool caseInsensitive = PathSafety.IsCaseInsensitive(destRoot);
                List<PlanItem> items = BuildPlan(map, destRoot, caseInsensitive);
                res.Total = items.Count;

                long largest = 0;
                string largestName = "";
                long totalBytes = 0;
                foreach (PlanItem it in items)
                {
                    if (it.Skip) continue;
                    totalBytes += it.Block.UnpLength;
                    if (it.Block.UnpLength > largest) { largest = it.Block.UnpLength; largestName = it.Block.Name; }
                }

                long free0 = FreeSpaceProvider(destRoot);
                Say(LogLevel.Info, "Largest unpacked file: " + largestName + " (" + Fmt.Bytes(largest) + ")");
                Say(LogLevel.Info, "Free space on the destination drive: " + Fmt.Bytes(free0));

                string archiveRoot = DiskSpace.MountPointOf(archivePath);
                string destDriveRoot = DiskSpace.MountPointOf(destRoot);
                if (!string.Equals(archiveRoot, destDriveRoot, PathSafety.PathComparison))
                    Say(LogLevel.Warning, "The destination is on a different drive than the archive. Cutting files off the archive frees space on the "
                        + "archive's drive, not on the destination, so the destination must be able to hold everything.");

                if (free0 < largest + o.BufferBytes)
                    throw new ChopException("Not enough free space for the largest file (" + Fmt.Bytes(largest) + "). Need "
                        + Fmt.Bytes(largest + o.BufferBytes) + " free including the safety buffer, but only " + Fmt.Bytes(free0)
                        + " is available. Nothing was changed.");

                byte[] buffer = new byte[8 * 1024 * 1024];
                long doneBytes = 0;
                bool warnedNoSpaceGain = false;
                Action<long, long> overall = OverallProgress;
                if (overall != null) overall(0, totalBytes);

                for (int i = 0; i < items.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    PlanItem it = items[i];
                    ArchiveBlock b = it.Block;
                    int number = i + 1;

                    long freeBefore = FreeSpaceProvider(destRoot);
                    long freeAfterExtract = freeBefore;

                    if (it.Skip)
                    {
                        Say(LogLevel.Warning, "[" + number + "/" + items.Count + "] Skipping (replaced by a later entry with the same name): " + b.Name);
                    }
                    else
                    {
                        if (freeBefore < b.UnpLength + o.BufferBytes)
                        {
                            res.Outcome = ExtractOutcome.Stopped;
                            res.Message = "Not enough free space for \"" + b.Name + "\" (" + Fmt.Bytes(b.UnpLength) + ").";
                            Say(LogLevel.Error, res.Message);
                            return;
                        }

                        string targetDir = Path.GetDirectoryName(it.Target);
                        if (!string.IsNullOrEmpty(targetDir)) Directory.CreateDirectory(PathSafety.LongPath(targetDir));

                        Action<int, int, string, long> started = FileStarted;
                        if (started != null) started(number, items.Count, b.Name, b.UnpLength);
                        Say(LogLevel.Info, "[" + number + "/" + items.Count + "] Extracting (" + Fmt.Bytes(b.UnpLength) + ")"
                            + (b.Method != 0 ? " [" + ZipMethods.Name(b.Method) + "]" : "") + ": " + b.Name);

                        ExtractOne(fs, it, buffer, o.VerifyCrc, ct);
                        doneBytes += b.UnpLength;
                        if (overall != null) overall(doneBytes, totalBytes);
                        freeAfterExtract = FreeSpaceProvider(destRoot);
                    }

                    // Never cut below data that has not been extracted yet.
                    long cutBytes = 0;
                    if (it.ChopTo < fs.Length)
                    {
                        cutBytes = fs.Length - it.ChopTo;
                        fs.SetLength(it.ChopTo);
                        fs.Flush(true);
                    }
                    res.Extracted++;

                    if (!it.Skip)
                    {
                        long freeAfterChop = FreeSpaceProvider(destRoot);

                        // Space should come back right away. If it clearly does not (snapshots such as Time Machine
                        // local snapshots on macOS, or shadow copies on Windows, keep the old data alive), say so once.
                        if (!warnedNoSpaceGain && cutBytes >= 256L * 1024 * 1024 && freeAfterChop - freeAfterExtract < cutBytes / 4)
                        {
                            warnedNoSpaceGain = true;
                            Say(LogLevel.Warning, "Cutting " + Fmt.Bytes(cutBytes) + " off the archive freed much less space than expected. "
                                + "Something is probably keeping the old data alive (for example Time Machine local snapshots on a Mac, "
                                + "or Windows shadow copies). Extraction can still run out of space; the run stops safely if it does.");
                        }
                        Say(LogLevel.Success, "    Extracted & chopped (" + Fmt.Bytes(b.UnpLength) + "): " + b.Name
                            + "  [Free: " + Fmt.Bytes(freeAfterExtract) + " -> " + Fmt.Bytes(freeAfterChop) + "]");
                    }
                }

                finished = res.Extracted == items.Count;
            }
            finally
            {
                fs.Dispose();
            }

            if (!finished) return;

            res.Outcome = ExtractOutcome.Completed;
            string done = "All " + res.Total + " file(s) extracted.";
            if (o.DeleteArchiveWhenDone && map.CleanEnd)
            {
                try
                {
                    File.Delete(archivePath);
                    res.ArchiveDeleted = !File.Exists(archivePath);
                }
                catch (Exception ex)
                {
                    Say(LogLevel.Warning, "Could not delete the archive: " + ex.Message);
                }
                done += res.ArchiveDeleted ? " The archive was removed." : " The leftover archive file could not be deleted.";
            }
            else if (!map.CleanEnd)
            {
                done += " The archive was kept because some trailing data in it could not be understood.";
            }
            else
            {
                done += " The (now empty) archive was kept.";
            }
            res.Message = done;
            Say(LogLevel.Success, done);
        }

        private static FileStream OpenArchive(string path)
        {
            try
            {
                return new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1 << 16, FileOptions.None);
            }
            catch (UnauthorizedAccessException)
            {
                throw new ChopException("Cannot open the archive for writing. It may be read-only, protected, or open in another program.");
            }
            catch (IOException ex)
            {
                throw new ChopException("Cannot open the archive: " + ex.Message + " (is another program using it?)");
            }
        }

        private List<PlanItem> BuildPlan(ArchiveMap map, string destRoot, bool caseInsensitive)
        {
            List<PlanItem> items = new List<PlanItem>();
            int renamed = 0;
            foreach (ArchiveBlock b in map.Blocks)
            {
                bool ren;
                PlanItem it = new PlanItem();
                it.Block = b;
                it.Target = PathSafety.ResolveTarget(destRoot, b.Name, out ren);
                if (ren) renamed++;
                items.Add(it);
            }

            // Highest offset first (the order of extraction). Stable sort keeps archive order for equal offsets.
            List<PlanItem> sorted = new List<PlanItem>(items.Count);
            foreach (PlanItem it in StableSortDescending(items)) sorted.Add(it);

            // Later entries win over earlier ones with the same target.
            Dictionary<string, bool> seen = new Dictionary<string, bool>(StringComparer.Ordinal);
            int superseded = 0;
            foreach (PlanItem it in sorted)
            {
                string key = PathSafety.CollisionKey(it.Target, caseInsensitive);
                if (seen.ContainsKey(key)) { it.Skip = true; superseded++; }
                else seen[key] = true;
            }

            // Safe cut point after each entry: its own start, but never below the end of anything not yet extracted.
            long running = 0;
            long[] remainingMax = new long[sorted.Count];
            for (int i = sorted.Count - 1; i >= 0; i--)
            {
                remainingMax[i] = running;
                if (sorted[i].Block.End > running) running = sorted[i].Block.End;
            }
            for (int i = 0; i < sorted.Count; i++)
                sorted[i].ChopTo = Math.Max(sorted[i].Block.BlockStart, remainingMax[i]);

            if (renamed > 0)
                Say(LogLevel.Warning, renamed + " file name(s) contained characters Windows does not allow and were adjusted.");
            if (superseded > 0)
                Say(LogLevel.Warning, superseded + " entr" + (superseded == 1 ? "y" : "ies") + " share a name with a later entry and will be skipped.");
            return sorted;
        }

        private static IEnumerable<PlanItem> StableSortDescending(List<PlanItem> items)
        {
            List<KeyValuePair<int, PlanItem>> indexed = new List<KeyValuePair<int, PlanItem>>();
            for (int i = 0; i < items.Count; i++) indexed.Add(new KeyValuePair<int, PlanItem>(i, items[i]));
            indexed.Sort(delegate (KeyValuePair<int, PlanItem> x, KeyValuePair<int, PlanItem> y)
            {
                int c = y.Value.Block.DataStart.CompareTo(x.Value.Block.DataStart);
                if (c != 0) return c;
                c = y.Value.Block.BlockStart.CompareTo(x.Value.Block.BlockStart);
                if (c != 0) return c;
                return y.Key.CompareTo(x.Key); // later archive position first
            });
            foreach (KeyValuePair<int, PlanItem> kv in indexed) yield return kv.Value;
        }

        private void ExtractOne(FileStream fs, PlanItem it, byte[] buffer, bool verifyCrc, CancellationToken ct)
        {
            ArchiveBlock b = it.Block;
            string path = PathSafety.LongPath(it.Target);
            bool ok = false;
            FileStream outFs = null;
            try
            {
                outFs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.SequentialScan);

                bool doCrc = (verifyCrc || b.EncMode == 1 || b.RarEnc != 0) && b.HasCrc; // a password can only be confirmed by the CRC for some formats
                uint crc = Crc32.Seed;
                long remaining = b.UnpLength;
                long written = 0;
                Stopwatch sw = Stopwatch.StartNew();
                long lastReport = -1000;

                Stream src;
                Stream decoder = null;
                IEntryVerifier verifier = null;
                Stream comp;
                if (b.EncMode != 0)
                    comp = ZipCrypt.Open(b, new BoundedStream(fs, b.DataStart, b.DataLength), _password, out verifier);
                else if (b.RarEnc != 0)
                    comp = RarCrypt.Open(b, new BoundedStream(fs, b.DataStart, b.DataLength), _password);
                else
                    comp = null;
                if (b.Method != 0)
                {
                    decoder = ZipMethods.Open(b, comp ?? new BoundedStream(fs, b.DataStart, b.DataLength));
                    src = decoder;
                }
                else if (comp != null)
                {
                    src = comp;
                }
                else
                {
                    fs.Position = b.DataStart;
                    src = fs;
                }

                try
                {
                    while (remaining > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        int want = (int)Math.Min((long)buffer.Length, remaining);
                        int n = src.Read(buffer, 0, want);
                        if (n <= 0)
                            throw new ChopException(b.Method != 0
                                ? "Compressed data of \"" + b.Name + "\" is damaged or ends early. Nothing was cut off for this file."
                                : "Unexpected end of archive data while reading \"" + b.Name + "\".");
                        outFs.Write(buffer, 0, n);
                        if (doCrc) crc = Crc32.Update(crc, buffer, 0, n);
                        written += n;
                        remaining -= n;

                        long now = sw.ElapsedMilliseconds;
                        if (remaining == 0 || now - lastReport >= 100)
                        {
                            lastReport = now;
                            Action<long, long> p = FileProgress;
                            if (p != null) p(written, b.UnpLength);
                        }
                    }
                }
                finally
                {
                    if (decoder != null) decoder.Dispose();
                }

                if (b.UnpLength == 0)
                {
                    Action<long, long> p0 = FileProgress;
                    if (p0 != null) p0(0, 0);
                }

                if (verifier != null) verifier.Verify();

                uint finalCrc = crc ^ 0xFFFFFFFFu;
                ICrcTransform tweak = src as ICrcTransform;
                if (tweak != null) finalCrc = tweak.Transform(finalCrc);
                if (doCrc && finalCrc != b.Crc && b.RarEnc != 0)
                    throw new WrongPasswordException("The password is wrong, or the data of \"" + b.Name
                        + "\" is damaged (a RAR archive cannot tell the two apart). Nothing was cut off for this file.");
                if (doCrc && finalCrc != b.Crc)
                    throw new ChopException(b.EncMode != 0
                        ? "CRC check failed for \"" + b.Name + "\" (the data is damaged, or the password is wrong). Nothing was cut off for this file."
                        : "CRC check failed for \"" + b.Name + "\" (the data is damaged, or the entry is encrypted). Nothing was cut off for this file.");

                outFs.Flush(true); // make sure it is really on disk before the source bytes are discarded
                outFs.Dispose();
                outFs = null;

                FileInfo fi = new FileInfo(path);
                if (!fi.Exists || fi.Length != b.UnpLength)
                    throw new ChopException("Byte verification failed for \"" + b.Name + "\". Stopping safely; nothing was cut off for this file.");
                ok = true;
            }
            finally
            {
                if (outFs != null) outFs.Dispose();
                if (!ok)
                {
                    try { File.Delete(path); } catch (Exception) { }
                }
            }
        }
    }
}
