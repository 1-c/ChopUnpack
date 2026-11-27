# ChopUnpack

Extract large archives when you don't have double the free disk space.

### Why?
To extract a 200 GB archive, you normally need 200 GB of free space just to hold the extracted files alongside the original archive. Even if you extract and delete files one by one inside WinRAR or 7-Zip, they still rewrite the entire remaining archive on every delete, which needs just as much free space and takes forever.

**ChopUnpack** avoids that by reading the archive structure directly, extracting files from the back to the front, and truncating each finished file off the end of the archive in place.

* **No double space needed** — you only need enough free space to fit the single largest file inside the archive.
* **Instant space recovery** — shrinks the archive in place in `0.01s` per file without rewriting anything.
* **Zero dependencies** — works out of the box on Windows PowerShell without WinRAR, 7-Zip, or any third-party tools.
* **Safe & resumable** — verifies exact file sizes on disk before truncating, and lets you stop (`Ctrl + C`) and re-run anytime to pick up where it left off.

### Supported Formats
* **ZIP / ZIP64** (`.zip`) — Supports both **Store** (uncompressed) and **Deflate** (standard compression)
* **RAR 4.x** (`.rar`) — Uncompressed (**Store** / `100%` ratio)
* **RAR 5.0** (`.rar`) — Uncompressed (**Store** / `100%` ratio)
* **TAR** (`.tar`)
* **ISO 9660** (`.iso`)

### Requirements
* Windows PowerShell 5.1+ (built into Windows 10 & Windows 11)

### Usage
1. Open `ChopUnpack.v1.0.0.ps1` and set your `$Archive` and `$Dest` paths at the top.
2. Right-click `ChopUnpack.v1.0.0.ps1` -> **Run with PowerShell**.

---
*Copyright (c) 2026 1-c*
