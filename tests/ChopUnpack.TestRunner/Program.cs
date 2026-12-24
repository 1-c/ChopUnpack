// ChopUnpack test runner - runs the extraction engine from the command line (no GUI).
// Copyright (c) 2026 1-c - MIT License
//
// Usage: TestRunner <archive> <dest> [--no-crc] [--keep] [--buffer BYTES] [--free BYTES] [--cancel-after N]

using System;
using System.Threading;
using ChopUnpack.Core;

internal static class Program
{
    private static int Main(string[] a)
    {
        if (a.Length == 2 && a[0] == "--preflight")
        {
            PreflightInfo pf = Preflight.Inspect(a[1]);
            Console.WriteLine("PREFLIGHT format=" + pf.Format + " files=" + pf.Files + " resume=" + pf.CanResume + " encrypted=" + pf.Encrypted
                + " error=" + (pf.Error ?? ""));
            Console.WriteLine(pf.Warning);
            return 0;
        }

        if (a.Length < 2)
        {
            Console.WriteLine("usage: TestRunner <archive> <dest> [--no-crc] [--keep] [--buffer BYTES] [--free BYTES] [--cancel-after N] [--password PW]");
            return 64;
        }

        ExtractOptions o = new ExtractOptions { Archive = a[0], Dest = a[1], BufferBytes = 0 };
        int cancelAfter = -1;
        long freeOverride = -1;
        for (int i = 2; i < a.Length; i++)
        {
            switch (a[i])
            {
                case "--no-crc": o.VerifyCrc = false; break;
                case "--keep": o.DeleteArchiveWhenDone = false; break;
                case "--buffer": o.BufferBytes = long.Parse(a[++i]); break;
                case "--free": freeOverride = long.Parse(a[++i]); break;
                case "--cancel-after": cancelAfter = int.Parse(a[++i]); break;
                case "--password": o.Password = a[++i]; break;
            }
        }

        Extractor ex = new Extractor();
        CancellationTokenSource cts = new CancellationTokenSource();
        int finished = 0;
        ex.Log += (level, msg) =>
        {
            Console.WriteLine("[" + level + "] " + msg);
            if (level == LogLevel.Success && msg.StartsWith("    Extracted"))
            {
                finished++;
                if (cancelAfter > 0 && finished >= cancelAfter) cts.Cancel();
            }
        };
        if (freeOverride >= 0) ex.FreeSpaceProvider = p => freeOverride;

        ExtractionResult r = ex.Run(o, cts.Token);
        Console.WriteLine("RESULT outcome=" + r.Outcome + " extracted=" + r.Extracted + " total=" + r.Total + " deleted=" + r.ArchiveDeleted
            + " needpw=" + r.NeedsPassword + " wrongpw=" + r.WrongPassword);
        Console.WriteLine("MSG " + r.Message);
        return r.Outcome == ExtractOutcome.Completed ? 0 : 2;
    }
}
