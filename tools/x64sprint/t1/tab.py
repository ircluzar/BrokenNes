import sys,re,collections
for f in sys.argv[1:]:
    rows=[l.rstrip("\n") for l in open(f,encoding="utf-8",errors="replace")]
    c=collections.Counter(); out=[]; bins=set()
    for l in rows:
        if l.startswith("DONE"): c["DONE"]+=1; continue
        p=l.split("|"); v=p[-1]; kv=p[1]
        lvl=[i for i,x in enumerate(p) if x in("quick","full")][0]; bins.add(p[lvl-1]); secs=p[lvl+1]
        if not kv:
            k="CTL-PASS" if "VERDICT PASS" in v else "CTL-FAIL"; out.append((k,p[0],p[2],secs,v[8:]))
        elif "SURVIVED" in v: k="SURVIVED"; out.append((k,kv,p[2],secs,""))
        elif "TIME LIMIT" in v: k="TIMELIMIT"; out.append((k,kv,p[2],secs,""))
        elif "CAUGHT" in v:
            m=re.search(r"(CAUGHT[-A-Z]*)(.*)",v); k=m.group(1)
            if "seed" not in v and "programs differ" not in v: k+="(noseed)"; out.append((k,kv,p[2],secs,m.group(2)[:150]))
        else: k="OTHER"; out.append((k,kv,p[2],secs,v[:200]))
        c[k]+=1
    print("==",f,len(rows),"lines; bins",sorted(bins),dict(c))
    for o in out:
        if o[0]!="CAUGHT": print("  ",*o)
