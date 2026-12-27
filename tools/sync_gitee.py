#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""把 GitHub Release 的安装包、清单与完整官网同步到 Gitee 镜像仓库。

用法：
    set GITEE_TOKEN=xxxxxxxx        # 在 gitee.com/personal_access_tokens 生成
    python tools/sync_gitee.py --repo baiyangmuzz/sp2-chinese
    python tools/sync_gitee.py --repo baiyangmuzz/sp2-chinese --clobber
"""
import argparse
import base64
import json
import os
import subprocess
import sys
import urllib.error
import urllib.parse
import urllib.request
import uuid
import zipfile

API = "https://gitee.com/api/v5"
USER_AGENT = "SP2Chinese-Sync"

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
sys.path.insert(0, HERE)
import dictlib


def make_request(url, token, data=None, method="GET", content_type=None):
    req = urllib.request.Request(url, data=data, method=method)
    req.add_header("Authorization", "token " + token)
    req.add_header("User-Agent", USER_AGENT)
    if content_type:
        req.add_header("Content-Type", content_type)
    return req


def api_post(url, fields, token):
    data = urllib.parse.urlencode(fields).encode("utf-8")
    req = make_request(url, token, data=data, method="POST",
                       content_type="application/x-www-form-urlencoded")
    with urllib.request.urlopen(req, timeout=60) as r:
        return json.loads(r.read().decode("utf-8"))


def api_get(url, token):
    req = make_request(url, token, method="GET")
    try:
        with urllib.request.urlopen(req, timeout=60) as r:
            return json.loads(r.read().decode("utf-8"))
    except urllib.error.HTTPError as e:
        if e.code == 404:
            return None
        raise


def api_delete(url, token):
    req = make_request(url, token, method="DELETE")
    with urllib.request.urlopen(req, timeout=60) as r:
        body = r.read().decode("utf-8", "replace")
        return json.loads(body) if body.strip() else None


def api_json(url, method, payload, token):
    data = json.dumps(payload).encode("utf-8")
    req = make_request(url, token, data=data, method=method,
                       content_type="application/json;charset=UTF-8")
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


def iter_site_files(root):
    site_dir = os.path.join(root, "site")
    result = []
    for base, _, names in os.walk(site_dir):
        for fn in sorted(names):
            full = os.path.join(base, fn)
            rel = os.path.relpath(full, site_dir).replace("\\", "/")
            result.append((rel, full))
    return sorted(result)


def sync_repo_files(repo, token, root, version, sync_site=True):
    """同步词库、manifest/签名、镜像 README 及完整 site/ 静态官网文件。"""
    # 先上传词库，再上传 manifest 与签名，尽量缩短内容切换窗口。
    master_pairs = [
        ("dictionary_zh_cn.tsv", os.path.join(root, "dictionary_zh_cn.tsv")),
        ("manifest.json", os.path.join(root, "manifest.json")),
        ("manifest.json.sig", os.path.join(root, "manifest.json.sig")),
        ("README.md", os.path.join(root, "docs", "gitee-mirror-readme.md")),
    ]
    site_files = iter_site_files(root) if sync_site else []
    for rel, full in site_files:
        master_pairs.append(("site/" + rel, full))

    for remote_path, local_path in master_pairs:
        if not os.path.isfile(local_path):
            raise SystemExit("缺少待同步文件：" + local_path)
        changed = sync_file(repo, token, remote_path, open(local_path, "rb").read(),
                            "同步 %s（v%s）" % (remote_path, version), branch="master")
        print("  master:%s %s" % (remote_path, "已更新" if changed else "无变化"))

    for rel, full in site_files:
        changed = sync_file(repo, token, rel, open(full, "rb").read(),
                            "同步官网 %s（v%s）" % (rel, version), branch="site")
        print("  site:%s %s" % (rel, "已更新" if changed else "无变化"))


def list_all_attachments(repo, rel_id, token):
    items = []
    page = 1
    while True:
        batch = api_get(
            "%s/repos/%s/releases/%s/attach_files?page=%d&per_page=100" % (API, repo, rel_id, page),
            token,
        ) or []
        items.extend(batch)
        if len(batch) < 100:
            break
        page += 1
    return items


def upload_file(url, path, token):
    """multipart/form-data 上传附件（凭据通过 Authorization 头发送，不落入 URL）。"""
    boundary = "----sp2sync" + uuid.uuid4().hex
    with open(path, "rb") as f:
        body = f.read()
    name = os.path.basename(path).replace('"', "_")
    parts = [
        ("--" + boundary + "\r\n").encode("ascii"),
        ('Content-Disposition: form-data; name="file"; filename="%s"\r\n' % name).encode("utf-8"),
        b"Content-Type: application/octet-stream\r\n\r\n",
        body,
        b"\r\n",
        ("--" + boundary + "--\r\n").encode("ascii"),
    ]
    payload = b"".join(parts)

    req = make_request(url, token, data=payload, method="POST",
                       content_type="multipart/form-data; boundary=" + boundary)
    with urllib.request.urlopen(req, timeout=300) as r:
        return json.loads(r.read().decode("utf-8"))


def find_current_zip(root, version, expected_build):
    matches = []
    for f in sorted(os.listdir(root)):
        if not (f.startswith("SP2Chinese-v%s-" % version) and f.endswith(".zip")):
            continue
        full = os.path.join(root, f)
        try:
            with zipfile.ZipFile(full) as zf:
                names = [n for n in zf.namelist() if n.endswith("/manifest.json")]
                if not names:
                    continue
                zmf = json.loads(zf.read(names[0]))
            if str(zmf.get("dictBuild")) == str(expected_build):
                matches.append(full)
        except (OSError, ValueError, zipfile.BadZipFile):
            continue
    if len(matches) > 1:
        raise SystemExit("存在多个匹配当前构建号的同版本 zip：" + ", ".join(os.path.basename(m) for m in matches))
    return matches


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--repo", required=True, help="owner/name，例如 baiyangmuzz/sp2-chinese")
    ap.add_argument("--tag", default=None, help="默认 v<版本号>")
    ap.add_argument("--files", nargs="*", default=None, help="默认自动找 exe 和当前构建 zip")
    ap.add_argument("--clobber", action="store_true", help="覆盖已存在的同名发行版附件（先删旧再传）")
    ap.add_argument("--no-site", action="store_true", help="不同步 site/ 与 site 分支")
    ap.add_argument("--dry-run", action="store_true")
    args = ap.parse_args()

    token = os.environ.get("GITEE_TOKEN", "").strip()
    if not token and not args.dry_run:
        raise SystemExit("缺少 GITEE_TOKEN 环境变量（gitee.com/personal_access_tokens 生成）")

    version = dictlib.read_plugin_version(ROOT)
    tag = args.tag or ("v" + version)
    with open(os.path.join(ROOT, "manifest.json"), encoding="utf-8-sig") as f:
        expected_build = json.load(f).get("dictBuild")

    if args.files:
        files = [os.path.abspath(p) for p in args.files]
    else:
        exe = os.path.join(ROOT, "SP2Chinese-Setup-v%s.exe" % version)
        zips = find_current_zip(ROOT, version, expected_build)
        files = ([exe] if os.path.isfile(exe) else []) + zips

    if not files:
        raise SystemExit("没找到可上传的文件（先跑 dist/build_setup.py）")

    # 上传前强制通过本地全量产物一致性门控，杜绝半构建或哈希不符的包流出。
    gate = subprocess.run([sys.executable, os.path.join(ROOT, "tools", "check_dist.py")])
    if gate.returncode != 0:
        raise SystemExit("check_dist.py 未通过，已中止同步")

    print("仓库     :", args.repo)
    print("版本     :", version, " tag:", tag, " clobber:", args.clobber)
    for f in files:
        print("  待上传 : %s (%.2f MB)" % (os.path.basename(f), os.path.getsize(f) / 1048576))

    if args.dry_run:
        print("\n--dry-run：不实际请求 Gitee")
        return 0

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

    rel_id = rel["id"]
    attach_list = list_all_attachments(args.repo, rel_id, token)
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

    print("\n同步仓库文件：")
    sync_repo_files(args.repo, token, ROOT, version, sync_site=not args.no_site)

    print("\n镜像地址：https://gitee.com/%s/releases" % args.repo)
    return 0


if __name__ == "__main__":
    sys.exit(main())
