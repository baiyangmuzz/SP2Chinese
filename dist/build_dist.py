# -*- coding: utf-8 -*-
"""Build the distributable package for the SP2 Chinese mod.

Layout produced:
    SP2Chinese-vX.Y.Z-YYYYMMDD/
        SP2汉化.bat
        install.ps1
        Gui.ps1
        安装说明.txt
        payload/ ...        <- what actually gets copied into the game folder

Run:  python build_dist.py
"""
import hashlib
import json
import os
import re
import shutil
import sys
import zipfile
from datetime import datetime

# 路径可用环境变量覆盖，不再绑死作者本机：
#   SP2_REPO        仓库根目录（默认 = 本文件所在 dist/ 的上一级）
#   SP2_GAME_DIR    游戏安装目录（默认 D:\steam\...\SimplePlanes 2）
SRC = os.path.dirname(os.path.abspath(__file__))
DIST_ROOT = os.environ.get("SP2_REPO") or os.path.dirname(SRC)
sys.path.insert(0, os.path.join(DIST_ROOT, "tools"))
import dictlib
GAME = os.environ.get("SP2_GAME_DIR") or r"D:\steam\steamapps\common\SimplePlanes 2"
PAYLOAD = os.path.join(SRC, "payload")
BEP_SRC = os.path.join(GAME, "BepInEx")
PLUG_SRC = os.path.join(BEP_SRC, "plugins", "SP2Chinese")
ROOT_DICT = os.path.join(DIST_ROOT, "dictionary_zh_cn.tsv")

# 随包分发的 BepInEx 5.4.23.2 / UnityDoorstop 4.3.0 运行时锁定哈希，
# 防止构建机游戏目录内的运行时缺失或被第三方 Mod 篡改后静默打包。
BEPINEX_SHA256 = {
    ".doorstop_version": "2744735fee2ee237e29f592f88ab669dc8d478fca31e6da4caf9a4a1b3abb7f1",
    "doorstop_config.ini": "4d5c6dfa0f771c6a5b1b0c559aca0bd0ece7d08b08fff894708dc3b73ce73cfc",
    "winhttp.dll": "d3b62f4c9c3e2196ef82603c52d6b98c043a0d6c125c081fd33d7ca3798b41b8",
    "BepInEx/core/0Harmony.dll": "1a21cc03424fc82c3dd1346905d16494536b9595ae4162228d99fb7c285c1031",
    "BepInEx/core/0Harmony20.dll": "d256c5373692a184018f171144712460ced1a6f01562fde26e742b077b36cbd6",
    "BepInEx/core/BepInEx.dll": "c65b42034bc8ffb9f0b336e416dc3884e3f99fc5a5a89eb1f2ff7868412322cd",
    "BepInEx/core/BepInEx.Harmony.dll": "d0739c4a13f369094cb164c205ee4cca5392bdd7241b9f242ee13f0d4c0b1856",
    "BepInEx/core/BepInEx.Preloader.dll": "116f8b879b1b87566f5ce30106fc5d5718da69d3870315d184a4460379a765c7",
    "BepInEx/core/HarmonyXInterop.dll": "4d6175fa6dfee743423380f62fb5cc7f1811b469748538bd1b974ded34f3f907",
    "BepInEx/core/Mono.Cecil.dll": "7ae470288fff4a402899c254d0a76cefef55877f5c54f96e83c797cc5bb6e2f6",
    "BepInEx/core/Mono.Cecil.Mdb.dll": "5896d1898f616701fff18f3b2c71e6b844d2390ef9f41e1c5fccce8cb27c698e",
    "BepInEx/core/Mono.Cecil.Pdb.dll": "174db44a067f58561510af746f3caeb032037762c57a31c8d9ee32db25174984",
    "BepInEx/core/Mono.Cecil.Rocks.dll": "54ac539fb5ddc8b44c0e9acd0fcb7324f89d1a072edf8ebc1b06dd691e3d3927",
    "BepInEx/core/MonoMod.RuntimeDetour.dll": "40e49bb314391cd7bddc2644f8553eeba92c194b940836b103df16955c464e0c",
    "BepInEx/core/MonoMod.Utils.dll": "9d1495f147ac93c4f81f84538c1a326e8f8a6aefc78d6289d798f3ce1162c5e9",
}


def read_version():
    return dictlib.read_plugin_version(DIST_ROOT)


def merged_dictionary():
    """Rebuild the runtime dictionary bytes in memory from dict/ batches."""
    merged, _origin, conflicts = dictlib.merge_batches(os.path.join(DIST_ROOT, "dict"))
    if conflicts:
        raise SystemExit("cross-batch key conflict(s): " +
                         ", ".join("%r (%s -> %s)" % (c[0], c[1], c[2])
                                   for c in conflicts[:5]))
    data = ("\n".join(k + "\t" + v for k, v in merged.items()) + "\n").encode("utf-8")
    return data, len(merged)


def load_payload(dict_data, version):
    if os.path.isdir(PAYLOAD):
        shutil.rmtree(PAYLOAD)
    os.makedirs(PAYLOAD)

    # --- BepInEx runtime（按固定清单拷贝并核对 SHA256，防缺文件或被污染）---
    for rel, expected_sha in BEPINEX_SHA256.items():
        src = os.path.join(GAME, rel.replace("/", os.sep))
        if not os.path.isfile(src):
            raise SystemExit("missing required BepInEx runtime file: " + src)
        actual_sha = sha256_of(src)
        if actual_sha != expected_sha:
            raise SystemExit(
                "BepInEx runtime hash mismatch for %s (%s != %s)"
                % (rel, actual_sha[:12], expected_sha[:12])
            )
        dst = os.path.join(PAYLOAD, rel.replace("/", os.sep))
        os.makedirs(os.path.dirname(dst), exist_ok=True)
        shutil.copy2(src, dst)

    # --- the mod itself ---
    plug_dst = os.path.join(PAYLOAD, "BepInEx", "plugins", "SP2Chinese")
    os.makedirs(plug_dst)

    # 发布构建强制使用本次编译出的 DLL（不再按 mtime 与游戏目录里的旧副本二选一）。
    built_dll = os.path.join(DIST_ROOT, "bin", "Release", "SP2Chinese.dll")
    if not os.path.isfile(built_dll):
        raise SystemExit("missing " + built_dll + " — run `dotnet build -c Release` first")
    shutil.copy2(built_dll, plug_dst)
    print("dll          : bin/Release (%s)" %
          datetime.fromtimestamp(os.path.getmtime(built_dll)).strftime("%Y-%m-%d %H:%M"))

    # 字典与根文件同源：直接用 merged_dictionary() 的字节，不从游戏目录拷。
    with open(os.path.join(plug_dst, "dictionary_zh_cn.tsv"), "wb") as f:
        f.write(dict_data)
    print("dictionary   : %d bytes (from dict/ batches)" % len(dict_data))

    for notice in ("THIRD-PARTY-NOTICES.md", "LICENSE-LGPL-2.1.txt"):
        src_notice = os.path.join(DIST_ROOT, notice)
        if not os.path.isfile(src_notice):
            raise SystemExit("missing " + src_notice)
        shutil.copy2(src_notice, plug_dst)

    with open(os.path.join(PAYLOAD, "VERSION.txt"), "w", encoding="ascii", newline="\n") as f:
        f.write(version + "\n")

    return plug_dst


def readme_text(version, rows):
    return r"""SimplePlanes 2 简体中文汉化 v{ver}
================================================================

这是给 SimplePlanes 2 使用的中文界面补丁，基于 BepInEx 运行。
覆盖范围：菜单、设置、设计师属性与提示、部件列表、气象设置、
挑战描述、驾驶舱仪表提示等（共 {rows} 条译文）。


【推荐：用 exe 安装器】
----------------------------------------------------------------
到 Releases 页面下载 SP2Chinese-Setup-v{ver}.exe，双击运行，
点「开始安装」即可。它会自动找游戏目录、自动校验、支持一键回滚。

下面这份 zip 是给需要脚本化 / CI 批量部署的人用的。


【用这个 zip 怎么装】
----------------------------------------------------------------
1. 先完全退出游戏（任务栏里也不能留）
2. 双击「SP2汉化.bat」
3. 弹出管理员授权时点「是」

也可以命令行无人值守：

    SP2汉化.bat -Silent -Yes     装完不弹任何窗口
    SP2汉化.bat -Uninstall       卸载


【怎么确认生效】
----------------------------------------------------------------
启动游戏，原本是英文的地方变成中文，就说明装好了。


【首次进游戏还是英文】
----------------------------------------------------------------
1. 确认是从 Steam 正常启动，不要用别的快捷方式
2. 完全退出游戏（不是最小化）再重新打开
3. 打开游戏目录下的 BepInEx\LogOutput.log，搜索 "SP2 chinese"
   找得到 -> 插件在跑，可能是字典没读到
   找不到 -> 插件没被加载，BepInEx 没装好，重新跑一遍安装


【怎么更新】
----------------------------------------------------------------
直接用新版本覆盖安装，不用先卸载。
旧版会自动挪到 BepInEx\_mod_backups\ 备份，不会弄丢。
词库支持游戏内热更新，平时不需要重装。


【怎么卸载】
----------------------------------------------------------------
双击「SP2汉化.bat」选卸载，或运行 exe 安装器点「卸载汉化」。
它只会把汉化插件目录移走（改名备份，不删除），
BepInEx 本体和其他模组不受影响。


【常见问题】
----------------------------------------------------------------
Q: 会覆盖我的载具吗？
A: 不会。只写游戏目录下的 BepInEx 和 plugins\SP2Chinese，
   存档（LocalLow\Jundroo）完全不碰。

Q: 我装了别的模组，会冲突吗？
A: 不会。检测到已有 BepInEx 时不会改动它的 core，
   只更新 plugins\SP2Chinese 这一个目录，旧版会改名备份。

Q: 游戏更新后还能用吗？
A: 多数情况可以直接用。游戏大更新导致部分文本对不上时，
   等新版词库或插件即可。

Q: 游戏打不开了 / 卡在启动画面？
A: 先卸载汉化看是否恢复，再把 BepInEx\LogOutput.log 发给群主。
   多半是 BepInEx 版本和游戏不匹配。

Q: 为什么有些英文没翻？
A: 涂装名、跑道编号、载具名、挑战名这些是专有名词，
   刻意保留原文，方便和社区对得上。


【校验】
----------------------------------------------------------------
每个文件的 SHA256 见包内 manifest.json。
如果校验对不上，说明包不完整，请重新下载。


版本信息
----------------------------------------------------------------
汉化版本    v{ver}
词条数      {rows} 条
开源地址    https://github.com/baiyangmuzz/SP2Chinese
交流群      QQ 1128992783

本软件开源免费。如果有人在任何平台向你收费，那不是我们。
""".format(ver=version, rows=rows)


def sha256_of(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def build_manifest(version, rows, build):
    """File-by-file hashes so the installer can verify an install and the plugin can
    decide purely from content whether its dictionary is stale (no version guessing)."""
    files = {}
    for root, _, names in os.walk(PAYLOAD):
        for fn in names:
            full = os.path.join(root, fn)
            rel = os.path.relpath(full, PAYLOAD).replace("\\", "/")
            # VERSION.txt 供 PowerShell 备选脚本读取版本，不写入游戏目录。
            if rel in ("manifest.json", "VERSION.txt"):
                continue
            files[rel] = {"sha256": sha256_of(full), "size": os.path.getsize(full)}

    dict_rel = "BepInEx/plugins/SP2Chinese/dictionary_zh_cn.tsv"
    dict_sha = files.get(dict_rel, {}).get("sha256", "")
    repo = "https://github.com/baiyangmuzz/SP2Chinese"

    return {
        "modVersion": version,
        # Content hash, not a date: unchanged dictionary => identical id => nobody re-downloads.
        "dictVersion": dict_sha[:12],
        "dictBuild": build,
        "dictRows": rows,
        "dictSha256": dict_sha,
        "generatedAt": datetime.now().astimezone().isoformat(timespec="seconds"),
        "author": "白杨木",
        "qqGroup": "1128992783",
        "repository": repo,
        "files": files,
        "update": {
            "dictionary": "https://raw.githubusercontent.com/baiyangmuzz/SP2Chinese/main/dictionary_zh_cn.tsv",
            "dictionaryGitee": "https://gitee.com/baiyangmuzz/sp2-chinese/raw/master/dictionary_zh_cn.tsv",
            "release": repo + "/releases/latest",
        },
    }


def write_dict_build(build):
    """把构建号写到发行 payload 字典旁边：插件与安装器据此判断本地是否已经比线上新。"""
    target = os.path.join(PAYLOAD, "BepInEx", "plugins", "SP2Chinese", "dict.build")
    os.makedirs(os.path.dirname(target), exist_ok=True)
    with open(target, "w", encoding="utf-8", newline="\n") as f:
        f.write(str(build) + "\n")


def main():
    version = read_version()
    manifest_path = os.path.join(DIST_ROOT, "manifest.json")
    previous = None
    prev_sha = None
    if os.path.isfile(manifest_path):
        with open(manifest_path, encoding="utf-8-sig") as stream:
            prev_mf = json.load(stream)
            previous = prev_mf.get("dictBuild")
            prev_sha = prev_mf.get("dictSha256")
    dict_data, rows = merged_dictionary()
    dict_sha = hashlib.sha256(dict_data).hexdigest()
    # 词库字节未变化时复用上次 dictBuild，避免纯代码发版触发线上客户端重复下载相同词库。
    if previous is not None and prev_sha == dict_sha:
        build = previous
    else:
        build = dictlib.next_build(previous)
    plug_dst = load_payload(dict_data, version)

    dict_path = os.path.join(plug_dst, "dictionary_zh_cn.tsv")
    chars = set()
    with open(dict_path, encoding="utf-8") as f:
        for line in f:
            i = line.find("\t")
            if i > 0:
                chars.update(c for c in line[i + 1:] if ord(c) > 127)

    # 分发文件名仅使用 ASCII，避免部分托管平台破坏非 ASCII 附件名。
    name = "SP2Chinese-v%s-%s" % (version, datetime.now().strftime("%Y%m%d"))
    stage = os.path.join(DIST_ROOT, "_stage", name)
    if os.path.isdir(os.path.dirname(stage)):
        shutil.rmtree(os.path.dirname(stage))
    os.makedirs(stage)

    # PowerShell 5.1 需要 UTF-8 BOM 才能正确识别中文；只校验源文件并按 CRLF+BOM 写入 stage，不原地改写源码。
    for f in ("SP2汉化.bat",):
        shutil.copy2(os.path.join(SRC, f), stage)
    for f in ("THIRD-PARTY-NOTICES.md", "LICENSE-LGPL-2.1.txt"):
        shutil.copy2(os.path.join(DIST_ROOT, f), stage)
    for f in ("install.ps1", "Gui.ps1"):
        src_ps = os.path.join(SRC, f)
        if not os.path.isfile(src_ps):
            raise SystemExit("missing GUI script: " + src_ps)
        raw_ps = open(src_ps, "rb").read()
        if not raw_ps.startswith(b"\xef\xbb\xbf"):
            raise SystemExit("source script missing UTF-8 BOM: " + src_ps)
        text = raw_ps.decode("utf-8-sig")
        dst = os.path.join(stage, f)
        with open(dst, "w", encoding="utf-8-sig", newline="\r\n") as out:
            out.write(text)
    with open(os.path.join(stage, "安装说明.txt"), "w",
              encoding="utf-8-sig", newline="\r\n") as out:
        out.write(readme_text(version, rows))

    # 构建号必须先写进 PAYLOAD，再整体拷到 stage，否则安装包里不会有这个文件，
    # 安装器读不到本地 build 就会误判"本地是旧版"而去拉线上旧词库。
    write_dict_build(build)
    shutil.copytree(PAYLOAD, os.path.join(stage, "payload"))

    # --- manifest: lets the installer verify files and lets the plugin self-update ---
    manifest = build_manifest(version, rows, build)
    manifest_bytes = (json.dumps(manifest, ensure_ascii=False, indent=2) + "\n").encode("utf-8")

    # 全部暂存校验就绪后再原子落盘根词库与三处 manifest，避免半途失败留下撕裂状态。
    dictlib.atomic_write(ROOT_DICT, dict_data)
    for target in (
        os.path.join(stage, "manifest.json"),
        os.path.join(SRC, "manifest.json"),
        os.path.join(DIST_ROOT, "manifest.json"),
    ):
        dictlib.atomic_write(target, manifest_bytes)

    zip_path = os.path.join(DIST_ROOT, name + ".zip")
    try:
        write_zip(zip_path, stage)
    except PermissionError as exc:
        raise SystemExit("无法写入 %s（文件被占用，请关闭占用进程后重试）：%s" % (zip_path, exc))

    size = os.path.getsize(zip_path) / 1024 / 1024
    print("version      : %s" % version)
    print("dictionary   : %d rows, %d unique CJK chars" % (rows, len(chars)))
    print("zip          : %s (%.2f MB)" % (zip_path, size))


def write_zip(zip_path, stage):
    with zipfile.ZipFile(zip_path, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as z:
        for root, _, files in os.walk(stage):
            for fn in files:
                full = os.path.join(root, fn)
                rel = os.path.relpath(full, os.path.dirname(stage))
                z.write(full, rel)


if __name__ == "__main__":
    main()
