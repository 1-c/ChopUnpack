// ChopUnpack for macOS - Zero-temp in-place multi-format archive extractor
// Copyright (c) 2026 1-c - MIT License

using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using ChopUnpack.Core;

namespace ChopUnpack.Mac
{
    /// <summary>
    /// "ChopUnpack --selftest": runs the real extraction engine on a small generated ZIP inside the shipped app.
    /// The build uses it to prove that trimming unused parts of .NET did not break anything the engine needs.
    /// </summary>
    internal static class SelfTest
    {
        public static int Run()
        {
            string dir = Path.Combine(Path.GetTempPath(), "chopunpack-selftest-" + Guid.NewGuid().ToString("N"));
            int failures = 0;
            try
            {
                Directory.CreateDirectory(dir);
                string zip = Path.Combine(dir, "test.zip");
                string dest = Path.Combine(dir, "out");

                byte[] big = new byte[3000000];
                new Random(7).NextBytes(big);
                StringBuilder sb = new StringBuilder();
                for (int i = 0; i < 20000; i++) sb.Append("hello chopunpack ").Append(i).Append('\n');
                byte[] text = Encoding.UTF8.GetBytes(sb.ToString());
                byte[] uni = Encoding.UTF8.GetBytes("unicode name test");

                using (FileStream fs = new FileStream(zip, FileMode.Create))
                using (ZipArchive za = new ZipArchive(fs, ZipArchiveMode.Create))
                {
                    Add(za, "text/readme.txt", text, CompressionLevel.Optimal);
                    Add(za, "data/big.bin", big, CompressionLevel.NoCompression);
                    Add(za, "caf\u00e9/\u00e9t\u00e9.txt", uni, CompressionLevel.Optimal);
                }

                Extractor ex = new Extractor();
                ex.Log += delegate (LogLevel level, string msg)
                {
                    if (level == LogLevel.Error || level == LogLevel.Warning) Console.WriteLine("  [" + level + "] " + msg);
                };
                ExtractOptions o = new ExtractOptions();
                o.Archive = zip;
                o.Dest = dest;
                o.BufferBytes = 0;
                ExtractionResult r = ex.Run(o, CancellationToken.None);

                failures += Check("engine completed (" + r.Outcome + ": " + r.Message + ")", r.Outcome == ExtractOutcome.Completed);
                failures += Check("3 files extracted", r.Extracted == 3);
                failures += Check("archive deleted", !File.Exists(zip));
                failures += Check("deflate text file correct", Same(Path.Combine(dest, "text", "readme.txt"), text));
                failures += Check("large file correct", Same(Path.Combine(dest, "data", "big.bin"), big));
                failures += Check("unicode name file correct", Same(Path.Combine(dest, "caf\u00e9", "\u00e9t\u00e9.txt"), uni));

                string mount = DiskSpace.MountPointOf(dir);
                failures += Check("mount point found (" + mount + ")", !string.IsNullOrEmpty(mount));
                failures += Check("free space readable", DiskSpace.GetFreeBytes(dir) > 0);
                failures += Check("legacy code page 437 available", Encoding.GetEncoding(437) != null);
                string ver = AppInfo.Version;
                failures += Check("app version looks like a release number (v" + ver + ")",
                    System.Text.RegularExpressions.Regex.IsMatch(ver, @"^\d+\.\d+\.\d+") && !ver.StartsWith("0.0.0", StringComparison.Ordinal));
                int snaps = TimeMachine.CountLocalSnapshots(dir);
                Console.WriteLine("info: Time Machine local snapshots = " + snaps + " (-1 means unknown)");
            }
            catch (Exception ex)
            {
                Console.WriteLine("SELFTEST FAILED with exception: " + ex);
                failures++;
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch (Exception) { }
            }

            Console.WriteLine(failures == 0 ? "SELFTEST PASSED" : "SELFTEST FAILED (" + failures + ")");
            return failures == 0 ? 0 : 1;
        }

        private static void Add(ZipArchive za, string name, byte[] data, CompressionLevel level)
        {
            ZipArchiveEntry e = za.CreateEntry(name, level);
            using (Stream s = e.Open()) s.Write(data, 0, data.Length);
        }

        private static bool Same(string path, byte[] expected)
        {
            if (!File.Exists(path)) return false;
            byte[] got = File.ReadAllBytes(path);
            if (got.Length != expected.Length) return false;
            for (int i = 0; i < got.Length; i++)
                if (got[i] != expected[i]) return false;
            return true;
        }

        private static int Check(string what, bool ok)
        {
            Console.WriteLine((ok ? "ok    " : "FAIL  ") + what);
            return ok ? 0 : 1;
        }
    }
}
