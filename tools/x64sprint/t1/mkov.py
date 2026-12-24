# usage: python mkov.py [BASEREF] [WT] -> ov/ = files of the worktree that differ from BASEREF (default 9a759143 = the ZIRCON seed tree x64s\S6\src), _delete.txt = files deleted
import os, subprocess, shutil, sys
base = sys.argv[1] if len(sys.argv) > 1 else "9a759143"; W = sys.argv[2] if len(sys.argv) > 2 else r"C:/BrokenNes-work/x64sprint/wt/T1-tests"
here = os.path.dirname(os.path.abspath(__file__)); ovn = sys.argv[3] if len(sys.argv) > 3 else "ov"
def g(*a): return subprocess.run(["git", "-C", W, *a], capture_output=True).stdout.decode("utf-8")
ch = set(x for x in g("diff", "--name-only", base).split("\n") if x) | set(x for x in g("ls-files", "--others", "--exclude-standard").split("\n") if x)
ov = os.path.join(here, ovn); shutil.rmtree(ov, ignore_errors=True); os.makedirs(ov); dele = []
for f in sorted(ch):
    p = os.path.join(W, f)
    if os.path.isfile(p): d = os.path.join(ov, f); os.makedirs(os.path.dirname(d), exist_ok=True); shutil.copyfile(p, d)
    else: dele.append(f.replace("/", "\\"))
# (the ZIRCON seed tree x64s\S6\src has another X64Backend.Hard.cs than 9a759143: always send ours)
hf = "Windows/NesEmulator/x86/X64Backend.Hard.cs"; d = os.path.join(ov, hf); os.makedirs(os.path.dirname(d), exist_ok=True); shutil.copyfile(os.path.join(W, hf), d)
open(os.path.join(ov, "_delete.txt"), "w").write("\n".join(dele) + ("\n" if dele else ""))
print("overlay files", len(ch) - len(dele), "deletes", len(dele))
