# -*- coding: utf-8 -*-
"""发布产物与 manifest 一致性检查。

校验模式：
  1. 默认（本地发布门控，fail-closed）：
     核对静态清单 + dist/payload 全量哈希/大小/未列出文件/dict.build + 本地 zip + setup exe。
     缺少任意产物直接失败。
  2. --manifest-only（push / PR CI）：
     仅核对仓库内静态一致性（签名、三端公钥、版本号、根字典哈希/行数、URL 白名单）。
  3. --release-dir <dir>（Release 发布后 CI）：
     核对静态清单 + <dir> 内的 setup exe（SHA256/大小）与发布 zip 内全量 payload。

  4. --dictionary-only REF：与上一份已签名清单比较，验证独立词库更新。

Exit 0 = 一致，1 = 不一致。
"""
import argparse
import glob
import hashlib
import json
import os
import re
import subprocess
import sys
import urllib.parse
import zipfile

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.join(ROOT, "tools"))
import dictlib
import manifest_sig

MANIFEST = os.path.join(ROOT, "manifest.json")
SIG = MANIFEST + ".sig"
DICT = os.path.join(ROOT, "dictionary_zh_cn.tsv")
PAYLOAD = os.path.join(ROOT, "dist", "payload")
BUILD_REL = "BepInEx/plugins/SP2Chinese/dict.build"
DICT_REL = "BepInEx/plugins/SP2Chinese/dictionary_zh_cn.tsv"
PLUGIN_CS = os.path.join(ROOT, "src", "Plugin.cs")
PLUGIN_CSPROJ = os.path.join(ROOT, "SP2Chinese.csproj")
README = os.path.join(ROOT, "README.md")
SETUP_CSPROJ = os.path.join(ROOT, "dist", "setup", "SP2Chinese.Setup.csproj")
SETUP_APP_MANIFEST = os.path.join(ROOT, "dist", "setup", "app.manifest")
INSTALL_PS1 = os.path.join(ROOT, "dist", "install.ps1")

# 随包分发但不写入游戏目录的辅助文件，不列入 manifest.files。
PAYLOAD_EXTRA_OK = {
    "VERSION.txt", "manifest.json",
}


def is_allowed_repo_url(url, kind):
    """用 urlparse 严格校验 scheme + host + 仓库路径前缀，拒绝 UserInfo/Query/Fragment 与路径穿越。"""
    if not url:
        return False
    low = url.lower()
    if ".." in url or "\\" in url or "%2e" in low or "%5c" in low:
        return False
    u = urllib.parse.urlparse(url)
    if u.scheme != "https" or not u.hostname:
        return False
    if u.username or u.password or u.query or u.fragment:
        return False
    host = u.hostname.lower()
    path = u.path or ""
    if kind == "github":
        return host in ("raw.githubusercontent.com", "github.com") and \
               path.lower().startswith("/baiyangmuzz/sp2chinese/")
    if kind == "gitee":
        return host == "gitee.com" and path.lower().startswith("/baiyangmuzz/sp2-chinese/")
    if kind == "dict":
        if host in ("raw.githubusercontent.com", "github.com"):
            return path.lower().startswith("/baiyangmuzz/sp2chinese/")
        if host in ("cdn.jsdelivr.net", "fastly.jsdelivr.net"):
            pl = path.lower()
            return pl.startswith("/gh/baiyangmuzz/sp2chinese/") or pl.startswith("/gh/baiyangmuzz/sp2chinese@")
    return False


def sha256_file(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def sha256_bytes(data):
    return hashlib.sha256(data).hexdigest()


def csharp_strings(block):
    """把 C# 里 `"a" + "b"` 形式的字符串常量拼回一整段。"""
    return "".join(re.findall(r'"((?:[^"\\]|\\.)*)"', block))


def check_public_keys(problems):
    """三端内嵌公钥必须与 tools/manifest_sig.py 一致（插件与安装器共享 src/ManifestSignature.cs）。"""
    expected = manifest_sig.public_key_xml()

    ps_path = os.path.join(ROOT, "dist", "install.ps1")
    try:
        ps = open(ps_path, encoding="utf-8-sig").read()
        m = re.search(r"\$script:ManifestPublicKeyXml\s*=\s*'([^']+)'", ps)
        if not m:
            problems.append("install.ps1 找不到 ManifestPublicKeyXml")
        elif m.group(1) != expected:
            problems.append("install.ps1 公钥与 tools/manifest_sig.py 不一致")
    except OSError:
        problems.append("cannot read dist/install.ps1")

    try:
        setup_csproj = open(SETUP_CSPROJ, encoding="utf-8-sig").read()
        if "../../src/ManifestSignature.cs" not in setup_csproj and r"..\..\src\ManifestSignature.cs" not in setup_csproj:
            problems.append("SP2Chinese.Setup.csproj 未共享编译 src/ManifestSignature.cs")
    except OSError:
        problems.append("cannot read dist/setup/SP2Chinese.Setup.csproj")

    plugin_path = os.path.join(ROOT, "src", "ManifestSignature.cs")
    try:
        src = open(plugin_path, encoding="utf-8-sig").read()
        mb = re.search(r"ModulusBase64\s*=\s*(.*?);", src, re.S)
        eb = re.search(r"ExponentBase64\s*=\s*(.*?);", src, re.S)
        if not mb or not eb:
            problems.append("src/ManifestSignature.cs 找不到公钥常量")
        else:
            xml = ("<RSAKeyValue><Modulus>%s</Modulus><Exponent>%s</Exponent></RSAKeyValue>"
                   % (csharp_strings(mb.group(1)), csharp_strings(eb.group(1))))
            if xml != expected:
                problems.append("src/ManifestSignature.cs 公钥与 tools/manifest_sig.py 不一致")
    except OSError:
        problems.append("cannot read src/ManifestSignature.cs")


def check_versions(problems, mf):
    """版本号以 src/Plugin.cs 为唯一事实来源，README / csproj / manifest 必须一致。"""
    try:
        version = dictlib.read_plugin_version(ROOT)
    except SystemExit:
        problems.append("cannot read version from src/Plugin.cs")
        return None

    if mf.get("modVersion") != version:
        problems.append("manifest.modVersion=%s != Plugin.cs %s" % (mf.get("modVersion"), version))

    try:
        plugin_csproj = open(PLUGIN_CSPROJ, encoding="utf-8-sig").read()
        m = re.search(r"<Version>([\d.]+)</Version>", plugin_csproj)
        if not m:
            problems.append("SP2Chinese.csproj 缺少 <Version>")
        elif m.group(1) != version:
            problems.append("SP2Chinese.csproj Version=%s != Plugin.cs %s" % (m.group(1), version))
    except OSError:
        problems.append("cannot read SP2Chinese.csproj")

    try:
        readme = open(README, encoding="utf-8").read()
        m = re.search(r"(?:\|\s*插件版本\s*\|\s*|-\s*\*\*插件版本\*\*[：:]\s*)([\d.]+)", readme)
        if not m:
            problems.append("README 缺少「插件版本」行")
        elif m.group(1) != version:
            problems.append("README 插件版本=%s != Plugin.cs %s" % (m.group(1), version))
    except OSError:
        problems.append("cannot read README.md")

    try:
        csproj = open(SETUP_CSPROJ, encoding="utf-8-sig").read()
        m = re.search(r"<Version>([\d.]+)</Version>", csproj)
        if not m:
            problems.append("setup csproj 缺少 <Version>")
        elif m.group(1) != version:
            problems.append("setup csproj Version=%s != Plugin.cs %s" % (m.group(1), version))
    except OSError:
        problems.append("cannot read setup csproj")

    try:
        app_mf = open(SETUP_APP_MANIFEST, encoding="utf-8-sig").read()
        m = re.search(r'<assemblyIdentity\s+version="([\d.]+)"', app_mf)
        expected_app_ver = version + ".0" if version.count(".") == 2 else version
        if not m:
            problems.append("setup app.manifest 缺少 assemblyIdentity version")
        elif m.group(1) != expected_app_ver:
            problems.append("setup app.manifest version=%s != %s" % (m.group(1), expected_app_ver))
    except OSError:
        problems.append("cannot read setup app.manifest")

    setup = mf.get("setup")
    if not setup:
        problems.append("manifest 缺少 setup 段（发布前运行 python dist/build_setup.py）")
        return version
    if setup.get("version") != version:
        problems.append("manifest.setup.version=%s != Plugin.cs %s"
                        % (setup.get("version"), version))
    for key, kind in (("url", "github"), ("urlGitee", "gitee")):
        su = str(setup.get(key) or "")
        if not is_allowed_repo_url(su, kind):
            problems.append("manifest.setup.%s 不在允许的 %s 仓库路径内: %s" % (key, kind, su))
        elif ("/v%s/" % version) not in su:
            problems.append("manifest.setup.%s 不指向 v%s: %s" % (key, version, su))
    return version


def verify_setup_exe(problems, mf, version, search_dir):
    setup = mf.get("setup") or {}
    if not version or not setup:
        return
    exe = os.path.join(search_dir, "SP2Chinese-Setup-v%s.exe" % version)
    if not os.path.isfile(exe):
        problems.append("missing setup exe: %s" % os.path.basename(exe))
        return
    if setup.get("sha256") != sha256_file(exe):
        problems.append("manifest.setup.sha256 != %s" % os.path.basename(exe))
    if setup.get("size") != os.path.getsize(exe):
        problems.append("manifest.setup.size != %s 实际大小" % os.path.basename(exe))
    print("setup exe     : %s (%d bytes)" % (os.path.basename(exe), os.path.getsize(exe)))


def verify_payload_map(problems, mf, entries, source_label):
    """核对 payload 文件集合（rel -> (sha256, size)）与 dict.build，供目录和 zip 共用。"""
    files = mf.get("files") or {}
    for rel, meta in files.items():
        if rel not in entries:
            problems.append("%s missing manifest file: %s" % (source_label, rel))
            continue
        actual_hash, actual_size = entries[rel]
        if meta.get("sha256") != actual_hash:
            problems.append("%s hash mismatch: %s (%s != %s)"
                            % (source_label, rel, str(meta.get("sha256"))[:12], actual_hash[:12]))
        if meta.get("size") != actual_size:
            problems.append("%s size mismatch: %s (%s != %d)"
                            % (source_label, rel, meta.get("size"), actual_size))
    unlisted = sorted(set(entries) - set(files) - PAYLOAD_EXTRA_OK)
    if unlisted:
        problems.append("%s files not covered by manifest: %s"
                        % (source_label, ", ".join(unlisted[:8])))


def read_payload_dir(payload_dir):
    entries = {}
    for base, _, names in os.walk(payload_dir):
        for n in names:
            p = os.path.join(base, n)
            rel = os.path.relpath(p, payload_dir).replace("\\", "/")
            entries[rel] = (sha256_file(p), os.path.getsize(p))
    return entries


def verify_local_payload(problems, mf):
    if not os.path.isdir(PAYLOAD):
        problems.append("dist/payload missing (run python dist/build_dist.py)")
        return 0
    entries = read_payload_dir(PAYLOAD)
    verify_payload_map(problems, mf, entries, "payload")
    build_file = os.path.join(PAYLOAD, BUILD_REL.replace("/", os.sep))
    if os.path.isfile(build_file):
        content = open(build_file, encoding="utf-8-sig").read().strip()
        if content != str(mf.get("dictBuild")):
            problems.append("dict.build=%s != manifest.dictBuild=%s"
                            % (content, mf.get("dictBuild")))
    else:
        problems.append("dist/payload/%s missing" % BUILD_REL)
    return len(entries)


def verify_zip_artifacts(problems, mf, search_dir, inspect_payload):
    zips = sorted(glob.glob(os.path.join(search_dir, "SP2Chinese-v*.zip")))
    matches = []
    stale = []
    for z in zips:
        try:
            with zipfile.ZipFile(z) as zf:
                names = [n for n in zf.namelist() if n.endswith("/manifest.json")]
                if not names:
                    stale.append(os.path.basename(z))
                    continue
                zmf = json.loads(zf.read(names[0]))
            if str(zmf.get("dictBuild")) == str(mf.get("dictBuild")):
                matches.append((z, zmf))
            else:
                stale.append(os.path.basename(z))
        except (OSError, ValueError, zipfile.BadZipFile):
            stale.append(os.path.basename(z))

    if stale:
        print("older zips    : %d (ignored: %s)" % (len(stale), ", ".join(stale[:3])))

    if not matches:
        problems.append("no zip in %s matches manifest.dictBuild=%s"
                        % (search_dir, mf.get("dictBuild")))
        return 0
    if len(matches) > 1:
        problems.append("multiple zips match manifest.dictBuild=%s: %s"
                        % (mf.get("dictBuild"), ", ".join(os.path.basename(m[0]) for m in matches)))
        return 0

    z, zmf = matches[0]
    zip_name = os.path.basename(z)
    print("current zip   : %s" % zip_name)
    payload_count = 0
    try:
        with zipfile.ZipFile(z) as zf:
            if {k: v for k, v in zmf.items() if k != "generatedAt"} != \
               {k: v for k, v in mf.items() if k != "generatedAt"}:
                problems.append("zip manifest differs from root manifest: " + zip_name)
            dnames = [n for n in zf.namelist() if n.endswith(DICT_REL)]
            if dnames:
                zh = sha256_bytes(zf.read(dnames[0]))
                if zh != mf.get("dictSha256"):
                    problems.append("zip dictionary hash != manifest.dictSha256")
            else:
                problems.append("zip has no %s: %s" % (DICT_REL, zip_name))

            rnames = [n for n in zf.namelist() if n.endswith("/安装说明.txt")]
            if rnames:
                rtxt = zf.read(rnames[0]).decode("utf-8-sig")
                if "{ver}" in rtxt or "{rows}" in rtxt:
                    problems.append("zip 安装说明.txt contains unexpanded placeholders: " + zip_name)
            else:
                problems.append("zip missing 安装说明.txt: " + zip_name)

            if inspect_payload:
                entries = {}
                build_text = None
                for info in zf.infolist():
                    if info.is_dir():
                        continue
                    parts = info.filename.split("/", 2)
                    if len(parts) != 3 or parts[1] != "payload" or not parts[2]:
                        continue
                    rel = parts[2]
                    data = zf.read(info.filename)
                    entries[rel] = (sha256_bytes(data), len(data))
                    if rel == BUILD_REL:
                        build_text = data.decode("utf-8-sig").strip()
                payload_count = len(entries)
                if not entries:
                    problems.append("zip has no payload/ entries: " + zip_name)
                else:
                    verify_payload_map(problems, mf, entries, "zip payload")
                if build_text is None:
                    problems.append("zip payload missing " + BUILD_REL)
                elif build_text != str(mf.get("dictBuild")):
                    problems.append("zip dict.build=%s != manifest.dictBuild=%s"
                                    % (build_text, mf.get("dictBuild")))
    except (OSError, ValueError, zipfile.BadZipFile) as e:
        problems.append("cannot inspect zip %s: %s" % (zip_name, e))
    return payload_count


def verify_dictionary_update(problems, current, ref):
    def from_git(name):
        return subprocess.check_output(
            ["git", "show", "--no-textconv", "--end-of-options", f"{ref}:{name}"], cwd=ROOT
        )

    try:
        raw = from_git("manifest.json")
        if not manifest_sig.verify(raw, from_git("manifest.json.sig").decode("ascii")):
            problems.append("基准清单签名无效")
            return
        previous = json.loads(raw)
    except (OSError, ValueError, subprocess.CalledProcessError) as exc:
        problems.append(f"无法读取已签名基准 {ref}: {exc}")
        return

    def package_fields(manifest):
        excluded = {"dictVersion", "dictBuild", "dictRows", "dictSha256", "generatedAt", "files"}
        fields = {k: v for k, v in manifest.items() if k not in excluded}
        fields["files"] = {k: v for k, v in manifest["files"].items() if k not in (DICT_REL, BUILD_REL)}
        return fields

    if package_fields(previous) != package_fields(current):
        problems.append("独立词库更新不得修改安装包或分发信息")
    if previous["dictSha256"] == current.get("dictSha256"):
        problems.append("词库内容未发生变化")
    build = current.get("dictBuild")
    if type(build) is not int or build <= previous["dictBuild"]:
        problems.append("词库构建号必须大于上次发布值")


def main():
    ap = argparse.ArgumentParser(description="校验 manifest 与发布产物一致性")
    group = ap.add_mutually_exclusive_group()
    group.add_argument("--manifest-only", action="store_true",
                       help="仅校验仓库内静态项（签名/公钥/版本/根字典/URL），不检查打包产物")
    group.add_argument("--release-dir", metavar="DIR",
                       help="校验从 Release 下载到 DIR 的 setup exe 与发布 zip（含 zip 内全量 payload）")
    group.add_argument("--dictionary-only", metavar="REF",
                       help="与 Git 中上次发布的签名清单核对，仅允许词库更新")
    ap.add_argument("--no-sig", action="store_true",
                    help="跳过 manifest.json.sig 验签与词库哈希一致性（供无私钥 PR CI 校验静态配置）")
    args = ap.parse_args()
    if args.no_sig and not args.manifest_only:
        ap.error("--no-sig 仅可与 --manifest-only 搭配使用")

    problems = []
    if not os.path.isfile(MANIFEST):
        print("manifest.json missing")
        return 1
    raw = open(MANIFEST, "rb").read()
    sig_ok = False
    if args.no_sig:
        sig_ok = True
    elif not os.path.isfile(SIG):
        problems.append("manifest.json.sig missing（运行 tools/sign_manifest.py）")
    else:
        try:
            sig_ok = manifest_sig.verify(raw, open(SIG, encoding="ascii").read())
        except Exception:
            sig_ok = False
        if not sig_ok:
            problems.append("manifest.json.sig 验签失败（manifest 被改过或密钥不匹配）")
    mf = json.loads(raw.decode("utf-8-sig"))

    for field in ("modVersion", "dictVersion", "dictBuild", "dictRows",
                  "dictSha256", "files", "update"):
        if field not in mf:
            problems.append("manifest.json missing field: " + field)

    version = check_versions(problems, mf)
    check_public_keys(problems)

    if os.path.isfile(DICT):
        data = open(DICT, "rb").read()
        h = sha256_bytes(data)
        rows = len(dictlib.read_tsv(DICT, strict=True)[0])
        if not args.no_sig:
            if mf.get("dictSha256") != h:
                problems.append("dictSha256=%s != actual %s" % (str(mf.get("dictSha256"))[:12], h[:12]))
            if mf.get("dictVersion") != h[:12]:
                problems.append("dictVersion != sha256[:12] of root dictionary")
            if mf.get("dictRows") != rows:
                problems.append("dictRows=%s != %d" % (mf.get("dictRows"), rows))
    else:
        problems.append("root dictionary_zh_cn.tsv missing")

    url = str((mf.get("update") or {}).get("dictionary") or "")
    if not is_allowed_repo_url(url, "dict"):
        problems.append("update.dictionary not in allowed repo path: " + url)
    url_gitee = str((mf.get("update") or {}).get("dictionaryGitee") or "")
    if url_gitee and not is_allowed_repo_url(url_gitee, "gitee"):
        problems.append("update.dictionaryGitee not under allowed Gitee repo: " + url_gitee)
    try:
        ps_txt = open(INSTALL_PS1, encoding="utf-8-sig").read()
        if "dictionaryGitee" not in ps_txt:
            problems.append("dist/install.ps1 未接入 manifest.update.dictionaryGitee（与插件/安装器不一致）")
        if ".EndsWith('.jsdelivr.net'" in ps_txt:
            problems.append("dist/install.ps1 仍使用宽松 *.jsdelivr.net 白名单（应与 C# 对齐）")
    except OSError:
        problems.append("cannot read dist/install.ps1")
    if type(mf.get("dictBuild")) is not int or mf["dictBuild"] <= 0:
        problems.append("dictBuild is not a plain integer: " + str(mf.get("dictBuild")))

    files = mf.get("files") or {}
    if os.path.isfile(DICT) and not args.no_sig:
        for rel, body in ((DICT_REL, data), (BUILD_REL, f"{mf.get('dictBuild')}\n".encode("utf-8"))):
            entry = files.get(rel, {})
            if entry.get("size") != len(body) or entry.get("sha256") != sha256_bytes(body):
                problems.append(f"manifest.files metadata mismatch: {rel}")

    if args.dictionary_only:
        print("mode          : dictionary-only against", args.dictionary_only)
        verify_dictionary_update(problems, mf, args.dictionary_only)
    elif args.manifest_only:
        print("mode          : manifest-only")
    elif args.release_dir:
        print("mode          : release-dir (%s)" % args.release_dir)
        verify_setup_exe(problems, mf, version, args.release_dir)
        payload_count = verify_zip_artifacts(problems, mf, args.release_dir, inspect_payload=True)
        print("payload files : %d (manifest lists %d)" % (payload_count, len(files)))
    else:
        print("mode          : full-local")
        verify_setup_exe(problems, mf, version, ROOT)
        payload_count = verify_local_payload(problems, mf)
        verify_zip_artifacts(problems, mf, ROOT, inspect_payload=True)
        print("payload files : %d (manifest lists %d)" % (payload_count, len(files)))

    print("dictBuild     : %s" % mf.get("dictBuild"))
    print("dictSha256    : %s" % str(mf.get("dictSha256"))[:12])
    print("signature     : %s" % ("OK" if sig_ok else "FAILED"))
    if problems:
        print("\nRESULT: FAILED")
        for p in problems:
            print("  - " + p)
        return 1
    print("\nRESULT: OK")
    return 0


if __name__ == "__main__":
    sys.exit(main())
