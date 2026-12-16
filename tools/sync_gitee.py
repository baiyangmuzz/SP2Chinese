#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""把 GitHub Release 的安装包与清单/官网同步到 Gitee 镜像仓库。

背景：国内用户下载 GitHub Releases 经常很慢甚至失败，Gitee 的下载速度正常。
Gitee Pages 已经下线，但「仓库 + 发行版附件」仍然可用，所以镜像做四件事：
  1. 用 docs/gitee-mirror-readme.md 同步仓库 README（Gitee 首页会自动渲染）
  2. 把 exe / zip 挂到发行版附件上（支持 --clobber 覆盖同名旧附件）
  3. 同步 manifest.json 与 manifest.json.sig（安装器/插件验签用）
  4. 同步官网文件（master/site/ 与 site 分支）

用法：

    set GITEE_TOKEN=xxxxxxxx        # 在 gitee.com/personal_access_tokens 生成
    python tools/sync_gitee.py --repo baiyangmuzz/sp2-chinese
    python tools/sync_gitee.py --repo baiyangmuzz/sp2-chinese --clobber

默认上传仓库根目录下当前版本的 exe 与 zip。加 --dry-run 只看会传什么。

注意：Gitee 的发行版附件有单文件大小限制（通常 100 MB 内），本项目约 1 MB，没问题。
"""
import argparse
import base64
import json
import os
import re
import sys
import urllib.error
import urllib.parse
import urllib.request

API = "https://gitee.com/api/v5"


def read_version():
    here = os.path.dirname(os.path.abspath(__file__))
    plugin = os.path.join(os.path.dirname(here), "src", "Plugin.cs")
    with open(plugin, encoding="utf-8") as f:
        m = re.search(r'"(\d+\.\d+\.\d+)"\)\]', f.read())
    if not m:
        raise SystemExit("无法从 src/Plugin.cs 读出版本号")
    return m.group(1)


def api_post(url, fields, token):
    """发一个 application/x-www-form-urlencoded 请求（Gitee v5 常见写法）。"""
    fields = dict(fields)
    fields["access_token"] = token
    data = urllib.parse.urlencode(fields).encode()
    req = urllib.request.Request(url, data=data, method="POST")
    req.add_header("Content-Type", "application/x-www-form-urlencoded")
    with urllib.request.urlopen(req, timeout=60) as r:
        return json.loads(r.read().decode("utf-8"))


def api_get(url, token):
    sep = "&" if "?" in url else "?"
    url = "%s%saccess_token=%s" % (url, sep, urllib.parse.quote(token))
    req = urllib.request.Request(url)
    try:
        with urllib.request.urlopen(req, timeout=60) as r:
            return json.loads(r.read().decode("utf-8"))
    except urllib.error.HTTPError as e:
        if e.code == 404:
            return None
        raise


def api_delete(url, token):
    sep = "&" if "?" in url else "?"
    url = "%s%saccess_token=%s" % (url, sep, urllib.parse.quote(token))
    req = urllib.request.Request(url, method="DELETE")
    with urllib.request.urlopen(req, timeout=60) as r:
        body = r.read().decode("utf-8", "replace")
        return json.loads(body) if body.strip() else None


def api_json(url, method, payload, token):
    """发送 JSON 请求（contents API 用）。"""
    payload = dict(payload)
    payload["access_token"] = token
    data = json.dumps(payload).encode("utf-8")
    req = urllib.request.Request(url, data=data, method=method)
    req.add_header("Content-Type", "application/json;charset=UTF-8")
    with urllib.request.urlopen(req, timeout=60) as r:
        return json.loads(r.read().decode("utf-8"))


def sync_file(repo, token, remote_path, data, message, branch="master"):
    """用 contents API 新建/更新 Gitee 镜像仓指定分支上的单个文件；内容一致则跳过。"""
    content = base64.b64encode(data).decode("ascii")
    quoted = urllib.parse.quote(remote_path, safe="/")
    remote = api_get("%s/repos/%s/contents/%s?ref=%s" % (API, repo, quoted, branch), token)
    if remote and isinstance(remote, dict) and remote.get("content"):
        existing_b64 = "".join(remote["content"].split())
        if existing_b64 == content:
            return False
    payload = {
        "content": content,
        "message": message,
        "branch": branch,
    }
    if remote and isinstance(remote, dict) and remote.get("sha"):
        payload["sha"] = remote["sha"]
        method = "PUT"
    else:
        method = "POST"
    api_json("%s/repos/%s/contents/%s" % (API, repo, quoted), method, payload, token)
    return True


def sync_repo_files(repo, token, root, version, sync_site=True):
    """同步 manifest.json / manifest.json.sig / README.md 以及可选的官网文件。"""
    # 先上传词库再上传 manifest/sig，避免同步中断时留下「新清单 + 旧词库」哈希撕裂窗口。
    master_pairs = [
        ("dictionary_zh_cn.tsv", "dictionary_zh_cn.tsv"),
        ("manifest.json", "manifest.json"),
        ("manifest.json.sig", "manifest.json.sig"),
        ("README.md", os.path.join("docs", "gitee-mirror-readme.md")),
    ]
    if sync_site:
        master_pairs += [
            ("site/index.html", os.path.join("site", "index.html")),
            ("site/assets/screenshot.png", os.path.join("site", "assets", "screenshot.png")),
        ]

    for remote_path, local_rel in master_pairs:
        path = os.path.join(root, local_rel)
        if not os.path.isfile(path):
            print("  ! 缺少 %s，跳过同步" % local_rel)
            continue
        changed = sync_file(repo, token, remote_path, open(path, "rb").read(),
                            "同步 %s（v%s）" % (remote_path, version), branch="master")
        print("  master:%s %s" % (remote_path, "已更新" if changed else "无变化"))

    if sync_site:
        site_pairs = [
            ("index.html", os.path.join("site", "index.html")),
            ("assets/screenshot.png", os.path.join("site", "assets", "screenshot.png")),
        ]
        for remote_path, local_rel in site_pairs:
            path = os.path.join(root, local_rel)
            if not os.path.isfile(path):
                continue
            try:
                changed = sync_file(repo, token, remote_path, open(path, "rb").read(),
                                    "同步官网 %s（v%s）" % (remote_path, version), branch="site")
                print("  site:%s %s" % (remote_path, "已更新" if changed else "无变化"))
            except urllib.error.HTTPError as e:
                print("  ! 同步 site:%s 失败（HTTP %s），跳过" % (remote_path, e.code))


def upload_file(url, path, token):
    """multipart/form-data 上传附件。"""
    boundary = "----sp2sync%d" % os.getpid()
    with open(path, "rb") as f:
        body = f.read()
    name = os.path.basename(path)
    parts = [
        ("--" + boundary + "\r\n").encode(),
        b'Content-Disposition: form-data; name="access_token"\r\n\r\n',
        (token + "\r\n").encode(),
        ("--" + boundary + "\r\n").encode(),
        ('Content-Disposition: form-data; name="file"; filename="%s"\r\n' % name).encode(),
        b"Content-Type: application/octet-stream\r\n\r\n",
        body,
        b"\r\n",
        ("--" + boundary + "--\r\n").encode(),
    ]
    payload = b"".join(parts)

    req = urllib.request.Request(url, data=payload, method="POST")
    req.add_header("Content-Type", "multipart/form-data; boundary=" + boundary)
    with urllib.request.urlopen(req, timeout=300) as r:
        return json.loads(r.read().decode("utf-8"))


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--repo", required=True, help="owner/name，例如 baiyangmuzz/sp2-chinese")
    ap.add_argument("--tag", default=None, help="默认 v<版本号>")
    ap.add_argument("--files", nargs="*", default=None, help="默认自动找 exe 和 zip")
    ap.add_argument("--clobber", action="store_true", help="覆盖已存在的同名发行版附件（先删旧再传）")
    ap.add_argument("--no-site", action="store_true", help="不同步 site/ 与 site 分支")
    ap.add_argument("--dry-run", action="store_true")
    args = ap.parse_args()

    token = os.environ.get("GITEE_TOKEN", "").strip()
    if not token and not args.dry_run:
        raise SystemExit("缺少 GITEE_TOKEN 环境变量（gitee.com/personal_access_tokens 生成）")

    here = os.path.dirname(os.path.abspath(__file__))
    root = os.path.dirname(here)
    version = read_version()
    tag = args.tag or ("v" + version)

    if args.files:
        files = [os.path.abspath(p) for p in args.files]
    else:
        exe = os.path.join(root, "SP2Chinese-Setup-v%s.exe" % version)
        zips = sorted(
            [os.path.join(root, f) for f in os.listdir(root)
             if f.startswith("SP2Chinese-v%s-" % version) and f.endswith(".zip")]
        )
        files = ([exe] if os.path.isfile(exe) else []) + zips

    if not files:
        raise SystemExit("没找到可上传的文件（先跑 dist/build_setup.py）")

    # 上传前强制通过本地全量产物一致性门控，杜绝半构建或哈希不符的包流出。
    import subprocess
    gate = subprocess.run([sys.executable, os.path.join(root, "tools", "check_dist.py")])
    if gate.returncode != 0:
        raise SystemExit("check_dist.py 未通过，已中止同步")

    print("仓库     :", args.repo)
    print("版本     :", version, " tag:", tag, " clobber:", args.clobber)
    for f in files:
        print("  待上传 : %s (%.2f MB)" % (os.path.basename(f), os.path.getsize(f) / 1048576))

    if args.dry_run:
        print("\n--dry-run：不实际请求 Gitee")
        return 0

    # 1) 取或建发行版
    rel = api_get("%s/repos/%s/releases/tags/%s" % (API, args.repo, tag), token)
    if rel:
        print("\n发行版已存在，id=%s" % rel["id"])
    else:
        print("\n创建发行版 %s" % tag)
        rel = api_post("%s/repos/%s/releases" % (API, args.repo), {
            "tag_name": tag,
            "name": "SP2Chinese " + tag,
            "body": "国内镜像。正式发布在 https://github.com/baiyangmuzz/SP2Chinese/releases",
            "target_commitish": "master",
        }, token)
        print("  创建成功 id=%s" % rel["id"])

    # 2) 上传附件（--clobber 时先删同名旧附件再传）
    rel_id = rel["id"]
    attach_list = api_get(
        "%s/repos/%s/releases/%s/attach_files?page=1&per_page=50" % (API, args.repo, rel_id),
        token,
    ) or []
    by_name = {a.get("name"): a.get("id") for a in attach_list if a.get("name")}

    for f in files:
        name = os.path.basename(f)
        if name in by_name:
            if not args.clobber:
                print("  已存在，跳过（加 --clobber 可覆盖）:", name)
                continue
            api_delete("%s/repos/%s/releases/%s/attach_files/%s" % (API, args.repo, rel_id, by_name[name]), token)
            print("  已删除旧附件:", name)
        print("  上传:", name)
        upload_file("%s/repos/%s/releases/%s/attach_files" % (API, args.repo, rel_id), f, token)
        print("    完成")

    # 3) 同步 manifest / 签名 / README / 官网文件
    print("\n同步仓库文件：")
    sync_repo_files(args.repo, token, root, version, sync_site=not args.no_site)

    print("\n镜像地址：https://gitee.com/%s/releases" % args.repo)
    return 0


if __name__ == "__main__":
    sys.exit(main())
