import json,statistics,sys
base,cur=sys.argv[1],sys.argv[2]
def load(p):
    d={}
    for l in open(p,encoding='utf-8'):
        r=json.loads(l); d[(r['Repository'],r['Project'],r['File'],r['Line'],r['Method'])]=r
    return d
b=load(base+'/methods.jsonl'); c=load(cur+'/methods.jsonl')
print('total s base',round(sum(r['Milliseconds'] for r in b.values())/1000,1),'cur',round(sum(r['Milliseconds'] for r in c.values())/1000,1))
to=lambda d:[k for k,r in d.items() if 'timeout' in (r.get('Detail') or '').lower() or any('timeout' in x.lower() for x in r['Labels'])]
print('timeouts base',len(to(b)),'cur',len(to(c)))
rat=sorted(c[k]['Milliseconds']/b[k]['Milliseconds'] for k in b if b[k]['Milliseconds']>1000 and b[k]['Labels']==c[k]['Labels'] and k in c)
print('n',len(rat),'median',round(statistics.median(rat),2),'p90',round(rat[int(len(rat)*.9)],2))
print('>5s base',sum(1 for r in b.values() if r['Milliseconds']>5000),'cur',sum(1 for r in c.values() if r['Milliseconds']>5000))
same=[c[k]['Milliseconds']-b[k]['Milliseconds'] for k in b if b[k]['Exact']==c[k]['Exact'] and b[k]['Labels']==c[k]['Labels']]
chg=[c[k]['Milliseconds']-b[k]['Milliseconds'] for k in b if not(b[k]['Exact']==c[k]['Exact'] and b[k]['Labels']==c[k]['Labels'])]
print('delta s unchanged',round(sum(same)/1000,1),'changed',round(sum(chg)/1000,1))
for name in ('ConvertToReferencedWorkflow','ConvertToOnTrigger','AddAsync','CreatePlan','TryCreate','CreateCatalogMaps'):
    out=[]
    for k,r in c.items():
        if k[4]==name and (r['Milliseconds']>2000 or name in('ConvertToReferencedWorkflow','ConvertToOnTrigger')):
            out.append((round(b[k]['Milliseconds']/1000,2),round(r['Milliseconds']/1000,2),r['Exact']))
    print(name,out[:6])
print('exact methods',sum(1 for r in c.values() if r['Exact']))
