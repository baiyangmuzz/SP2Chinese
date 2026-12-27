"""SP2Chinese.QA unattended local acceptance and replay."""
import argparse
from collections import Counter
import contextlib
import hashlib
import io
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import time
import uuid

import audit_game
from qa_visual import analyse, PAGES

ROOT = audit_game.ROOT
OUTPUT = ROOT / ".qa"
DEFAULT = Path(os.getenv("SP2_GAME_DIR", r"D:\steam\steamapps\common\SimplePlanes 2"))


def command(*args):
    return subprocess.run(args, cwd=ROOT, check=True, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                          encoding="utf8", errors="replace").stdout


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def prepare(game):
    for project in ("test/trtest.csproj", "SP2Chinese.csproj", "qa/SP2Chinese.QA.csproj"):
        command("dotnet", "build", project, "-c", "Release", f"-p:GameDir={game}")
    return {
        "SP2Chinese/SP2Chinese.dll": ROOT / "bin/Release/SP2Chinese.dll",
        "SP2Chinese/dictionary_zh_cn.tsv": audit_game.DICTIONARY,
        "SP2Chinese.QA/SP2Chinese.QA.dll": ROOT / "qa/bin/Release/netstandard2.1/SP2Chinese.QA.dll"
    }


def launch(game, files):
    plugins = game / "BepInEx/plugins"
    if "SimplePlanes 2.exe" in command("tasklist", "/FI", "IMAGENAME eq SimplePlanes 2.exe", "/FO", "CSV"):
        raise RuntimeError("请先退出正在运行的游戏，QA 不会结束现有进程")
    for name, path in files.items():
        if not name.startswith("SP2Chinese.QA/") and sha(plugins / name) != sha(path):
            raise RuntimeError("安装内容与本次源码构建不一致，请先部署候选版本 " + name)
    root = game / "BepInEx/SP2Chinese.QA"
    root.mkdir(exist_ok=True)
    run = root / uuid.uuid4().hex
    target = plugins / "SP2Chinese.QA/SP2Chinese.QA.dll"
    target.parent.mkdir(exist_ok=True)
    shutil.copy2(files["SP2Chinese.QA/SP2Chinese.QA.dll"], target)
    marker = root / "request"
    if marker.exists() and (time.time() - marker.stat().st_mtime) > 600:
        marker.unlink()
    with marker.open("x", encoding="ascii") as stream:
        stream.write(run.name)
    print("QA", run, flush=True)
    try:
        proc = subprocess.Popen([game / "SimplePlanes 2.exe"], cwd=game)
        until = time.monotonic() + 600
        while not (run / "result.txt").exists():
            if proc.poll() is not None:
                raise RuntimeError(f"游戏进程提前退出（exit={proc.returncode}），未生成 QA 结果")
            if time.monotonic() > until:
                raise TimeoutError("未收到完成标记")
            time.sleep(1)
    except BaseException:
        if run.is_dir():
            (run / "stop").touch()
        raise
    finally:
        if marker.exists() and marker.read_text().strip() == run.name:
            marker.unlink()
    return run


def static(game, output):
    logs = []
    python = [sys.executable, "-B", "-X", "utf8"]
    logs.append(command(*python, "tools/verify_dict.py"))
    logs.append(command(*python, "tools/check_dict.py", "--no-manifest"))
    for flags in ([], ["--format"], ["--context"], ["--reload"]):
        logs.append(command("dotnet", audit_game.RUNNER, audit_game.DICTIONARY, *flags))
    terms = audit_game.collect(game)
    baseline = OUTPUT / "resources.json"
    out = io.StringIO()
    with contextlib.redirect_stdout(out):
        snapshot = audit_game.compare(terms, baseline)
        ok = audit_game.evaluate(terms)
    logs.append(out.getvalue())
    (output / "static.txt").write_text("\n".join(logs), "utf8")
    if ok:
        baseline.write_text(json.dumps(snapshot, ensure_ascii=False, sort_keys=True), "utf8")
    rules = [row.split("\t") for row in (ROOT / "qa/terms.tsv").read_text("utf8").splitlines()]
    requests = [[scope, term] for scope, term, _ in rules]
    actual = json.loads(subprocess.check_output(["dotnet", audit_game.RUNNER, audit_game.DICTIONARY, "--batch"],
                                                input=json.dumps(requests).encode()))
    bad = [row + [value] for row, value in zip(rules, actual, strict=True) if row[2] != value]
    return dict(resources=len(terms), groups=dict(Counter(t[0] for t in terms)), valid=ok, rules=len(rules),
                errors=bad, dictionary_sha256=sha(audit_game.DICTIONARY))


def report(run, output, result):
    coverage, issues = analyse(run, output, audit_game.PROTECTED | {"Gravy Mod Menu"})
    categories = (run / "categories.txt").read_text("utf-8-sig").splitlines() if (run / "categories.txt").exists() else []
    expected = PAGES | {f"parts-{i}" for i in range(len(categories))}
    missing = sorted(expected - coverage.keys())
    if not categories:
        missing.append("parts-*")
    missing.extend(sorted(p.stem for p in run.glob("*-scroll*.json") if p.stem not in coverage))
    status = (run / "result.txt").read_text("utf8").strip() if (run / "result.txt").exists() else "incomplete"
    counts = Counter(item["kind"] for flags in issues.values() for item in flags)
    log = run / "runtime-errors.txt"
    diagnostics = log.read_text("utf8") if log.is_file() else ""
    localization = status == "OK" and result["valid"] and not (missing or counts or result["errors"])
    passed = localization and not diagnostics
    summary = dict(passed=passed, localization=localization, runtime=status, diagnostics=diagnostics,
                   static=result, coverage=coverage, missing=missing,
                   categories=categories, issues=issues, evidence=str(run))
    baseline = OUTPUT / "last.json"
    keys = sorted({(page, item["kind"], item["text"]) for page, flags in issues.items() for item in flags})
    previous = {tuple(row) for row in json.loads(baseline.read_text("utf8"))} if baseline.exists() else set()
    summary["new"] = sorted(set(keys) - previous)
    summary["resolved"] = sorted(row for row in previous - set(keys) if row[0] in coverage)
    if status == "OK" and not missing and not diagnostics:
        baseline.write_text(json.dumps(keys, ensure_ascii=False), "utf8")
    (output / "report.json").write_text(json.dumps(summary, ensure_ascii=False, indent=2), "utf8")
    lines = ["# SP2Chinese.QA", "", "通过" if passed else "未通过或待复核", "",
             f"资源 {result['resources']} 条，术语 {result['rules']} 组，实机 {len(coverage)} 帧。",
             f"路线 {len(expected.intersection(coverage))}/{len(expected)}，未覆盖项为 {', '.join(missing) or '无'}。",
             f"新增候选 {len(summary['new'])}，同页未再出现 {len(summary['resolved'])}。", "",
             "[静态检查](static.txt) · [结构化报告](report.json)", "",
             "范围仅含测试路线，联机、玩家输入和未触发的弹窗不在通过结论内。", ""]
    lines.append("汉化规则通过。" if localization else "汉化检查未通过或覆盖不足。")
    if status != "OK" or diagnostics:
        lines.extend(["## 运行异常", "", "~~~", diagnostics if status == "OK" else status + "\n" + diagnostics, "~~~", ""])
    for scope, source, expected_value, actual in result["errors"]:
        lines.append(f"- {scope} 中的 {source} 应为 {expected_value}，实际为 {actual}")
    for page, flags in issues.items():
        lines.append(f"## [{page}]({page}.png)")
        for item in flags:
            lines.append("- " + item["kind"] + " " + repr(item["text"]) + " " + item["detail"])
    lines.extend(["", "## 采集明细", "", "| 画面 | 实际尺寸 | 前景文本控件 |", "| --- | --- | --- |"])
    for name, (w, h, count) in coverage.items():
        href = (run / (name + ".png")).as_uri()
        lines.append(f"| [{name}]({href}) | {w} × {h} | {count} |")
    (output / "report.md").write_text("\n".join(lines) + "\n", "utf8")
    print(output / "report.md", "PASS" if passed else "FAIL", len(coverage), missing, counts)
    return 0 if passed else 1


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--game", type=Path, default=DEFAULT)
    parser.add_argument("--replay", type=Path, help="已有的 QA 采集目录")
    args = parser.parse_args()
    game = args.game.resolve()
    files = prepare(game)
    output = OUTPUT / uuid.uuid4().hex
    output.mkdir(parents=True)
    result = static(game, output)
    run = args.replay.resolve() if args.replay else launch(game, files)
    return report(run, output, result)


if __name__ == "__main__":
    try:
        sys.exit(main())
    except subprocess.CalledProcessError as exc:
        print(exc.output)
        raise
