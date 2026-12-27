# -*- coding: utf-8 -*-
"""合并词库批次。只有维护者准备独立词库更新时才显式指定新构建号。"""
import argparse
import hashlib
import json
import os
import sys
from datetime import datetime

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.join(ROOT, "tools"))
import dictlib

DICT_DIR = os.path.join(ROOT, "dict")
LIVE = os.path.join(ROOT, "dictionary_zh_cn.tsv")
MANIFEST = os.path.join(ROOT, "manifest.json")
DIST_MANIFEST = os.path.join(ROOT, "dist", "manifest.json")
DICT_ENTRY = "BepInEx/plugins/SP2Chinese/dictionary_zh_cn.tsv"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dry-run", action="store_true", help="显示差异，不写文件")
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--no-manifest", action="store_true", help="贡献译稿时仅更新根词库")
    mode.add_argument("--next-build", action="store_true", help="自动分配递增的 UTC 分钟构建号")
    mode.add_argument("--dict-build", type=int, help="维护者指定递增的 UTC 构建号 YYYYMMDDHHMM")
    args = parser.parse_args()

    merged, _origin, conflicts = dictlib.merge_batches(DICT_DIR)
    batch_count = sum(1 for name in os.listdir(DICT_DIR) if name.endswith(".tsv"))

    if conflicts:
        print("发现 %d 处跨批次冲突（同一 key 在不同批次里译文不同）：" % len(conflicts))
        for k, a, b, va, vb in conflicts[:10]:
            print("  key  : %r" % k[:70])
            print("    %s -> %r" % (a, va[:50]))
            print("    %s -> %r" % (b, vb[:50]))
        print("\n请先在一处修改，使两批次的译文一致（或删掉重复行），再重新运行。")
        print("RESULT: FAILED (conflicts)")
        return 1

    data = ("\n".join(k + "\t" + v for k, v in merged.items()) + "\n").encode("utf-8")
    sha = hashlib.sha256(data).hexdigest()

    old_rows = 0
    old = None
    old_map = {}
    if os.path.isfile(LIVE):
        old = open(LIVE, "rb").read()
        for line in old.decode("utf-8-sig").splitlines():
            i = line.find("\t")
            if i > 0:
                old_map[line[:i]] = line[i + 1:]
        old_rows = len(old_map)

    # 给维护者看：这一批到底改了什么，审核时按这份清单逐条看译文
    added = [k for k in merged if k not in old_map]
    removed = [k for k in old_map if k not in merged]
    changed = [k for k in merged if k in old_map and merged[k] != old_map[k]]

    print("批次文件    : %d" % batch_count)
    print("合并后行数  : %d（原 %d，%+d）" % (len(merged), old_rows, len(merged) - old_rows))
    print("本次改动    : 新增 %d / 修改 %d / 删除 %d" % (len(added), len(changed), len(removed)))
    print("字典 SHA256 : %s" % sha)

    for label, keys in (("新增", added), ("修改", changed), ("删除", removed)):
        for k in keys[:8]:
            if label == "修改":
                print("  %s %r" % (label, k[:60]))
                print("        旧: %s" % old_map[k][:60])
                print("        新: %s" % merged[k][:60])
            elif label == "新增":
                print("  %s %r -> %r" % (label, k[:50], merged[k][:50]))
            else:
                print("  %s %r" % (label, k[:60]))
        if len(keys) > 8:
            print("  …… 另有 %d 条%s" % (len(keys) - 8, label))

    manifest_data = None
    if not args.no_manifest:
        with open(MANIFEST, encoding="utf-8-sig") as f:
            mf = json.load(f)
        original = dict(mf)
        files = dict(mf["files"])
        mf.update(dictSha256=sha, dictVersion=sha[:12], dictRows=len(merged), files=files)
        files[DICT_ENTRY] = {"sha256": sha, "size": len(data)}
        prev_build = original.get("dictBuild")
        if type(prev_build) is not int or prev_build <= 0:
            parser.error("当前 manifest.json 缺少有效的整数 dictBuild")
        if args.next_build:
            args.dict_build = dictlib.next_build(prev_build)
        if args.dict_build is not None:
            number = str(args.dict_build)
            if len(number) != 12 or args.dict_build <= prev_build:
                parser.error("构建号必须为 12 位且晚于当前构建")
            try:
                datetime.strptime(number, "%Y%m%d%H%M")
            except ValueError:
                parser.error("构建号不是有效的 UTC 日期和时间")
            mf["dictBuild"] = args.dict_build
            mf["generatedAt"] = datetime.now().astimezone().isoformat(timespec="seconds")
            build_bytes = (number + "\n").encode("ascii")
            files["BepInEx/plugins/SP2Chinese/dict.build"] = {
                "sha256": hashlib.sha256(build_bytes).hexdigest(), "size": len(build_bytes)
            }
        if original != mf:
            manifest_data = (json.dumps(mf, ensure_ascii=False, indent=2) + "\n").encode("utf-8")
        print("词库构建号  :", mf["dictBuild"])

    if args.dry_run:
        print("--dry-run：未写入任何文件")
        return 0

    if old != data:
        dictlib.atomic_write(LIVE, data)
        print("已更新 dictionary_zh_cn.tsv")
    if manifest_data is not None:
        dictlib.atomic_write(MANIFEST, manifest_data)
        if os.path.isdir(os.path.dirname(DIST_MANIFEST)):
            dictlib.atomic_write(DIST_MANIFEST, manifest_data)
        print("已更新 manifest.json 与 dist/manifest.json，发布前须由维护者重新签名并校验")
    return 0


if __name__ == "__main__":
    sys.exit(main())
