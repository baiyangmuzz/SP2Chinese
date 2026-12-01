#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""从反编译游戏源码（.cache/Game.decompiled.cs）提取 UI 词条语境表并审计词库。

用途：
  1. 提取所有 PartModifierDesignerHeader、DesignerProperty 标签、ToggleButton 同组选项，
     写入 .cache/dict_context.json，供后续新增/校对词条时查询真实语境，避免望文生义。
  2. 交叉核对 dictionary_zh_cn.tsv，输出：
     - 漏译的设计器标题/属性标签（排除 do-not-translate.txt）
     - 同组选项只翻了一半的切换按钮组（如 V. Striped / H. Striped）
     - 单个英文单词被翻成「小心*/注意*/当心*」等窄化警示语的条目

用法：
    python tools/extract_context.py
"""
import json
import os
import re
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
DECOMPILED = os.path.join(ROOT, ".cache", "Game.decompiled.cs")
DICT_PATH = os.path.join(ROOT, "dictionary_zh_cn.tsv")
DNT_PATH = os.path.join(ROOT, "dict", "do-not-translate.txt")
OUT_PATH = os.path.join(ROOT, ".cache", "dict_context.json")

RE_HEADER = re.compile(r'PartModifierDesignerHeader\("([^"]+)"\)')
RE_LABEL = re.compile(r'\bLabel\s*=\s*"([^"]+)"')
RE_TOGGLE = re.compile(
    r'DesignerPropertyToggleButton\(new string\[\]\s*\{([^}]+)\}[^\n]*?Label\s*=\s*"([^"]+)"'
)
RE_QUOTED = re.compile(r'"([^"]+)"')
RE_SINGLE_WORD = re.compile(r'^[A-Za-z]{2,15}$')
RE_WARN_PREFIX = re.compile(r'^(小心|注意|当心)')


def load_dict():
    m = {}
    ctx = {}
    with open(DICT_PATH, encoding="utf-8-sig") as f:
        for line in f:
            line = line.rstrip("\r\n")
            if "\t" not in line:
                continue
            k, v = line.split("\t", 1)
            if k.startswith("@ctx:") and "::" in k:
                scope_part, src = k[5:].split("::", 1)
                ctx.setdefault(src, {})[scope_part] = v
            else:
                m[k] = v
    return m, ctx


def load_dnt():
    s = set()
    if os.path.isfile(DNT_PATH):
        with open(DNT_PATH, encoding="utf-8-sig") as f:
            for line in f:
                t = line.strip()
                if t and not t.startswith("#"):
                    s.add(t)
    return s


def main():
    if not os.path.isfile(DECOMPILED):
        print("找不到反编译源码：%s（跳过语境提取）" % DECOMPILED)
        return 1

    code = open(DECOMPILED, encoding="utf-8", errors="ignore").read()
    live, ctx_map = load_dict()
    dnt = load_dnt()

    headers = sorted(set(RE_HEADER.findall(code)))
    labels = sorted(set(RE_LABEL.findall(code)))
    toggle_groups = []
    seen_groups = set()
    for opts_raw, label in RE_TOGGLE.findall(code):
        opts = RE_QUOTED.findall(opts_raw)
        if not opts:
            continue
        key = (label, tuple(opts))
        if key in seen_groups:
            continue
        seen_groups.add(key)
        toggle_groups.append({"label": label, "options": opts})

    # 构建反向语境索引：string -> list of contexts
    contexts = {}

    def add_ctx(term, kind, detail):
        contexts.setdefault(term, []).append({"kind": kind, "detail": detail})

    for h in headers:
        add_ctx(h, "part-header", "PartModifierDesignerHeader")
    for lb in labels:
        add_ctx(lb, "property-label", "DesignerProperty.Label")
    for g in toggle_groups:
        siblings = " | ".join(g["options"])
        for opt in g["options"]:
            add_ctx(opt, "toggle-option", "%s: [%s]" % (g["label"], siblings))

    os.makedirs(os.path.dirname(OUT_PATH), exist_ok=True)
    with open(OUT_PATH, "w", encoding="utf-8", newline="\n") as f:
        json.dump(
            {
                "headers": headers,
                "labels": labels,
                "toggleGroups": toggle_groups,
                "contexts": contexts,
            },
            f,
            ensure_ascii=False,
            indent=2,
        )

    print("语境表已写入 : %s" % os.path.relpath(OUT_PATH, ROOT))
    print("提取统计     : %d 部件标题, %d 属性标签, %d 切换按钮组, %d 独立语境词"
          % (len(headers), len(labels), len(toggle_groups), len(contexts)))

    # 审计 1：漏译的设计器标题/标签（排除禁译表）
    miss_headers = [h for h in headers if h not in dnt and h not in live]
    miss_labels = [lb for lb in labels if lb not in dnt and lb not in live]
    print("漏译标题/标签: %d / %d" % (len(miss_headers), len(miss_labels)))
    for h in miss_headers:
        print("  [漏译标题] %s" % h)
    for lb in miss_labels[:15]:
        print("  [漏译标签] %s" % lb)

    # 审计 2：同组切换选项只翻了一部分
    partial = []
    for g in toggle_groups:
        opts = [o for o in g["options"] if o not in dnt and not o.isdigit()]
        if len(opts) < 2:
            continue
        tr = [o for o in opts if o in live and live[o] != o]
        un = [o for o in opts if o not in live or live[o] == o]
        if tr and un:
            partial.append((g["label"], tr, un))
    print("部分翻译选项组: %d" % len(partial))
    for lb, tr, un in partial:
        print("  [%s] 已翻=%s | 未翻=%s" % (lb, tr, un))

    # 审计 3：单词警示语译文
    warn_hits = []
    for k, v in live.items():
        if RE_SINGLE_WORD.match(k) and RE_WARN_PREFIX.match(v):
            used_in = [c["kind"] for c in contexts.get(k, [])]
            warn_hits.append((k, v, used_in, ctx_map.get(k)))
    print("单词警示语译文: %d" % len(warn_hits))
    for k, v, used_in, overrides in warn_hits:
        flag = "  <-- 撞车! 出现在 " + ",".join(used_in) if used_in else ""
        ov = "  (上下文覆盖: %s)" % overrides if overrides else ""
        print("  %-14s => %-8s%s%s" % (k, v, flag, ov))

    return 0


if __name__ == "__main__":
    sys.exit(main())
