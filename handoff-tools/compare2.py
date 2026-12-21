import json,sys,collections
# Key-based comparison of two audit reports (methods.jsonl or non-methods.jsonl).
# usage: compare2.py base.jsonl cur.jsonl label [show]
base_p,cur_p,label=sys.argv[1:4]; show=int(sys.argv[4]) if len(sys.argv)>4 else 8
def load(p):
    d=collections.defaultdict(list)
    with open(p,encoding='utf-8') as f:
        for l in f:
            r=json.loads(l)
            d[(r['Repository'],r['Project'],r['File'],r['Line'],r['Method'],r.get('Kind'))].append(r)
    return d
b=load(base_p); c=load(cur_p)
newly=[];lost=[];label_only=[];removed=[];added=[];same=0
for k,rows in b.items():
    cr=c.get(k)
    if cr is None:
        removed.extend((k,r) for r in rows); continue
    for i,r in enumerate(rows):
        if i>=len(cr): removed.append((k,r)); continue
        x=cr[i]
        if r['Exact']!=x['Exact']:
            (newly if x['Exact'] else lost).append((k,r,x))
        elif r['Labels']!=x['Labels']: label_only.append((k,r,x))
        else: same+=1
    if len(cr)>len(rows): added.extend((k,x) for x in cr[len(rows):])
for k,rows in c.items():
    if k not in b: added.extend((k,x) for x in rows)
print(f'{label}: baseline {sum(len(v) for v in b.values())} rows, current {sum(len(v) for v in c.values())} rows')
print(f'{label}: newly exact {len(newly)} (distinct file+line+method {len({(k[0],k[2],k[3],k[4]) for k,_,_ in newly})}), LOST (exact -> not exact) {len(lost)}, label-only {len(label_only)}, unchanged {same}')
print(f'{label}: removed {len(removed)} (of which exact in baseline {sum(1 for _,r in removed if r["Exact"])}), added {len(added)}')
rm=collections.Counter((k[0],k[1]) for k,_ in removed)
print(f'{label}: removed by repo/project:',dict(collections.Counter(k[0] for k,_ in removed)))
for k,r,x in lost[:show]: print('  LOST',k[:5],'->',x['Labels'][:2])
for k,r,x in newly[:show]: print('  new ',k[0],k[2],k[3],k[4],'| was:',(r['Labels'] or ['?'])[0][:90])
