"""Game folder -> standard 2000 MB FAT32 game drive (.n98d, sparse) for the "test any game" runner.

    python -I mkgamedrive.py FOLDER OUT.n98d

The folder's contents go directly into D:\\GAME (one game per drive). A start.bat in any case is stored as START.BAT
(an exact upper-case name keeps the 8.3 short name; 'start.bat' would get START~1.BAT). The drive is always exactly
2000 MB: fat32.mkfs only places its probe sectors correctly for the standard sizes, and x86boot --hdd2 holds the whole
disk in one byte[] (limit ~2047 MiB). After writing, the drive is re-opened read-only and every file is compared.
"""
import os, sys, time, hashlib

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(HERE, '..', 'nano98', 'pkg'))
import fat32, sparse  # noqa: E402

DRIVE_MB = 2000
MAX_TOTAL = 1900 * 1000 * 1000      # leave room for the FAT, the reserved file and what the game writes
MAX_FILE = (1 << 32) - 1             # FAT32 size field is uint32


def fat_times(t):
    lt = time.localtime(max(t, 315532800))
    d = ((lt.tm_year - 1980) << 9) | (lt.tm_mon << 5) | lt.tm_mday
    h = (lt.tm_hour << 11) | (lt.tm_min << 5) | (lt.tm_sec // 2)
    return (h, d, d, h, d)           # ctime, cdate, adate, wtime, wdate


def scan(src):
    """(files [(host path, drive path)], dirs, total bytes, problems)."""
    files, dirs, total, problems = [], [], 0, []
    for root, ds, fs in os.walk(src):
        ds.sort(); fs.sort()
        rel = os.path.relpath(root, src).replace(os.sep, '/')
        base = 'GAME' + ('' if rel == '.' else '/' + rel)
        dirs.append((root, base))
        for f in fs:
            if rel == '.' and f.upper() == 'STEPS.TXT':
                continue                         # the runner's input (gametest.py), not part of the game: the drive stays the same
            p = os.path.join(root, f)
            sz = os.path.getsize(p)
            if sz > MAX_FILE:
                problems.append(f'file too big for FAT32 (>= 4 GB): {os.path.relpath(p, src)}')
            total += sz
            name = 'START.BAT' if (rel == '.' and f.upper() == 'START.BAT') else f
            files.append((p, base + '/' + name))
    if total > MAX_TOTAL:
        problems.append(f'game is {total / 1e9:.2f} GB; the 2000 MB drive takes at most {MAX_TOTAL / 1e9:.1f} GB')
    if not any(d == 'GAME/START.BAT' for _, d in files):
        problems.append('no START.BAT in the top of the folder')
    return files, dirs, total, problems


def build(src, out):
    files, dirs, total, problems = scan(src)
    if problems:
        raise SystemExit('mkgamedrive: ' + '; '.join(problems))
    disk = fat32.MemDisk(DRIVE_MB << 20)
    fat32.mkfs(disk, DRIVE_MB)
    D = fat32.Fat32(disk, write=True)
    for root, base in dirs:
        if base != 'GAME':                       # mkfs already made D:\GAME
            D.mkdir(base, fat_times(os.path.getmtime(root)))
    sums = {}
    for p, dp in files:
        data = open(p, 'rb').read()
        sums[dp] = hashlib.sha256(data).hexdigest()
        D.write_file(dp, data, 0x20, fat_times(os.path.getmtime(p)))
    D.fat_dirty = True
    D.close()
    tmp = out + '.tmp'
    p256 = sparse.write_mem(disk, tmp)
    os.replace(tmp, out)
    verify(out, sums)
    return p256, len(files), total


def verify(out, sums):
    fs = fat32.Fat32(fat32.open_ro(out))
    seen = {p.upper(): e for p, e in fs.walk() if not e.is_dir}
    for dp, h in sums.items():
        if dp.upper() not in seen:
            raise SystemExit(f'mkgamedrive: verify: {dp} missing on the drive')
        if hashlib.sha256(fs.read_file(dp)).hexdigest() != h:
            raise SystemExit(f'mkgamedrive: verify: {dp} differs on the drive')
    e, _ = fs.lookup('GAME/START.BAT')
    if e is None or fat32.Fat32._sn(e) != 'START.BAT':
        raise SystemExit('mkgamedrive: verify: D:\\GAME\\START.BAT has no exact 8.3 name')


if __name__ == '__main__':
    if len(sys.argv) != 3:
        raise SystemExit(__doc__)
    p256, n, total = build(sys.argv[1], sys.argv[2])
    print(f'mkgamedrive: {n} files, {total / 1e6:.1f} MB -> {sys.argv[2]} (p256 {p256}), verified')
