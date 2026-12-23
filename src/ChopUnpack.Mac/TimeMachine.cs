// ChopUnpack for macOS - Zero-temp in-place multi-format archive extractor
// Copyright (c) 2026 1-c - MIT License

using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using ChopUnpack.Core;

namespace ChopUnpack.Mac
{
    internal static class TimeMachine
    {
        /// <summary>
        /// Number of Time Machine local snapshots on the volume that holds <paramref name="path"/>,
        /// or -1 if it could not be determined. Local snapshots keep deleted/cut-off data alive,
        /// so space is not freed when the archive is shortened.
        /// </summary>
        public static int CountLocalSnapshots(string path)
        {
            const string tmutil = "/usr/bin/tmutil";
            try
            {
                if (!File.Exists(tmutil)) return -1;
                string mount = DiskSpace.MountPointOf(path);

                ProcessStartInfo psi = new ProcessStartInfo(tmutil);
                psi.ArgumentList.Add("listlocalsnapshots");
                psi.ArgumentList.Add(mount);
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;

                using (Process p = Process.Start(psi))
                {
                    Task<string> output = p.StandardOutput.ReadToEndAsync();
                    if (!output.Wait(8000) || !p.WaitForExit(2000))
                    {
                        try { p.Kill(); } catch (Exception) { }
                        return -1;
                    }
                    if (p.ExitCode != 0) return -1;

                    int count = 0;
                    foreach (string line in output.Result.Split('\n'))
                        if (line.Trim().StartsWith("com.apple.", StringComparison.Ordinal)) count++;
                    return count;
                }
            }
            catch (Exception)
            {
                return -1;
            }
        }
    }
}
