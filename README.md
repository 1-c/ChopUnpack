<div align="center">

<img src="assets/icon.png" alt="ChopUnpack icon" width="128" height="128">

# ChopUnpack

**Extract large archives when you don't have double the free disk space.**

[![Build](https://img.shields.io/github/check-runs/1-c/ChopUnpack/main?nameFilter=build&label=build)](https://github.com/1-c/ChopUnpack/actions/workflows/release.yml)
[![Latest release](https://img.shields.io/github/v/release/1-c/ChopUnpack?label=release)](https://github.com/1-c/ChopUnpack/releases/latest)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11%20%7C%20macOS%2013%2B-0078D4.svg)](#download)
[![License](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

[Download](#download) &nbsp;·&nbsp; [How it works](#how-it-works) &nbsp;·&nbsp; [Formats](#supported-formats) &nbsp;·&nbsp; [macOS](#macos) &nbsp;·&nbsp; [Windows security warnings](#windows-security-warnings) &nbsp;·&nbsp; [Build from source](#build-from-source)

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

Everything is on the [Releases](../../releases) page:

* **Windows:** `ChopUnpack.exe`
* **macOS:** `ChopUnpack-v<version>-macOS.dmg`, a disk image with one app that runs on both Apple silicon and Intel Macs (the version in the file name matches the release). See [macOS](#macos) for the first-launch steps.

Both are built from this source by GitHub Actions, and each file has a SHA-256 checksum next to it so you can [verify your download](#verify-your-download).

## Usage

1. Run `ChopUnpack.exe`, or drag an archive onto the window.
2. Choose the archive and the folder to extract into.
3. Press **Start** and confirm the warning.

Options: the free space to keep on the drive (default 5 GB), CRC verification (on by default), and whether to delete the empty archive at the end.

Before anything is changed, ChopUnpack looks at the archive and shows a warning that matches its format. It also says up front when a stopped run could not be continued. If the archive is password-protected (ZIP or Store-mode RAR), a password box appears when it is needed. A wrong password stops the run before anything is cut, so the archive stays untouched and you can try again.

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
| ZIP / ZIP64 | Store, Deflate, Deflate64, bzip2, LZMA and Zstandard. Password-protected ZIPs (ZipCrypto and WinZip AES-128/192/256). ZIPs written as a stream, such as the ones macOS Compress and many web servers create. |
| RAR 4.x | Store only (`-m0`), including password-protected files (AES-128) |
| RAR 5.0 | Store only (`-m0`), including password-protected files (AES-256) |
| TAR | ustar, GNU and PAX |
| ISO 9660 | including Joliet long names |

**Refused without touching the file:** compressed RAR, 7z, tar.gz and other single-stream compression, multi-volume ZIPs (`.z01`, `.z02`), RAR archives that also hide the file names (`-hp`), and ZIPs that use PKWARE strong encryption or Zstandard dictionaries. These can't be cut apart safely.

**One limit to know about:** a ZIP that is both password-protected *and* written as a stream can only be resumed while its index is still intact. If you stop such a run after the first file has been cut, the next run refuses it, because the tool can no longer find where the next file ends without the password-checked index. Let those run to the end in one go.

Every file is checked against its size and CRC-32 (and the AES authentication code for AES ZIPs) before it is cut off. If anything doesn't match, the tool stops and leaves the archive as it is.

## macOS

Needs macOS 13 or newer. The app includes everything it needs, so there is nothing else to install. It is the same extraction engine as the Windows version, and the same end-to-end tests run on a real Mac in GitHub Actions for every change.

1. Download the `.dmg`. It is one app for every Mac, so there is nothing to choose.
2. Open it and drag **ChopUnpack** onto the **Applications** shortcut in the window. Then eject the disk image (the eject button next to it in Finder's sidebar).
3. **First launch:** the app is not notarized by Apple (that needs a paid developer account), so macOS blocks it the first time.
   * **macOS 15 (Sequoia) and later:** try to open it once, then go to **System Settings → Privacy & Security**, scroll down, and click **Open Anyway**.
   * **macOS 13 and 14:** right-click the app, choose **Open**, then **Open** again.
   * **Terminal alternative:** `xattr -dr com.apple.quarantine /Applications/ChopUnpack.app`

   You only have to do this once. Check the [checksum](#verify-your-download) first if you want to be sure the download is untouched.

**Time Machine local snapshots can stop space from being freed.** macOS keeps temporary local snapshots of your disk, normally for about a day. A snapshot still holds the old archive data, so cutting a file off the archive may not free any space until the snapshot is gone, and then you are back to needing double the space. The app checks for snapshots before it starts and warns you, and it also warns during a run if cutting the archive isn't freeing space. To see them, run `tmutil listlocalsnapshots /` in Terminal. macOS removes them on its own after a while or when the disk is nearly full.

Also on a Mac: names that differ only in upper and lower case are the same file on a default Mac disk, so the later one in the archive wins. The app detects whether your destination is case-sensitive and does the right thing.

## Windows security warnings

ChopUnpack is new and unsigned, and by design it opens an archive for writing, shortens it, and deletes it. Some security software flags programs that do that, usually with generic machine-learning labels such as `Trojan:Win32/Wacatac.B!ml`, `malicious_confidence` or `Anomalous`. These labels are guesses, not matches to known malware. This program makes no network connections and doesn't touch the registry, and you can check that yourself in the source.

**If Windows SmartScreen says "Windows protected your PC":** click **More info**, then **Run anyway**.

**If Microsoft Defender quarantines the file:**
1. [Verify the download](#verify-your-download) against the published checksum first.
2. Open **Windows Security → Virus & threat protection → Protection history**.
3. Find the ChopUnpack item, open **Actions**, and choose **Restore** (or **Allow on device**).

Don't turn off your antivirus to run this tool. If you'd rather not trust a binary, build it yourself (below).

## Verify your download

Compare the SHA-256 of your file with the `.sha256` file next to it on the release page. The two values must match exactly.

Windows:
```
certutil -hashfile ChopUnpack.exe SHA256
```

macOS:
```
shasum -a 256 ChopUnpack-v<version>-macOS.dmg
```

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

The Mac app (needs the .NET 10 SDK, on a Mac) and its `.app` bundle:

```
dotnet publish src/ChopUnpack.Mac/ChopUnpack.Mac.csproj -c Release -r osx-arm64 --self-contained true -o publish/osx-arm64
packaging/mac/make_app.sh publish/osx-arm64 ChopUnpack.app 1.0.0 packaging/mac/ChopUnpack.icns
```
Use `osx-x64` for an Intel build. The engine in `src/ChopUnpack/Core` is shared by both apps.

The original PowerShell version is kept in [`legacy/`](legacy/).

## License

[MIT](LICENSE). Copyright (c) 2026 1-c.
