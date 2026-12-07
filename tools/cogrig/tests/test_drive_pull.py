"""drive.py pull folders: two drives of one session must not share a pull folder (the old '.pull_tmp' race made
adopt_pull die with FileNotFoundError on .pull_tmp/blocks.jsonl). Run: python -I tools/cogrig/tests/test_drive_pull.py"""
import hashlib, os, shutil, sys, tempfile
sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
import drive

FAILS = []


def check(name, cond, detail=""):
    print("%s %s %s" % ("ok  " if cond else "FAIL", name, detail))
    if not cond:
        FAILS.append(name)


def write(folder, files):
    man = {}
    for rel, text in files.items():
        p = os.path.join(folder, rel)
        os.makedirs(os.path.dirname(p), exist_ok=True)
        data = text.encode()
        with open(p, "wb") as fh:
            fh.write(data)
        man[rel] = {"bytes": len(data), "sha256": hashlib.sha256(data).hexdigest()}
    return man


def main():
    root = tempfile.mkdtemp()
    try:
        sdir = os.path.join(root, "rig")
        os.makedirs(sdir)
        base = {"session.json": "{}\n", "session.sha256": "x\n", "chunk_log.jsonl": "", "blocks.jsonl": ""}
        write(sdir, base)
        a, b = drive.new_pull_tmp(sdir), drive.new_pull_tmp(sdir)
        check("two pull folders differ", a != b and os.path.isdir(a) and os.path.isdir(b), "%s %s" % (a, b))
        pulled = dict(base, **{"blocks.jsonl": '{"k":1}\n', "chunk_log.jsonl": '{"c":1}\n', "legs/l0.json": "{}\n"})
        man_a = write(a, pulled)
        write(b, pulled)
        shutil.rmtree(b)                       # the other drive cleaning up its own pull must not touch ours
        n = drive.adopt_pull(a, sdir, man_a)
        check("adopt after the other pull folder is removed", n == 1, "n=%s" % n)
        with open(os.path.join(sdir, "legs", "l0.json")) as fh:
            check("files taken over", fh.read() == "{}\n")
    finally:
        shutil.rmtree(root, ignore_errors=True)
    print("FAILED: %s" % FAILS if FAILS else "all ok")
    return 1 if FAILS else 0


if __name__ == "__main__":
    sys.exit(main())
