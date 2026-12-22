<div align="center">

<img src="assets/icon.png" alt="ChopUnpack icon" width="128" height="128">

# ChopUnpack

**Extract large archives when you don't have double the free disk space.**

[![Build](https://img.shields.io/github/check-runs/1-c/ChopUnpack/main?nameFilter=build&label=build)](https://github.com/1-c/ChopUnpack/actions/workflows/release.yml)
[![Latest release](https://img.shields.io/github/v/release/1-c/ChopUnpack?label=release)](https://github.com/1-c/ChopUnpack/releases/latest)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-0078D4.svg)](#download)
[![License](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

[Download](#download) &nbsp;·&nbsp; [How it works](#how-it-works) &nbsp;·&nbsp; [Formats](#supported-formats) &nbsp;·&nbsp; [Windows security warnings](#windows-security-warnings) &nbsp;·&nbsp; [Build from source](#build-from-source)

</div>

---

## Why?

To extract a 200 GB archive, you normally need 200 GB of free space for the extracted files **plus** the original archive. Deleting files one by one inside WinRAR or 7-Zip doesn't help: they rewrite the whole remaining archive on every delete, which needs just as much free space and takes forever.

**ChopUnpack** avoids that. It reads the archive structure directly, extracts files from the **back to the front**, and cuts each finished file off the end of the archive in place.

* **No double space needed.** You only need free space for the single largest file in the archive.
* **Instant space recovery.** The archive shrinks in place after every file, with no rewriting.
* **No dependencies.** One small `.exe`. It uses .NET Framework 4.8, which is built into Windows 10 and 11. No installer, WinRAR or 7-Zip.
* **Safe and resumable.** Every file is checked (size, plus CRC-32 where the format has one) before it is cut off the archive. Stop any time and run again with the same archive to continue.

## Download

Get **`ChopUnpack.exe`** from the [Releases](../../releases) page.

The exe is built from this source by GitHub Actions, and each release lists its SHA-256 checksum so you can [verify your download](#verify-your-download).

## Usage

1. Run `ChopUnpack.exe`, or drag an archive onto the window.
2. Choose the archive and the folder to extract into.
3. Press **Start** and confirm the warning.

Options: the free space to keep on the drive (default 5 GB), CRC verification (on by default), and whether to delete the empty archive at the end.

> **The archive is consumed.** Each file is permanently cut off the archive once it has been extracted and verified, so the archive can't be restored. Test on a copy first if the archive is irreplaceable.

If you stop part-way, the extracted files stay in the destination folder and the rest stays in the shortened archive. Run ChopUnpack again with the same archive to continue.

## How it works

```
archive:  [ file A ][ file B ][ file C ][ file D ]
step 1:   extract D, verify it, cut D off the end  ->  [ A ][ B ][ C ]
step 2:   extract C, verify it, cut C off the end  ->  [ A ][ B ]
...       until nothing is left
```

At no point does the archive and a full copy of its contents exist together. The most extra space you ever need is one file's worth.

## Supported formats

| Format | Supported |
|---|---|
| ZIP / ZIP64 | Store and Deflate |
| RAR 4.x | Store only (`-m0`) |
| RAR 5.0 | Store only (`-m0`) |
| TAR | ustar, GNU and PAX |
| ISO 9660 | including Joliet long names |

**Refused without touching the file:** compressed RAR, 7z, tar.gz and other single-stream compression, encrypted or multi-volume archives, and ZIPs written as streams. These can't be cut apart safely.

## Windows security warnings

ChopUnpack is new and unsigned, and by design it opens an archive for writing, shortens it, and deletes it. Some security software flags programs that do that, usually with generic machine-learning labels such as `Trojan:Win32/Wacatac.B!ml`, `malicious_confidence` or `Anomalous`. These labels are guesses, not matches to known malware. This program makes no network connections and doesn't touch the registry, and you can check that yourself in the source.

**If Windows SmartScreen says "Windows protected your PC":** click **More info**, then **Run anyway**.

**If Microsoft Defender quarantines the file:**
1. [Verify the download](#verify-your-download) against the published checksum first.
2. Open **Windows Security → Virus & threat protection → Protection history**.
3. Find the ChopUnpack item, open **Actions**, and choose **Restore** (or **Allow on device**).

Don't turn off your antivirus to run this tool. If you'd rather not trust a binary, build it yourself (below).

## Verify your download

Compare the SHA-256 of your file with `ChopUnpack.exe.sha256` on the release page:

```
certutil -hashfile ChopUnpack.exe SHA256
```

The two values must match exactly.

## Notes

* Keep the destination on the same drive as the archive. Cutting the archive frees space on the archive's drive, so a destination on another drive has to hold everything.
* Files in the destination with the same names as files in the archive are overwritten.
* Names that Windows can't store (for example with `:` or `?`) are adjusted, and paths that would escape the destination folder (`..`) are refused.

## Build from source

You need the .NET SDK on Windows.

```
dotnet build src/ChopUnpack/ChopUnpack.csproj -c Release
```

Tests build archives in every supported format and check the extracted files:

```
dotnet build tests/ChopUnpack.TestRunner/ChopUnpack.TestRunner.csproj -c Release -o testout
python tests/run_tests.py testout/TestRunner.exe
```

The original PowerShell version is kept in [`legacy/`](legacy/).

## License

[MIT](LICENSE). Copyright (c) 2026 1-c.
