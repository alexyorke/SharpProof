import sys,collections
rows=[]
for l in open(sys.argv[1],encoding='utf-8',errors='replace'):
    if l.startswith('PROFILE\t'):
        _,k,n,ms=l.rstrip('\n').split('\t'); rows.append((k,int(n),int(ms)))
if not rows: print('no PROFILE lines'); sys.exit()
def show(prefix,limit=40):
    sel=[r for r in rows if r[0].startswith(prefix)]
    tot=sum(r[2] for r in sel)
    print('== %s  (total %d s over %d calls)'%(prefix,tot/1000,sum(r[1] for r in sel)))
    for k,n,ms in sorted(sel,key=lambda r:-r[2])[:limit]:
        print('  %-92s %9d calls %8.1f s %8.2f ms avg'%(k,n,ms/1000,ms/max(n,1)))
show('method|',30); show('attempt|',30); show('beforeStage|'); show('reuse|'); show('census|'); show('lowerOnce|')
