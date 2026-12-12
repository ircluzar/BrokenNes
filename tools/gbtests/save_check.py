"""Battery save + savestate restart proof for any Game Boy / Color cart (release1 gb2, 2026-12-12).

    python -I save_check.py <gbtests.exe> <work dir> <rom> [<rom> ...]

Runs `gbtests --save-selftest --phase write` and then `--phase read` as two separate processes per cart (the read phase is the
"restart": fresh boards, files read back from disk). Prints one line per cart; exit 0 = every cart passed."""
import os, subprocess, sys

exe, work, roms = sys.argv[1], sys.argv[2], sys.argv[3:]
bad = 0
for rom in roms:
    d = os.path.join(work, os.path.splitext(os.path.basename(rom))[0].strip())
    out = []
    ok = True
    for phase in ("write", "read"):
        p = subprocess.run([exe, "--save-selftest", "--rom", rom, "--dir", d, "--phase", phase], capture_output=True, text=True)
        out.append(p.stdout + p.stderr)
        ok = ok and p.returncode == 0
    bad += not ok
    print(("PASS " if ok else "FAIL ") + os.path.basename(rom) + ("" if ok else "\n" + "".join(out)), flush=True)
sys.exit(1 if bad else 0)
