"""从 FEIGE_DEV_DUMP_FRAMES 抓到的 frames.tsv 中按 “时间 店铺ID 名称” 提取测试夹具（每个文件一行 base64）。
用法：python -I tools/extract-fixtures.py frames.tsv FeigeCore.Tests/Fixtures 23:12:45,198981200,buyer_text ...
同一秒同一店铺有多帧时，取第一条命令 500 且消息类型为 1000 的帧（名称以 :update 结尾时取 50002）。"""
import sys, base64, os
sys.path.insert(0, os.path.dirname(__file__))
from pbparse import parse

src, out = sys.argv[1], sys.argv[2]
wanted = [w.split(',') for w in sys.argv[3:]]
frames = [l.rstrip('\n').split('\t') for l in open(src, encoding='utf-8')]

def kind(b64):
    try:
        fr = {}
        for a, _, c in parse(base64.b64decode(b64)): fr.setdefault(a, c)
        inner = {}
        for a, _, c in parse(fr[8]): inner.setdefault(a, c)
        if inner.get(1) != 500: return inner.get(1), None
        body = dict((a, c) for a, _, c in parse(inner[6]))
        msg = dict((a, c) for a, _, c in parse(dict((a, c) for a, _, c in parse(body[500]))[5]))
        return 500, msg.get(6)
    except Exception:
        return None, None

for t, shop, name in wanted:
    want_type = 50002 if name.endswith(':update') else 1000
    name = name.replace(':update', '_update')
    hit = next((b for ts, s, b in frames if s == shop and ts[11:19] == t and kind(b) == (500, want_type)), None)
    if hit is None:
        print('未找到', t, shop, name); continue
    open(os.path.join(out, name + '.b64'), 'w', encoding='ascii').write(hit + '\n')
    print('写入', name)
