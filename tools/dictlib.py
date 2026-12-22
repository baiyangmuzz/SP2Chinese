# -*- coding: utf-8 -*-
"""词库 TSV 的单一解析/合并实现，供 verify/check/rebuild/build 四个脚本共用。

统一规则（与 CONTRIBUTING.md 一致）：
  - UTF-8（允许 BOM），LF/CRLF 均可；
  - 空行跳过；
  - 其余每行必须恰好一个 TAB：key<TAB>value；
  - 批次合并按文件名排序、后写覆盖；同一个 key 在不同批次里译文不同视为冲突。
"""
import os
from collections import OrderedDict
from datetime import datetime, timedelta, timezone


def next_build(previous, now=None):
    """构建号按 UTC 分钟递增，防止时钟回拨或同一分钟重建导致更新被忽略。"""
    current = (now or datetime.now(timezone.utc)).astimezone(timezone.utc)
    if previous is None:
        return int(current.strftime("%Y%m%d%H%M"))
    if type(previous) is not int or len(str(previous)) != 12:
        raise ValueError("无效的上次词库构建号")
    last = datetime.strptime(str(previous), "%Y%m%d%H%M").replace(tzinfo=timezone.utc)
    return int(max(current, last + timedelta(minutes=1)).strftime("%Y%m%d%H%M"))


def read_tsv(path, strict=True):
    """Returns (rows, tab_counts).

    rows: [(key, value)] in file order.
    tab_counts: [(line_no, tab_count)] for every non-blank line (for structural checks).
    strict: raise SystemExit on a line whose TAB count is not 1; otherwise skip it.
    """
    rows = []
    tab_counts = []
    with open(path, encoding="utf-8-sig", newline="") as f:
        for n, line in enumerate(f, 1):
            line = line.rstrip("\r\n")
            if not line.strip():
                continue
            tabs = line.count("\t")
            tab_counts.append((n, tabs))
            if tabs != 1:
                if strict:
                    raise SystemExit("%s:%d has %d TABs (need exactly 1)"
                                     % (os.path.basename(path), n, tabs))
                continue
            key, value = line.split("\t", 1)
            if key:
                rows.append((key, value))
    return rows, tab_counts


def merge_batches(dict_dir):
    """Merge dict/*.tsv in filename order (later wins).

    Returns (merged, origin, conflicts) where conflicts is a list of
    (key, first_file, later_file, old_value, new_value).
    """
    merged = OrderedDict()
    origin = {}
    conflicts = []
    for name in sorted(os.listdir(dict_dir)):
        if not name.endswith(".tsv"):
            continue
        rows, _ = read_tsv(os.path.join(dict_dir, name), strict=True)
        for key, value in rows:
            if key in merged and merged[key] != value:
                conflicts.append((key, origin[key], name, merged[key], value))
            merged[key] = value
            origin.setdefault(key, name)
    return merged, origin, conflicts
