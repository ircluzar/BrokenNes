"""Generic adapter: time any command as one leg and print the COGRIG v1 line.

    python -I generic_cmd.py --preset {preset} [--clock wall|cpu] [--hash-file F | --hash-stdout] [--units N] -- <command ...>

ms is the whole command (wall time, or the CPU time of the process with --clock cpu): there is no warm-up
split, so use it only for benches whose start-up is small against the run, or that have no own timer.
The hash is sha256 of --hash-file after the run, or of the command's stdout (--hash-stdout), or 'none'.
hash=none is NO evidence of identical output: a session with --expect identical then ends as the infra result
`no_hash`, and the nondeterminism check sees only work and units.
"""
import argparse, hashlib, os, subprocess, sys, time


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--preset", required=True)
    ap.add_argument("--clock", choices=("wall", "cpu"), default="wall")
    ap.add_argument("--hash-file")
    ap.add_argument("--hash-stdout", action="store_true")
    ap.add_argument("--units", type=int, default=1)
    ap.add_argument("cmd", nargs=argparse.REMAINDER)
    a = ap.parse_args()
    cmd = a.cmd[1:] if a.cmd[:1] == ["--"] else a.cmd
    if not cmd:
        ap.error("give the command after --")
    t = time.perf_counter()
    p = subprocess.Popen(cmd, stdout=subprocess.PIPE if a.hash_stdout else subprocess.DEVNULL)
    so = p.communicate()[0]
    wall = (time.perf_counter() - t) * 1000.0
    cpu = None
    if sys.platform == "win32":
        sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
        import idle
        c = idle.process_cpu(int(p._handle))
        cpu = None if c is None else c * 1000.0
    if p.returncode != 0:
        sys.stderr.write("generic_cmd: command exit %s\n" % p.returncode)
        return p.returncode or 1
    if a.hash_file:
        h = hashlib.sha256(open(a.hash_file, "rb").read()).hexdigest()
    elif a.hash_stdout:
        h = hashlib.sha256(so).hexdigest()
    else:
        h = "none"
    if a.clock == "cpu" and cpu is None:
        sys.stderr.write("generic_cmd: no CPU time on this platform\n")
        return 1
    ms = cpu if a.clock == "cpu" else wall
    print("COGRIG v1 key=%s ms=%.4f clock=%s units=%d hash=%s work=0 wall_ms=%.3f%s" % (
        a.preset, ms, a.clock, a.units, h, wall, "" if cpu is None else " cpu_ms=%.3f" % cpu))
    return 0


if __name__ == "__main__":
    sys.exit(main())
