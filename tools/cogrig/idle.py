"""Idle check: system busy time, free RAM, uptime, process list, CPU and memory canaries, leg accounting.

Every rule here uses load data only, never leg timings. Nothing is killed. Windows only for the real probe
(ctypes on kernel32); FakeProbe is the scripted stand-in the self-test uses.
"""
import ctypes, hashlib, json, os, sys, time

WIN = sys.platform == "win32"
if WIN:
    from ctypes import wintypes
    k32 = ctypes.WinDLL("kernel32", use_last_error=True)

    class FILETIME(ctypes.Structure):
        _fields_ = [("lo", wintypes.DWORD), ("hi", wintypes.DWORD)]

        def sec(self):
            return ((self.hi << 32) | self.lo) / 1e7

    class MEMORYSTATUSEX(ctypes.Structure):
        _fields_ = [("dwLength", wintypes.DWORD), ("dwMemoryLoad", wintypes.DWORD),
                    ("ullTotalPhys", ctypes.c_ulonglong), ("ullAvailPhys", ctypes.c_ulonglong),
                    ("ullTotalPageFile", ctypes.c_ulonglong), ("ullAvailPageFile", ctypes.c_ulonglong),
                    ("ullTotalVirtual", ctypes.c_ulonglong), ("ullAvailVirtual", ctypes.c_ulonglong),
                    ("ullAvailExtendedVirtual", ctypes.c_ulonglong)]

    class PROCESSENTRY32W(ctypes.Structure):
        _fields_ = [("dwSize", wintypes.DWORD), ("cntUsage", wintypes.DWORD), ("th32ProcessID", wintypes.DWORD),
                    ("th32DefaultHeapID", ctypes.c_void_p), ("th32ModuleID", wintypes.DWORD),
                    ("cntThreads", wintypes.DWORD), ("th32ParentProcessID", wintypes.DWORD),
                    ("pcPriClassBase", ctypes.c_long), ("dwFlags", wintypes.DWORD), ("szExeFile", ctypes.c_wchar * 260)]

    class JOB_ACCT(ctypes.Structure):
        _fields_ = [("TotalUserTime", ctypes.c_longlong), ("TotalKernelTime", ctypes.c_longlong),
                    ("ThisPeriodTotalUserTime", ctypes.c_longlong), ("ThisPeriodTotalKernelTime", ctypes.c_longlong),
                    ("TotalPageFaultCount", wintypes.DWORD), ("TotalProcesses", wintypes.DWORD),
                    ("ActiveProcesses", wintypes.DWORD), ("TotalTerminatedProcesses", wintypes.DWORD)]

    k32.GetSystemTimes.argtypes = [ctypes.POINTER(FILETIME)] * 3
    k32.GetTickCount64.restype = ctypes.c_ulonglong
    k32.CreateToolhelp32Snapshot.restype = ctypes.c_void_p
    k32.CreateToolhelp32Snapshot.argtypes = [wintypes.DWORD, wintypes.DWORD]
    k32.Process32FirstW.argtypes = [ctypes.c_void_p, ctypes.POINTER(PROCESSENTRY32W)]
    k32.Process32NextW.argtypes = [ctypes.c_void_p, ctypes.POINTER(PROCESSENTRY32W)]
    k32.OpenProcess.restype = ctypes.c_void_p
    k32.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
    k32.GetProcessTimes.argtypes = [ctypes.c_void_p] + [ctypes.POINTER(FILETIME)] * 4
    k32.CloseHandle.argtypes = [ctypes.c_void_p]
    k32.CreateJobObjectW.restype = ctypes.c_void_p
    k32.CreateJobObjectW.argtypes = [ctypes.c_void_p, ctypes.c_wchar_p]
    k32.AssignProcessToJobObject.argtypes = [ctypes.c_void_p, ctypes.c_void_p]
    k32.QueryInformationJobObject.argtypes = [ctypes.c_void_p, ctypes.c_int, ctypes.c_void_p, wintypes.DWORD, ctypes.c_void_p]
    k32.TerminateJobObject.argtypes = [ctypes.c_void_p, wintypes.UINT]

ALWAYS_NAMED = ("msmpeng.exe", "tiworker.exe", "searchindexer.exe")


# ---------------------------------------------------------------- raw readings

def system_times():
    """(busy_seconds, total_seconds) summed over all logical CPUs since boot."""
    i, k, u = FILETIME(), FILETIME(), FILETIME()
    if not k32.GetSystemTimes(ctypes.byref(i), ctypes.byref(k), ctypes.byref(u)):
        raise OSError("GetSystemTimes failed")
    total = k.sec() + u.sec()          # kernel time includes idle time
    return total - i.sec(), total


def ncpu():
    return os.cpu_count() or 1


def free_mb():
    m = MEMORYSTATUSEX()
    m.dwLength = ctypes.sizeof(m)
    k32.GlobalMemoryStatusEx(ctypes.byref(m))
    return m.ullAvailPhys / 1048576.0, m.ullTotalPhys / 1048576.0


def uptime_s():
    return k32.GetTickCount64() / 1000.0


def boot_id():
    """Boot time to the minute (information only; a reboot is detected by the uptime going down)."""
    return time.strftime("%Y-%m-%dT%H:%M", time.localtime(time.time() - uptime_s()))


def process_cpu(handle):
    c, e, k, u = FILETIME(), FILETIME(), FILETIME(), FILETIME()
    if not k32.GetProcessTimes(handle, ctypes.byref(c), ctypes.byref(e), ctypes.byref(k), ctypes.byref(u)):
        return None
    return k.sec() + u.sec()


def snapshot():
    """{pid: (name, parent pid, cpu seconds or None)} of every process. Unreadable processes give cpu None."""
    out = {}
    snap = k32.CreateToolhelp32Snapshot(0x2, 0)
    if not snap or snap == ctypes.c_void_p(-1).value:
        return out
    try:
        pe = PROCESSENTRY32W()
        pe.dwSize = ctypes.sizeof(pe)
        ok = k32.Process32FirstW(snap, ctypes.byref(pe))
        while ok:
            pid, cpu = pe.th32ProcessID, None
            if pid:
                h = k32.OpenProcess(0x1000, False, pid)        # PROCESS_QUERY_LIMITED_INFORMATION
                if h:
                    cpu = process_cpu(h)
                    k32.CloseHandle(h)
            out[pid] = (pe.szExeFile, pe.th32ParentProcessID, cpu)
            ok = k32.Process32NextW(snap, ctypes.byref(pe))
    finally:
        k32.CloseHandle(snap)
    return out


def own_tree(snap, pid=None):
    """Our pid, its ancestors and its descendants in a snapshot."""
    pid = pid or os.getpid()
    mine = {pid}
    p = pid
    for _ in range(64):
        par = snap.get(p, (None, None, None))[1]
        if not par or par in mine or par not in snap:
            break
        mine.add(par)
        p = par
    grew = True
    desc = {pid}
    while grew:
        grew = False
        for q, (_, par, _) in snap.items():
            if par in desc and q not in desc:
                desc.add(q)
                grew = True
    return mine | desc


def deltas(before, after, exclude=()):
    """[(cpu seconds, name, pid)] for processes present in both snapshots, largest first."""
    rows = []
    for pid, (name, _, cpu1) in after.items():
        if pid in exclude or pid not in before:
            continue
        cpu0 = before[pid][2]
        if cpu0 is None or cpu1 is None or before[pid][0] != name:
            continue
        rows.append((cpu1 - cpu0, name, pid))
    rows.sort(reverse=True)
    return rows


class Job:
    """A Windows job object: CPU time of a whole process tree, also of processes that already ended."""

    def __init__(self):
        self.h = k32.CreateJobObjectW(None, None) if WIN else None

    def assign(self, proc_handle):
        return bool(self.h and k32.AssignProcessToJobObject(self.h, int(proc_handle)))

    def cpu_s(self):
        if not self.h:
            return None
        a = JOB_ACCT()
        if not k32.QueryInformationJobObject(self.h, 1, ctypes.byref(a), ctypes.sizeof(a), None):
            return None
        return (a.TotalUserTime + a.TotalKernelTime) / 1e7

    def kill(self):
        if self.h:
            k32.TerminateJobObject(self.h, 124)

    def close(self):
        if self.h:
            k32.CloseHandle(self.h)
            self.h = None


# ---------------------------------------------------------------- canaries

_CBUF = None


def cpu_canary_ms(reps=9):
    """Minimum of `reps` timings of sha256 over a fixed 16 MiB buffer."""
    global _CBUF
    if _CBUF is None:
        _CBUF = bytes(bytearray(range(256)) * (16 * 4096))
    best = 1e9
    for _ in range(reps):
        t = time.perf_counter()
        hashlib.sha256(_CBUF).digest()
        best = min(best, time.perf_counter() - t)
    return best * 1000.0


_MSET = None
_MN, _MOFF, _MBLOCKS = 16 << 20, (20 << 20) + (1 << 17), 8
MEM_LOCKED = None            # True/False once the canary's blocks exist: were their pages locked?


def _mem_set():
    """The memory canary's blocks: made once per process and kept (locked into memory when Windows allows it)."""
    global _MSET, MEM_LOCKED
    if _MSET is None:
        for _ in range(4):                                   # the first blocks of a process are slower: not kept
            b = bytearray(_MOFF + _MN)
            b[::4096] = b"\x01" * len(b[::4096])
            del b
        blocks, locked = [], 0
        if os.name == "nt":
            try:
                k32 = ctypes.WinDLL("kernel32", use_last_error=True)
                k32.GetCurrentProcess.restype = ctypes.c_void_p
                k32.SetProcessWorkingSetSizeEx.argtypes = [ctypes.c_void_p, ctypes.c_size_t, ctypes.c_size_t, ctypes.c_uint32]
                k32.VirtualLock.argtypes = [ctypes.c_void_p, ctypes.c_size_t]
                k32.SetProcessWorkingSetSizeEx(k32.GetCurrentProcess(), 400 << 20, 800 << 20, 0)
            except Exception:
                k32 = None
        else:
            k32 = None
        for _ in range(_MBLOCKS):
            b = bytearray(_MOFF + _MN)
            b[::4096] = b"\x01" * len(b[::4096])
            if k32 is not None:
                try:
                    locked += bool(k32.VirtualLock(ctypes.addressof((ctypes.c_char * 1).from_buffer(b)), len(b)))
                except Exception:
                    pass
            blocks.append(b)
        for _ in range(3):                                   # the first passes of a process are slower: not timed
            for b in blocks:
                mv = memoryview(b)
                mv[_MOFF:_MOFF + _MN] = mv[0:_MN]
                del mv
        _MSET, MEM_LOCKED = blocks, locked == _MBLOCKS
    return _MSET


def mem_canary_ms(reps=7):
    """Memory copy canary over pages the process KEEPS: 8 blocks made once (locked into memory), in each a 16 MiB
    copy in a fixed layout (source at 0, destination at 20 MiB + 128 KiB); per block the fastest of `reps` copies
    after one untimed pass; the value is the mean over the blocks without the fastest and the slowest block.
    Why, measured on QUARTZ (C:/BrokenNes-work/cog/RIG-TIMING/diag/canarydiag2, 5, 6, 7, 10): the copy time of two
    buffers depends on their distance in the address space (two separate bytearrays land at a random distance: 5.5
    to 7.6 ms for 64 MiB) and on the pages they got (same layout, fresh blocks: 5.42 to 5.58 ms), and the pages a
    fresh allocation gets change over minutes (median over 40 fresh blocks: 5.40 to 5.51 ms during one idle chunk).
    A canary over fresh buffers therefore measures the allocator, not the PC. Kept blocks gave 1.317 to 1.329 ms
    over two legs in one process and 1.329 to 1.338 ms in the next."""
    blocks = _mem_set()
    views = []
    for b in blocks:
        mv = memoryview(b)
        views.append((mv[0:_MN], mv[_MOFF:_MOFF + _MN]))
    for src, dst in views:
        dst[:] = src
    out = []
    for src, dst in views:
        best = 1e9
        for _ in range(reps):
            t = time.perf_counter()
            dst[:] = src
            best = min(best, time.perf_counter() - t)
        out.append(best * 1000.0)
    del views
    out.sort()
    mid = out[1:-1] if len(out) > 2 else out
    return sum(mid) / len(mid)


# ---------------------------------------------------------------- probes

def host_name():
    """The measured identity of this PC: COMPUTERNAME (upper case). With COGRIG_PROBE=fake:<script> (tests only) the
    script's "host" (default FAKE): a fake-probe line says so in its rig record and can never look like a real PC's."""
    spec = os.environ.get("COGRIG_PROBE", "")
    if spec.startswith("fake:"):
        try:
            with open(spec[5:], encoding="utf-8") as fh:
                return str(json.load(fh).get("host", "FAKE")).upper()
        except (OSError, ValueError):
            return "FAKE"
    import socket
    return (os.environ.get("COMPUTERNAME") or socket.gethostname() or "?").upper()


class RealProbe:
    fake = False
    kind = "real"

    def host(self):
        return host_name()

    def __init__(self, idle_cfg):
        self.cfg = idle_cfg
        self._leg = None

    def sample(self, seconds=None, quad=None):
        """A load sample over `seconds`: busy fraction of all logical CPUs, free RAM, uptime, active foreign workloads."""
        seconds = self.cfg.get("sample_s", 5) if seconds is None else seconds
        b0, t0 = system_times()
        s0 = snapshot()
        time.sleep(seconds)
        b1, t1 = system_times()
        s1 = snapshot()
        mine = own_tree(s1)
        names = [n.lower() for n in self.cfg.get("foreign_names", [])]
        thr = self.cfg.get("foreign_proc_cpu_s", 0.05)
        foreign = []
        for pid, (name, _, cpu1) in s1.items():
            if pid in mine or not any(n in name.lower() for n in names):
                continue
            old = s0.get(pid)
            if old is None or old[0] != name:
                foreign.append("%s(%d) new" % (name, pid))
            elif cpu1 is not None and old[2] is not None and cpu1 - old[2] >= thr:
                foreign.append("%s(%d) %.2fs" % (name, pid, cpu1 - old[2]))
        fm, tm = free_mb()
        return {"busy": round((b1 - b0) / max(1e-9, t1 - t0), 5), "free_mb": round(fm), "uptime_s": round(uptime_s(), 1),
                "boot_id": boot_id(), "foreign_procs": foreign[:8]}

    def canaries(self, quad=None):
        return round(cpu_canary_ms(), 4), round(mem_canary_ms(), 4)

    def settle(self):
        """Wait before the post-quad sample: for some seconds after a leg exits, the system clears the memory the
        leg gave back (QUARTZ: 3.9 GB) and a memory copy can be 5% slower. That is the leg's own after-effect, the
        same after every leg, and not the state of the PC the post check asks about."""
        time.sleep(self.cfg.get("settle_s", 10))

    def leg_begin(self, quad=None, pos=None):
        self._leg = (system_times()[0], snapshot(), time.perf_counter())

    def leg_end(self, tree_cpu_s, quad=None, pos=None):
        """-> (foreign_cpu in logical CPUs, top foreign rows). tree_cpu_s None: foreign_cpu is None."""
        b0, s0, w0 = self._leg
        wall = max(1e-6, time.perf_counter() - w0)
        busy = system_times()[0] - b0
        self.last_busy_s = busy
        s1 = snapshot()
        mine = own_tree(s1)
        rows = deltas(s0, s1, mine)
        top = [{"name": n, "pid": p, "cpu_s": round(c, 3)} for c, n, p in rows[:3] if c > 0]
        seen = {r["name"].lower() for r in top}
        for want in ALWAYS_NAMED:
            if want in seen:
                continue
            got = [(c, n, p) for c, n, p in rows if n.lower() == want]
            present = any(v[0].lower() == want for v in s1.values())
            top.append({"name": want, "pid": got[0][2] if got else None,
                        "cpu_s": round(got[0][0], 3) if got else None,
                        "note": None if got else ("unreadable" if present else "not running")})
        foreign = None if tree_cpu_s is None else round(max(0.0, busy - tree_cpu_s) / wall, 5)
        return foreign, top


class FakeProbe:
    """Scripted probe for the self-test. Script file (JSON):
    {"busy":0.01, "free_mb":8000, "uptime_s":100000, "canary_ms":10.0, "mem_canary_ms":20.0,
     "events":[{"quad":3,"leg":1,"foreign_cpu":0.3}, {"quad":5,"reboot":true}, {"quad":7,"busy_post":0.5}]}"""
    fake = True
    kind = "fake"

    def host(self):
        return str(self.s.get("host", "FAKE")).upper()

    def __init__(self, idle_cfg, script_path):
        self.cfg = idle_cfg
        with open(script_path, encoding="utf-8") as fh:
            self.s = json.load(fh)
        self.t0 = time.time()
        self.rebooted_at = None
        self.calls = {}

    def _ev(self, quad, key):
        for e in self.s.get("events", []):
            if e.get("quad") == quad and key in e:
                return e
        return None

    def _uptime(self):
        if self.rebooted_at is not None:
            return 700.0 + (time.time() - self.rebooted_at)
        return self.s.get("uptime_s", 100000.0) + (time.time() - self.t0)

    def sample(self, seconds=None, quad=None):
        n = self.calls.get(("s", quad), 0)
        self.calls[("s", quad)] = n + 1
        busy = self.s.get("busy", 0.01)
        if quad == "ref" and n < self.s.get("ref_busy", 0):       # the first samples of the reference guard are busy
            busy = 0.5
        if quad is not None and quad != "ref" and n >= 1:                         # the post-quad sample
            if self._ev(quad, "reboot") and self.rebooted_at is None:
                self.rebooted_at = time.time()
            e = self._ev(quad, "busy_post")
            if e:
                busy = e["busy_post"]
        return {"busy": busy, "free_mb": self.s.get("free_mb", 8000), "uptime_s": round(self._uptime(), 1),
                "boot_id": "fake-%s" % ("b" if self.rebooted_at else "a"),
                "foreign_procs": list(self.s.get("foreign_procs", [])) if sum(c for (k, q), c in self.calls.items() if k == "s" and q is not None) <= self.s.get("foreign_tries", 10 ** 9) else []}

    def canaries(self, quad=None):
        return self.s.get("canary_ms", 10.0), self.s.get("mem_canary_ms", 20.0)

    def settle(self):
        pass

    def leg_begin(self, quad=None, pos=None):
        pass

    def leg_end(self, tree_cpu_s, quad=None, pos=None):
        for e in self.s.get("events", []):
            if e.get("quad") == quad and e.get("leg", 0) == pos and "foreign_cpu" in e:
                return e["foreign_cpu"], [{"name": "fake_burst.exe", "pid": 1, "cpu_s": e["foreign_cpu"]}]
        fc = self.s.get("foreign_cpu", 0.0)
        return (None if fc == "unknown" else fc), []


def make_probe(idle_cfg):
    spec = os.environ.get("COGRIG_PROBE", "")
    if spec.startswith("fake:"):
        return FakeProbe(idle_cfg, spec[5:])
    if not WIN:
        raise SystemExit("cogrig: the real idle probe needs Windows (set COGRIG_PROBE=fake:<script.json> for tests)")
    return RealProbe(idle_cfg)


def pre_check(sample, canary, ref, cfg, min_free_mb):
    """Reasons a quad may not start (empty list = idle). An active foreign workload process is one of them."""
    why = []
    if sample.get("foreign_procs"):
        why.append("foreign workload: " + ", ".join(sample["foreign_procs"]))
    if sample["busy"] > cfg["busy_max"]:
        why.append("busy %.3f > %.3f" % (sample["busy"], cfg["busy_max"]))
    if sample["free_mb"] < min_free_mb:
        why.append("free_mb %d < %d" % (sample["free_mb"], min_free_mb))
    if sample["uptime_s"] < cfg.get("min_uptime_s", 600):
        why.append("uptime %.0f s < %d s" % (sample["uptime_s"], cfg.get("min_uptime_s", 600)))
    tol = cfg["canary_tol"]
    if ref and canary:
        if abs(canary[0] / ref[0] - 1) > tol:
            why.append("cpu canary %.3f ms vs reference %.3f" % (canary[0], ref[0]))
        if abs(canary[1] / ref[1] - 1) > cfg.get("mem_canary_tol", tol):
            why.append("mem canary %.3f ms vs reference %.3f" % (canary[1], ref[1]))
    return why


def survey(seconds, cfg, out=sys.stdout):
    """Sample the machine for `seconds`: how often would a quad be allowed to start?"""
    p = RealProbe(cfg)
    ref = None
    rows = []
    end = time.time() + seconds
    while True:
        s = p.sample()
        c = p.canaries()
        if ref is None:
            ref = c
        rows.append({"busy": s["busy"], "free_mb": s["free_mb"], "canary_ms": c[0], "mem_canary_ms": c[1],
                     "foreign_procs": s["foreign_procs"]})
        if time.time() >= end:
            break

    def pct(v, q):
        v = sorted(v)
        return v[min(len(v) - 1, int(q * len(v)))]
    busy = [r["busy"] for r in rows]
    cc = [r["canary_ms"] for r in rows]
    mc = [r["mem_canary_ms"] for r in rows]
    res = {"samples": len(rows), "seconds": seconds, "ncpu": ncpu(), "uptime_s": uptime_s(), "boot_id": boot_id(),
           "free_mb": rows[-1]["free_mb"],
           "busy": {"min": min(busy), "p50": pct(busy, .5), "p90": pct(busy, .9), "max": max(busy)},
           "busy_ok_frac": sum(b <= cfg["busy_max"] for b in busy) / len(busy),
           "cpu_canary_ms": {"min": min(cc), "p50": pct(cc, .5), "max": max(cc), "spread": max(cc) / min(cc) - 1},
           "mem_canary_ms": {"min": min(mc), "p50": pct(mc, .5), "max": max(mc), "spread": max(mc) / min(mc) - 1},
           "foreign_procs_seen": sorted({f.split("(")[0] for r in rows for f in r["foreign_procs"]})}
    json.dump(res, out, indent=1)
    out.write("\n")
    return res
