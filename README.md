<div align="center">

<img src="assets/icon.png" alt="ChopUnpack icon" width="128" height="128">

# ChopUnpack

**Extract large archives when you don't have double the free disk space.**

[![Build](https://img.shields.io/github/check-runs/1-c/ChopUnpack/main?nameFilter=build&label=build)](https://github.com/1-c/ChopUnpack/actions/workflows/release.yml)
[![Latest release](https://img.shields.io/github/v/release/1-c/ChopUnpack?label=release)](https://github.com/1-c/ChopUnpack/releases/latest)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-0078D4.svg)](#download)
[![License](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

</div>

### Why?
To extract a 200 GB archive, you normally need 200 GB of free space just to hold the extracted files alongside the original archive. Even if you extract and delete files one by one inside WinRAR or 7-Zip, they still rewrite the entire remaining archive on every delete, which needs just as much free space and takes forever.

**ChopUnpack** avoids that by reading the archive structure directly, extracting files from the back to the front, and truncating each finished file off the end of the archive in place.

* **No double space needed**: you only need enough free space to fit the single largest file inside the archive.
* **Instant space recovery**: shrinks the archive in place without rewriting anything.
* **Zero dependencies**: a single small `.exe`; uses .NET Framework 4.8, which is built into Windows 10 and 11. No WinRAR, 7-Zip or installer.
* **Safe and resumable**: every file is checked (size, and CRC-32 where the format has one) before it is cut off the archive. Stop any time and run again with the same archive to continue.

### Download
Get `ChopUnpack.exe` from the [Releases](../../releases) page. Each release lists a SHA-256 checksum, and the exe is built from this source by GitHub Actions.

### Usage
1. Run `ChopUnpack.exe` (or drag an archive onto the window).
2. Choose the archive and the folder to extract into.
3. Press **Start** and confirm the warning.

**The archive is consumed.** Each file is permanently cut off the archive once it has been extracted and verified, so the archive can't be restored. If you stop part-way, the extracted files stay in the destination and the rest stays in the shortened archive.

### Supported formats
* **ZIP / ZIP64**: Store and Deflate
* **RAR 4.x**: Store only (`-m0`)
* **RAR 5.0**: Store only (`-m0`)
* **TAR**: ustar, GNU and PAX
* **ISO 9660**: including Joliet long names

Not supported (refused without touching the file): compressed RAR, 7z, tar.gz and other single-stream compression, encrypted or multi-volume archives, ZIPs written as streams.

### Notes
* The destination should be on the same drive as the archive. Otherwise cutting the archive frees space on its own drive, not the destination.
* Network (UNC) paths like `\\server\share` are not supported. Map the share to a drive letter first.
* **Antivirus warnings:** ChopUnpack is new and unsigned, and it shortens and deletes files by design, so a few antivirus engines flag it with generic machine-learning labels (for example `malicious_confidence` or `Anomalous`). These are false positives. The full source is in this repository, the release exe is built from it by GitHub Actions, and you can compare its SHA-256 with the one on the release page or build it yourself with `dotnet build`.

### Build from source
```
dotnet build src/ChopUnpack/ChopUnpack.csproj -c Release
```
Tests (they build archives of every format and check the extracted files):
```
dotnet build tests/ChopUnpack.TestRunner/ChopUnpack.TestRunner.csproj -c Release -o testout
python tests/run_tests.py testout/TestRunner.exe
```

The original PowerShell version is kept in `legacy/`.

---
*Copyright (c) 2026 1-c. MIT License.*
