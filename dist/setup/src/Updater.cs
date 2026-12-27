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

        private const int MaxManifestBytes = 256 * 1024;
        private const int MaxSignatureBytes = 4 * 1024;
        private const int MaxApiBytes = 1024 * 1024;
        private const int MaxBytes = 8 * 1024 * 1024;
        private const int MaxRedirects = 5;

        internal sealed class DictionaryResult
        {
            public DictionaryUpdate Update;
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
                summary.Dict = EvaluateDictStatus(remote, localVersion, localBuild, localSha);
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
            byte[] body = await FetchBytesAsync(url, MaxManifestBytes, allowReleaseAssetRedirect: false).ConfigureAwait(false);
            if (body == null || body.Length == 0) return null;
            string text = Encoding.UTF8.GetString(StripBom(body));
            return text.TrimEnd().EndsWith("}") ? text : null;
        }

        private static RemoteVersion EvaluatePluginVersion(Manifest remote, string localVersion)
        {
            var r = new RemoteVersion
            {
                Online = true,
                ModVersion = remote.ModVersion,
                ReleaseUrl = ReleaseUrl
            };
            if (!UpdatePolicy.TryCompareVersions(remote.ModVersion, localVersion, out int cmp))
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

        private static DictStatus EvaluateDictStatus(Manifest remote, string localVersion, long localBuild, string localSha)
        {
            var d = new DictStatus { Online = true, Build = remote.DictBuild };
            string reason = UpdatePolicy.DictionaryUnavailableReason(remote.ModVersion, localVersion,
                remote.DictBuild, localBuild, remote.DictVersion, localSha);
            if (reason != null)
            {
                d.Message = reason;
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

            if (!UpdatePolicy.TryCompareVersions(remote.SetupVersion, localVersion, out int cmp))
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
            if (!IsValidSha256(remote.SetupSha256))
            {
                r.Message = "新版 " + remote.SetupVersion + " 可用，但校验哈希缺失或格式异常，请到 Releases 手动下载";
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
                    var m = Regex.Match(loc, @"releases/tag/v?(\d+(?:\.\d+)+(?:-[0-9A-Za-z.-]+)?)");
                    if (!m.Success) return null;

                    string ver = m.Groups[1].Value;
                    if (UpdatePolicy.TryCompareVersions(ver, localVersion, out int cmp) && cmp > 0)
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
                string rawTag = (Convert.ToString(tagObj, CultureInfo.InvariantCulture) ?? "").Trim();
                string version = rawTag.Length > 0 && (rawTag[0] == 'v' || rawTag[0] == 'V')
                    ? rawTag.Substring(1) : rawTag;
                if (!IsValidVersion(version)) { r.Message = "Releases 版本号格式异常"; return r; }
                r.Version = version;

                if (!UpdatePolicy.TryCompareVersions(r.Version, localVersion, out int cmp) || cmp <= 0)
                {
                    r.Message = "安装器已是最新（" + localVersion + "）";
                    return r;
                }

                List<object> assets = Manifest.Arr(release, "assets");
                if (assets == null) { r.Message = "Releases 无附件"; return r; }
                bool foundAsset = false;
                foreach (object item in assets)
                {
                    MiniJson a = item as MiniJson;
                    if (a == null) continue;
                    string name = Manifest.Str(a, "name").ToLowerInvariant();
                    if (!name.StartsWith("sp2chinese-setup-") || !name.EndsWith(".exe")) continue;

                    foundAsset = true;
                    string url = Manifest.Str(a, "browser_download_url");
                    string digest = Manifest.Str(a, "digest");
                    string sha256 = digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
                        ? digest.Substring(7)
                        : "";
                    if (!IsAllowed(url) || !IsValidSha256(sha256))
                    {
                        r.Message = "新版 " + r.Version + " 可用（缺少校验哈希或下载地址无效，请到 Releases 手动下载）";
                        return r;
                    }

                    r.Available = true;
                    r.DownloadUrl = url;
                    AddAllowedUrl(r.DownloadUrls, url);
                    r.Size = Manifest.Long(a, "size");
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

        /// <summary>按 Gitee → GitHub 顺序下载新版安装器，校验大小与 SHA256 通过后写入独立随机临时目录。</summary>
        internal static async Task<string> DownloadInstallerAsync(NewInstaller info)
        {
            if (info == null || !IsValidSha256(info.Sha256) || !IsValidVersion(info.Version))
                return null;

            var urls = new List<string>();
            foreach (string u in info.DownloadUrls) AddAllowedUrl(urls, u);
            AddAllowedUrl(urls, info.DownloadUrl);
            if (urls.Count == 0) return null;

            foreach (string url in urls)
            {
                try
                {
                    byte[] body = await FetchBytesAsync(url, MaxBytes, allowReleaseAssetRedirect: true).ConfigureAwait(false);
                    if (body == null || body.Length == 0) continue;
                    if (info.Size > 0 && body.Length != info.Size) continue;
                    if (!string.Equals(Payload.Sha256OfBytes(body), info.Sha256, StringComparison.OrdinalIgnoreCase))
                        continue;

                    string path = PathSafety.CreateSecureTempFilePath(
                        "sp2setup", "SP2Chinese-Setup-" + info.Version + ".exe");
                    PathSafety.WriteNewFile(path, body);
                    return path;
                }
                catch { }
            }
            return null;
        }

        private static bool IsValidVersion(string version)
        {
            return !string.IsNullOrEmpty(version)
                && version.IndexOf("..", StringComparison.Ordinal) < 0
                && Regex.IsMatch(version, @"^\d+(?:\.\d+)+(?:-[0-9A-Za-z.-]+)?$");
        }

        private static bool IsValidSha256(string sha256)
        {
            if (string.IsNullOrEmpty(sha256) || sha256.Length != 64) return false;
            for (int i = 0; i < 64; i++)
            {
                char c = sha256[i];
                bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!hex) return false;
            }
            return true;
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

        internal static void ScheduleSelfReplace(string newExePath, string newVersion, string expectedSha256 = null)
        {
            if (string.IsNullOrEmpty(newExePath) || !IsValidVersion(newVersion) || !IsSafeTempInstallerPath(newExePath))
                throw new ArgumentException("无效的自更新参数");
            if (!string.IsNullOrEmpty(expectedSha256))
            {
                string actual = Payload.Sha256OfFile(newExePath);
                if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("启动前复核安装包哈希失败，已中止自更新");
            }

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
                if (!fileName.StartsWith("SP2Chinese-Setup-", StringComparison.OrdinalIgnoreCase)
                    || !fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    return false;
                if (PathSafety.HasReparsePoint(full)) return false;
                if (File.Exists(full) && !PathSafety.HasSingleHardLink(full)) return false;
                return true;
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

        private static bool IsOwnInstallerBinary(string fullPath)
        {
            try
            {
                if (!File.Exists(fullPath)) return false;
                if (PathSafety.HasReparsePoint(fullPath)) return false;
                if (!PathSafety.HasSingleHardLink(fullPath)) return false;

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
            bool movedOldToBackup = false;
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
                    string candidateBackup = finalPath + ".bak-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                    PathSafety.MoveFileWithRetry(finalPath, candidateBackup);
                    backupPath = candidateBackup;
                    movedOldToBackup = true;
                }

                PathSafety.MoveFileWithRetry(incomingPath, finalPath);
                incomingPath = null;

                if (movedOldToBackup && backupPath != null)
                {
                    PathSafety.DeleteFileWithRetry(backupPath);
                    backupPath = null;
                    movedOldToBackup = false;
                }
                if (!samePath)
                    PathSafety.DeleteFileWithRetry(normOldExe);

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
                    PathSafety.DeleteFileWithRetry(incomingPath);
                if (movedOldToBackup && backupPath != null && File.Exists(backupPath) && !string.IsNullOrEmpty(finalPath))
                {
                    try
                    {
                        PathSafety.DeleteFileWithRetry(finalPath);
                        PathSafety.MoveFileWithRetry(backupPath, finalPath);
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

        private static string ComputeRenamedPath(string exePath, string version)
        {
            try
            {
                if (string.IsNullOrEmpty(version)) return exePath;
                string dir = Path.GetDirectoryName(exePath) ?? "";
                string name = Path.GetFileNameWithoutExtension(exePath);
                string ext = Path.GetExtension(exePath);

                var m = Regex.Match(name, @"v\d+(?:\.\d+)+(?:-[0-9A-Za-z.-]+)?", RegexOptions.IgnoreCase);
                if (!m.Success) return exePath;

                string renamed = name.Substring(0, m.Index) + "v" + version
                               + name.Substring(m.Index + m.Length);
                return Path.Combine(dir, renamed + ext);
            }
            catch { return exePath; }
        }

        internal static string SelfExePath => Process.GetCurrentProcess().MainModule.FileName;

        internal static async Task<DictionaryResult> FetchDictionaryAsync(string localVersion, long localBuild, string localSha)
        {
            var outcome = new DictionaryResult();
            try
            {
                string json = await FetchManifestAsync(ManifestUrls).ConfigureAwait(false);
                if (string.IsNullOrEmpty(json))
                {
                    outcome.Message = "manifest 不可达或签名无效，跳过词库更新";
                    return outcome;
                }

                Manifest remote = Manifest.Parse(json);
                var status = EvaluateDictStatus(remote, localVersion, localBuild, localSha);
                if (!status.HasUpdate)
                {
                    outcome.Message = status.Message;
                    return outcome;
                }

                var candidates = BuildDictionaryCandidates(remote);
                if (candidates.Count == 0)
                {
                    outcome.Message = "词库地址不在允许列表，已拒绝";
                    return outcome;
                }

                long expectedSize = remote.Files.TryGetValue("BepInEx/plugins/SP2Chinese/dictionary_zh_cn.tsv", out var dictMeta) ? dictMeta.Size : 0;
                byte[] matched = null;
                bool sawHashMismatch = false;
                foreach (string url in candidates)
                {
                    byte[] body = await FetchBytesAsync(url, MaxBytes, allowReleaseAssetRedirect: false).ConfigureAwait(false);
                    if (body == null || body.Length == 0) continue;
                    if (expectedSize > 0 && body.Length != expectedSize)
                    {
                        sawHashMismatch = true;
                        continue;
                    }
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

                outcome.Update = new DictionaryUpdate(matched, remote.DictBuild, remote.DictSha256);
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

        private static bool HasUnsafePathSegment(string value)
        {
            return value.IndexOf("..", StringComparison.Ordinal) >= 0
                || value.IndexOf("%2e", StringComparison.OrdinalIgnoreCase) >= 0
                || value.IndexOf('\\') >= 0
                || value.IndexOf("%5c", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsAllowedRepoHostAndPath(string host, string path, bool allowGiteeRawCdn)
        {
            if (host == "raw.githubusercontent.com" || host == "github.com")
                return path.StartsWith("/baiyangmuzz/SP2Chinese/", StringComparison.OrdinalIgnoreCase);
            if (host == "gitee.com" || (allowGiteeRawCdn && host == "raw.giteeusercontent.com"))
                return path.StartsWith("/baiyangmuzz/sp2-chinese/", StringComparison.OrdinalIgnoreCase);
            if (host == "cdn.jsdelivr.net" || host == "fastly.jsdelivr.net")
                return path.StartsWith("/gh/baiyangmuzz/SP2Chinese/", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith("/gh/baiyangmuzz/SP2Chinese@", StringComparison.OrdinalIgnoreCase);
            return false;
        }

        internal static bool IsAllowed(string url)
        {
            if (string.IsNullOrWhiteSpace(url) || HasUnsafePathSegment(url)) return false;

            Uri u;
            if (!Uri.TryCreate(url, UriKind.Absolute, out u)) return false;
            if (u.Scheme != Uri.UriSchemeHttps || !u.IsDefaultPort) return false;
            if (!string.IsNullOrEmpty(u.UserInfo) || !string.IsNullOrEmpty(u.Query) || !string.IsNullOrEmpty(u.Fragment))
                return false;

            return IsAllowedRepoHostAndPath(u.Host.ToLowerInvariant(), u.AbsolutePath, allowGiteeRawCdn: false);
        }

        internal static bool IsAllowedRedirect(Uri u, bool allowReleaseAssetRedirect)
        {
            if (u == null || !u.IsAbsoluteUri) return false;
            if (u.Scheme != Uri.UriSchemeHttps || !u.IsDefaultPort) return false;
            if (!string.IsNullOrEmpty(u.UserInfo) || !string.IsNullOrEmpty(u.Fragment)) return false;
            if (HasUnsafePathSegment(u.AbsolutePath)) return false;

            string host = u.Host.ToLowerInvariant();
            if (host == "raw.giteeusercontent.com")
                return IsAllowedRepoHostAndPath(host, u.AbsolutePath, allowGiteeRawCdn: true);

            if (allowReleaseAssetRedirect)
            {
                if (host == "release-assets.githubusercontent.com"
                    || host == "objects.githubusercontent.com"
                    || host == "github-releases.githubusercontent.com"
                    || host == "foruda.gitee.com"
                    || host == "release.gitee.com")
                    return true;
            }

            if (!string.IsNullOrEmpty(u.Query)) return false;
            return IsAllowedRepoHostAndPath(host, u.AbsolutePath, allowGiteeRawCdn: false);
        }

        private static bool IsAllowedApiUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url) || HasUnsafePathSegment(url)) return false;
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri u)) return false;
            return u.Scheme == Uri.UriSchemeHttps && u.IsDefaultPort
                && string.IsNullOrEmpty(u.UserInfo) && string.IsNullOrEmpty(u.Fragment)
                && string.Equals(u.Host, "api.github.com", StringComparison.OrdinalIgnoreCase)
                && u.AbsolutePath.StartsWith("/repos/baiyangmuzz/SP2Chinese/", StringComparison.OrdinalIgnoreCase);
        }

        private static HttpClient NewClient(bool allowRedirect = false)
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

        private static byte[] StripBom(byte[] body)
        {
            if (body.Length >= 3 && body[0] == 0xEF && body[1] == 0xBB && body[2] == 0xBF)
            {
                byte[] stripped = new byte[body.Length - 3];
                Array.Copy(body, 3, stripped, 0, stripped.Length);
                return stripped;
            }
            return body;
        }

        private static async Task<string> FetchManifestAsync(IEnumerable<string> urls)
        {
            foreach (string url in urls)
            {
                try
                {
                    byte[] body = await FetchBytesAsync(url, MaxManifestBytes, allowReleaseAssetRedirect: false).ConfigureAwait(false);
                    if (body == null || body.Length < 40) continue;
                    byte[] sigBytes = await FetchBytesAsync(url + ".sig", MaxSignatureBytes, allowReleaseAssetRedirect: false).ConfigureAwait(false);
                    string sig = sigBytes == null ? null : Encoding.UTF8.GetString(StripBom(sigBytes));
                    if (!ManifestSignature.Verify(body, sig)) continue;

                    string text = Encoding.UTF8.GetString(StripBom(body));
                    if (!string.IsNullOrEmpty(text) && text.TrimEnd().EndsWith("}"))
                        return text;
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
                    byte[] body = await FetchBytesAsync(url, MaxApiBytes, allowReleaseAssetRedirect: false, allowApiHost: true).ConfigureAwait(false);
                    if (body == null || body.Length == 0) continue;
                    string text = Encoding.UTF8.GetString(StripBom(body));
                    string trimmed = text.Trim();
                    if (trimmed.StartsWith("{") && trimmed.EndsWith("}"))
                        return text;
                }
                catch { }
            }
            return null;
        }

        private static bool IsRedirectStatus(int code)
        {
            return code == 301 || code == 302 || code == 303 || code == 307 || code == 308;
        }

        private static async Task<byte[]> FetchBytesAsync(
            string url, int maxBytes, bool allowReleaseAssetRedirect, bool allowApiHost = false)
        {
            if (!(IsAllowed(url) || (allowApiHost && IsAllowedApiUrl(url)))) return null;
            try
            {
                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                using (HttpClient http = NewClient(allowRedirect: false))
                {
                    http.Timeout = Timeout.InfiniteTimeSpan;
                    var current = new Uri(url, UriKind.Absolute);
                    for (int hop = 0; hop <= MaxRedirects; hop++)
                    {
                        using (var resp = await http.GetAsync(current, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false))
                        {
                            int code = (int)resp.StatusCode;
                            if (IsRedirectStatus(code))
                            {
                                if (hop == MaxRedirects || resp.Headers.Location == null) return null;
                                Uri next = resp.Headers.Location.IsAbsoluteUri
                                    ? resp.Headers.Location
                                    : new Uri(current, resp.Headers.Location);
                                if (!IsAllowedRedirect(next, allowReleaseAssetRedirect)) return null;
                                current = next;
                                continue;
                            }

                            if (!resp.IsSuccessStatusCode) return null;
                            long? declared = resp.Content.Headers.ContentLength;
                            if (declared.HasValue && declared.Value > maxBytes) return null;

                            using (Stream s = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                            using (cts.Token.Register(() => { try { s.Close(); } catch { } }))
                            using (var ms = new MemoryStream())
                            {
                                var buf = new byte[Math.Min(64 * 1024, maxBytes)];
                                int n;
                                while ((n = await s.ReadAsync(buf, 0, buf.Length, cts.Token).ConfigureAwait(false)) > 0)
                                {
                                    if (ms.Length + n > maxBytes) return null;
                                    ms.Write(buf, 0, n);
                                }
                                return ms.ToArray();
                            }
                        }
                    }
                    return null;
                }
            }
            catch { return null; }
        }
    }
}
