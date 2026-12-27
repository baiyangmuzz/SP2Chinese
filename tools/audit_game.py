"""将本地游戏资源和属性定义送入 trtest，按场景核对实际匹配情况。"""
import argparse
from collections import Counter, defaultdict
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import xml.etree.ElementTree as ET

from check_dict import BINDING, EXAMPLE, line_layout, unescape
from dictlib import load_do_not_translate, read_tsv

ROOT = Path(__file__).resolve().parents[1]
DICTIONARY = ROOT / "dictionary_zh_cn.tsv"
RUNNER = ROOT / "test/bin/Release/trtest.dll"
PROTECTED = set(load_do_not_translate(str(ROOT / "dict")))
SYMBOLS = {
    "Toggle": {"AS-200", "AS-400", "AS-600", "ATV", "KPH", "m/s", "MPH", "TC", "VTOL",
               "Roboto", "Tractor", "Tractor2"},
    "DisplayName": {"Roboto"},
    "Output": {"N1", "N2"},
    "Option": {"FXAA", "MSAA 4x", "MSAA 8x", "MSAA x2", "SMAA"},
    "UI.text": {"P", "AGL", "N", "E", "S", "W", "VS", "X", "Y", "Z", "s", "L", "C", "IN"},
    "UI.title": {"TEMP"},
}


def render_xml(value):
    value = value.replace(r"\n", "\n")
    value = re.sub(r"\[(/?(?:i|color|link)(?:=[^\]]+)?)\]", r"<\1>", value)
    return value.replace("@ColorPrimaryLight", "#306BBE").replace("@ColorSuccess", "#28a745")


def xml_terms(game):
    import UnityPy

    with (game / "SimplePlanes 2_Data/resources.assets").open("rb") as stream:
        environment = UnityPy.load(stream)
        for obj in environment.objects:
            if obj.type.name != "TextAsset":
                continue
            asset = obj.read()
            name, data = asset.m_Name, asset.m_Script
            if not data.lstrip("\ufeff \r\n\t").startswith("<"):
                continue
            root = ET.fromstring(data)
            if root.tag == "Aircraft":
                for node in root.iter("Instructions"):
                    yield "Instructions", name, node.text
            elif root.tag == "DesignerParts":
                for part in root.iter("DesignerPart"):
                    for field in ("name", "description"):
                        yield "Part." + field, "PartList", part.get(field)
            elif root.tag == "Xml":
                for node in root.iter():
                    for field in ("title", "text", "tooltip", "placeholderText"):
                        value = node.get(field)
                        if value:
                            yield "UI." + field, name, render_xml(value)
                    if node.tag == "Text" and node.text:
                        yield "UI.text", name, render_xml(node.text)


def collect(game):
    shell = shutil.which("pwsh") or shutil.which("powershell")
    if not shell:
        raise RuntimeError("未找到 pwsh 或 powershell 可执行文件")
    attributes = subprocess.check_output([
        shell, "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
        str(ROOT / "tools/read_game_attributes.ps1"), str(game)
    ])
    terms = {tuple(row) for row in json.loads(attributes)}
    terms.update(row for row in xml_terms(game) if row[2] and re.search("[a-zA-Z]", row[2]))
    required = {"Part.name", "Part.description", "Instructions", "UI.text", "UI.tooltip",
                "Header", "Label", "Tooltip", "Toggle", "Output", "Category", "Option", "DisplayName"}
    missing = required - {row[0] for row in terms}
    if missing:
        raise ValueError("缺少资源类别，请检查游戏格式或路径：" + ", ".join(sorted(missing)))
    return sorted(terms)


def samples(source):
    if re.fullmatch(r"@[A-Za-z0-9_]+", source):
        return []
    if "@side" in source:
        return [source.replace("@side", side) for side in ("Top", "Bottom", "Left", "Right")]
    return [re.sub(r"@ag[12]\b", str(n), source) for n in (1, 8)] if "@ag" in source else [source]


RICH_TEXT = re.compile(r"</?[a-zA-Z][^<>\r\n]*>")
PERCENT = re.compile(r"[-+]?\d+(?:\.\d+)?(?=\s*%)")
ENGLISH_PHRASE = re.compile(r"\b[A-Za-z]{3,}(?: [A-Za-z]{3,}){2,}\b")


def inspect_translation(group, source, output):
    if not re.search(r"[\u3400-\u9fff]", output):
        return "未译"
    if RICH_TEXT.findall(source) != RICH_TEXT.findall(output):
        return "富文本标签或链接变化"
    if Counter(BINDING.findall(source)) != Counter(BINDING.findall(output)):
        return "按键标识变化"
    if Counter(PERCENT.findall(source)) != Counter(PERCENT.findall(output)):
        return "百分比变化"
    if line_layout(source.replace("\n", r"\n")) != line_layout(output.replace("\n", r"\n")):
        return "排版变化"
    if group == "Instructions":
        name = source.strip().splitlines()[0].strip()
        if "\nBy:" in source and output.strip().splitlines()[0].strip() != name:
            return "载具名变化"
        output = output.replace(name, "")
    if "Example " in source and EXAMPLE.findall(source) != EXAMPLE.findall(output):
        return "表达式变化"
    if ENGLISH_PHRASE.search(RICH_TEXT.sub("", output)):
        return "需复核连续英文"
    return ""


def evaluate(terms):
    requests = [(scope, sample) for _, scope, source in terms for sample in samples(source)]
    result = subprocess.run(["dotnet", str(RUNNER), str(DICTIONARY), "--batch"],
                            input=json.dumps(requests).encode(), stdout=subprocess.PIPE, check=True)
    translations = dict(zip(requests, json.loads(result.stdout), strict=True))
    rows = defaultdict(dict)
    failed = False
    for group, scope, source in terms:
        probes = samples(source)
        outputs = [translations[scope, text] for text in probes]
        protected = (source in SYMBOLS.get(group, set())
                     or (scope == "DefaultMfdUI" and ("{craft." in source or "{-craft." in source
                                                      or "@(Newline)" in source))
                     or (group in {"Part.name", "UI.text"} and source in PROTECTED))
        reasons = set()
        if not probes:
            status = "变量"
        elif protected:
            status = "保留"
            if outputs != probes:
                reasons.add("保护项被改写")
        else:
            status = "中文"
            reasons = {inspect_translation(group, src, out) for src, out in zip(probes, outputs)} - {""}
        if reasons:
            status = "异常"
            print(f"{status} {group} / {scope} {sorted(reasons)} {source[:70]!r}")
            failed = True
        previous = rows[group].get(source)
        rows[group][source] = "异常" if previous == "异常" else status

    for group, entries in sorted(rows.items()):
        counts = Counter(entries.values())
        print(f"{group:20} 共 {len(entries):3}  中文 {counts['中文']:3}  保留 {counts['保留']:2}"
              f"  变量 {counts['变量']:2}  异常 {counts['异常']:2}")

    craft = ROOT / "dict/new22_craft_instructions_zh_cn.tsv"
    recorded = {unescape(k) for k, _ in read_tsv(craft)[0]}
    current = set(rows["Instructions"])
    for title, keys in (("新增或变更", current - recorded), ("旧版或失效", recorded - current)):
        for key in sorted(keys):
            print(f"载具说明{title} {key.strip().splitlines()[0]}")
    return not failed and recorded == current


def compare(terms, baseline):
    snapshot = defaultdict(dict)
    for group, scope, source in terms:
        digest = hashlib.sha256(source.encode()).hexdigest()
        snapshot[f"{group}/{scope}"][digest] = source.strip().splitlines()[0][:48]
    if not baseline.exists():
        return snapshot
    previous = json.loads(baseline.read_text("utf-8"))
    for section in sorted(set(snapshot) | set(previous)):
        old, new = previous.get(section, {}), snapshot.get(section, {})
        for title, difference in (("新增或改写", new.keys() - old.keys()), ("移除或改写", old.keys() - new.keys())):
            for digest in sorted(difference):
                print(section, title, new.get(digest) or old.get(digest))
    return snapshot


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--game", type=Path, default=os.getenv("SP2_GAME_DIR"),
                        required=not os.getenv("SP2_GAME_DIR"))
    parser.add_argument("--baseline", type=Path, help="本地游戏文本快照，供版本间比对")
    parser.add_argument("--save-baseline", action="store_true", help="校验通过后保存或更新快照")
    args = parser.parse_args()
    if args.save_baseline and not args.baseline:
        parser.error("--save-baseline 需要 --baseline")
    if args.baseline and not args.save_baseline and not args.baseline.is_file():
        parser.error("找不到快照，首次生成请使用 --save-baseline")
    terms = collect(args.game)
    if args.baseline:
        snapshot = compare(terms, args.baseline)
    if not evaluate(terms):
        return 1
    if args.save_baseline:
        args.baseline.write_text(json.dumps(snapshot, ensure_ascii=False, sort_keys=True, indent=2),
                                 encoding="utf-8")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
