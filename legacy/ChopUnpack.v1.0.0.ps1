# ==============================================================================
# ChopUnpack v1.0.0 - Zero-Temp In-Place Multi-Format Archive Extractor
# Copyright (c) 2026 1-c
# Supports: RAR 4.x, RAR 5.0, ZIP / ZIP64 (Store & Deflate), TAR, ISO 9660
# ==============================================================================

# ================= CONFIGURATION =================
$Archive  = "C:\Path\To\Your\File.rar"
$Dest     = "C:\Path\To\Your\Folder"
$BufferGB = 5  # Keeps at least 5GB free on the drive as a safety cushion
# =================================================

[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$CheckIcon = [char]0x2714  # ✔
$CrossIcon = [char]0x2716  # ✖
$BarFull   = [char]0x2588  # █
$BarEmpty  = [char]0x2591  # ░

function Wait-Key([string]$Message = "Press any key to exit...") {
    Write-Host "`n$Message" -ForegroundColor Gray -NoNewline
    $null = [Console]::ReadKey($true)
    Write-Host ""
}

$Archive = $Archive.Trim('"')
$Dest    = $Dest.Trim('"').Replace('/', '\').TrimEnd('\') + '\'

Write-Host "ChopUnpack v1.0.0 - Copyright (c) 2026 1-c" -ForegroundColor Yellow

if (-not (Test-Path -LiteralPath $Archive -PathType Leaf)) {
    Write-Host "$CrossIcon [ERROR] Archive not found at: $Archive" -ForegroundColor Red
    Wait-Key; exit 1
}
if (-not (Test-Path -LiteralPath $Dest -PathType Container)) {
    New-Item -ItemType Directory -Path $Dest -Force | Out-Null
}

$ResolvedDest = (Resolve-Path -LiteralPath $Dest).Path.Replace('/', '\').TrimEnd('\') + '\'
$DriveRoot    = [System.IO.Path]::GetPathRoot($ResolvedDest)

function Read-Rar5Vint([System.IO.BinaryReader]$reader) {
    [uint64]$val = 0
    [int]$shift = 0
    while ($true) {
        if ($reader.BaseStream.Position -ge $reader.BaseStream.Length) { return $null }
        [byte]$b = $reader.ReadByte()
        $val = $val -bor (([uint64]($b -band 0x7F)) -shl $shift)
        if (($b -band 0x80) -eq 0) { break }
        $shift += 7
        if ($shift -gt 63) { return $null }
    }
    return [int64]$val
}

$fs = [System.IO.File]::Open($Archive, [System.IO.FileMode]::Open, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)
$br = New-Object System.IO.BinaryReader($fs)
$fileLen = $fs.Length
$Blocks = New-Object System.Collections.Generic.List[PSObject]
$DetectedFormat = "UNKNOWN"
$SortByOffset = $false

try {
    if ($fileLen -lt 8) { throw "File is too small to be a valid archive." }

    $headBytes = $br.ReadBytes([int][math]::Min([int64]32776, $fileLen))
    $sig8 = [System.BitConverter]::ToString($headBytes, 0, 8)
    $sig7 = [System.BitConverter]::ToString($headBytes, 0, 7)
    $sig4 = [System.BitConverter]::ToString($headBytes, 0, 4)

    # 1. RAR 5.0 (52-61-72-21-1A-07-01-00)
    if ($sig8 -eq "52-61-72-21-1A-07-01-00") {
        $DetectedFormat = "RAR 5.0"
        $pos = [int64]8
        while ($pos + 6 -le $fileLen) {
            $fs.Position = $pos
            $null = $br.ReadUInt32()
            $headSize = Read-Rar5Vint $br
            if ($null -eq $headSize -or $headSize -le 0) { break }
            $headerStart = $fs.Position
            $headerEnd   = $headerStart + $headSize
            if ($headerEnd -gt $fileLen) { break }

            $headType  = Read-Rar5Vint $br
            $headFlags = Read-Rar5Vint $br
            if ($null -eq $headType -or $null -eq $headFlags) { break }

            if (($headFlags -band 0x0001) -ne 0) { $null = Read-Rar5Vint $br }
            $dataSize = [int64]0
            if (($headFlags -band 0x0002) -ne 0) {
                $dataSize = Read-Rar5Vint $br
                if ($null -eq $dataSize) { break }
            }

            if ($headerEnd + $dataSize -gt $fileLen) { break }

            if ($headType -eq 2) {
                $fileFlags = Read-Rar5Vint $br
                $unpSize   = Read-Rar5Vint $br
                $null      = Read-Rar5Vint $br
                if (($fileFlags -band 0x0002) -ne 0) { $null = $br.ReadUInt32() }
                if (($fileFlags -band 0x0004) -ne 0) { $null = $br.ReadUInt32() }
                $compInfo  = Read-Rar5Vint $br
                $null      = Read-Rar5Vint $br
                $nameLen   = Read-Rar5Vint $br

                $compMethod = ($compInfo -shr 7) -band 0x07
                $isDir = (($fileFlags -band 0x0001) -ne 0)

                if (-not $isDir) {
                    if ($compMethod -ne 0 -or $unpSize -ne $dataSize) {
                        throw "RAR 5.0 archive uses compression (Method $compMethod). Only Store RAR archives are supported."
                    }
                    $nameBytes = $br.ReadBytes([int]$nameLen)
                    $rawName = [System.Text.Encoding]::UTF8.GetString($nameBytes)
                    if (-not $rawName.EndsWith("\") -and -not $rawName.EndsWith("/")) {
                        $Blocks.Add([PSCustomObject]@{
                            Name       = $rawName
                            BlockStart = $pos
                            DataStart  = $headerEnd
                            DataLength = $dataSize
                            UnpLength  = $unpSize
                            IsDeflate  = $false
                        })
                    }
                }
            }
            $pos = $headerEnd + $dataSize
        }
    }
    # 2. RAR 4.x (52-61-72-21-1A-07-00)
    elseif ($sig7 -eq "52-61-72-21-1A-07-00") {
        $DetectedFormat = "RAR 4.x"
        $pos = [int64]7
        while ($pos + 7 -le $fileLen) {
            $fs.Position = $pos
            $null      = $br.ReadUInt16()
            $headType  = $br.ReadByte()
            $headFlags = $br.ReadUInt16()
            $headSize  = [int64]$br.ReadUInt16()
            if ($headSize -lt 7) { break }

            $addSize = [int64]0
            if (($headFlags -band 0x8000) -ne 0 -or $headType -eq 0x74) {
                if ($pos + 11 -gt $fileLen) { break }
                $addSize = [int64]$br.ReadUInt32()
                if ($headType -eq 0x74 -and ($headFlags -band 0x0100) -ne 0) {
                    $fs.Position = $pos + 32
                    $highPack = [int64]$br.ReadUInt32()
                    $null     = $br.ReadUInt32()
                    $addSize  = ($highPack -shl 32) -bor $addSize
                }
            }

            $blockTotal = $headSize + $addSize
            if ($pos + $blockTotal -gt $fileLen) { break }

            if ($headType -eq 0x74) {
                $fs.Position = $pos + 15
                $hostOS = $br.ReadByte()
                $fs.Position = $pos + 25
                $method = $br.ReadByte()
                $nameSize = [int]$br.ReadUInt16()
                $fileAttr = $br.ReadUInt32()

                $isWinDir  = (($headFlags -band 0x00E0) -eq 0x00E0) -or (($hostOS -in 0,1,2) -and (($fileAttr -band 0x10) -ne 0))
                $isUnixDir = ($hostOS -in 3,4,5) -and (($fileAttr -band 0xF000) -eq 0x4000)

                $nameOffset = if (($headFlags -band 0x0100) -ne 0) { 40 } else { 32 }
                $fs.Position = $pos + $nameOffset
                $nameBytes = $br.ReadBytes($nameSize)
                $nullIdx = [Array]::IndexOf($nameBytes, [byte]0)
                $rawName = if ($nullIdx -ge 0) {
                    [System.Text.Encoding]::UTF8.GetString($nameBytes, 0, $nullIdx)
                } else {
                    [System.Text.Encoding]::UTF8.GetString($nameBytes)
                }

                if (-not $isWinDir -and -not $isUnixDir -and -not $rawName.EndsWith("\") -and -not $rawName.EndsWith("/")) {
                    if ($method -ne 0x30) {
                        throw "RAR 4.x archive uses compression. Only Store RAR archives are supported."
                    }
                    $Blocks.Add([PSCustomObject]@{
                        Name       = $rawName
                        BlockStart = $pos
                        DataStart  = $pos + $headSize
                        DataLength = $addSize
                        UnpLength  = $addSize
                        IsDeflate  = $false
                    })
                }
            }
            $pos += $blockTotal
        }
    }
    # 3. ZIP / ZIP64 (50-4B-03-04) - Supports BOTH Method 0 (Store) and Method 8 (Deflate)
    elseif ($sig4 -eq "50-4B-03-04") {
        $DetectedFormat = "ZIP / ZIP64"
        $pos = [int64]0
        while ($pos + 30 -le $fileLen) {
            $fs.Position = $pos
            $sig = $br.ReadUInt32()
            if ($sig -ne 0x04034B50) { break }

            $null       = $br.ReadUInt16()
            $flags      = $br.ReadUInt16()
            $compMethod = $br.ReadUInt16()
            $null       = $br.ReadUInt32()
            $null       = $br.ReadUInt32()
            $compSize   = [int64]$br.ReadUInt32()
            $uncompSize = [int64]$br.ReadUInt32()
            $nameLen    = [int]$br.ReadUInt16()
            $extraLen   = [int]$br.ReadUInt16()

            if ($pos + 30 + $nameLen + $extraLen -gt $fileLen) { break }
            $nameBytes = $br.ReadBytes($nameLen)
            $rawName   = [System.Text.Encoding]::UTF8.GetString($nameBytes)

            if ($extraLen -gt 0) {
                $extraEnd = $fs.Position + $extraLen
                while ($fs.Position + 4 -le $extraEnd) {
                    $headerId = $br.ReadUInt16()
                    $dataSize = [int]$br.ReadUInt16()
                    if ($headerId -eq 0x0001 -and $fs.Position + $dataSize -le $extraEnd) {
                        if ($uncompSize -eq 0xFFFFFFFF -and $dataSize -ge 8)  { $uncompSize = $br.ReadInt64() }
                        if ($compSize -eq 0xFFFFFFFF -and $dataSize -ge 16)   { $compSize   = $br.ReadInt64() }
                        break
                    }
                    $fs.Position += $dataSize
                }
            }

            $dataStart = $pos + 30 + $nameLen + $extraLen
            if ($dataStart + $compSize -gt $fileLen) { break }

            if (-not $rawName.EndsWith("\") -and -not $rawName.EndsWith("/")) {
                if ($compMethod -ne 0 -and $compMethod -ne 8) {
                    throw "ZIP uses unsupported compression (Method $compMethod). Supported ZIP methods: Store (0) and Deflate (8)."
                }
                if (($flags -band 0x0008) -ne 0 -and $compSize -eq 0) {
                    throw "ZIP uses streaming Data Descriptors (bit 3) without header sizes, which cannot be stream-chopped."
                }
                $Blocks.Add([PSCustomObject]@{
                    Name       = $rawName
                    BlockStart = $pos
                    DataStart  = $dataStart
                    DataLength = $compSize
                    UnpLength  = $uncompSize
                    IsDeflate  = ($compMethod -eq 8)
                })
            }

            $descLen = if (($flags -band 0x0008) -ne 0) { 12 } else { 0 }
            $pos = $dataStart + $compSize + $descLen
        }
    }
    # 4. ISO 9660 Disk Image ("CD001" at byte offset 32769)
    elseif ($fileLen -ge 32776 -and [System.Text.Encoding]::ASCII.GetString($headBytes, 32769, 5) -eq "CD001") {
        $DetectedFormat = "ISO 9660"
        $SortByOffset = $true
        $fs.Position = 32768 + 156
        $null = $br.ReadByte()
        $null = $br.ReadByte()
        $rootLBA  = [int64]$br.ReadUInt32()
        $null = $br.ReadUInt32()
        $rootSize = [int64]$br.ReadUInt32()

        $dirQueue = New-Object System.Collections.Generic.Queue[PSObject]
        $dirQueue.Enqueue([PSCustomObject]@{ LBA = $rootLBA; Size = $rootSize; Path = "" })

        while ($dirQueue.Count -gt 0) {
            $dir = $dirQueue.Dequeue()
            $dirStart = $dir.LBA * 2048
            $dirEnd   = $dirStart + $dir.Size
            if ($dirEnd -gt $fileLen) { continue }

            $dPos = $dirStart
            while ($dPos -lt $dirEnd) {
                $fs.Position = $dPos
                $recLen = [int]$br.ReadByte()
                if ($recLen -eq 0) {
                    $dPos = ([math]::Floor($dPos / 2048) + 1) * 2048
                    continue
                }
                if ($dPos + $recLen -gt $dirEnd) { break }

                $null = $br.ReadByte()
                $extLBA  = [int64]$br.ReadUInt32()
                $null    = $br.ReadUInt32()
                $extSize = [int64]$br.ReadUInt32()
                $null    = $br.ReadBytes(7)
                $fileFlags = $br.ReadByte()
                $null    = $br.ReadUInt16()
                $null    = $br.ReadUInt32()
                $idLen   = [int]$br.ReadByte()
                $idBytes = $br.ReadBytes($idLen)

                if ($idLen -eq 1 -and ($idBytes[0] -eq 0 -or $idBytes[0] -eq 1)) {
                    $dPos += $recLen
                    continue
                }

                $entryName = [System.Text.Encoding]::ASCII.GetString($idBytes) -replace ";\d+$", ""
                $fullPath  = if ($dir.Path -eq "") { $entryName } else { "$($dir.Path)\$entryName" }
                $isDir     = (($fileFlags -band 0x02) -ne 0)

                if ($isDir) {
                    $dirQueue.Enqueue([PSCustomObject]@{ LBA = $extLBA; Size = $extSize; Path = $fullPath })
                }
                else {
                    $dataStart = $extLBA * 2048
                    if ($dataStart + $extSize -le $fileLen) {
                        $Blocks.Add([PSCustomObject]@{
                            Name       = $fullPath
                            BlockStart = $dataStart
                            DataStart  = $dataStart
                            DataLength = $extSize
                            UnpLength  = $extSize
                            IsDeflate  = $false
                        })
                    }
                }
                $dPos += $recLen
            }
        }
    }
    # 5. TAR (USTAR / GNU TAR)
    elseif ($fileLen -ge 512 -and ([System.Text.Encoding]::ASCII.GetString($headBytes, 257, 5) -eq "ustar" -or $headBytes[0] -ne 0)) {
        $pos = [int64]0
        $validTarHeaders = 0
        while ($pos + 512 -le $fileLen) {
            $fs.Position = $pos
            $hdr = $br.ReadBytes(512)
            $allZero = $true
            for ($i = 0; $i -lt 512; $i++) { if ($hdr[$i] -ne 0) { $allZero = $false; break } }
            if ($allZero) { break }

            $rawName = ([System.Text.Encoding]::ASCII.GetString($hdr, 0, 100)).Trim([char]0, ' ')
            $sizeOct = ([System.Text.Encoding]::ASCII.GetString($hdr, 124, 12)).Trim([char]0, ' ')
            $typeFlag = [char]$hdr[156]
            $prefix  = ([System.Text.Encoding]::ASCII.GetString($hdr, 345, 155)).Trim([char]0, ' ')

            if ($sizeOct -notmatch "^[0-7]+$") { break }
            $validTarHeaders++
            $DetectedFormat = "TAR"
            $dataLen = [Convert]::ToInt64($sizeOct, 8)
            $fullName = if ($prefix -ne "") { "$prefix/$rawName" } else { $rawName }
            $paddedData = [int64]([math]::Ceiling($dataLen / 512.0) * 512)

            if ($pos + 512 + $paddedData -gt $fileLen) { break }

            if (($typeFlag -eq '0' -or $typeFlag -eq [char]0) -and -not $fullName.EndsWith("/")) {
                $Blocks.Add([PSCustomObject]@{
                    Name       = $fullName
                    BlockStart = $pos
                    DataStart  = $pos + 512
                    DataLength = $dataLen
                    UnpLength  = $dataLen
                    IsDeflate  = $false
                })
            }
            $pos += 512 + $paddedData
        }
        if ($validTarHeaders -eq 0) { $DetectedFormat = "UNKNOWN" }
    }

    if ($DetectedFormat -eq "UNKNOWN") {
        throw "Unsupported or compressed archive format. ChopUnpack supports RAR 4.x/5.0 (Store), ZIP/ZIP64 (Store & Deflate), TAR, and ISO 9660."
    }
    if ($Blocks.Count -eq 0) {
        throw "No extractable file blocks found inside archive (it may already be completely extracted)."
    }
}
catch {
    if ($null -ne $br) { try { $br.Dispose() } catch {} }
    if ($null -ne $fs) { try { $fs.Dispose() } catch {} }
    Write-Host "$CrossIcon [STOPPED] $($_.Exception.Message)" -ForegroundColor Red
    Wait-Key; exit 1
}

# Upfront Largest Unpacked File Space Check
$Largest   = $Blocks | Sort-Object UnpLength -Descending | Select-Object -First 1
$LargestGB = [math]::Round($Largest.UnpLength / 1GB, 2)
$InitialGB = [math]::Round((([System.IO.DriveInfo]::new($DriveRoot)).AvailableFreeSpace) / 1GB, 2)

Write-Host "Format: $DetectedFormat | Mapped $($Blocks.Count) files. Largest unpacked: $($Largest.Name) ($LargestGB GB)" -ForegroundColor Cyan
Write-Host "Current free space on $DriveRoot : $InitialGB GB`n" -ForegroundColor Cyan

if ((([System.IO.DriveInfo]::new($DriveRoot)).AvailableFreeSpace) -lt ($Largest.UnpLength + ($BufferGB * 1GB))) {
    $br.Dispose(); $fs.Dispose()
    Write-Host "$CrossIcon [STOPPED] Not enough space for largest unpacked file ($LargestGB GB)." -ForegroundColor Red
    Wait-Key; exit 1
}

if ($SortByOffset) {
    [array]$RevBlocks = $Blocks | Sort-Object DataStart -Descending
} else {
    [array]$RevBlocks = $Blocks.ToArray()
    [array]::Reverse($RevBlocks)
}

$Total = $RevBlocks.Count
$Count = 0
$Completed = 0
$Buffer = New-Object byte[] (8MB)

try {
    foreach ($Blk in $RevBlocks) {
        $Count++
        $Item       = $Blk.Name
        $CompLen    = $Blk.DataLength
        $UnpLen     = $Blk.UnpLength
        $NormItem   = $Item.Replace('/', '\').TrimStart('\')
        $TargetPath = $ResolvedDest + $NormItem
        $TargetDir  = [System.IO.Path]::GetDirectoryName($TargetPath)

        $FreeBytes = ([System.IO.DriveInfo]::new($DriveRoot)).AvailableFreeSpace
        if ($FreeBytes -lt ($UnpLen + ($BufferGB * 1GB))) {
            Write-Host "`n$CrossIcon [STOPPED] Not enough free space for '$Item'." -ForegroundColor Red
            break
        }

        if (-not (Test-Path -LiteralPath $TargetDir -PathType Container)) {
            New-Item -ItemType Directory -Path $TargetDir -Force | Out-Null
        }

        $SizeMB = [math]::Round($UnpLen / 1MB, 1)
        $ModeTag = if ($Blk.IsDeflate) { " [Deflate]" } else { "" }
        Write-Host "[$Count/$Total] Extracting ($SizeMB MB)$ModeTag : $Item" -ForegroundColor DarkYellow

        $fs.Position = $Blk.DataStart
        $outFs = [System.IO.File]::Create($TargetPath)
        $lastDraw = [DateTime]::MinValue

        try {
            if ($UnpLen -eq 0) {
                $barStr = ($BarFull.ToString() * 20)
                Write-Host "        [$barStr] 100.0% (0.0 / 0.0 MB)" -ForegroundColor Yellow
            }
            elseif ($Blk.IsDeflate) {
                $deflate = New-Object System.IO.Compression.DeflateStream($fs, [System.IO.Compression.CompressionMode]::Decompress, $true)
                $written = [int64]0
                try {
                    while ($written -lt $UnpLen) {
                        $toRead = [int][math]::Min([int64]$Buffer.Length, ($UnpLen - $written))
                        $read = $deflate.Read($Buffer, 0, $toRead)
                        if ($read -le 0) { break }
                        $outFs.Write($Buffer, 0, $read)
                        $written += $read

                        $now = [DateTime]::UtcNow
                        if ($written -ge $UnpLen -or ($now - $lastDraw).TotalMilliseconds -ge 250) {
                            $lastDraw = $now
                            $pct = [math]::Min(100, [math]::Round(($written / $UnpLen) * 100, 1))
                            $filled = [int][math]::Floor($pct / 5)
                            $empty  = 20 - $filled
                            $barStr = ($BarFull.ToString() * $filled) + ($BarEmpty.ToString() * $empty)
                            $copiedMB = [math]::Round($written / 1MB, 1)
                            Write-Host -NoNewline ("`r        [$barStr] {0,5:N1}% ({1} / {2} MB)   " -f $pct, $copiedMB, $SizeMB) -ForegroundColor Yellow
                        }
                    }
                    Write-Host ""
                }
                finally {
                    $deflate.Dispose()
                }
            }
            else {
                $remaining = $CompLen
                $copied    = [int64]0
                while ($remaining -gt 0) {
                    $toRead = [int][math]::Min([int64]$Buffer.Length, $remaining)
                    $read = $fs.Read($Buffer, 0, $toRead)
                    if ($read -le 0) { throw "Unexpected end of stream" }
                    $outFs.Write($Buffer, 0, $read)
                    $remaining -= $read
                    $copied    += $read

                    $now = [DateTime]::UtcNow
                    if ($remaining -eq 0 -or ($now - $lastDraw).TotalMilliseconds -ge 250) {
                        $lastDraw = $now
                        $pct = [math]::Min(100, [math]::Round(($copied / $UnpLen) * 100, 1))
                        $filled = [int][math]::Floor($pct / 5)
                        $empty  = 20 - $filled
                        $barStr = ($BarFull.ToString() * $filled) + ($BarEmpty.ToString() * $empty)
                        $copiedMB = [math]::Round($copied / 1MB, 1)
                        Write-Host -NoNewline ("`r        [$barStr] {0,5:N1}% ({1} / {2} MB)   " -f $pct, $copiedMB, $SizeMB) -ForegroundColor Yellow
                    }
                }
                Write-Host ""
            }
        }
        finally {
            $outFs.Close()
        }

        # Verify exact unpacked byte count on disk before chopping
        $LongPath = "\\?\$TargetPath"
        if ([System.IO.File]::Exists($LongPath) -and ([System.IO.FileInfo]::new($LongPath)).Length -eq $UnpLen) {
            $AfterExtGB = [math]::Round((([System.IO.DriveInfo]::new($DriveRoot)).AvailableFreeSpace) / 1GB, 2)

            if ($Blk.BlockStart -lt $fs.Length) {
                $fs.SetLength($Blk.BlockStart)
                $fs.Flush()
            }

            $Completed++
            $AfterChopGB = [math]::Round((([System.IO.DriveInfo]::new($DriveRoot)).AvailableFreeSpace) / 1GB, 2)
            Write-Host "        $CheckIcon Extracted & Chopped ($SizeMB MB): $Item [Free: $AfterExtGB GB -> $AfterChopGB GB]" -ForegroundColor Green
        }
        else {
            Write-Host "        $CrossIcon [FAILED] Byte verification failed on '$Item'. Stopping safely!" -ForegroundColor Red
            break
        }
    }
}
finally {
    if ($null -ne $br) { try { $br.Dispose() } catch {} }
    if ($null -ne $fs) { try { $fs.Dispose() } catch {} }
}

if ($Completed -eq $Total) {
    Remove-Item -LiteralPath $Archive -Force -ErrorAction SilentlyContinue
    if (-not (Test-Path -LiteralPath $Archive)) {
        $FinalGB = [math]::Round((([System.IO.DriveInfo]::new($DriveRoot)).AvailableFreeSpace) / 1GB, 2)
        Write-Host "`n============================================================" -ForegroundColor Green
        Write-Host "$CheckIcon ALL $Total FILES EXTRACTED & ARCHIVE REMOVED! [Free Space: $FinalGB GB]" -ForegroundColor Green
        Write-Host "============================================================" -ForegroundColor Green
    }
    else {
        Write-Host "`n$CheckIcon All $Total files extracted, but archive stub could not be deleted (in use)." -ForegroundColor Yellow
    }
}
Wait-Key "Press any key to finish..."
