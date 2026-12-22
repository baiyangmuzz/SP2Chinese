"""更新当前词库统计，保留各版本发布时的历史数字。"""
import argparse
import re
from pathlib import Path

from dictlib import read_tsv

ROOT = Path(__file__).resolve().parents[1]


def replace_one(text, pattern, replacement):
    result, count = re.subn(pattern, lambda _: replacement, text)
    if count != 1:
        raise ValueError(f"词库统计字段应唯一，实际匹配 {count} 次：{pattern}")
    return result


def render():
    rows, _ = read_tsv(ROOT / "dictionary_zh_cn.tsv")
    kept = sum(key == value for key, value in rows)
    translated = len(rows) - kept
    counts = (len(rows), translated, kept)
    readme = ROOT / "README.md"
    mirror = ROOT / "docs/gitee-mirror-readme.md"
    site = ROOT / "site/index.html"
    md = replace_one(
        readme.read_text(encoding="utf-8"),
        r"[\d,]+ curated dictionary rows \([\d,]+ translated \+ [\d,]+ deliberately kept in English\)",
        f"{len(rows):,} curated dictionary rows ({translated:,} translated + {kept:,} deliberately kept in English)",
    )
    md = replace_one(md, r"(?m)^- \*\*词库条目\*\*：.*$",
                     f"- **词库条目**：{len(rows):,}（{translated:,} 条译文 + {kept:,} 条保留英文）")
    gitee = replace_one(mirror.read_text(encoding="utf-8"), r"共 [\d,]+ 条精选有效词条",
                        f"共 {len(rows):,} 条精选有效词条")
    html = site.read_text(encoding="utf-8")
    for label, number in zip(("词库总条目", "已翻译", "刻意保留英文"), counts):
        html = replace_one(html, rf"<b>[\d,]+</b><span>{label}</span>",
                           f"<b>{number:,}</b><span>{label}</span>")
    return {readme: md, mirror: gitee, site: html, ROOT / "docs/index.html": html}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check", action="store_true", help="只检查，不写入")
    args = parser.parse_args()
    stale = []
    for path, content in render().items():
        if path.read_text(encoding="utf-8") == content:
            continue
        stale.append(path.relative_to(ROOT))
        if not args.check:
            with path.open("w", encoding="utf-8", newline="\n") as stream:
                stream.write(content)
    if stale:
        print("需同步" if args.check else "已同步", *stale)
    else:
        print("词库统计与官网副本一致")
    return int(args.check and bool(stale))


if __name__ == "__main__":
    raise SystemExit(main())
