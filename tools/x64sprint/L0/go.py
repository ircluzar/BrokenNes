# L0 fleet helper: go.py PC cmd args...
import sys; sys.path.insert(0, r"E:\fleet")
from jobs import job, poll, stop
from fleet import boxes, run, enc, push, SCP, OPTS
import subprocess
pc = sys.argv[1]; b = boxes([pc])[pc]; c = sys.argv[2]
PW = r'C:\brokennes\kit\pwsh\pwsh.exe -NoProfile -File '
if c == 'push': print(push(b, sys.argv[3], sys.argv[4]))
elif c == 'pull': print(subprocess.run([SCP, *OPTS, '-q', '-r', '%s@%s:%s' % (b['user'], b['ip'], sys.argv[3]), sys.argv[4]], timeout=540).returncode)
elif c == 'job': print(job(b, sys.argv[3], sys.argv[4], limit=int(sys.argv[5]) if len(sys.argv) > 5 else 3*3600, low=False))
elif c == 'pjob': print(job(b, sys.argv[3], PW + sys.argv[4], limit=int(sys.argv[5]) if len(sys.argv) > 5 else 3*3600, low=False))
elif c == 'poll': print(poll(b, sys.argv[3], int(sys.argv[4]) if len(sys.argv) > 4 else 5))
elif c == 'stop': print(stop(b, sys.argv[3]))
elif c == 'ps': r = run(b, enc(open(sys.argv[3]).read()), 540); print(r[1]); print(r[2][:500] if len(r) > 2 and r[2] else '')
else: r = run(b, enc(c), 540); print(r[1]); print(r[2][:500] if len(r) > 2 and r[2] else '')
