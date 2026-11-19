import json,base64,time,sys
def varint(b,i):
    r=s=0
    while True:
        c=b[i]; i+=1; r|=(c&0x7f)<<s; s+=7
        if c<0x80: return r,i
def parse(b):
    i=0; out=[]
    while i<len(b):
        k,i=varint(b,i); f,t=k>>3,k&7
        if f==0: raise ValueError
        if t==0: v,i=varint(b,i)
        elif t==2:
            l,i=varint(b,i)
            if i+l>len(b): raise ValueError
            v=b[i:i+l]; i+=l
        elif t==1: v=b[i:i+8]; i+=8
        elif t==5: v=b[i:i+4]; i+=4
        else: raise ValueError
        out.append((f,t,v))
    return out
def mask(s):
    # hide long ids/tokens, keep structure
    if len(s)>24 and not any('\u4e00'<=c<='\u9fff' for c in s): return s[:6]+'…('+str(len(s))+')'
    return s
def dump(b,ind=0,path=''):
    for f,t,v in parse(b):
        p=f'{path}.{f}'
        if t==2:
            sub=None
            if len(v)>1:
                try: sub=parse(v)
                except Exception: sub=None
            try: s=v.decode('utf-8'); printable=all(c.isprintable() for c in s)
            except Exception: printable=False
            if printable and (sub is None or len(s)<40 and s.isascii() is False or s.startswith('{')):
                print('  '*ind+f'{p} str: {mask(s)[:300]}')
            elif sub is not None:
                print('  '*ind+f'{p} {{'); dump(v,ind+1,p)
            elif printable: print('  '*ind+f'{p} str: {mask(s)[:300]}')
            else: print('  '*ind+f'{p} bytes[{len(v)}]')
        else: print('  '*ind+f'{p} = {v if t==0 else v.hex()}')
if __name__=='__main__':
    ev=[json.loads(l) for l in open(sys.argv[1],encoding='utf-8')]
    want=sys.argv[2]
    for e in ev:
        if e['kind'] in('ws_recv','ws_sent') and e.get('opcode')==2 and time.strftime('%H:%M:%S',time.localtime(e['t']))==want:
            raw=base64.b64decode(e['payload'])
            fr=dict((f,v) for f,t,v in parse(raw))
            print('=====',want,e['kind'],len(raw))
            dump(fr[8])
            if len(sys.argv)<4: break
