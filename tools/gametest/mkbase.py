"""The gametest C: = the library's 2 GB FX 5200 disk with the boot popups turned off (offline registry patch).

    python -I mkbase.py SRC.img OUT.img

SRC is only read (copied first). Patched in OUT: the 'Welcome to Windows 98' autostart (HKLM Run\\Welcome) removed, Tips off,
the Active Desktop Channel Bar off. Those windows take the focus on every cold boot, so a blind {alt+f4} closed the
Channel Bar instead of the Welcome box (gate run 2026-11-28). The new disk has its own p256: states of SRC do not load on it.
"""
import os, shutil, sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(HERE, '..', 'nano98', 'pkg'))
import fat32, creg  # noqa: E402

SYSTEM_OPS = [{'op': 'delval', 'key': r'Software\Microsoft\Windows\CurrentVersion\Run', 'name': 'Welcome'}]
USER_OPS = [
    {'op': 'set', 'key': r'.DEFAULT\Software\Microsoft\Internet Explorer\Main', 'name': 'Show_ChannelBand', 'type': 1, 'data': b'no\0'.hex()},
    {'op': 'set', 'key': r'.DEFAULT\Software\Microsoft\Windows\CurrentVersion\Explorer\Tips', 'name': 'Show', 'type': 3, 'data': '00000000'},
]


def patch(img):
    fs = fat32.Fat32(img, write=True)
    for hive, ops in (('WINDOWS/SYSTEM.DAT', SYSTEM_OPS), ('WINDOWS/USER.DAT', USER_OPS)):
        new = creg.Hive(fs.read_file(hive)).apply(ops)
        for h in (hive, hive[:-1] + '0'):          # the .DA0 backup too, so Windows does not restore the old hive
            e, _ = fs.lookup(h)
            if e is not None:
                fs.write_file(h, new, e.attr, (e.ctime, e.cdate, e.adate, e.wtime, e.wdate))
    fs.fat_dirty = True
    fs.close()
    fs = fat32.Fat32(fat32.open_ro(img))
    run = creg.Hive(fs.read_file('WINDOWS/SYSTEM.DAT')).flat()[r'Software\Microsoft\Windows\CurrentVersion\Run']
    usr = creg.Hive(fs.read_file('WINDOWS/USER.DAT')).flat()[r'.DEFAULT\Software\Microsoft\Internet Explorer\Main']
    assert 'WELCOME' not in run and usr['SHOW_CHANNELBAND'][2] == b'no\0', 'patch did not land'


if __name__ == '__main__':
    if len(sys.argv) != 3:
        raise SystemExit(__doc__)
    src, out = sys.argv[1], sys.argv[2]
    if 'library' in os.path.abspath(out).lower():
        raise SystemExit('mkbase: never write into the library')
    tmp = out + '.tmp'
    shutil.copyfile(src, tmp)
    patch(tmp)
    os.replace(tmp, out)
    print(f'mkbase: {out}: Welcome, Tips and Channel Bar off')
