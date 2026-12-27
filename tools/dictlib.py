# -*- coding: utf-8 -*-
"""词库 TSV 解析/合并与工具链共享辅助函数，供各脚本作为单一事实来源复用。

统一规则（与 CONTRIBUTING.md 一致）：
  - UTF-8（允许 BOM），LF/CRLF 均可；
  - 空行跳过；
  - 其余每行必须恰好一个 TAB 且 key 非空：key<TAB>value；
  - 批次合并按文件名排序、后写覆盖；同一个 key 在不同批次里译文不同视为冲突。
"""
import os
import re
import uuid
from collections import OrderedDict
from datetime import datetime, timedelta, timezone

PLUGIN_VERSION_RE = re.compile(r'\[BepInPlugin\("sp2\.zh",\s*"[^"]*",\s*"([\d.]+)"\)\]')


def read_plugin_version(repo_root):
    """以 src/Plugin.cs 为唯一版本事实来源读取插件版本号。"""
    plugin_cs = os.path.join(repo_root, "src", "Plugin.cs")
    with open(plugin_cs, encoding="utf-8-sig") as f:
        m = PLUGIN_VERSION_RE.search(f.read())
    if not m:
        raise SystemExit("cannot read plugin version from src/Plugin.cs")
    return m.group(1)


def atomic_write(path, data):
    """先写入同目录临时文件再原子替换，避免中断留下半写产物。"""
    parent = os.path.dirname(os.path.abspath(path))
    tmp = os.path.join(parent, ".%s.%s.tmp" % (os.path.basename(path), uuid.uuid4().hex[:8]))
    try:
        with open(tmp, "wb") as f:
            f.write(data)
        os.replace(tmp, path)
    finally:
        if os.path.exists(tmp):
            try:
                os.remove(tmp)
            except OSError:
                pass


def load_do_not_translate(dict_dir):
    """读取 dict/do-not-translate.txt，过滤注释行与空行。"""
    path = os.path.join(dict_dir, "do-not-translate.txt")
    if not os.path.isfile(path):
        return []
    entries = []
    with open(path, encoding="utf-8-sig") as f:
        for line in f:
            item = line.rstrip("\r\n").strip()
            if item and not item.startswith("#"):
                entries.append(item)
    return entries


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
    tab_counts: [(line_no, tab_count)] for every non-blank line (tab_count == -1 marks empty key).
    strict: raise SystemExit on a line whose TAB count != 1 or key is empty; otherwise skip it.
    """
    rows = []
    tab_counts = []
    with open(path, encoding="utf-8-sig", newline="") as f:
        for n, line in enumerate(f, 1):
            line = line.rstrip("\r\n")
            if not line.strip():
                continue
            tabs = line.count("\t")
            if tabs != 1:
                tab_counts.append((n, tabs))
                if strict:
                    raise SystemExit("%s:%d has %d TABs (need exactly 1)"
                                     % (os.path.basename(path), n, tabs))
                continue
            key, value = line.split("\t", 1)
            if not key:
                tab_counts.append((n, -1))
                if strict:
                    raise SystemExit("%s:%d has empty key" % (os.path.basename(path), n))
                continue
            tab_counts.append((n, 1))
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
