#!/usr/bin/env python3
"""End-to-end tests: build archives, run the engine on them, check the results.

Usage: run_tests.py RUNNER_COMMAND [WORKDIR]
  RUNNER_COMMAND  command that starts the test runner, e.g. "mono build/TestRunner.exe" or "TestRunner.exe"
"""
import hashlib
import json
import os
import shlex
import shutil
import subprocess
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import make_archives  # noqa: E402


def sha_file(path):
    h = hashlib.sha256()
    with open(path, "rb") as fh:
        for chunk in iter(lambda: fh.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def tree(root):
    out = {}
    for base, _dirs, names in os.walk(root):
        for n in names:
            full = os.path.join(base, n)
            out[os.path.relpath(full, root).replace(os.sep, "/")] = sha_file(full)
    return out


class Ctx:
    def __init__(self, runner, work):
        self.runner = shlex.split(runner)
        self.work = work
        self.failures = []
        self.count = 0

    def run(self, archive, dest, *extra):
        p = subprocess.run(self.runner + [archive, dest] + list(extra), capture_output=True, text=True)
        return p.returncode, p.stdout + p.stderr

    def check(self, ok, label, detail=""):
        self.count += 1
        if not ok:
            self.failures.append(label + (": " + detail if detail else ""))
            print("  FAIL", label, detail)


def pwargs(man):
    return ["--password", man["password"]] if man.get("password") else []


def fresh(ctx, case, archive_src):
    base = os.path.join(ctx.work, case)
    shutil.rmtree(base, ignore_errors=True)
    os.makedirs(base)
    arc = os.path.join(base, os.path.basename(archive_src))
    shutil.copy(archive_src, arc)
    return base, arc, os.path.join(base, "out")


def fs_is_case_insensitive(folder):
    probe = os.path.join(folder, "CaseProbe.tmp")
    with open(probe, "w") as fh:
        fh.write("x")
    try:
        return os.path.exists(os.path.join(folder, "caseprobe.tmp"))
    finally:
        os.remove(probe)


def test_basic(ctx, arcdir, name):
    man = json.load(open(os.path.join(arcdir, name + ".json")))
    if "files" not in man:
        key = "files_insensitive" if fs_is_case_insensitive(ctx.work) else "files_sensitive"
        man["files"] = man[key]
    base, arc, dest = fresh(ctx, "basic_" + name, os.path.join(arcdir, name))
    orig_size = os.path.getsize(arc)
    orig_bytes = open(arc, "rb").read() if orig_size < 50_000_000 else None
    code, out = ctx.run(arc, dest, *pwargs(man))
    got = tree(dest) if os.path.isdir(dest) else {}
    label = "[" + name + "] "
    if man["expect"] == "completed":
        ctx.check(code == 0, label + "exit code", "got %d\n%s" % (code, out[-600:]))
        ctx.check(not os.path.exists(arc), label + "archive removed")
        ctx.check(got == man["files"], label + "extracted files match",
                  "missing=%s extra=%s wrong=%s" % (
                      sorted(set(man["files"]) - set(got))[:5], sorted(set(got) - set(man["files"]))[:5],
                      [k for k in got if k in man["files"] and got[k] != man["files"][k]][:5]))
    else:
        ctx.check(code == 2, label + "stops with an error", "got %d\n%s" % (code, out[-600:]))
        ctx.check(os.path.exists(arc), label + "archive kept")
        ctx.check(got == man["files"], label + "only verified files were extracted",
                  "got=%s want=%s" % (sorted(got), sorted(man["files"])))
        if not man["files"]:
            ctx.check(open(arc, "rb").read() == orig_bytes, label + "archive untouched")
        ctx.check(not os.path.exists(os.path.join(base, "evil.txt")), label + "nothing escaped the destination")
        # the archive must never lose data that was not extracted: size can only shrink for extracted files
    return code


def test_resume(ctx, arcdir, name):
    man = json.load(open(os.path.join(arcdir, name + ".json")))
    base, arc, dest = fresh(ctx, "resume_" + name, os.path.join(arcdir, name))
    start = os.path.getsize(arc)
    code, out = ctx.run(arc, dest, "--cancel-after", "3", *pwargs(man))
    label = "[" + name + " resume] "
    ctx.check(code == 2 and os.path.exists(arc), label + "first run stops with the archive kept", out[-400:])
    ctx.check(os.path.getsize(arc) < start, label + "archive shrank")
    code, out = ctx.run(arc, dest, *pwargs(man))
    ctx.check(code == 0, label + "second run completes", out[-400:])
    ctx.check(tree(dest) == man["files"], label + "all files correct after resume")
    ctx.check(not os.path.exists(arc), label + "archive removed after resume")


def test_password(ctx, arcdir, name):
    man = json.load(open(os.path.join(arcdir, name + ".json")))
    label = "[" + name + " password] "
    base, arc, dest = fresh(ctx, "pw_" + name, os.path.join(arcdir, name))
    before = open(arc, "rb").read()
    code, out = ctx.run(arc, dest)
    ctx.check(code == 2 and "needpw=True" in out, label + "asks for a password", out[-300:])
    ctx.check(open(arc, "rb").read() == before, label + "archive untouched without a password")
    code, out = ctx.run(arc, dest, "--password", "definitely wrong")
    ctx.check(code == 2 and ("wrongpw=True" in out or "CRC check failed" in out or "authentication code" in out),
              label + "wrong password is refused", out[-300:])
    ctx.check(open(arc, "rb").read() == before, label + "archive untouched with a wrong password")


def test_no_space(ctx, arcdir, name):
    base, arc, dest = fresh(ctx, "space_" + name, os.path.join(arcdir, name))
    before = open(arc, "rb").read()
    code, out = ctx.run(arc, dest, "--free", "1000")
    label = "[" + name + " no space] "
    ctx.check(code == 2, label + "refuses to start", out[-300:])
    ctx.check(open(arc, "rb").read() == before, label + "archive untouched")


def test_keep(ctx, arcdir, name):
    man = json.load(open(os.path.join(arcdir, name + ".json")))
    base, arc, dest = fresh(ctx, "keep_" + name, os.path.join(arcdir, name))
    code, out = ctx.run(arc, dest, "--keep", "--no-crc")
    label = "[" + name + " keep] "
    ctx.check(code == 0 and os.path.exists(arc), label + "archive kept when asked", out[-300:])
    ctx.check(tree(dest) == man["files"], label + "files correct")


def test_preflight(ctx, arcdir):
    cases = [("zip_deflate.zip", "ZIP", "True", ""), ("zip_stream.zip", "ZIP", "True", ""), ("zip_aes256.zip", "ZIP", "True", ""),
             ("zip_zipcrypto_stream.zip", "ZIP", "False", ""), ("rar5_store.rar", "RAR 5.0", "True", ""), ("rar4_enc.rar", "RAR 4.x", "True", ""),
             ("tar_gnu.tar", "TAR", "True", ""), ("iso_plain.iso", "ISO", "True", ""), ("rar5_compressed.rar", "", "True", "compression")]
    for name, fmt, resume, err in cases:
        arc = os.path.join(arcdir, name)
        if not os.path.exists(arc):
            continue
        p = subprocess.run(ctx.runner + ["--preflight", arc], capture_output=True, text=True)
        out = p.stdout + p.stderr
        label = "[" + name + " preflight] "
        if err:
            ctx.check("error=" in out and err in out.split("error=", 1)[1].split("\n", 1)[0], label + "refused with a reason", out[-200:])
        else:
            ctx.check("format=" + fmt in out and "resume=" + resume in out, label + "format and resume detected", out[:200])
            ctx.check("destroyed" in out and "Continue" not in out, label + "warning text present", out[-200:])


def main():
    runner = sys.argv[1]
    work = sys.argv[2] if len(sys.argv) > 2 else os.path.join(HERE, "_work")
    shutil.rmtree(work, ignore_errors=True)
    arcdir = os.path.join(work, "archives")
    make_archives.main(arcdir)
    ctx = Ctx(runner, work)

    names = sorted(n for n in os.listdir(arcdir) if not n.endswith(".json"))
    for n in names:
        print("testing", n)
        test_basic(ctx, arcdir, n)
    present = lambda names: [n for n in names if os.path.exists(os.path.join(arcdir, n))]
    for n in present(["zip_store.zip", "zip_deflate.zip", "zip_stream.zip", "zip_stream_store.zip", "zip_stream_mixed.zip", "zip_stream_zip64.zip", "zip_deflate64.zip", "zip_deflate64_stream.zip", "zip_bzip2.zip", "zip_bzip2_stream.zip", "zip_lzma.zip", "zip_lzma_stream.zip", "zip_zstd.zip", "zip_zstd_stream.zip", "zip_zipcrypto.zip", "zip_aes256.zip", "tar_gnu.tar", "rar4_store.rar", "rar5_store.rar", "rar4_enc.rar", "rar5_enc.rar", "rar5_enc_nocheck.rar", "iso_joliet.iso", "iso_plain.iso"]):
        print("resume", n)
        test_resume(ctx, arcdir, n)
    test_preflight(ctx, arcdir)
    for n in sorted(os.listdir(arcdir)):
        if (n.endswith(".zip") and ("crypto" in n or "aes" in n) or (n.endswith(".rar") and n.startswith(("rar4_enc", "rar5_enc")))) and "corrupt" not in n:
            test_password(ctx, arcdir, n)
    for n in ["zip_deflate.zip", "rar5_store.rar"]:
        test_no_space(ctx, arcdir, n)
        test_keep(ctx, arcdir, n)

    print("\n%d checks, %d failures" % (ctx.count, len(ctx.failures)))
    for f in ctx.failures:
        print(" -", f)
    sys.exit(1 if ctx.failures else 0)


if __name__ == "__main__":
    main()
