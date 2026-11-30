#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""给 manifest.json 生成 detached 签名 manifest.json.sig。

发布流程的最后一步（build_dist → build_setup → 本脚本 → check_dist）。
私钥默认读 _keys/manifest_private.pem（已 gitignore），可用 SP2_SIGN_KEY 指向别处。
私钥不会写入仓库，也不会打印到输出。

用法：
    python tools/sign_manifest.py                 # 签名根 manifest.json
    python tools/sign_manifest.py --verify        # 只校验现有签名
"""
import argparse
import base64
import hashlib
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import manifest_sig

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
DEFAULT_KEY = os.path.join(ROOT, "_keys", "manifest_private.pem")


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--manifest", default=os.path.join(ROOT, "manifest.json"))
    ap.add_argument("--out", default=None)
    ap.add_argument("--key", default=os.environ.get("SP2_SIGN_KEY") or DEFAULT_KEY)
    ap.add_argument("--verify", action="store_true")
    args = ap.parse_args()

    out = args.out or (args.manifest + ".sig")
    data = open(args.manifest, "rb").read()
    fingerprint = hashlib.sha256(manifest_sig.public_key_xml().encode()).hexdigest()[:16]

    if args.verify:
        if not os.path.isfile(out):
            print("签名不存在：%s" % out)
            return 1
        ok = manifest_sig.verify(data, open(out, encoding="ascii").read())
        print(("签名有效" if ok else "签名无效") + "  (" + os.path.basename(args.manifest) +
              ", 公钥 " + fingerprint + ")")
        return 0 if ok else 1

    if not os.path.isfile(args.key):
        print("找不到私钥：%s" % args.key)
        print("首次使用可生成（PKCS#1，不要进仓库）：")
        print("  openssl genrsa -traditional -out _keys/manifest_private.pem 2048")
        print("换密钥时还必须同步更新三端内嵌公钥，见 tools/manifest_sig.py 顶部说明。")
        return 1

    sig = manifest_sig.sign(data, args.key)
    with open(out, "w", encoding="ascii", newline="\n") as f:
        f.write(base64.b64encode(sig).decode("ascii") + "\n")
    if not manifest_sig.verify(data, open(out, encoding="ascii").read()):
        print("签名自检失败")
        return 1
    print("已签名：%s（公钥 %s）" % (os.path.relpath(out, ROOT), fingerprint))
    return 0


if __name__ == "__main__":
    sys.exit(main())
