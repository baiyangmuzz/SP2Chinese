using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SP2Chinese.Setup
{
    /// <summary>
    /// 词库、插件版本与安装器自更新检查与下载。
    /// 统一先走 Gitee 镜像，失败自动回落 GitHub / jsDelivr，强制 RSA 签名与 SHA256 校验。
    /// </summary>
    internal static class Updater
    {
        private static readonly string[] ManifestUrls =
        {
            "https://gitee.com/baiyangmuzz/sp2-chinese/raw/master/manifest.json",
            "https://raw.githubusercontent.com/baiyangmuzz/SP2Chinese/main/manifest.json",
            "https://fastly.jsdelivr.net/gh/baiyangmuzz/SP2Chinese@main/manifest.json",
            "https://cdn.jsdelivr.net/gh/baiyangmuzz/SP2Chinese@main/manifest.json"
        };

        private const string GiteeDictionaryUrl =
            "https://gitee.com/baiyangmuzz/sp2-chinese/raw/master/dictionary_zh_cn.tsv";
        private const string ReleaseUrl =
            "https://github.com/baiyangmuzz/SP2Chinese/releases/latest";
        private const string ReleaseApi =
            "https://api.github.com/repos/baiyangmuzz/SP2Chinese/releases/latest";

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

        [StructLayout(LayoutKind.Sequential)]
        private struct BY_HANDLE_FILE_INFORMATION
        {
            public uint FileAttributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
            public uint VolumeSerialNumber;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint NumberOfLinks;
            public uint FileIndexHigh;
            public uint FileIndexLow;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(
            Microsoft.Win32.SafeHandles.SafeFileHandle hFile,
            out BY_HANDLE_FILE_INFORMATION lpFileInformation);

        private static void ShowSelfUpdateErrorDialog(string reason, string logPath)
        {
            try
            {
                string msg = "自动更新安装器失败：\n\n" + reason
                    + "\n\n原版安装器已保留，你可以重新运行或到 GitHub Releases / Gitee 手动下载最新版。"
                    + (string.IsNullOrEmpty(logPath) ? "" : "\n诊断日志：" + logPath);
                MessageBoxW(IntPtr.Zero, msg, "SimplePlanes 2 简体中文汉化", 0x00000010u);
            }
            catch { }
        }

        private const int MaxBytes = 8 * 1024 * 1024;

        internal sealed class Result
        {
            public bool HasUpdate;
            public byte[] Dictionary;
            public string Sha256 = "";
            public long Build;
            public string Message = "";
        }

        internal sealed class RemoteVersion
        {
            public bool Online;
            public bool HasUpdate;
            public string ModVersion = "";
            public string ReleaseUrl = "";
            public string Message = "";
        }

        internal sealed class DictStatus
        {
            public bool Online;
            public bool HasUpdate;
            public long Build;
            public string Message = "";
        }

        internal sealed class NewInstaller
        {
            public bool Available;
            public bool Online;
            public string Version = "";
            public string DownloadUrl = "";
            public readonly List<string> DownloadUrls = new List<string>();
            public long Size;
            public string Sha256 = "";
            public string Message = "";
        }

        internal sealed class CheckSummary
        {
            public RemoteVersion Plugin = new RemoteVersion();
            public DictStatus Dict = new DictStatus();
            public NewInstaller Installer = new NewInstaller();
        }

        /// <summary>
        /// 一次拉取已验签的 manifest，同时检查插件版本、词库状态与安装器自更新，
        /// 避免重复请求与检查阶段的整库下载。
        /// </summary>
        internal static async Task<CheckSummary> CheckAllAsync(
            string localVersion, long localBuild, string localSha)
        {
            var summary = new CheckSummary();
            Manifest remote = null;
            string fetchError = "网络不可用或 manifest 签名无效";

            try
            {
                string json = await FetchManifestAsync(ManifestUrls).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(json))
                    remote = Manifest.Parse(json);
            }
            catch (Exception ex)
            {
                fetchError = "manifest 解析失败：" + ex.Message;
            }

            if (remote != null)
            {
                summary.Plugin = EvaluatePluginVersion(remote, localVersion);
                summary.Dict = EvaluateDictStatus(remote, localBuild, localSha);
                summary.Installer = EvaluateInstallerFromManifest(remote, localVersion);
            }
            else
            {
                summary.Plugin.Message = fetchError;
                summary.Dict.Message = fetchError;
                summary.Installer.Message = fetchError;
            }

            // 仅在 manifest 不可达或缺少 setup 段时，才回落 GitHub API / 重定向检查安装器。
            if (!summary.Installer.Available && !summary.Installer.Online)
            {
                var viaApi = await CheckInstallerViaApi(localVersion).ConfigureAwait(false);
                if (viaApi.Available || viaApi.Online)
                {
                    summary.Installer = viaApi;
                }
                else
                {
                    var viaHtml = await CheckInstallerViaHtml(localVersion).ConfigureAwait(false);
                    if (viaHtml != null)
                        summary.Installer = viaHtml;
                    else if (string.IsNullOrEmpty(summary.Installer.Message))
                        summary.Installer.Message = string.IsNullOrEmpty(viaApi.Message) ? "所有更新源都不可达" : viaApi.Message;
                }
            }

            return summary;
        }

        /// <summary>独立版本检查入口（支持 overrideManifestUrl 指向本地 file:// 供离线测试）。</summary>
        internal static async Task<RemoteVersion> CheckVersionAsync(
            string localVersion, string overrideManifestUrl = null)
        {
            var r = new RemoteVersion();
            try
            {
                string json = overrideManifestUrl != null
                    ? await FetchTextFromUrlAsync(overrideManifestUrl).ConfigureAwait(false)
                    : await FetchManifestAsync(ManifestUrls).ConfigureAwait(false);

                if (string.IsNullOrEmpty(json))
                {
                    r.Message = "网络不可用或 manifest 签名无效";
                    return r;
                }

                return EvaluatePluginVersion(Manifest.Parse(json), localVersion);
            }
            catch (Exception ex)
            {
                r.Message = "版本检查失败：" + ex.Message;
                return r;
            }
        }

        /// <summary>独立安装器更新检查入口（支持 overrideManifestUrl 指向本地 file:// 供 E2E 测试）。</summary>
        internal static async Task<NewInstaller> CheckInstallerUpdateAsync(
            string localVersion, string overrideManifestUrl = null)
        {
            if (overrideManifestUrl != null)
            {
                var r = new NewInstaller();
                try
                {
                    string json = await FetchTextFromUrlAsync(overrideManifestUrl).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(json)) { r.Message = "manifest 不可达"; return r; }
                    return EvaluateInstallerFromManifest(Manifest.Parse(json), localVersion);
                }
                catch (Exception ex)
                {
                    r.Message = "manifest 检查失败：" + ex.Message;
                    return r;
                }
            }

            var summary = await CheckAllAsync(localVersion, 0, "").ConfigureAwait(false);
            return summary.Installer;
        }

        private static async Task<string> FetchTextFromUrlAsync(string url)
        {
            if (url.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                string path = new Uri(url).LocalPath;
                return File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : null;
            }
            using (HttpClient http = NewClient())
            {
                string text = await http.GetStringAsync(url).ConfigureAwait(false);
                return (text ?? "").TrimEnd().EndsWith("}") ? text : null;
            }
        }

        private static RemoteVersion EvaluatePluginVersion(Manifest remote, string localVersion)
        {
            var r = new RemoteVersion
            {
                Online = true,
                ModVersion = remote.ModVersion,
                ReleaseUrl = ReleaseUrl
            };
            if (!TryCompareVersions(remote.ModVersion, localVersion, out int cmp))
            {
                r.Message = "线上版本号格式异常（" + (remote.ModVersion ?? "") + "）";
                return r;
            }
            if (cmp > 0)
            {
                r.HasUpdate = true;
                r.Message = "新版 " + remote.ModVersion + " 可用（当前 " + localVersion + "）";
            }
            else
            {
                r.Message = "已是最新版本（" + localVersion + "）";
            }
            return r;
        }

        private static DictStatus EvaluateDictStatus(Manifest remote, long localBuild, string localSha)
        {
            var d = new DictStatus { Online = true, Build = remote.DictBuild };
            if (localBuild > 0 && (remote.DictBuild <= 0 || remote.DictBuild <= localBuild))
            {
                d.Message = "词库已是最新（build " + localBuild + "）";
                return d;
            }
            if (!string.IsNullOrEmpty(remote.DictVersion) && !string.IsNullOrEmpty(localSha) &&
                string.Equals(remote.DictVersion, localSha, StringComparison.OrdinalIgnoreCase))
            {
                d.Message = "词库已是最新（" + remote.DictVersion + "）";
                return d;
            }
            if (string.IsNullOrEmpty(remote.DictSha256))
            {
                d.Message = "线上清单缺少词库哈希，跳过";
                return d;
            }
            d.HasUpdate = true;
            d.Message = "发现新词库（build " + remote.DictBuild + "，" + remote.DictRows + " 条）";
            return d;
        }

        private static NewInstaller EvaluateInstallerFromManifest(Manifest remote, string localVersion)
        {
            var r = new NewInstaller { Online = true };

            if (string.IsNullOrEmpty(remote.SetupVersion))
            {
                r.Online = false;
                r.Message = "manifest 无 setup 段";
                return r;
            }
            if (!IsValidVersion(remote.SetupVersion))
            {
                r.Message = "manifest 版本号格式异常，无法自动更新";
                return r;
            }
            r.Version = remote.SetupVersion;

            if (!TryCompareVersions(remote.SetupVersion, localVersion, out int cmp))
            {
                r.Message = "manifest 版本号格式异常，无法自动更新";
                return r;
            }
            if (cmp <= 0)
            {
                r.Message = "安装器已是最新（" + localVersion + "）";
                return r;
            }

            // 明确存在 setup 段但缺哈希或地址不合法时保持 Online=true，阻止降级到无签名路径。
            if (string.IsNullOrEmpty(remote.SetupSha256))
            {
                r.Message = "新版 " + remote.SetupVersion + " 可用，但缺少校验哈希，请到 Releases 手动下载";
                return r;
            }

            AddAllowedUrl(r.DownloadUrls, remote.SetupUrlGitee);
            AddAllowedUrl(r.DownloadUrls, remote.SetupUrl);
            if (r.DownloadUrls.Count == 0)
            {
                r.Message = "新版 " + remote.SetupVersion + " 的下载地址不在允许列表，请到 Releases 手动下载";
                return r;
            }

            r.Available = true;
            r.DownloadUrl = r.DownloadUrls[0];
            r.Sha256 = remote.SetupSha256;
            r.Size = remote.SetupSize;
            r.Message = "安装器新版 " + remote.SetupVersion + " 可用";
            return r;
        }

        private static void AddAllowedUrl(List<string> list, string url)
        {
            if (string.IsNullOrEmpty(url) || !IsAllowed(url)) return;
            foreach (string existing in list)
                if (string.Equals(existing, url, StringComparison.OrdinalIgnoreCase)) return;
            list.Add(url);
        }

        /// <summary>任意段数版本号比较，按 SemVer 规则处理 -prerelease/+build，无法解析时返回 false。</summary>
        internal static bool TryCompareVersions(string a, string b, out int result)
        {
            result = 0;
            if (!TryParseVersion(a, out int[] pa, out string[] preA)) return false;
            if (!TryParseVersion(b, out int[] pb, out string[] preB)) return false;

            int len = Math.Max(pa.Length, pb.Length);
            for (int i = 0; i < len; i++)
            {
                int va = i < pa.Length ? pa[i] : 0;
                int vb = i < pb.Length ? pb[i] : 0;
                if (va != vb) { result = va.CompareTo(vb); return true; }
            }

            if (preA.Length == 0 && preB.Length == 0) return true;
            if (preA.Length == 0) { result = 1; return true; }
            if (preB.Length == 0) { result = -1; return true; }

            int preLen = Math.Min(preA.Length, preB.Length);
            for (int i = 0; i < preLen; i++)
            {
                if (string.Equals(preA[i], preB[i], StringComparison.Ordinal)) continue;
                bool numA = int.TryParse(preA[i], NumberStyles.None, CultureInfo.InvariantCulture, out int na);
                bool numB = int.TryParse(preB[i], NumberStyles.None, CultureInfo.InvariantCulture, out int nb);
                if (numA && numB) { result = na.CompareTo(nb); return true; }
                if (numA != numB) { result = numA ? -1 : 1; return true; }
                result = string.CompareOrdinal(preA[i], preB[i]);
                return true;
            }
            result = preA.Length.CompareTo(preB.Length);
            return true;
        }

        private static bool TryParseVersion(string raw, out int[] parts, out string[] prerelease)
        {
            parts = null;
            prerelease = null;
            if (string.IsNullOrWhiteSpace(raw)) return false;

            string s = raw.Trim().TrimStart('v', 'V');
            int plus = s.IndexOf('+');
            if (plus >= 0) s = s.Substring(0, plus);

            string prePart = null;
            int dash = s.IndexOf('-');
            if (dash >= 0)
            {
                prePart = s.Substring(dash + 1);
                if (string.IsNullOrEmpty(prePart)) return false;
                s = s.Substring(0, dash);
            }

            string[] segs = s.Split('.');
            if (segs.Length == 0) return false;
            parts = new int[segs.Length];
            for (int i = 0; i < segs.Length; i++)
            {
                if (segs[i].Length == 0
                    || !int.TryParse(segs[i], NumberStyles.None, CultureInfo.InvariantCulture, out parts[i]))
                    return false;
            }

            if (prePart == null)
            {
                prerelease = new string[0];
                return true;
            }

            string[] preSegs = prePart.Split('.');
            for (int i = 0; i < preSegs.Length; i++)
                if (string.IsNullOrEmpty(preSegs[i])) return false;
            prerelease = preSegs;
            return true;
        }

        private static async Task<NewInstaller> CheckInstallerViaHtml(string localVersion)
        {
            try
            {
                using (HttpClient http = NewClient(allowRedirect: false))
                using (var resp = await http.GetAsync(ReleaseUrl, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
                {
                    if (resp.StatusCode != HttpStatusCode.Found &&
                        resp.StatusCode != HttpStatusCode.MovedPermanently) return null;

                    string loc = resp.Headers.Location?.ToString() ?? "";
                    var m = Regex.Match(loc, @"releases/tag/v?(\d+\.\d+\.\d+)");
                    if (!m.Success) return null;

                    string ver = m.Groups[1].Value;
                    if (TryCompareVersions(ver, localVersion, out int cmp) && cmp > 0)
                    {
                        return new NewInstaller
                        {
                            Online = true,
                            Version = ver,
                            Message = "新版 " + ver + " 可用（API 不可达，请到 Releases 页面手动下载）",
                            DownloadUrl = ReleaseUrl
                        };
                    }
                    return new NewInstaller
                    {
                        Online = true,
                        Version = ver,
                        Message = "安装器已是最新（" + localVersion + "）"
                    };
                }
            }
            catch { return null; }
        }

        private static async Task<NewInstaller> CheckInstallerViaApi(string localVersion)
        {
            var r = new NewInstaller();
            try
            {
                string json = await FetchTextAsync(new[] { ReleaseApi + "?per_page=1" }).ConfigureAwait(false);
                if (string.IsNullOrEmpty(json)) { r.Message = "api.github.com 不可达"; return r; }

                r.Online = true;
                MiniJson release = MiniJson.Parse(json);
                if (release == null) { r.Message = "Releases 返回格式异常"; return r; }

                object tagObj;
                if (!release.TryGet("tag_name", out tagObj)) { r.Message = "Releases 无 tag"; return r; }
                string version = Convert.ToString(tagObj).TrimStart('v', 'V');
                if (!IsValidVersion(version)) { r.Message = "Releases 版本号格式异常"; return r; }
                r.Version = version;

                if (!TryCompareVersions(r.Version, localVersion, out int cmp) || cmp <= 0)
                {
                    r.Message = "安装器已是最新（" + localVersion + "）";
                    return r;
                }

                MiniJson assets = SubArray(release, "assets");
                if (assets == null) { r.Message = "Releases 无附件"; return r; }
                bool foundAsset = false;
                foreach (var kv in assets.Items)
                {
                    MiniJson a = kv.Value as MiniJson;
                    if (a == null) continue;
                    string name = (Str2(a, "name") ?? "").ToLowerInvariant();
                    if (!name.StartsWith("sp2chinese-setup-") || !name.EndsWith(".exe")) continue;

                    foundAsset = true;
                    string url = Str2(a, "browser_download_url") ?? "";
                    string digest = Str2(a, "digest") ?? "";
                    string sha256 = digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
                        ? digest.Substring(7)
                        : "";
                    if (!IsAllowed(url) || string.IsNullOrEmpty(sha256))
                    {
                        r.Message = "新版 " + r.Version + " 可用（缺少校验哈希或下载地址无效，请到 Releases 手动下载）";
                        return r;
                    }

                    r.Available = true;
                    r.DownloadUrl = url;
                    AddAllowedUrl(r.DownloadUrls, url);
                    r.Size = Long2(a, "size");
                    r.Sha256 = sha256;
                    break;
                }
                if (!foundAsset) { r.Message = "新版本 " + r.Version + " 存在但没有安装器附件"; return r; }

                r.Message = "安装器新版 " + r.Version + " 可用";
                return r;
            }
            catch (Exception ex)
            {
                r.Message = "检查安装器更新失败：" + ex.Message;
                return r;
            }
        }

        /// <summary>按 Gitee → GitHub 顺序下载新版安装器，校验大小与 SHA256 通过后写入临时目录。</summary>
        internal static async Task<string> DownloadInstallerAsync(NewInstaller info)
        {
            if (info == null || string.IsNullOrEmpty(info.Sha256) || !IsValidVersion(info.Version))
                return null;

            var urls = new List<string>();
            foreach (string u in info.DownloadUrls) AddAllowedUrl(urls, u);
            AddAllowedUrl(urls, info.DownloadUrl);
            if (urls.Count == 0) return null;

            foreach (string url in urls)
            {
                try
                {
                    byte[] body = await FetchBytesAsync(url).ConfigureAwait(false);
                    if (body == null || body.Length == 0) continue;
                    if (info.Size > 0 && body.Length != info.Size) continue;
                    if (!string.Equals(Payload.Sha256OfBytes(body), info.Sha256, StringComparison.OrdinalIgnoreCase))
                        continue;

                    string path = Path.Combine(Path.GetTempPath(),
                        "SP2Chinese-Setup-" + info.Version + ".exe");
                    File.WriteAllBytes(path, body);
                    return path;
                }
                catch { }
            }
            return null;
        }

        private static bool IsValidVersion(string version)
        {
            return !string.IsNullOrEmpty(version) && Regex.IsMatch(version, @"^\d+(\.\d+)*$");
        }

        private static MiniJson SubArray(MiniJson node, string key)
        {
            object v;
            if (node == null || !node.TryGet(key, out v)) return null;
            var arr = v as List<object>;
            if (arr == null) return null;
            var wrapper = new MiniJson();
            for (int i = 0; i < arr.Count; i++) wrapper.Set("#" + i, arr[i]);
            return wrapper;
        }

        private static string Str2(MiniJson node, string key)
        {
            object v;
            if (node == null || !node.TryGet(key, out v) || v == null) return null;
            return Convert.ToString(v, CultureInfo.InvariantCulture);
        }

        private static long Long2(MiniJson node, string key)
        {
            return long.TryParse(Str2(node, key) ?? "", out long l) ? l : 0;
        }

        /// <summary>按 Windows CommandLineToArgvW 规则转义参数，正确处理含空格与末尾反斜杠的路径。</summary>
        internal static string JoinArguments(string[] args)
        {
            var sb = new StringBuilder();
            foreach (var raw in args)
            {
                if (sb.Length > 0) sb.Append(' ');
                string a = raw ?? "";
                bool needQuote = a.Length == 0 || a.IndexOfAny(new[] { ' ', '\t', '"' }) >= 0;
                if (!needQuote)
                {
                    sb.Append(a);
                    continue;
                }

                sb.Append('"');
                int backslashes = 0;
                for (int i = 0; i < a.Length; i++)
                {
                    char c = a[i];
                    if (c == '\\')
                    {
                        backslashes++;
                    }
                    else if (c == '"')
                    {
                        sb.Append('\\', backslashes * 2 + 1).Append('"');
                        backslashes = 0;
                    }
                    else
                    {
                        if (backslashes > 0) { sb.Append('\\', backslashes); backslashes = 0; }
                        sb.Append(c);
                    }
                }
                if (backslashes > 0) sb.Append('\\', backslashes * 2);
                sb.Append('"');
            }
            return sb.ToString();
        }

        internal static void ScheduleSelfReplace(string newExePath, string newVersion)
        {
            if (string.IsNullOrEmpty(newExePath) || !IsValidVersion(newVersion))
                throw new ArgumentException("无效的自更新参数");

            string current = Process.GetCurrentProcess().MainModule.FileName;
            string[] args =
            {
                "--replace-self",
                current,
                Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture),
                newVersion
            };
            Process.Start(new ProcessStartInfo
            {
                FileName = newExePath,
                Arguments = JoinArguments(args),
                UseShellExecute = true
            });
        }

        internal static bool IsSafeTempInstallerPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            try
            {
                string full = Path.GetFullPath(path);
                string tempDir = Path.GetFullPath(Path.GetTempPath()).TrimEnd('\\', '/') + "\\";
                if (!full.StartsWith(tempDir, StringComparison.OrdinalIgnoreCase)) return false;
                string fileName = Path.GetFileName(full);
                return fileName.StartsWith("SP2Chinese-Setup-", StringComparison.OrdinalIgnoreCase)
                    && fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        private static bool IsUnderProtectedSystemDir(string fullPath)
        {
            var roots = new[]
            {
                Environment.SpecialFolder.Windows,
                Environment.SpecialFolder.System,
                Environment.SpecialFolder.SystemX86,
                Environment.SpecialFolder.ProgramFiles,
                Environment.SpecialFolder.ProgramFilesX86
            };
            foreach (var folder in roots)
            {
                string dir = Environment.GetFolderPath(folder);
                if (string.IsNullOrEmpty(dir)) continue;
                string norm = Path.GetFullPath(dir).TrimEnd('\\', '/') + "\\";
                if (fullPath.StartsWith(norm, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static bool HasReparsePointInAncestors(string fullPath)
        {
            try
            {
                DirectoryInfo dir = new FileInfo(fullPath).Directory;
                while (dir != null)
                {
                    if ((dir.Attributes & FileAttributes.ReparsePoint) != 0)
                        return true;
                    dir = dir.Parent;
                }
                return false;
            }
            catch { return true; }
        }

        private static bool IsOwnInstallerBinary(string fullPath)
        {
            try
            {
                if (!File.Exists(fullPath)) return false;
                if ((File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0)
                    return false;
                if (HasReparsePointInAncestors(fullPath))
                    return false;

                using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (!GetFileInformationByHandle(fs.SafeFileHandle, out BY_HANDLE_FILE_INFORMATION fi))
                        return false;
                    // 拒绝任何多硬链接文件，防止通过 NTFS 硬链接间接覆写其它路径。
                    if (fi.NumberOfLinks != 1)
                        return false;
                }

                FileVersionInfo info = FileVersionInfo.GetVersionInfo(fullPath);
                if (!string.Equals(info.OriginalFilename, "SP2Chinese-Setup.exe", StringComparison.OrdinalIgnoreCase))
                    return false;
                string product = info.ProductName ?? "";
                return product.IndexOf("SimplePlanes 2", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { return false; }
        }

        internal static bool IsAllowedSelfReplaceTarget(string path, out string normalized, out string reason)
        {
            normalized = null;
            reason = null;
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path))
            {
                reason = "目标路径无效";
                return false;
            }
            try
            {
                string full = Path.GetFullPath(path);
                string fileName = Path.GetFileName(full);
                if (!fileName.StartsWith("SP2Chinese-Setup", StringComparison.OrdinalIgnoreCase)
                    || !fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    reason = "拒绝覆盖非本项目安装器文件：" + fileName;
                    return false;
                }
                if (IsUnderProtectedSystemDir(full))
                {
                    reason = "拒绝写入受保护的系统目录";
                    return false;
                }
                if (!IsOwnInstallerBinary(full))
                {
                    reason = "目标文件不存在或非本项目安装器程序";
                    return false;
                }
                normalized = full;
                return true;
            }
            catch (Exception ex)
            {
                reason = "校验目标路径失败：" + ex.Message;
                return false;
            }
        }

        internal const string ReplaceSelfMutexName = "Local\\SP2Chinese.Setup.ReplaceSelf";

        internal static int RunReplaceSelf(string oldExePath, string oldPidStr,
                                           string newVersion, string logPath,
                                           int waitTimeoutMs = 15000, bool showUiOnError = true,
                                           bool launchFinal = true, bool requireTempSelf = true,
                                           bool useSingleInstanceMutex = true)
        {
            string finalPath = null;
            string backupPath = null;
            string incomingPath = null;
            Mutex replaceMutex = null;
            bool ownsMutex = false;
            try
            {
                if (useSingleInstanceMutex)
                {
                    replaceMutex = new Mutex(false, ReplaceSelfMutexName);
                    try { ownsMutex = replaceMutex.WaitOne(0); }
                    catch (AbandonedMutexException) { ownsMutex = true; }
                    if (!ownsMutex) return 0;
                }

                if (!int.TryParse(oldPidStr, out int oldPid)) return 1;
                if (!IsValidVersion(newVersion)) return 1;
                if (requireTempSelf && !IsSafeTempInstallerPath(SelfExePath))
                {
                    string denySelf = "仅允许临时目录中的新版安装器执行自替换";
                    try { File.WriteAllText(logPath, "replace-self denied: " + denySelf); } catch { }
                    return 1;
                }
                if (!IsAllowedSelfReplaceTarget(oldExePath, out string normOldExe, out string denyReason))
                {
                    try { File.WriteAllText(logPath, "replace-self denied: " + denyReason); } catch { }
                    return 1;
                }

                bool exited = false;
                var sw = Stopwatch.StartNew();
                do
                {
                    try
                    {
                        using (var p = Process.GetProcessById(oldPid))
                        {
                            if (p.HasExited) { exited = true; break; }
                        }
                        Thread.Sleep(200);
                    }
                    catch (ArgumentException)
                    {
                        exited = true;
                        break;
                    }
                } while (sw.ElapsedMilliseconds < waitTimeoutMs);

                if (!exited)
                {
                    string timeoutMsg = "旧版安装器进程（PID " + oldPid + "）未在限定时间内退出";
                    try { File.WriteAllText(logPath, "replace-self aborted: " + timeoutMsg); } catch { }
                    if (showUiOnError) ShowSelfUpdateErrorDialog(timeoutMsg, logPath);
                    return 1;
                }

                finalPath = Path.GetFullPath(ComputeRenamedPath(normOldExe, newVersion));
                string oldDir = Path.GetDirectoryName(normOldExe) ?? "";
                string finalDir = Path.GetDirectoryName(finalPath) ?? "";
                string finalName = Path.GetFileName(finalPath);
                if (!string.Equals(oldDir, finalDir, StringComparison.OrdinalIgnoreCase)
                    || !finalName.StartsWith("SP2Chinese-Setup", StringComparison.OrdinalIgnoreCase)
                    || !finalName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    return 1;

                bool samePath = string.Equals(finalPath, normOldExe, StringComparison.OrdinalIgnoreCase);
                if (File.Exists(finalPath) && !IsOwnInstallerBinary(finalPath))
                {
                    try { File.WriteAllText(logPath, "replace-self denied: 目标路径存在非本项目文件或硬链接"); } catch { }
                    return 1;
                }

                // 先在同目录新建独立 .incoming-<rand>.exe 文件，写完即触发并完成实时扫描，
                // 再移开旧文件并重命名就位，避免覆写时跟随链接。
                incomingPath = Path.Combine(finalDir,
                    Path.GetFileNameWithoutExtension(finalPath) + ".incoming-"
                    + Guid.NewGuid().ToString("N").Substring(0, 8) + ".exe");
                File.Copy(SelfExePath, incomingPath, false);
                if (!File.Exists(incomingPath) || new FileInfo(incomingPath).Length == 0)
                    throw new IOException("复制后的安装器文件为空");

                if (File.Exists(finalPath))
                {
                    backupPath = finalPath + ".bak-selfupdate";
                    DeleteWithRetry(backupPath);
                    MoveWithRetry(finalPath, backupPath);
                }

                MoveWithRetry(incomingPath, finalPath);
                incomingPath = null;

                if (backupPath != null)
                {
                    DeleteWithRetry(backupPath);
                    backupPath = null;
                }
                if (!samePath)
                    DeleteWithRetry(normOldExe);

                if (launchFinal)
                {
                    WaitUntilReadable(finalPath);
                    string selfCopy = SelfExePath;
                    string args = string.Equals(selfCopy, finalPath, StringComparison.OrdinalIgnoreCase)
                        ? ""
                        : JoinArguments(new[] { "--cleanup-temp", selfCopy });
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = finalPath,
                        Arguments = args,
                        UseShellExecute = true
                    });
                }
                return 0;
            }
            catch (Exception ex)
            {
                if (incomingPath != null)
                    DeleteWithRetry(incomingPath);
                if (backupPath != null && File.Exists(backupPath) && !string.IsNullOrEmpty(finalPath))
                {
                    try
                    {
                        DeleteWithRetry(finalPath);
                        MoveWithRetry(backupPath, finalPath);
                    }
                    catch { }
                }
                try { File.WriteAllText(logPath, "replace-self failed: " + ex); } catch { }
                if (showUiOnError) ShowSelfUpdateErrorDialog(ex.Message, logPath);
                return 1;
            }
            finally
            {
                if (replaceMutex != null)
                {
                    if (ownsMutex) try { replaceMutex.ReleaseMutex(); } catch { }
                    replaceMutex.Dispose();
                }
            }
        }

        private static void WaitUntilReadable(string path)
        {
            for (int i = 0; i < 20; i++)
            {
                try
                {
                    using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                        return;
                }
                catch { Thread.Sleep(250); }
            }
        }

        private static void MoveWithRetry(string src, string dst)
        {
            Exception last = null;
            for (int i = 0; i < 12; i++)
            {
                try
                {
                    File.SetAttributes(src, FileAttributes.Normal);
                    File.Move(src, dst);
                    return;
                }
                catch (Exception ex)
                {
                    last = ex;
                    Thread.Sleep(200);
                }
            }
            throw last ?? new IOException("无法移动文件：" + src);
        }

        private static void DeleteWithRetry(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
            for (int i = 0; i < 12; i++)
            {
                try
                {
                    File.SetAttributes(path, FileAttributes.Normal);
                    File.Delete(path);
                    return;
                }
                catch { Thread.Sleep(200); }
            }
        }

        private static string ComputeRenamedPath(string exePath, string version)
        {
            try
            {
                if (string.IsNullOrEmpty(version)) return exePath;
                string dir = Path.GetDirectoryName(exePath) ?? "";
                string name = Path.GetFileNameWithoutExtension(exePath);
                string ext = Path.GetExtension(exePath);

                var m = Regex.Match(name, @"v\d+(?:\.\d+)+", RegexOptions.IgnoreCase);
                if (!m.Success) return exePath;

                string renamed = name.Substring(0, m.Index) + "v" + version
                               + name.Substring(m.Index + m.Length);
                return Path.Combine(dir, renamed + ext);
            }
            catch { return exePath; }
        }

        internal static string SelfExePath => Process.GetCurrentProcess().MainModule.FileName;

        /// <summary>安装完成后顺带检查并多源回落下载最新词库；所有源不可达或哈希不符时安全跳过。</summary>
        internal static async Task<Result> CheckAsync(long localBuild, string localSha)
        {
            var outcome = new Result();
            try
            {
                string json = await FetchManifestAsync(ManifestUrls).ConfigureAwait(false);
                if (string.IsNullOrEmpty(json))
                {
                    outcome.Message = "manifest 不可达或签名无效，跳过词库更新";
                    return outcome;
                }

                Manifest remote = Manifest.Parse(json);
                if (localBuild > 0 && (remote.DictBuild <= 0 || remote.DictBuild <= localBuild))
                {
                    outcome.Message = "词库已是本地较新版本";
                    return outcome;
                }
                if (!string.IsNullOrEmpty(remote.DictVersion)
                    && string.Equals(remote.DictVersion, localSha, StringComparison.OrdinalIgnoreCase))
                {
                    outcome.Message = "词库已是最新";
                    return outcome;
                }
                if (string.IsNullOrEmpty(remote.DictSha256))
                {
                    outcome.Message = "线上清单缺少哈希，拒绝未校验的词库";
                    return outcome;
                }

                var candidates = BuildDictionaryCandidates(remote);
                if (candidates.Count == 0)
                {
                    outcome.Message = "词库地址不在允许列表，已拒绝";
                    return outcome;
                }

                byte[] matched = null;
                bool sawHashMismatch = false;
                foreach (string url in candidates)
                {
                    byte[] body = await FetchBytesAsync(url).ConfigureAwait(false);
                    if (body == null || body.Length == 0) continue;
                    string actual = Payload.Sha256OfBytes(body);
                    if (string.Equals(actual, remote.DictSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        matched = body;
                        break;
                    }
                    sawHashMismatch = true;
                }

                if (matched == null)
                {
                    outcome.Message = sawHashMismatch ? "词库哈希不符（镜像缓存未刷新），已跳过" : "词库下载失败";
                    return outcome;
                }

                outcome.HasUpdate = true;
                outcome.Dictionary = matched;
                outcome.Sha256 = remote.DictSha256.ToLowerInvariant();
                outcome.Build = remote.DictBuild;
                outcome.Message = "已获取新词库（" + (matched.Length / 1024) + " KB）";
                return outcome;
            }
            catch (Exception ex)
            {
                outcome.Message = "更新检查失败：" + ex.Message;
                return outcome;
            }
        }

        private static List<string> BuildDictionaryCandidates(Manifest remote)
        {
            var list = new List<string>(4);
            AddAllowedUrl(list, remote.UpdateDictionaryGitee);
            AddAllowedUrl(list, GiteeDictionaryUrl);
            AddAllowedUrl(list, remote.UpdateDictionary);
            AddAllowedUrl(list, MirrorUrl(remote.UpdateDictionary, "fastly.jsdelivr.net"));
            AddAllowedUrl(list, MirrorUrl(remote.UpdateDictionary, "cdn.jsdelivr.net"));
            return list;
        }

        private static string MirrorUrl(string url, string cdnHost)
        {
            if (string.IsNullOrEmpty(url)) return null;
            const string marker = "/SP2Chinese/";
            int i = url.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (i < 0) return null;
            string rest = url.Substring(i + marker.Length);
            if (rest.StartsWith("raw/main/", StringComparison.OrdinalIgnoreCase))
                rest = rest.Substring("raw/main/".Length);
            else if (rest.StartsWith("main/", StringComparison.OrdinalIgnoreCase))
                rest = rest.Substring("main/".Length);
            else
                return null;
            return "https://" + cdnHost + "/gh/baiyangmuzz/SP2Chinese@main/" + rest;
        }

        internal static bool IsAllowed(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            if (url.IndexOf("..", StringComparison.Ordinal) >= 0
                || url.IndexOf("%2e", StringComparison.OrdinalIgnoreCase) >= 0
                || url.IndexOf('\\') >= 0
                || url.IndexOf("%5c", StringComparison.OrdinalIgnoreCase) >= 0)
                return false;

            Uri u;
            if (!Uri.TryCreate(url, UriKind.Absolute, out u)) return false;
            if (u.Scheme != Uri.UriSchemeHttps) return false;
            if (!string.IsNullOrEmpty(u.UserInfo) || !string.IsNullOrEmpty(u.Query) || !string.IsNullOrEmpty(u.Fragment))
                return false;

            string host = u.Host.ToLowerInvariant();
            string path = u.AbsolutePath;

            if (host == "raw.githubusercontent.com" || host == "github.com")
                return path.StartsWith("/baiyangmuzz/SP2Chinese/", StringComparison.OrdinalIgnoreCase);
            if (host == "gitee.com")
                return path.StartsWith("/baiyangmuzz/sp2-chinese/", StringComparison.OrdinalIgnoreCase);
            if (host == "cdn.jsdelivr.net" || host == "fastly.jsdelivr.net")
                return path.StartsWith("/gh/baiyangmuzz/SP2Chinese/", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith("/gh/baiyangmuzz/SP2Chinese@", StringComparison.OrdinalIgnoreCase);
            return false;
        }

        private static HttpClient NewClient(bool allowRedirect = true)
        {
            var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                AllowAutoRedirect = allowRedirect
            };
            var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "SP2Chinese-Setup");
            return http;
        }

        private static async Task<string> FetchManifestAsync(IEnumerable<string> urls)
        {
            foreach (string url in urls)
            {
                try
                {
                    using (HttpClient http = NewClient())
                    {
                        byte[] body = await http.GetByteArrayAsync(url).ConfigureAwait(false);
                        if (body == null || body.Length < 40) continue;
                        string sig = null;
                        try { sig = await http.GetStringAsync(url + ".sig").ConfigureAwait(false); }
                        catch { }
                        if (!ManifestSignature.Verify(body, sig)) continue;

                        if (body.Length >= 3 && body[0] == 0xEF && body[1] == 0xBB && body[2] == 0xBF)
                        {
                            byte[] stripped = new byte[body.Length - 3];
                            Array.Copy(body, 3, stripped, 0, stripped.Length);
                            body = stripped;
                        }
                        string text = Encoding.UTF8.GetString(body);
                        if (!string.IsNullOrEmpty(text) && text.TrimEnd().EndsWith("}"))
                            return text;
                    }
                }
                catch { }
            }
            return null;
        }

        private static async Task<string> FetchTextAsync(IEnumerable<string> urls)
        {
            foreach (string url in urls)
            {
                try
                {
                    using (HttpClient http = NewClient())
                    {
                        string text = await http.GetStringAsync(url).ConfigureAwait(false);
                        if (!string.IsNullOrEmpty(text))
                        {
                            string trimmed = text.Trim();
                            if (trimmed.StartsWith("{") && trimmed.EndsWith("}"))
                                return text;
                        }
                    }
                }
                catch { }
            }
            return null;
        }

        private static async Task<byte[]> FetchBytesAsync(string url)
        {
            try
            {
                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                using (HttpClient http = NewClient())
                {
                    http.Timeout = Timeout.InfiniteTimeSpan;
                    using (var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false))
                    {
                        if (!resp.IsSuccessStatusCode) return null;
                        long? declared = resp.Content.Headers.ContentLength;
                        if (declared.HasValue && declared.Value > MaxBytes) return null;

                        using (Stream s = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        using (cts.Token.Register(() => { try { s.Close(); } catch { } }))
                        using (var ms = new MemoryStream())
                        {
                            var buf = new byte[64 * 1024];
                            int n;
                            while ((n = await s.ReadAsync(buf, 0, buf.Length, cts.Token).ConfigureAwait(false)) > 0)
                            {
                                if (ms.Length + n > MaxBytes) return null;
                                ms.Write(buf, 0, n);
                            }
                            return ms.ToArray();
                        }
                    }
                }
            }
            catch { return null; }
        }
    }
}
