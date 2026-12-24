#!/usr/bin/env python3
"""Generates test archives for ChopUnpack with independent, hand-written writers.

Usage: make_archives.py OUTDIR

For every archive OUTDIR/<name> a OUTDIR/<name>.json manifest is written:
  {"expect": "completed" | "stopped", "files": {relative/path: sha256}, "note": "..."}
"""
import hashlib
import io
import json
import os
import random
import re
import struct
import sys
import tarfile
import zipfile
import zlib


def sha(b):
    return hashlib.sha256(b).hexdigest()


def make_files(seed=1):
    r = random.Random(seed)
    f = {}
    f["readme.txt"] = b"hello world\n"
    f["empty.bin"] = b""
    f["dir1/a.bin"] = r.randbytes(1)
    f["dir1/b511.bin"] = r.randbytes(511)
    f["dir1/c512.bin"] = r.randbytes(512)
    f["dir1/sub/d513.bin"] = r.randbytes(513)
    f["dir2/compress.txt"] = b"The quick brown fox jumps over the lazy dog.\n" * 5000
    f["dir2/random_300k.bin"] = r.randbytes(300000)
    f["big_3m.bin"] = r.randbytes(3000000)
    f["dir3/nine_mb.bin"] = r.randbytes(9 * 1024 * 1024 + 17)
    f["dir3/last.txt"] = b"last file\n"
    return f


def manifest(path, expect, files, note="", password=None):
    d = {"expect": expect, "files": {k: sha(v) for k, v in files.items()}, "note": note}
    if password is not None:
        d["password"] = password
    with open(path + ".json", "w") as fh:
        json.dump(d, fh, indent=1)


def dirs_of(files):
    d = set()
    for name in files:
        parts = name.split("/")[:-1]
        for i in range(1, len(parts) + 1):
            d.add("/".join(parts[:i]))
    return sorted(d)


# --------------------------------------------------------------------------- ZIP

def write_zip(path, files, compress, zip64=False, with_dirs=True, mixed=False, extra_entries=None):
    with zipfile.ZipFile(path, "w", compression=zipfile.ZIP_STORED) as z:
        if with_dirs:
            for d in dirs_of(files):
                z.writestr(d + "/", b"")
        for i, (name, data) in enumerate(files.items()):
            ct = compress
            if mixed:
                ct = zipfile.ZIP_DEFLATED if i % 2 else zipfile.ZIP_STORED
            zi = zipfile.ZipInfo(name, date_time=(2026, 1, 2, 3, 4, 6))
            zi.compress_type = ct
            with z.open(zi, "w", force_zip64=zip64) as w:
                w.write(data)
        for name, data in (extra_entries or {}).items():
            z.writestr(zipfile.ZipInfo(name, date_time=(2026, 1, 2, 3, 4, 6)), data)


class NoSeek(io.RawIOBase):
    def __init__(self):
        self.buf = io.BytesIO()

    def writable(self):
        return True

    def seekable(self):
        return False

    def write(self, b):
        return self.buf.write(b)

    def tell(self):
        return self.buf.tell()


def write_zip_stream(path, files, compress=zipfile.ZIP_DEFLATED, zip64=False, mixed=False, with_dirs=True):
    """A ZIP written to a pipe-like target: sizes and CRC only in data descriptors (what macOS Compress produces)."""
    ns = NoSeek()
    with zipfile.ZipFile(ns, "w", compression=zipfile.ZIP_STORED) as z:
        if with_dirs:
            for d in dirs_of(files):
                zi = zipfile.ZipInfo(d + "/", date_time=(2026, 1, 2, 3, 4, 6))
                z.writestr(zi, b"")
        for i, (name, data) in enumerate(files.items()):
            ct = compress
            if mixed:
                ct = zipfile.ZIP_DEFLATED if i % 2 else zipfile.ZIP_STORED
            zi = zipfile.ZipInfo(name, date_time=(2026, 1, 2, 3, 4, 6))
            zi.compress_type = ct
            with z.open(zi, "w", force_zip64=zip64) as w:
                w.write(data)
    raw = ns.buf.getvalue()
    with open(path, "wb") as fh:
        fh.write(raw)
    return raw


# --------------------------------------------------------------------------- hand-built ZIPs (methods Python cannot write)

import struct
import zlib


def raw_zip(path, entries, stream=False, zip64=False):
    """entries: list of dicts(name, method, cdata, crc, usize, flags=0, extra=b"").
    stream=True writes sizes only in data descriptors, like a ZIP written to a pipe."""
    out = bytearray()
    cd = bytearray()
    for e in entries:
        name = e["name"].encode("utf-8")
        flags = 0x0800 | e.get("flags", 0) | (0x08 if stream else 0)
        method = e["method"]
        data = e["cdata"]
        crc = e["crc"]
        csize, usize = len(data), e["usize"]
        extra = e.get("extra", b"")
        off = len(out)
        if stream:
            hcrc, hc, hu = 0, (0xFFFFFFFF if zip64 else 0), (0xFFFFFFFF if zip64 else 0)
            lextra = (struct.pack("<HHQQ", 1, 16, 0, 0) if zip64 else b"") + extra
        else:
            hcrc, hc, hu = crc, csize, usize
            lextra = extra
        out += struct.pack("<IHHHHHIIIHH", 0x04034B50, 45, flags, method, 0x6000, 0x5A22, hcrc, hc, hu, len(name), len(lextra))
        out += name + lextra + data
        if stream:
            if zip64:
                out += struct.pack("<IIQQ", 0x08074B50, crc, csize, usize)
            else:
                out += struct.pack("<IIII", 0x08074B50, crc, csize, usize)
        cd += struct.pack("<IHHHHHHIIIHHHHHII", 0x02014B50, 45, 45, flags, method, 0x6000, 0x5A22, crc, csize, usize,
                          len(name), len(extra), 0, 0, 0, 0, off)
        cd += name + extra
    cd_off = len(out)
    out += cd
    out += struct.pack("<IHHHHIIH", 0x06054B50, 0, 0, len(entries), len(entries), len(cd), cd_off, 0)
    with open(path, "wb") as fh:
        fh.write(out)


class BitWriter:
    def __init__(self):
        self.buf = bytearray()
        self.acc = 0
        self.n = 0

    def put(self, value, bits):                 # LSB-first, as Deflate wants for header bits and extra bits
        self.acc |= value << self.n
        self.n += bits
        while self.n >= 8:
            self.buf.append(self.acc & 0xFF)
            self.acc >>= 8
            self.n -= 8

    def code(self, code, bits):                 # Huffman codes are packed MSB-first
        rev = 0
        for i in range(bits):
            rev |= ((code >> i) & 1) << (bits - 1 - i)
        self.put(rev, bits)

    def finish(self):
        if self.n:
            self.buf.append(self.acc & 0xFF)
        return bytes(self.buf)


_LB = [3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31, 35, 43, 51, 59, 67, 83, 99, 115, 131, 163, 195, 227]
_LE = [0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5]
_DB = [1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193, 257, 385, 513, 769, 1025, 1537, 2049, 3073,
       4097, 6145, 8193, 12289, 16385, 24577, 32769, 49153]
_DE = [0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13, 14, 14]


def _fixed_lit(bw, sym):
    if sym < 144:
        bw.code(0x30 + sym, 8)
    elif sym < 256:
        bw.code(0x190 + sym - 144, 9)
    elif sym < 280:
        bw.code(sym - 256, 7)
    else:
        bw.code(0xC0 + sym - 280, 8)


def deflate64_encode(tokens):
    """tokens: ("lit", bytes) or ("match", length, distance). One fixed-Huffman Deflate64 block.
    Returns (compressed, plain)."""
    bw = BitWriter()
    plain = bytearray()
    bw.put(1, 1)   # final
    bw.put(1, 2)   # fixed Huffman
    for t in tokens:
        if t[0] == "lit":
            for b in t[1]:
                _fixed_lit(bw, b)
                plain.append(b)
        else:
            _, length, dist = t
            assert 3 <= length <= 65538 and 1 <= dist <= 65536 and dist <= len(plain)
            if length <= 258:
                i = max(k for k in range(28) if _LB[k] <= length)
                _fixed_lit(bw, 257 + i)
                bw.put(length - _LB[i], _LE[i])
            else:
                _fixed_lit(bw, 285)
                bw.put(length - 3, 16)
            j = max(k for k in range(32) if _DB[k] <= dist)
            bw.code(j, 5)
            bw.put(dist - _DB[j], _DE[j])
            for _ in range(length):
                plain.append(plain[-dist])
    _fixed_lit(bw, 256)
    return bw.finish(), bytes(plain)



# --------------------------------------------------------------------------- encrypted ZIPs

import shutil
import subprocess
import tempfile

PW = "p\u00e4ss w0rd!"        # non-ASCII on purpose: the password is used as UTF-8


def _tree(files):
    root = tempfile.mkdtemp(prefix="chop_enc_")
    for name, data in files.items():
        full = os.path.join(root, name)
        os.makedirs(os.path.dirname(full), exist_ok=True)
        with open(full, "wb") as fh:
            fh.write(data)
    return root


def make_encrypted(p, files, small):
    ef = {k: v for k, v in files.items() if k != "empty.bin"}      # Info-ZIP skips empty files' encryption oddities
    zipbin = shutil.which("zip")
    if zipbin:
        root = _tree(ef)
        names = sorted(ef)
        for nm, level in (("zip_zipcrypto.zip", "-6"), ("zip_zipcrypto_store.zip", "-0")):
            out = p(nm)
            if os.path.exists(out):
                os.remove(out)
            subprocess.run([zipbin, "-q", level, "-X", "-P", PW, out] + names, cwd=root, check=True)
            manifest(out, "completed", ef, password=PW)
        # streaming to a pipe: Info-ZIP writes data descriptors and checks the password with the file time
        out = p("zip_zipcrypto_stream.zip")
        with open(out, "wb") as fh:
            subprocess.run([zipbin, "-q", "-r", "-X", "-P", PW, "-"] + sorted({n.split("/")[0] for n in ef}),
                           cwd=root, stdout=fh, check=True)
        raw = open(out, "rb").read()
        manifest(out, "completed", ef, password=PW)
        shutil.rmtree(root, ignore_errors=True)
    else:
        print("note: zip not found, ZipCrypto test archives skipped")

    try:
        import pyzipper
    except ImportError:
        print("note: pyzipper not installed, AES test archives skipped")
        return
    for nm, bits, comp in (("zip_aes256.zip", 256, zipfile.ZIP_DEFLATED), ("zip_aes128_store.zip", 128, zipfile.ZIP_STORED),
                           ("zip_aes192_lzma.zip", 192, zipfile.ZIP_LZMA)):
        with pyzipper.AESZipFile(p(nm), "w", compression=comp, encryption=pyzipper.WZ_AES) as z:
            z.setpassword(PW.encode("utf-8"))
            z.setencryption(pyzipper.WZ_AES, nbits=bits)
            for name, data in files.items():
                z.writestr(name, data)
        manifest(p(nm), "completed", files, password=PW)
    # a damaged AES entry must be refused untouched
    with pyzipper.AESZipFile(p("zip_aes_corrupt.zip"), "w", compression=zipfile.ZIP_STORED, encryption=pyzipper.WZ_AES) as z:
        z.setpassword(PW.encode("utf-8"))
        z.setencryption(pyzipper.WZ_AES, nbits=256)
        for name, data in small.items():
            z.writestr(name, data)
    raw = bytearray(open(p("zip_aes_corrupt.zip"), "rb").read())
    j = raw.rfind(b"PK\x03\x04")
    raw[j + 30 + len("dir3/last.txt") + 11 + 16 + 4] ^= 0x01
    open(p("zip_aes_corrupt.zip"), "wb").write(raw)
    manifest(p("zip_aes_corrupt.zip"), "stopped", {}, "damaged AES data must never be cut", password=PW)



# --------------------------------------------------------------------------- TAR

def write_tar(path, files, fmt, with_dirs=True):
    with tarfile.open(path, "w", format=fmt) as t:
        if with_dirs:
            for d in dirs_of(files):
                ti = tarfile.TarInfo(d)
                ti.type = tarfile.DIRTYPE
                ti.mode = 0o755
                t.addfile(ti)
        for name, data in files.items():
            ti = tarfile.TarInfo(name)
            ti.size = len(data)
            ti.mode = 0o644
            t.addfile(ti, io.BytesIO(data))


def patch_tar_base256(path):
    raw = bytearray(open(path, "rb").read())
    with tarfile.open(path, "r") as t:
        offsets = [m.offset for m in t.getmembers()]
    for off in offsets:
        size = int(bytes(raw[off + 124:off + 135]).strip(b"\0 ") or b"0", 8)
        raw[off + 124:off + 136] = b"\x80" + size.to_bytes(11, "big")
        raw[off + 148:off + 156] = b"        "
        chk = sum(raw[off:off + 512])
        raw[off + 148:off + 156] = ("%06o\0 " % chk).encode()
    open(path, "wb").write(raw)


# --------------------------------------------------------------------------- RAR 4

def r4_block(htype, flags, body, add=b""):
    size = 7 + len(body)
    rest = struct.pack("<BHH", htype, flags, size) + body
    return struct.pack("<H", zlib.crc32(rest) & 0xFFFF) + rest + add


def r4_unicode_name(name):
    std = name.encode("ascii", "replace")
    enc = bytearray([0])  # high byte 0
    chars = list(name)
    for i in range(0, len(chars), 4):
        group = chars[i:i + 4]
        enc.append(0xAA)  # four times mode 2 (raw UTF-16LE)
        for c in group:
            enc += c.encode("utf-16-le")
    return std + b"\0" + bytes(enc)


def r4_file(name, data, method=0x30, is_dir=False, unicode_name=False, large=False):
    flags = 0x8000
    if is_dir:
        flags |= 0xE0
    if unicode_name:
        name_b = r4_unicode_name(name)
        flags |= 0x0200
    else:
        name_b = name.replace("/", "\\").encode("utf-8")
    if large:
        flags |= 0x0100
    body = struct.pack("<IIBIIBBHI", len(data), len(data), 2, zlib.crc32(data) & 0xFFFFFFFF,
                       0x5A210000, 29, method, len(name_b), 0x10 if is_dir else 0x20)
    if large:
        body += struct.pack("<II", 0, 0)
    body += name_b
    return r4_block(0x74, flags, body, data)


def write_rar4(path, files, method=0x30, unicode_names=False, large=False, with_dirs=True):
    out = bytearray(b"Rar!\x1a\x07\x00")
    out += r4_block(0x73, 0, struct.pack("<HI", 0, 0))
    if with_dirs:
        for d in dirs_of(files):
            out += r4_file(d, b"", method=0x30, is_dir=True)
    for name, data in files.items():
        out += r4_file(name, data, method=method, unicode_name=unicode_names and not name.isascii(), large=large)
    out += r4_block(0x7B, 0x4000, b"")
    open(path, "wb").write(out)


# --------------------------------------------------------------------------- RAR 5

def vint(n):
    out = bytearray()
    while True:
        b = n & 0x7F
        n >>= 7
        if n:
            out.append(b | 0x80)
        else:
            out.append(b)
            return bytes(out)


def r5_block(htype, hflags, body, data=b""):
    parts = vint(htype) + vint(hflags)
    if hflags & 2:
        parts += vint(len(data))
    parts += body
    hs = vint(len(parts))
    crc = zlib.crc32(hs + parts) & 0xFFFFFFFF
    return struct.pack("<I", crc) + hs + parts + data


def r5_file(name, data, is_dir=False, method=0):
    name_b = name.encode("utf-8")
    fflags = 0x0001 if is_dir else 0x0004
    body = vint(fflags) + vint(len(data)) + vint(0x10 if is_dir else 0x20)
    if not is_dir:
        body += struct.pack("<I", zlib.crc32(data) & 0xFFFFFFFF)
    body += vint(method << 7) + vint(1) + vint(len(name_b)) + name_b
    return r5_block(2, 0 if is_dir else 0x0002, body, b"" if is_dir else data)


def write_rar5(path, files, method=0, with_dirs=True):
    out = bytearray(b"Rar!\x1a\x07\x01\x00")
    out += r5_block(1, 0, vint(0))
    if with_dirs:
        for d in dirs_of(files):
            out += r5_file(d, b"", is_dir=True)
    for name, data in files.items():
        out += r5_file(name, data, method=method)
    out += r5_block(5, 0, vint(0))
    open(path, "wb").write(out)



# --------------------------------------------------------------------------- encrypted RAR (Store)

def _aes_cbc(key, iv, data):
    from Cryptodome.Cipher import AES
    pad = (-len(data)) % 16
    return AES.new(key, AES.MODE_CBC, iv).encrypt(data + b"\0" * pad)


def _r5_keys(pw, salt, log2):
    import hashlib
    b = pw.encode("utf-8")
    n = 1 << log2
    return (hashlib.pbkdf2_hmac("sha256", b, salt, n), hashlib.pbkdf2_hmac("sha256", b, salt, n + 16),
            hashlib.pbkdf2_hmac("sha256", b, salt, n + 32))


def r5_enc_file(name, data, pw, rnd, log2=10, check=True, tweaked=True):
    import hashlib, hmac
    salt = bytes(rnd.randrange(256) for _ in range(16))
    iv = bytes(rnd.randrange(256) for _ in range(16))
    key, hkey, pchk = _r5_keys(pw, salt, log2)
    crc = zlib.crc32(data) & 0xFFFFFFFF
    if tweaked:
        d = hmac.new(hkey, struct.pack("<I", crc), hashlib.sha256).digest()
        crc = 0
        for i, v in enumerate(d):
            crc ^= v << ((i & 3) * 8)
    enc = _aes_cbc(key, iv, data)
    rec = vint(0) + vint((1 if check else 0) | (2 if tweaked else 0)) + bytes([log2]) + salt + iv
    if check:
        fold = bytearray(8)
        for i, v in enumerate(pchk):
            fold[i & 7] ^= v
        rec += bytes(fold) + hashlib.sha256(bytes(fold)).digest()[:4]
    extra = vint(len(rec) + 1) + vint(1) + rec
    name_b = name.encode("utf-8")
    body = vint(0x0004) + vint(len(data)) + vint(0x20) + struct.pack("<I", crc) + vint(0) + vint(1) + vint(len(name_b)) + name_b + extra
    parts = vint(2) + vint(0x0003) + vint(len(extra)) + vint(len(enc)) + body
    hs = vint(len(parts))
    return struct.pack("<I", zlib.crc32(hs + parts) & 0xFFFFFFFF) + hs + parts + enc


def write_rar5_enc(path, files, pw, seed=7, **kw):
    rnd = random.Random(seed)
    out = bytearray(b"Rar!\x1a\x07\x01\x00")
    out += r5_block(1, 0, vint(0))
    for name, data in files.items():
        out += r5_enc_file(name, data, pw, rnd, **kw)
    out += r5_block(5, 0, vint(0))
    open(path, "wb").write(out)


def r4_enc_file(name, data, pw, rnd):
    import rarfile
    salt = bytes(rnd.randrange(256) for _ in range(8))
    key, iv = rarfile.rar3_s2k(pw, salt)
    enc = _aes_cbc(key, iv, data)
    name_b = name.replace("/", "\\").encode("utf-8")
    flags = 0x8000 | 0x0004 | 0x0400
    body = struct.pack("<IIBIIBBHI", len(enc), len(data), 2, zlib.crc32(data) & 0xFFFFFFFF,
                       0x5A210000, 29, 0x30, len(name_b), 0x20) + name_b + salt
    return r4_block(0x74, flags, body, enc)


def write_rar4_enc(path, files, pw, seed=9):
    rnd = random.Random(seed)
    out = bytearray(b"Rar!\x1a\x07\x00")
    out += r4_block(0x73, 0, struct.pack("<HI", 0, 0))
    for name, data in files.items():
        out += r4_file(name, data, 0x30) if False else r4_enc_file(name, data, pw, rnd)
    out += r4_block(0x7B, 0x4000, b"")
    open(path, "wb").write(out)


def make_rar_encrypted(p, files, small):
    try:
        import Cryptodome, rarfile  # noqa: F401  (rarfile supplies the reference RAR 3 key derivation)
    except ImportError:
        print("note: Cryptodome/rarfile not installed, encrypted RAR test archives skipped")
        return
    ef = {k: v for k, v in files.items() if k != "empty.bin"}
    for nm, kw in (("rar5_enc.rar", {}), ("rar5_enc_nocheck.rar", {"check": False}), ("rar5_enc_plain_crc.rar", {"tweaked": False}),
                   ("rar5_enc_kdf15.rar", {"log2": 15})):
        write_rar5_enc(p(nm), ef, PW, **kw)
        manifest(p(nm), "completed", ef, password=PW)
    write_rar4_enc(p("rar4_enc.rar"), ef, PW)
    manifest(p("rar4_enc.rar"), "completed", ef, password=PW)
    # a password longer than 28 characters hits RAR 3's in-place SHA-1 quirk in the key derivation
    LONGPW = "a very long pass phrase \u00fc with more than thirty characters in it!"
    write_rar4_enc(p("rar4_enc_longpw.rar"), ef, LONGPW)
    manifest(p("rar4_enc_longpw.rar"), "completed", ef, password=LONGPW)
    # a damaged encrypted entry must be refused untouched
    write_rar5_enc(p("rar5_enc_corrupt.rar"), small, PW)
    raw = bytearray(open(p("rar5_enc_corrupt.rar"), "rb").read())
    raw[len(raw) - 9] ^= 0x01   # last ciphertext byte of the last file (the end block is 8 bytes)
    open(p("rar5_enc_corrupt.rar"), "wb").write(raw)
    manifest(p("rar5_enc_corrupt.rar"), "stopped", {}, "damaged encrypted RAR data must never be cut", password=PW)


# --------------------------------------------------------------------------- ISO 9660

def both32(n):
    return struct.pack("<I", n) + struct.pack(">I", n)


def both16(n):
    return struct.pack("<H", n) + struct.pack(">H", n)


def dirrec(lba, size, flags, ident):
    idlen = len(ident)
    reclen = 33 + idlen
    if reclen % 2:
        reclen += 1
    rec = bytes([reclen, 0]) + both32(lba) + both32(size) + bytes([126, 1, 2, 3, 4, 5, 0]) + bytes([flags, 0, 0]) \
        + both16(1) + bytes([idlen]) + ident
    return rec.ljust(reclen, b"\0")


def iso_component(comp, is_dir):
    stem, ext = os.path.splitext(comp)
    stem = re.sub(r"[^A-Z0-9_]", "_", stem.upper())[:8]
    ext = re.sub(r"[^A-Z0-9_]", "_", ext[1:].upper())[:3]
    if is_dir:
        return stem
    return stem + ("." + ext if ext else "")


def write_iso(path, files, joliet):
    # trees: {dirpath: {"dirs": [names], "files": [names]}}
    tree = {"": {"dirs": set(), "files": []}}
    for d in dirs_of(files):
        tree[d] = {"dirs": set(), "files": []}
        parent = "/".join(d.split("/")[:-1])
        tree[parent]["dirs"].add(d.split("/")[-1])
    for name in files:
        parent = "/".join(name.split("/")[:-1])
        tree[parent]["files"].append(name.split("/")[-1])

    dirnames = sorted(tree)
    kinds = ["primary"] + (["joliet"] if joliet else [])
    nvd = 2 + (1 if joliet else 0)  # PVD, [SVD], terminator
    next_sector = 16 + nvd
    dir_lba = {}
    for kind in kinds:
        for d in dirnames:
            dir_lba[(kind, d)] = next_sector
            next_sector += 1

    file_lba = {}
    for name, data in files.items():
        if len(data) == 0:
            file_lba[name] = 0  # many writers point empty files at LBA 0
        else:
            file_lba[name] = next_sector
            next_sector += (len(data) + 2047) // 2048
    total = next_sector

    def ident(kind, comp, is_dir):
        if kind == "joliet":
            return (comp + ("" if is_dir else ";1")).encode("utf-16-be")
        return (iso_component(comp, is_dir) + ("" if is_dir else ";1")).encode("ascii")

    img = bytearray(total * 2048)

    def put(sector, blob):
        img[sector * 2048:sector * 2048 + len(blob)] = blob

    for kind in kinds:
        for d in dirnames:
            recs = [dirrec(dir_lba[(kind, d)], 2048, 2, b"\0"),
                    dirrec(dir_lba[(kind, d if d else "")], 2048, 2, b"\1")]
            for sub in sorted(tree[d]["dirs"]):
                sp = (d + "/" + sub) if d else sub
                recs.append(dirrec(dir_lba[(kind, sp)], 2048, 2, ident(kind, sub, True)))
            for fn in sorted(tree[d]["files"]):
                fp = (d + "/" + fn) if d else fn
                recs.append(dirrec(file_lba[fp], len(files[fp]), 0, ident(kind, fn, False)))
            blob = b"".join(recs)
            assert len(blob) <= 2048
            put(dir_lba[(kind, d)], blob)

    for name, data in files.items():
        if data:
            put(file_lba[name], data)

    def vd(vtype, kind):
        v = bytearray(2048)
        v[0] = vtype
        v[1:6] = b"CD001"
        v[6] = 1
        v[8:40] = b" " * 32
        v[40:72] = b"CHOPTEST".ljust(32)
        v[80:88] = both32(total)
        if vtype == 2:
            v[88:91] = b"%/E"
        v[120:128] = both16(1) + both16(1)
        v[128:132] = both16(2048)
        v[156:190] = dirrec(dir_lba[(kind, "")], 2048, 2, b"\0")
        return bytes(v)

    put(16, vd(1, "primary"))
    if joliet:
        put(17, vd(2, "joliet"))
    term = bytearray(2048)
    term[0] = 255
    term[1:6] = b"CD001"
    term[6] = 1
    put(16 + nvd - 1, bytes(term))
    open(path, "wb").write(img)


def iso_expected(files):
    exp = {}
    for name, data in files.items():
        parts = name.split("/")
        mapped = [iso_component(p, True) for p in parts[:-1]] + [iso_component(parts[-1], False)]
        exp["/".join(mapped)] = data
    return exp


# --------------------------------------------------------------------------- main

def main(out):
    os.makedirs(out, exist_ok=True)
    files = make_files()

    def p(n):
        return os.path.join(out, n)

    # ZIP family
    write_zip(p("zip_store.zip"), files, zipfile.ZIP_STORED)
    manifest(p("zip_store.zip"), "completed", files)
    write_zip(p("zip_deflate.zip"), files, zipfile.ZIP_DEFLATED)
    manifest(p("zip_deflate.zip"), "completed", files)
    write_zip(p("zip_mixed.zip"), files, zipfile.ZIP_STORED, mixed=True)
    manifest(p("zip_mixed.zip"), "completed", files)
    small = {k: v for k, v in files.items() if len(v) < 1000000}
    write_zip(p("zip64_store.zip"), small, zipfile.ZIP_STORED, zip64=True)
    manifest(p("zip64_store.zip"), "completed", small)
    write_zip(p("zip64_deflate.zip"), small, zipfile.ZIP_DEFLATED, zip64=True)
    manifest(p("zip64_deflate.zip"), "completed", small)
    for nm, kw in (("zip_stream.zip", {}),
                   ("zip_stream_store.zip", {"compress": zipfile.ZIP_STORED}),
                   ("zip_stream_mixed.zip", {"mixed": True}),
                   ("zip_stream_zip64.zip", {"zip64": True}),
                   ("zip_stream_nodirs.zip", {"with_dirs": False})):
        raw = write_zip_stream(p(nm), files, **kw)
        assert raw[6] & 0x08 or raw[6:8] != b"\x00\x00", nm   # first local header must announce a data descriptor
        manifest(p(nm), "completed", files)
    # a stream-written ZIP whose data descriptor disagrees with the index must be refused untouched
    raw = bytearray(write_zip_stream(p("zip_stream_baddesc.zip"), small))
    i = raw.find(b"PK\x07\x08")
    raw[i + 4] ^= 0xFF
    open(p("zip_stream_baddesc.zip"), "wb").write(raw)
    manifest(p("zip_stream_baddesc.zip"), "stopped", {}, "descriptor disagrees with the index: refused untouched")
    write_zip(p("zip_traversal.zip"), small, zipfile.ZIP_STORED, extra_entries={"../evil.txt": b"evil"})
    manifest(p("zip_traversal.zip"), "stopped", {}, "path traversal must be refused untouched")

    # corrupt ZIP: flip a byte in the data of the LAST file (processed first) and of the FIRST file
    write_zip(p("zip_corrupt_last.zip"), small, zipfile.ZIP_STORED, with_dirs=False)
    raw = bytearray(open(p("zip_corrupt_last.zip"), "rb").read())
    idx = raw.rfind(b"last file\n")
    raw[idx + 2] ^= 0xFF
    open(p("zip_corrupt_last.zip"), "wb").write(raw)
    manifest(p("zip_corrupt_last.zip"), "stopped", {}, "CRC failure on the first processed file")

    write_zip(p("zip_corrupt_first.zip"), small, zipfile.ZIP_STORED, with_dirs=False)
    raw = bytearray(open(p("zip_corrupt_first.zip"), "rb").read())
    idx = raw.find(b"hello world\n")
    raw[idx + 2] ^= 0xFF
    open(p("zip_corrupt_first.zip"), "wb").write(raw)
    ok = {k: v for k, v in small.items() if k != "readme.txt"}
    manifest(p("zip_corrupt_first.zip"), "stopped", ok, "everything except the corrupt first file must be extracted")

    # names that differ only in case: both survive on a case-sensitive disk, the later one wins on a case-insensitive disk (Windows, macOS)
    cfiles = {"Case/A.txt": b"upper", "case/a.txt": b"lower", "plain.txt": b"plain"}
    write_zip(p("zip_case.zip"), cfiles, zipfile.ZIP_STORED, with_dirs=False)
    with open(p("zip_case.zip") + ".json", "w") as fh:
        json.dump({"expect": "completed",
                   "files_sensitive": {k: sha(v) for k, v in cfiles.items()},
                   "files_insensitive": {"case/a.txt": sha(b"lower"), "plain.txt": sha(b"plain")},
                   "note": "case collision"}, fh, indent=1)

    # Deflate64: matches farther than 32 KB and longer than 258 bytes
    rnd = random.Random(7)
    r1 = bytes(rnd.getrandbits(8) for _ in range(40000))
    r2 = bytes(rnd.getrandbits(8) for _ in range(60000))
    c64, plain64 = deflate64_encode([("lit", r1), ("match", 40000, 40000), ("lit", b"x"), ("match", 65538, 1),
                                     ("lit", r2), ("match", 1000, 60000), ("match", 258, 7), ("match", 300, 40000)])
    d64files = {"d64/big.bin": plain64, "d64/tiny.txt": b"tiny"}
    c64tiny, ptiny = deflate64_encode([("lit", b"tiny")])
    ents = [dict(name="d64/big.bin", method=9, cdata=c64, crc=zlib.crc32(plain64) & 0xFFFFFFFF, usize=len(plain64)),
            dict(name="d64/tiny.txt", method=9, cdata=c64tiny, crc=zlib.crc32(ptiny) & 0xFFFFFFFF, usize=len(ptiny))]
    for k in range(4):
        cc, pp = deflate64_encode([("lit", b"file number %d " % k), ("match", 30, 10)])
        d64files["d64/small%d.txt" % k] = pp
        ents.append(dict(name="d64/small%d.txt" % k, method=9, cdata=cc, crc=zlib.crc32(pp) & 0xFFFFFFFF, usize=len(pp)))
    raw_zip(p("zip_deflate64.zip"), ents)
    manifest(p("zip_deflate64.zip"), "completed", d64files)
    raw_zip(p("zip_deflate64_stream.zip"), ents, stream=True)
    manifest(p("zip_deflate64_stream.zip"), "completed", d64files)

    # bzip2 (method 12), including long byte runs, many blocks, stream-written and a damaged block
    bzfiles = dict(files)
    bzfiles["runs/runs.bin"] = (b"A" * 1000 + b"B" * 4 + b"C" * 259 + b"D" * 3 + b"E" * 255 + b"F" * 256 + bytes(range(256)) * 3
                                + b"\x00" * 70000 + b"G" * 5)
    write_zip(p("zip_bzip2.zip"), bzfiles, zipfile.ZIP_BZIP2)
    manifest(p("zip_bzip2.zip"), "completed", bzfiles)
    write_zip_stream(p("zip_bzip2_stream.zip"), bzfiles, compress=zipfile.ZIP_BZIP2)
    manifest(p("zip_bzip2_stream.zip"), "completed", bzfiles)
    write_zip(p("zip_bzip2_corrupt.zip"), small, zipfile.ZIP_BZIP2, with_dirs=False)
    raw = bytearray(open(p("zip_bzip2_corrupt.zip"), "rb").read())
    raw[raw.rfind(b"BZh") + 30] ^= 0x55
    open(p("zip_bzip2_corrupt.zip"), "wb").write(raw)
    manifest(p("zip_bzip2_corrupt.zip"), "stopped", {}, "damaged bzip2 data must never be cut")

    # LZMA (method 14): with an end marker, stream-written, and a damaged stream
    write_zip(p("zip_lzma.zip"), bzfiles, zipfile.ZIP_LZMA)
    manifest(p("zip_lzma.zip"), "completed", bzfiles)
    write_zip_stream(p("zip_lzma_stream.zip"), bzfiles, compress=zipfile.ZIP_LZMA)
    manifest(p("zip_lzma_stream.zip"), "completed", bzfiles)
    write_zip(p("zip_lzma_corrupt.zip"), small, zipfile.ZIP_LZMA, with_dirs=False)
    raw = bytearray(open(p("zip_lzma_corrupt.zip"), "rb").read())
    j = raw.rfind(b"PK\x03\x04")
    raw[j + 30 + len("dir3/last.txt") + 20] ^= 0x55
    open(p("zip_lzma_corrupt.zip"), "wb").write(raw)
    manifest(p("zip_lzma_corrupt.zip"), "stopped", {}, "damaged LZMA data must never be cut")

    # password-protected ZIPs: ZipCrypto (Info-ZIP) and WinZip AES (pyzipper), plain and stream-written
    make_encrypted(p, files, small)
    make_rar_encrypted(p, files, small)

    # Zstandard (method 93): several levels, with and without checksum/content size, multi-block, stream-written
    try:
        import zstandard
    except ImportError:
        zstandard = None
        print("note: zstandard not installed, Zstandard test archives skipped")
    if zstandard:
        zfiles = dict(bzfiles)
        zfiles["text/words.txt"] = b" ".join(b"word%d" % (i * 7919 % 1000) for i in range(60000))
        zfiles["text/lorem.txt"] = (b"The quick brown fox jumps over the lazy dog. " * 4000) + bytes(range(256)) * 50
        zents = []
        for i, (name, data) in enumerate(zfiles.items()):
            level = (1, 3, 9, 19, -5)[i % 5]
            if i % 3 == 2:
                cobj = zstandard.ZstdCompressor(level=level, write_checksum=True).compressobj()   # no content size in the header
                comp = cobj.compress(data) + cobj.flush()
            else:
                comp = zstandard.ZstdCompressor(level=level, write_checksum=(i % 2 == 0)).compress(data)
            zents.append(dict(name=name, method=93, cdata=comp, crc=zlib.crc32(data) & 0xFFFFFFFF, usize=len(data)))
        raw_zip(p("zip_zstd.zip"), zents)
        manifest(p("zip_zstd.zip"), "completed", zfiles)
        raw_zip(p("zip_zstd_stream.zip"), zents, stream=True)
        manifest(p("zip_zstd_stream.zip"), "completed", zfiles)
        bad = [dict(e) for e in zents]
        bad[-1]["cdata"] = bytearray(bad[-1]["cdata"])
        bad[-1]["cdata"][len(bad[-1]["cdata"]) // 2] ^= 0x5A
        bad[-1]["cdata"] = bytes(bad[-1]["cdata"])
        raw_zip(p("zip_zstd_corrupt.zip"), bad)
        manifest(p("zip_zstd_corrupt.zip"), "stopped", {k: v for k, v in zfiles.items()} if False else {}, "damaged Zstandard data must never be cut")

    # TAR family
    tfiles = dict(small)
    tfiles["dir1/" + "long_name_" * 14 + ".bin"] = b"long name payload"
    write_tar(p("tar_ustar.tar"), small, tarfile.USTAR_FORMAT)
    manifest(p("tar_ustar.tar"), "completed", small)
    write_tar(p("tar_gnu.tar"), tfiles, tarfile.GNU_FORMAT)
    manifest(p("tar_gnu.tar"), "completed", tfiles)
    pfiles = dict(small)
    pfiles["dir1/\u00fcn\u00ef\u00e7\u00f8d\u00e9.bin"] = b"unicode payload"
    pfiles["dir1/" + "p" * 130 + ".bin"] = b"pax long"
    write_tar(p("tar_pax.tar"), pfiles, tarfile.PAX_FORMAT)
    manifest(p("tar_pax.tar"), "completed", pfiles)
    write_tar(p("tar_base256.tar"), small, tarfile.USTAR_FORMAT)
    patch_tar_base256(p("tar_base256.tar"))
    manifest(p("tar_base256.tar"), "completed", small)

    # RAR
    write_rar4(p("rar4_store.rar"), files)
    manifest(p("rar4_store.rar"), "completed", files)
    ufiles = dict(small)
    ufiles["dir1/\u00fcn\u00ef\u00e7\u00f8d\u00e9.bin"] = b"unicode rar4"
    write_rar4(p("rar4_unicode.rar"), ufiles, unicode_names=True)
    manifest(p("rar4_unicode.rar"), "completed", ufiles)
    write_rar4(p("rar4_large.rar"), small, large=True)
    manifest(p("rar4_large.rar"), "completed", small)
    write_rar4(p("rar4_compressed.rar"), small, method=0x33)
    manifest(p("rar4_compressed.rar"), "stopped", {}, "compressed RAR must be refused untouched")
    write_rar5(p("rar5_store.rar"), files)
    manifest(p("rar5_store.rar"), "completed", files)
    write_rar5(p("rar5_unicode.rar"), ufiles)
    manifest(p("rar5_unicode.rar"), "completed", ufiles)
    write_rar5(p("rar5_compressed.rar"), small, method=3)
    manifest(p("rar5_compressed.rar"), "stopped", {}, "compressed RAR must be refused untouched")

    # ISO
    write_iso(p("iso_plain.iso"), small, joliet=False)
    exp = iso_expected(small)
    manifest(p("iso_plain.iso"), "completed", exp)
    write_iso(p("iso_joliet.iso"), small, joliet=True)
    manifest(p("iso_joliet.iso"), "completed", small)

    print("wrote", len(os.listdir(out)) // 2, "archives to", out)


if __name__ == "__main__":
    main(sys.argv[1])
