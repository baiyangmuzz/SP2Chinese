# -*- coding: utf-8 -*-
"""把汉化包打成单个自包含 exe 安装程序。

产物：SP2Chinese-Setup-v<版本>.exe
  - 双击即装：找游戏目录、备份旧版、写文件、SHA256 校验、注册表/Steam 库定位
  - 全原生 C#：不内嵌 PowerShell 脚本、不释放临时文件、不调用外部命令
  - 只用 .NET Framework 4.8（Windows 10/11 系统自带），体积约 1 MB

依赖：先有 dist/payload（由 dist/build_dist.py 生成）+ manifest.json。

用法：
    python dist/build_setup.py
"""
import base64
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import zipfile

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.environ.get("SP2_REPO") or os.path.dirname(HERE)
sys.path.insert(0, os.path.join(REPO, "tools"))
import dictlib

# 可覆盖来源，用于构建「旧版本测试包」：
#   SP2_REPO         仓库根目录（默认 dist/ 的上一级）
#   SP2_PAYLOAD_SRC  替换 payload 目录（默认 dist/payload）
#   SP2_MANIFEST_SRC 替换 manifest（默认 dist/manifest.json）
#   SP2_VERSION      强制版本号（默认从 Plugin.cs 读取）
#   SP2_OUT_SUFFIX   输出文件名后缀，避免覆盖正式包
PAYLOAD = os.environ.get("SP2_PAYLOAD_SRC") or os.path.join(HERE, "payload")
MANIFEST_SRC = os.environ.get("SP2_MANIFEST_SRC") or os.path.join(HERE, "manifest.json")
SETUP = os.path.join(HERE, "setup")
RESOURCES = os.path.join(SETUP, "resources")


def read_version():
    forced = os.environ.get("SP2_VERSION")
    if forced:
        return forced
    return dictlib.read_plugin_version(REPO)


def sha256(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def prepare_resources():
    if not os.path.isdir(PAYLOAD):
        raise SystemExit("缺少 dist/payload，请先运行 python dist/build_dist.py")

    if os.path.isdir(RESOURCES):
        shutil.rmtree(RESOURCES)
    os.makedirs(RESOURCES)

    # payload -> zip（级别 9：2.6MB 能压到约 0.9MB）
    zip_path = os.path.join(RESOURCES, "payload.zip")
    count = 0
    with zipfile.ZipFile(zip_path, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as z:
        for root, _, files in os.walk(PAYLOAD):
            for fn in files:
                full = os.path.join(root, fn)
                rel = os.path.relpath(full, PAYLOAD).replace("\\", "/")
                z.write(full, rel)
                count += 1

    # manifest 原样嵌入（安装器从中读哈希与版本，不再依赖外部文件）
    mf_src = MANIFEST_SRC
    if not os.path.isfile(mf_src):
        raise SystemExit("缺少 manifest：" + mf_src + "（请先运行 build_dist.py）")
    embedded = os.path.join(RESOURCES, "manifest.json")
    shutil.copy2(mf_src, embedded)

    # 给内嵌载荷清单附一份签名：exe 的 --selftest 会用它验证 C# 验签实现
    # （注意：内嵌清单为不含自身 setup 段的载荷清单；正式发布清单在 exe 构建完成后再次写入 setup 段并签名）。
    sig_out = os.path.join(RESOURCES, "manifest.json.sig")
    key = os.environ.get("SP2_SIGN_KEY") or os.path.join(REPO, "_keys", "manifest_private.pem")
    if os.path.isfile(key):
        import manifest_sig
        embedded_bytes = open(embedded, "rb").read()
        signature = manifest_sig.sign(embedded_bytes, key)
        sig_text = base64.b64encode(signature).decode("ascii") + "\n"
        if not manifest_sig.verify(embedded_bytes, sig_text):
            raise SystemExit("内嵌 manifest 签名自检失败")
        dictlib.atomic_write(sig_out, sig_text.encode("ascii"))
    else:
        open(sig_out, "w").close()
        print("签名         : 未找到私钥，内嵌 manifest 不签名（selftest 将跳过验签项）")

    raw = sum(os.path.getsize(os.path.join(root, f))
              for root, _, files in os.walk(PAYLOAD) for f in files)
    zsz = os.path.getsize(zip_path)
    print("payload      : %d 个文件, %.2f MB -> 压缩后 %.2f MB (%.0f%%)"
          % (count, raw / 1048576, zsz / 1048576, 100.0 * zsz / raw))
    return zip_path


def load_source_manifest():
    with open(MANIFEST_SRC, encoding="utf-8-sig") as f:
        return json.load(f)


def write_setup_block(final, version):
    """把安装器自身的版本/哈希/下载地址写进发布用的 manifest。"""
    if os.environ.get("SP2_MANIFEST_SRC") or os.environ.get("SP2_OUT_SUFFIX"):
        print("setup 段      : 测试构建，跳过（不写发布 manifest）")
        return None

    info = {
        "version": version,
        "sha256": sha256(final),
        "size": os.path.getsize(final),
        # Gitee 放前面：安装器自更新优先走国内镜像；GitHub 仅作兜底。
        "urlGitee": ("https://gitee.com/baiyangmuzz/sp2-chinese/releases/download/"
                     "v%s/SP2Chinese-Setup-v%s.exe" % (version, version)),
        "url": ("https://github.com/baiyangmuzz/SP2Chinese/releases/download/"
                "v%s/SP2Chinese-Setup-v%s.exe" % (version, version)),
    }

    for path in (os.path.join(REPO, "manifest.json"),
                 os.path.join(HERE, "manifest.json")):
        with open(path, encoding="utf-8-sig") as f:
            mf = json.load(f)
        mf["setup"] = info
        body = (json.dumps(mf, ensure_ascii=False, indent=2) + "\n").encode("utf-8")
        dictlib.atomic_write(path, body)
        print("setup 段      : 已写入 %s" % os.path.relpath(path, REPO))
    return info


def refresh_zip_manifest(version, expected_build):
    """把根 manifest（已带 setup 段）同步进匹配当前构建号的同版本 zip。"""
    import glob
    zips = sorted(glob.glob(os.path.join(REPO, "SP2Chinese-v%s-*.zip" % version)))
    matches = []
    for zpath in zips:
        with zipfile.ZipFile(zpath) as zin:
            names = [n for n in zin.namelist() if n == "manifest.json" or n.endswith("/manifest.json")]
            if not names:
                continue
            zmf = json.loads(zin.read(names[0]))
            if str(zmf.get("dictBuild")) == str(expected_build):
                matches.append(zpath)
    if not matches:
        return
    if len(matches) > 1:
        raise SystemExit("存在多个匹配当前构建号的同版本 zip，请先清理冗余包："
                         + ", ".join(os.path.basename(m) for m in matches))
    zpath = matches[0]
    with open(os.path.join(REPO, "manifest.json"), "rb") as f:
        root_manifest = f.read()

    tmp = zpath + ".tmp"
    try:
        with zipfile.ZipFile(zpath) as zin, \
             zipfile.ZipFile(tmp, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as zout:
            for item in zin.infolist():
                data = zin.read(item.filename)
                if item.filename == "manifest.json" or item.filename.endswith("/manifest.json"):
                    data = root_manifest
                zout.writestr(item, data)
        os.replace(tmp, zpath)
    finally:
        if os.path.exists(tmp):
            try:
                os.remove(tmp)
            except OSError:
                pass
    print("zip 同步      : %s" % os.path.basename(zpath))


def build():
    version = read_version()
    prepare_resources()
    mf = load_source_manifest()
    print("版本         : %s（词库 %s 条, build %s）"
          % (version, mf.get("dictRows"), mf.get("dictBuild")))

    print("正在编译……")
    cmd = ["dotnet", "build", os.path.join(SETUP, "SP2Chinese.Setup.csproj"),
           "-c", "Release", "--nologo", "-v", "minimal",
           "-p:Version=" + version, "-p:FileVersion=" + version + ".0"]
    r = subprocess.run(cmd, cwd=REPO, capture_output=True, text=True,
                       encoding="utf-8", errors="replace")
    if r.returncode != 0:
        for line in (r.stdout + r.stderr).splitlines():
            if "error" in line.lower():
                print("  " + line.strip())
        raise SystemExit("编译失败")

    built = None
    for root, _, files in os.walk(os.path.join(SETUP, "bin")):
        for fn in files:
            if fn.lower() == "sp2chinese-setup.exe":
                built = os.path.join(root, fn)
    if not built:
        raise SystemExit("编译产物里找不到 exe")

    suffix = os.environ.get("SP2_OUT_SUFFIX", "")
    final = os.path.join(REPO, "SP2Chinese-Setup-v%s%s.exe" % (version, suffix))
    if os.path.exists(final):
        try:
            os.remove(final)
        except OSError as exc:
            raise SystemExit("目标安装包被占用，请关闭占用进程后重试：%s (%s)" % (final, exc))
    shutil.copy2(built, final)

    size = os.path.getsize(final)
    print()
    print("输出         : %s" % os.path.basename(final))
    print("体积         : %.2f MB" % (size / 1048576))
    print("SHA256       : %s" % sha256(final))

    if os.environ.get("SP2_SKIP_SELFTEST") != "1":
        run_selftest(final)

    if os.environ.get("SP2_MANIFEST_SRC") or os.environ.get("SP2_OUT_SUFFIX"):
        print()
        print("测试构建：不写发布 manifest、不签名。")
        return 0

    write_setup_block(final, version)
    refresh_zip_manifest(version, mf.get("dictBuild"))
    sign_release()
    print()
    print("单个 exe 即完整安装包：原生实现，不释放脚本、不调用 PowerShell。")
    print()
    print("发布清单：")
    print("  1) exe 传到 Release v%s，文件名必须完全一致：%s"
          % (version, os.path.basename(final)))
    print("  2) 提交并推送 manifest.json 与 manifest.json.sig（安装器自动更新靠它们）")
    return 0


def run_selftest(final):
    """跑 exe 内置自测；失败即中止发布。日志写临时文件，只回显末尾几行。"""
    import tempfile
    log = os.path.join(tempfile.gettempdir(), "sp2setup-selftest.log")
    print()
    print("正在自测……")
    r = subprocess.run([final, "--selftest", log], capture_output=True, text=True,
                       encoding="utf-8", errors="replace")
    text = ""
    if os.path.isfile(log):
        try: text = open(log, encoding="utf-8").read()
        except OSError: pass
    lines = (text or r.stdout or r.stderr or "").strip().splitlines()
    for line in lines[-12:]:
        print("  " + line)
    if r.returncode != 0:
        raise SystemExit("自测失败（退出码 %d），发布包不可用" % r.returncode)


def sign_release():
    """给最终 manifest（含 setup 段）签名；私钥缺失时中止发布。"""
    if os.environ.get("SP2_SKIP_SIGN") == "1":
        print("签名         : 已跳过（SP2_SKIP_SIGN=1）")
        return
    print()
    print("正在签名……")
    r = subprocess.run([sys.executable, os.path.join(REPO, "tools", "sign_manifest.py")],
                       cwd=REPO)
    if r.returncode != 0:
        raise SystemExit("manifest 签名失败：发布包必须带 manifest.json.sig"
                         "（私钥缺失可设 SP2_SKIP_SIGN=1 仅本地构建）")


if __name__ == "__main__":
    sys.exit(build())
