"""Audit helpers: who measured (host), what was measured (build hashes), with which rig code, at which priority,
under which inherited runtime variables; the single-chunk lock; the verified pull-back of a session folder.

Everything here is recorded where the legs run (chunk.py) and checked where the verdict is made (estimator.judge).
Standard library only.
"""
import hashlib, json, os, sys, tempfile

HERE = os.path.dirname(os.path.abspath(__file__))
WIN = sys.platform == "win32"
PRIORITY_NAMES = {0x20: "normal", 0x40: "idle", 0x80: "high", 0x100: "realtime", 0x4000: "below_normal", 0x8000: "above_normal"}
PRIORITY_FLAGS = {"normal": 0x20, "high": 0x80}
BUILD_EXT = (".exe", ".dll", ".json")
SKIP_RIG = ("__pycache__",)
SKIP_RIG_FILES = ("manifest.sha",)
RIG_TEXT = (".py", ".json", ".cs", ".txt")


class PullError(Exception):
    """A pulled session folder does not match what the PC says it holds."""


def sha256_file(path):
    h = hashlib.sha256()
    with open(path, "rb") as fh:
        for chunk in iter(lambda: fh.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def save_json_atomic(path, obj):
    """Write through a temporary file in the same folder and os.replace: a reader sees the old file or the whole new
    one, never a part. A crash inside the write leaves the old file untouched."""
    d = os.path.dirname(os.path.abspath(path))
    os.makedirs(d, exist_ok=True)
    fd, tmp = tempfile.mkstemp(prefix=os.path.basename(path) + ".", suffix=".tmp", dir=d)
    try:
        with os.fdopen(fd, "w", encoding="utf-8") as fh:
            json.dump(obj, fh, indent=1)
            fh.flush()
            os.fsync(fh.fileno())
        os.replace(tmp, path)
    except BaseException:
        try:
            os.remove(tmp)
        except OSError:
            pass
        raise


# ---------------------------------------------------------------- identity of the rig code and of a build

def rig_manifest(folder=HERE):
    m = {}
    for root, dirs, files in os.walk(folder):
        dirs[:] = [d for d in dirs if d not in SKIP_RIG]
        for f in files:
            if f in SKIP_RIG_FILES or f.endswith((".pyc", ".tmp", ".md")):       # .md = documentation, not rig code
                continue
            p = os.path.join(root, f)
            # Text files are hashed with LF line ends: a git checkout with autocrlf (CRLF here, LF there) is the
            # same rig code, and must give the same rig_sha on the dev PC and on a fleet PC.
            with open(p, "rb") as fh:
                data = fh.read()
            if f.endswith(RIG_TEXT):
                data = data.replace(b"\r\n", b"\n")
            m[os.path.relpath(p, folder).replace("\\", "/")] = hashlib.sha256(data).hexdigest()
    return m


_RIG_SHA = None


def rig_sha():
    """sha256 over the manifest of this folder: the version of the rig code that is running."""
    global _RIG_SHA
    if _RIG_SHA is None:
        _RIG_SHA = hashlib.sha256(json.dumps(rig_manifest(), sort_keys=True).encode()).hexdigest()
    return _RIG_SHA


def build_sha(build):
    """sha256 of a build: the file itself, or the top-level .exe/.dll/.json files of a folder (names and contents;
    the .json files are the runtimeconfig and deps, which change how the runtime behaves). None if not on this PC."""
    if os.path.isfile(build):
        return sha256_file(build)
    if os.path.isdir(build):
        h = hashlib.sha256()
        n = 0
        for f in sorted(os.listdir(build)):
            if f.lower().endswith(BUILD_EXT) and os.path.isfile(os.path.join(build, f)):
                h.update(f.lower().encode() + b"\0" + sha256_file(os.path.join(build, f)).encode() + b"\n")
                n += 1
        return h.hexdigest() if n else None
    return None


def dotnet_env(env=None):
    """The inherited DOTNET_* / COMPlus_* variables (they change tiering, GC and so the timings)."""
    env = os.environ if env is None else env
    return {k: v for k, v in sorted(env.items()) if k.upper().startswith(("DOTNET_", "COMPLUS_"))}


def python_version():
    return "%d.%d.%d" % sys.version_info[:3]


# ---------------------------------------------------------------- process priority

def priority_class(handle=None):
    """Name of the priority class of a process handle (default: this process). None when it cannot be read."""
    if not WIN:
        return None
    import ctypes
    k32 = ctypes.WinDLL("kernel32", use_last_error=True)
    k32.GetCurrentProcess.restype = ctypes.c_void_p
    k32.GetPriorityClass.argtypes = [ctypes.c_void_p]
    k32.GetPriorityClass.restype = ctypes.c_ulong
    v = k32.GetPriorityClass(ctypes.c_void_p(int(handle)) if handle is not None else k32.GetCurrentProcess())
    return PRIORITY_NAMES.get(v, "0x%x" % v) if v else None


def set_priority(name):
    """Set this process to the recipe's priority class. -> (before, after) names."""
    before = priority_class()
    if WIN and name in PRIORITY_FLAGS:
        import ctypes
        k32 = ctypes.WinDLL("kernel32", use_last_error=True)
        k32.GetCurrentProcess.restype = ctypes.c_void_p
        k32.SetPriorityClass.argtypes = [ctypes.c_void_p, ctypes.c_ulong]
        k32.SetPriorityClass(k32.GetCurrentProcess(), PRIORITY_FLAGS[name])
    return before, priority_class()


# ---------------------------------------------------------------- one chunk per session folder

def pid_alive(pid):
    if pid <= 0:
        return False
    if WIN:
        import ctypes
        k32 = ctypes.WinDLL("kernel32", use_last_error=True)
        k32.OpenProcess.restype = ctypes.c_void_p
        k32.OpenProcess.argtypes = [ctypes.c_ulong, ctypes.c_int, ctypes.c_ulong]
        k32.GetExitCodeProcess.argtypes = [ctypes.c_void_p, ctypes.POINTER(ctypes.c_ulong)]
        k32.CloseHandle.argtypes = [ctypes.c_void_p]
        h = k32.OpenProcess(0x1000, False, pid)
        if not h:
            return ctypes.get_last_error() == 5          # access denied: it exists
        code = ctypes.c_ulong(0)
        ok = k32.GetExitCodeProcess(h, ctypes.byref(code))
        k32.CloseHandle(h)
        return bool(ok) and code.value == 259            # STILL_ACTIVE
    try:
        os.kill(pid, 0)
        return True
    except OSError:
        return False


class ChunkLock:
    """Exclusive lock file with the pid in the session folder. Stale (its pid is gone, or the PC rebooted) = taken over."""

    def __init__(self, sdir, boot=None):
        self.path = os.path.join(sdir, "chunk.lock")
        self.boot = boot                  # boot time as an epoch (time - uptime); equal within 2 minutes = same boot
        self.held = False

    def acquire(self):
        """-> None when taken, or a text saying who holds it."""
        for _ in range(2):
            try:
                fd = os.open(self.path, os.O_CREAT | os.O_EXCL | os.O_WRONLY)
            except FileExistsError:
                try:
                    with open(self.path, encoding="utf-8") as fh:
                        cur = json.load(fh)
                except (OSError, ValueError):
                    cur = {}
                pid = int(cur.get("pid") or 0)
                same_boot = self.boot is None or cur.get("boot") is None or abs(cur["boot"] - self.boot) < 120
                if pid and same_boot and pid != os.getpid() and pid_alive(pid):
                    return "chunk pid %d holds %s" % (pid, self.path)
                try:
                    os.remove(self.path)                  # stale
                except OSError:
                    return "cannot remove the stale lock %s" % self.path
                continue
            with os.fdopen(fd, "w", encoding="utf-8") as fh:
                json.dump({"pid": os.getpid(), "boot": self.boot}, fh)
            self.held = True
            return None
        return "cannot take %s" % self.path

    def release(self):
        if self.held:
            self.held = False
            try:
                os.remove(self.path)
            except OSError:
                pass


# ---------------------------------------------------------------- verified pull-back

PACK_SKIP = ("chunk.lock",)


def pack(sdir):
    """Manifest of a session folder as it is on the PC: {relative path: {sha256, bytes, lines}} (lines for *.jsonl)."""
    m = {}
    for root, dirs, files in os.walk(sdir):
        for f in files:
            if f in PACK_SKIP or f.endswith(".tmp"):
                continue
            p = os.path.join(root, f)
            rel = os.path.relpath(p, sdir).replace("\\", "/")
            with open(p, "rb") as fh:
                data = fh.read()
            ent = {"sha256": hashlib.sha256(data).hexdigest(), "bytes": len(data)}
            if f.endswith(".jsonl"):
                ent["lines"] = sum(1 for ln in data.split(b"\n") if ln.strip())
            m[rel] = ent
    return m


def verify_pack(folder, manifest, need=("blocks.jsonl", "chunk_log.jsonl", "session.json", "session.sha256")):
    """Every file of the PC's manifest must be in `folder` with the same sha256, size and line count. Raises PullError."""
    for rel in need:
        if rel not in manifest:
            raise PullError("the PC's manifest has no %s" % rel)
    for rel, ent in sorted(manifest.items()):
        p = os.path.join(folder, rel)
        if not os.path.isfile(p):
            raise PullError("pulled folder lacks %s" % rel)
        with open(p, "rb") as fh:
            data = fh.read()
        if len(data) != ent["bytes"]:
            raise PullError("%s: %d bytes pulled, the PC has %d (truncated or changed)" % (rel, len(data), ent["bytes"]))
        if hashlib.sha256(data).hexdigest() != ent["sha256"]:
            raise PullError("%s: sha256 differs from the PC's" % rel)
        if "lines" in ent:
            n = sum(1 for ln in data.split(b"\n") if ln.strip())
            if n != ent["lines"]:
                raise PullError("%s: %d lines pulled, the PC has %d" % (rel, n, ent["lines"]))
    return len(manifest)
