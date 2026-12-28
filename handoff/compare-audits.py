import json,sys,collections
def load(p):
    d=collections.Counter(); n=0
    for l in open(p,encoding='utf-8'):
        r=json.loads(l); n+=1
        d[(r['Repository'],r['Project'],r['File'],r['Line'],r.get('Method'),r.get('Kind'))]+=r['Exact']
    return d,n
def compare(a,b):
    (A,na),(B,nb)=load(a),load(b)
    lost=sum(max(0,A[k]-B[k]) for k in A); gained=sum(max(0,B[k]-A[k]) for k in B)
    print(f'{a} -> {b}: records {na}/{nb}, exact {sum(A.values())} -> {sum(B.values())}, gained {gained}, lost {lost}')
if __name__=='__main__':
    for suffix in ('methods','nonmethods'):
        compare(f'full{sys.argv[1]}-{suffix}.jsonl',f'full{sys.argv[2]}-{suffix}.jsonl')
