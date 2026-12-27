#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""以 site/ 为唯一静态官网源，同步至 docs/（GitHub Pages）与远端 site 分支。

用法：
    python tools/sync_site.py                 # 将 site/ 静态资源同步到 docs/
    python tools/sync_site.py --check         # 仅检查 docs/ 一致性与页面引用完整性（供 CI 使用）
    python tools/sync_site.py --push-branch   # 以纯 LF 树重建并推送 origin/site 分支
"""
import argparse
import os
import re
import shutil
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SITE_DIR = ROOT / "site"
DOCS_DIR = ROOT / "docs"

# 同步到 docs/（GitHub Pages）的文件范围：不含仅适用于主域名的根验证 txt 与 sitemap/robots。
DOCS_ROOT_FILES = ("index.html", "favicon.ico", ".nojekyll")
HREF_OR_SRC_RE = re.compile(r'(?:href|src)=["\']([^"\'#]+)["\']')


def iter_docs_mirror_pairs():
    """返回 [(相对路径, site源路径, docs目标路径)]。"""
    pairs = []
    for name in DOCS_ROOT_FILES:
        src = SITE_DIR / name
        if src.is_file():
            pairs.append((name, src, DOCS_DIR / name))
    assets = SITE_DIR / "assets"
    if assets.is_dir():
        for path in sorted(assets.rglob("*")):
            if path.is_file():
                rel = path.relative_to(SITE_DIR).as_posix()
                pairs.append((rel, path, DOCS_DIR / rel))
    return pairs


def check_html_references(base_dir):
    """核查 index.html 中引用的所有本地相对资源在 base_dir 下真实存在。"""
    index_path = base_dir / "index.html"
    if not index_path.is_file():
        return [f"缺少 {index_path.relative_to(ROOT)}"]
    text = index_path.read_text(encoding="utf-8")
    missing = []
    for ref in HREF_OR_SRC_RE.findall(text):
        if ref.startswith(("http://", "https://", "mailto:", "data:", "/")):
            continue
        target = base_dir / ref
        if not target.is_file():
            missing.append(f"{base_dir.name}/index.html 引用了不存在的资源：{ref}")
    return missing


def sync_docs(check_only=False):
    problems = []
    expected_assets = set()
    for rel, src, dst in iter_docs_mirror_pairs():
        if rel.startswith("assets/"):
            expected_assets.add(dst.resolve())
        src_bytes = src.read_bytes()
        if dst.is_file() and dst.read_bytes() == src_bytes:
            continue
        if check_only:
            problems.append(f"docs/{rel} 与 site/{rel} 不一致或缺失")
        else:
            dst.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(src, dst)
            print(f"已同步 docs/{rel}")

    docs_assets = DOCS_DIR / "assets"
    if docs_assets.is_dir():
        for existing in sorted(docs_assets.rglob("*")):
            if existing.is_file() and existing.resolve() not in expected_assets:
                rel = existing.relative_to(DOCS_DIR).as_posix()
                if check_only:
                    problems.append(f"docs/{rel} 在 site/ 中已移除，需同步清理")
                else:
                    existing.unlink()
                    print(f"已清理 docs/{rel}")

    problems.extend(check_html_references(SITE_DIR))
    problems.extend(check_html_references(DOCS_DIR))
    return problems


def build_git_tree(directory):
    """按纯 LF 字节递归构建 Git 树对象，避免 Windows/PowerShell 管道注入回车符。"""
    entries = []
    for child in sorted(directory.iterdir(), key=lambda p: p.name):
        if child.is_dir():
            sub_tree = build_git_tree(child)
            entries.append(f"040000 tree {sub_tree}\t{child.name}")
        elif child.is_file():
            blob = subprocess.check_output(
                ["git", "hash-object", "-w", str(child)], cwd=ROOT
            ).decode("ascii").strip()
            entries.append(f"100644 blob {blob}\t{child.name}")
    payload = ("\n".join(entries) + "\n").encode("utf-8")
    proc = subprocess.run(
        ["git", "mktree"], input=payload, cwd=ROOT,
        stdout=subprocess.PIPE, stderr=subprocess.PIPE, check=True
    )
    return proc.stdout.decode("ascii").strip()


def push_site_branch(remote="origin", branch="site", message=None):
    sys.path.insert(0, str(ROOT / "tools"))
    import dictlib

    version = dictlib.read_plugin_version(str(ROOT))
    tree = build_git_tree(SITE_DIR)
    parent = subprocess.check_output(
        ["git", "rev-parse", f"{remote}/{branch}"], cwd=ROOT
    ).decode("ascii").strip()
    parent_tree = subprocess.check_output(
        ["git", "rev-parse", f"{parent}^{{tree}}"], cwd=ROOT
    ).decode("ascii").strip()
    if tree == parent_tree:
        print(f"{remote}/{branch} 已与 site/ 完全一致，无需推送")
        return 0
    msg = message or f"官网更新至 v{version}"
    commit = subprocess.check_output(
        ["git", "commit-tree", tree, "-p", parent, "-m", msg], cwd=ROOT
    ).decode("ascii").strip()
    subprocess.run(
        ["git", "push", remote, f"{commit}:refs/heads/{branch}"], cwd=ROOT, check=True
    )
    print(f"已推送 {commit[:7]} 至 {remote}/{branch}")
    return 0


def main():
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--check", action="store_true", help="只检查一致性与资源引用，不写入")
    ap.add_argument("--push-branch", action="store_true", help="将 site/ 推送到远端 site 分支")
    ap.add_argument("--remote", default="origin")
    ap.add_argument("--branch", default="site")
    ap.add_argument("--message", default=None)
    args = ap.parse_args()

    problems = sync_docs(check_only=args.check)
    if problems:
        for p in problems:
            print("  - " + p)
        return 1

    if args.check:
        print("官网静态资源与 docs/ 副本一致")
        return 0

    if args.push_branch:
        return push_site_branch(args.remote, args.branch, args.message)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
