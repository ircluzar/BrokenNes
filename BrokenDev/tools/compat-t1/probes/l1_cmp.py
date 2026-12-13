import json,os,glob
L=r"C:\BrokenNes-work\wt\L1-fleet\res"
rows={r["sha1"]:r for r in json.load(open(r"C:/BrokenNes-work/release3/sweep/compare.json"))["rows"] if r["console"]=="md"}
sel=json.load(open(r"C:\BrokenNes-work\wt\L1-fleet\selection.json"))
def load(k):
    o={}
    for f in glob.glob(L+f"\\{k}\\**\\result.json",recursive=True):
        d=json.load(open(f)); o[os.path.basename(os.path.dirname(f))]=d
    return o
E,B=load("exp"),load("base")
def st(d): g=d["grade"]; return g if isinstance(g,str) else g.get("status")
from collections import Counter
for grp in ["jank","top","sample"]:
    c=Counter()
    for s in sel[grp]:
        if s not in E: continue
        e=st(E[s]); c[(rows[s]["new"],e)]+=1
        if e!=rows[s]["new"] or grp=="jank":
            print(f"{grp:6} {rows[s]['title'][:36]:36} sweep={rows[s]['new']:5} base={st(B[s]) if s in B else '-':5} exp={e:5} {E[s].get('why','')[:90]}")
    print(grp, dict(c))
