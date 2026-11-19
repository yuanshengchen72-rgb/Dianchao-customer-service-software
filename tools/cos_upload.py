"""把文件上传到腾讯云 COS（XML API，签名 v5 HMAC-SHA1）。只用标准库。
用法：python -I tools/cos_upload.py <publish.config.json> <本地文件> <对象名> [Content-Type]
密钥只从环境变量读取：FEIGE_COS_SECRET_ID、FEIGE_COS_SECRET_KEY（不写入任何文件、不打印）。"""
import hashlib, hmac, json, os, sys, time, urllib.parse, urllib.request


def sign(secret_id, secret_key, method, path, headers):
    now = int(time.time())
    key_time = f"{now - 60};{now + 600}"
    sign_key = hmac.new(secret_key.encode(), key_time.encode(), hashlib.sha1).hexdigest()
    hdr = {k.lower(): urllib.parse.quote(v, safe='-_.~') for k, v in headers.items()}
    names = sorted(hdr)
    http_string = f"{method.lower()}\n{path}\n\n" + "&".join(f"{k}={hdr[k]}" for k in names) + "\n"
    string_to_sign = f"sha1\n{key_time}\n{hashlib.sha1(http_string.encode()).hexdigest()}\n"
    signature = hmac.new(sign_key.encode(), string_to_sign.encode(), hashlib.sha1).hexdigest()
    return (f"q-sign-algorithm=sha1&q-ak={secret_id}&q-sign-time={key_time}&q-key-time={key_time}"
            f"&q-header-list={';'.join(names)}&q-url-param-list=&q-signature={signature}")


def main():
    cfg = json.load(open(sys.argv[1], encoding='utf-8'))
    local, key = sys.argv[2], sys.argv[3]
    ctype = sys.argv[4] if len(sys.argv) > 4 else 'application/octet-stream'
    sid, skey = os.environ.get('FEIGE_COS_SECRET_ID'), os.environ.get('FEIGE_COS_SECRET_KEY')
    if not sid or not skey:
        sys.exit('缺少环境变量 FEIGE_COS_SECRET_ID / FEIGE_COS_SECRET_KEY')
    host = f"{cfg['bucket']}.cos.{cfg['region']}.myqcloud.com"
    path = '/' + key.lstrip('/')
    data = open(local, 'rb').read()
    headers = {'Host': host, 'Content-Type': ctype, 'Content-Length': str(len(data))}
    if key.endswith('version.json'):
        headers['Cache-Control'] = 'no-cache'
    headers['Authorization'] = sign(sid, skey, 'PUT', path, {k: v for k, v in headers.items() if k != 'Authorization'})
    req = urllib.request.Request(f"https://{host}{urllib.parse.quote(path)}", data=data, method='PUT', headers=headers)
    with urllib.request.urlopen(req, timeout=600) as r:
        print(f"已上传 {key}（{len(data)} 字节，HTTP {r.status}）")


if __name__ == '__main__':
    main()
