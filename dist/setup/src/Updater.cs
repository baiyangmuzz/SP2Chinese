using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SP2Chinese.Setup
{
    /// <summary>
    /// 安装时顺带检查有没有更新的词库。
    ///
    /// 直接登录器里做这件事的意义：玩家装一次就拿到最新词库，不用先进游戏等热更新。
    /// 网络不通时静默跳过，绝不阻塞安装。
    /// 实现用 HttpClient（不再 depend 系统 curl.exe），并强制 TLS 校验。
    /// </summary>
    internal static class Updater
    {
        private static readonly string[] ManifestUrls =
        {
            // 国内优先走 Gitee 镜像；镜像不可达时再回落 GitHub / jsDelivr。
            "https://gitee.com/baiyangmuzz/sp2-chinese/raw/master/manifest.json",
            "https://raw.githubusercontent.com/baiyangmuzz/SP2Chinese/main/manifest.json",
            "https://fastly.jsdelivr.net/gh/baiyangmuzz/SP2Chinese@main/manifest.json",
            "https://cdn.jsdelivr.net/gh/baiyangmuzz/SP2Chinese@main/manifest.json"
        };

        private const int MaxBytes = 8 * 1024 * 1024;

        internal sealed class Result
        {
            public bool HasUpdate;
            public byte[] Dictionary;
            public string Sha256 = "";
            public long Build;
            public string Message = "";
        }

        /// <summary>线上版本信息，用于提示「有新版本安装包」。</summary>
        internal sealed class RemoteVersion
        {
            public bool Online;              // 是否成功取到 manifest
            public string ModVersion = "";
            public string ReleaseUrl = "";
            public string Message = "";
        }

        /// <summary>
        /// 只查版本号，不下载任何东西。
        /// 插件本体（DLL）改了必须换整个安装包，所以这里只提示，不自动替换。
        ///
        /// overrideManifestUrl 仅供测试：指向本地假 manifest 就能验证
        /// 「有新版本 / 已是最新 / 网络失败」三种分支，不必真去改线上文件。
        /// </summary>
        internal static async Task<RemoteVersion> CheckVersionAsync(string localVersion, string overrideManifestUrl = null)
        {
            var r = new RemoteVersion();
            try
            {
                string json = overrideManifestUrl != null
                    ? await FetchTextFromUrlAsync(overrideManifestUrl).ConfigureAwait(false)
                    : await FetchManifestAsync(ManifestUrls).ConfigureAwait(false);

                if (string.IsNullOrEmpty(json)) { r.Message = "网络不可用或 manifest 签名无效"; return r; }

                Manifest remote = Manifest.Parse(json);
                r.Online = true;
                r.ModVersion = remote.ModVersion;
                r.ReleaseUrl = "https://github.com/baiyangmuzz/SP2Chinese/releases/latest";

                if (CompareVersions(remote.ModVersion, localVersion) > 0)
                    r.Message = "新版 " + remote.ModVersion + " 可用（当前 " + localVersion + "）";
                else
                    r.Message = "已是最新版本（" + localVersion + "）";
                return r;
            }
            catch (Exception ex)
            {
                r.Message = "版本检查失败：" + ex.Message;
                return r;
            }
        }

        /// <summary>测试用：从任意 URL 取文本（支持 file:// 便于离线验证）。</summary>
        private static async Task<string> FetchTextFromUrlAsync(string url)
        {
            if (url.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                string path = new Uri(url).LocalPath;
                return File.Exists(path) ? File.ReadAllText(path, System.Text.Encoding.UTF8) : null;
            }
            using (HttpClient http = NewClient())
            {
                string text = await http.GetStringAsync(url).ConfigureAwait(false);
                return (text ?? "").TrimEnd().EndsWith("}") ? text : null;
            }
        }

        /// <summary>语义化版本比较：a &gt; b 返回正数。解析失败按相等处理，避免误报。</summary>
        private static int CompareVersions(string a, string b)
        {
            Version va, vb;
            if (!Version.TryParse(Normalize(a), out va)) return 0;
            if (!Version.TryParse(Normalize(b), out vb)) return 0;
            return va.CompareTo(vb);
        }

        /// <summary>把 "1.6.3" 补成可解析的 "1.6.3.0"。</summary>
        private static string Normalize(string v)
        {
            if (string.IsNullOrEmpty(v)) return "0.0.0.0";
            int dots = 0;
            foreach (char c in v) if (c == '.') dots++;
            while (dots < 3) { v += ".0"; dots++; }
            return v;
        }

        private const string ReleaseApi =
            "https://api.github.com/repos/baiyangmuzz/SP2Chinese/releases/latest";

        /// <summary>查询最新安装器版本与带校验的下载地址（优先 Gitee manifest，其次 GitHub API / 重定向）。</summary>
        internal static async Task<NewInstaller> CheckInstallerUpdateAsync(
            string localVersion, string overrideManifestUrl = null)
        {
            var viaManifest = await CheckInstallerViaManifest(localVersion, overrideManifestUrl)
                .ConfigureAwait(false);
            if (viaManifest.Available || viaManifest.Online) return viaManifest;

            var viaApi = await CheckInstallerViaApi(localVersion).ConfigureAwait(false);
            if (viaApi.Available || viaApi.Online) return viaApi;

            var viaHtml = await CheckInstallerViaHtml(localVersion).ConfigureAwait(false);
            if (viaHtml != null) return viaHtml;

            if (!string.IsNullOrEmpty(viaManifest.Message)) return viaManifest;
            if (string.IsNullOrEmpty(viaApi.Message)) viaApi.Message = "所有更新源都不可达";
            return viaApi;
        }

        /// <summary>通过 /releases/latest 重定向获取版本号；无哈希时仅提示手动下载。</summary>
        private static async Task<NewInstaller> CheckInstallerViaHtml(string localVersion)
        {
            try
            {
                using (HttpClient http = NewClient(AllowRedirect: false))
                using (var resp = await http.GetAsync(
                    "https://github.com/baiyangmuzz/SP2Chinese/releases/latest",
                    HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
                {
                    if (resp.StatusCode != HttpStatusCode.Found &&
                        resp.StatusCode != HttpStatusCode.MovedPermanently) return null;

                    string loc = resp.Headers.Location?.ToString() ?? "";
                    var m = System.Text.RegularExpressions.Regex.Match(
                        loc, @"releases/tag/v?(\d+\.\d+\.\d+)");
                    if (!m.Success) return null;

                    string ver = m.Groups[1].Value;
                    if (CompareVersions(ver, localVersion) > 0)
                    {
                        return new NewInstaller
                        {
                            Online = true,
                            Version = ver,
                            Message = "新版 " + ver + " 可用（API 不可达，请到 Releases 页面手动下载）",
                            DownloadUrl = "https://github.com/baiyangmuzz/SP2Chinese/releases/latest"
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

        /// <summary>
        /// 来源 2：manifest.json 的 setup 段。
        ///
        /// 为什么放在 API 之后、HTML 之前：api.github.com 被墙时这里仍然可达
        /// （raw.githubusercontent / jsDelivr），而且带 sha256 —— 有了哈希就能
        /// 安全地自动下载并替换，不必让用户自己去浏览器翻 Releases。
        /// </summary>
        private static async Task<NewInstaller> CheckInstallerViaManifest(
            string localVersion, string overrideManifestUrl = null)
        {
            var r = new NewInstaller();
            try
            {
                string json = overrideManifestUrl != null
                    ? await FetchTextFromUrlAsync(overrideManifestUrl).ConfigureAwait(false)
                    : await FetchManifestAsync(ManifestUrls).ConfigureAwait(false);
                if (string.IsNullOrEmpty(json)) { r.Message = "manifest 不可达或签名无效"; return r; }

                Manifest remote = Manifest.Parse(json);
                r.Online = true;

                if (string.IsNullOrEmpty(remote.SetupVersion))
                {
                    // 清单可达但还没写 setup 段（发布端尚未带上安装器信息）。
                    // 标 Online=false 让调用方继续走 HTML 兜底，而不是停在这里。
                    r.Online = false;
                    r.Message = "manifest 无 setup 段（发布端未写入安装器信息）";
                    return r;
                }
                if (!IsValidVersion(remote.SetupVersion))
                {
                    r.Message = "manifest 版本号格式异常，无法自动更新";
                    return r;
                }
                r.Version = remote.SetupVersion;

                if (CompareVersions(remote.SetupVersion, localVersion) <= 0)
                {
                    r.Message = "安装器已是最新（" + localVersion + "）";
                    return r;
                }

                // 明确存在 setup 段但缺哈希或地址不合法时，保持 Online=true，阻止降级到无签名路径。
                if (string.IsNullOrEmpty(remote.SetupSha256) ||
                    (string.IsNullOrEmpty(remote.SetupUrl) && string.IsNullOrEmpty(remote.SetupUrlGitee)))
                {
                    r.Message = "新版 " + remote.SetupVersion + " 可用，但缺哈希/地址，请到 Releases 手动下载";
                    return r;
                }
                string url = remote.SetupUrlGitee;
                if (string.IsNullOrEmpty(url) || !IsAllowed(url)) url = remote.SetupUrl;
                if (!IsAllowed(url))
                {
                    r.Message = "新版 " + remote.SetupVersion + " 的下载地址不在允许列表，请到 Releases 手动下载";
                    return r;
                }

                r.Available = true;
                r.DownloadUrl = url;
                r.Sha256 = remote.SetupSha256;
                r.Size = remote.SetupSize;
                r.Message = "安装器新版 " + remote.SetupVersion + " 可用";
                return r;
            }
            catch (Exception ex)
            {
                r.Message = "manifest 检查失败：" + ex.Message;
                return r;
            }
        }

        /// <summary>来源 1：api.github.com 的结构化数据。</summary>
        private static async Task<NewInstaller> CheckInstallerViaApi(string localVersion)
        {
            var r = new NewInstaller();
            try
            {
                string json = await FetchTextAsync(new[] { ReleaseApi + "?per_page=1" })
                    .ConfigureAwait(false);
                if (string.IsNullOrEmpty(json)) { r.Message = "api.github.com 不可达"; return r; }

                r.Online = true;
                MiniJson release = MiniJson.Parse(json) as MiniJson;
                if (release == null) { r.Message = "Releases 返回格式异常"; return r; }

                object tagObj;
                if (!release.TryGet("tag_name", out tagObj)) { r.Message = "Releases 无 tag"; return r; }
                string tag = Convert.ToString(tagObj);
                string version = tag.TrimStart('v', 'V');
                if (!IsValidVersion(version)) { r.Message = "Releases 版本号格式异常"; return r; }
                r.Version = version;

                if (CompareVersions(r.Version, localVersion) <= 0)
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

        internal sealed class NewInstaller
        {
            public bool Available;
            public bool Online;              // 至少连上了一个来源（哪怕拿不到附件明细）
            public string Version = "";
            public string DownloadUrl = "";
            public long Size;
            public string Sha256 = "";      // GitHub API 的 digest 字段（sha256:xxx）
            public string Message = "";
        }

        /// <summary>下载新版安装器到临时目录并强制校验哈希、白名单与版本号格式。失败返回 null。</summary>
        internal static async Task<string> DownloadInstallerAsync(NewInstaller info)
        {
            if (info == null || string.IsNullOrEmpty(info.Sha256)
                || !IsAllowed(info.DownloadUrl) || !IsValidVersion(info.Version))
                return null;

            try
            {
                byte[] body = await FetchBytesAsync(info.DownloadUrl).ConfigureAwait(false);
                if (body == null || body.Length == 0) return null;
                if (info.Size > 0 && body.Length != info.Size) return null;
                if (!string.Equals(Payload.Sha256OfBytes(body), info.Sha256, StringComparison.OrdinalIgnoreCase))
                    return null;

                string path = Path.Combine(Path.GetTempPath(),
                    "SP2Chinese-Setup-" + info.Version + ".exe");
                File.WriteAllBytes(path, body);
                return path;
            }
            catch { return null; }
        }

        private static bool IsValidVersion(string version)
        {
            return !string.IsNullOrEmpty(version)
                && System.Text.RegularExpressions.Regex.IsMatch(version, @"^\d+(\.\d+)*$");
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
            return Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture);
        }

        private static long Long2(MiniJson node, string key)
        {
            return long.TryParse(Str2(node, key) ?? "", out long l) ? l : 0;
        }

        /// <summary>启动新下载的安装器（--replace-self）并在本进程退出后完成替换与重启。</summary>
        internal static void ScheduleSelfReplace(string newExePath, string newVersion)
        {
            if (string.IsNullOrEmpty(newExePath) || !IsValidVersion(newVersion))
                throw new ArgumentException("无效的自更新参数");

            string current = Process.GetCurrentProcess().MainModule.FileName;

            var psi = new ProcessStartInfo
            {
                FileName = newExePath,
                Arguments = "--replace-self \"" + current + "\" "
                          + Process.GetCurrentProcess().Id + " \"" + newVersion + "\"",
                UseShellExecute = true          // 走 shell，继承当前提权令牌
            };
            Process.Start(psi);
        }

        /// <summary>
        /// --replace-self 模式：等旧进程退出后，将新版本复制到目标版本文件名，删掉旧文件，
        /// 再以正常方式启动新版本（并附带 --cleanup-temp 清理临时下载文件）。
        ///
        /// 相比先 Move 再 Rename 的两步搬运：直接 Copy 到最终版本路径可跨盘符（C:→D:），
        /// 不会触发 Windows 禁止对运行中 exe 二次移动或跨卷移动的限制。
        /// </summary>
        internal static int RunReplaceSelf(string oldExePath, string oldPidStr,
                                           string newVersion, string logPath)
        {
            try
            {
                if (!int.TryParse(oldPidStr, out int oldPid)) return 1;
                if (string.IsNullOrEmpty(oldExePath) || !Path.IsPathRooted(oldExePath)
                    || !oldExePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    return 1;
                if (!IsValidVersion(newVersion)) return 1;

                // 等旧进程完全退出（最多 15 秒）
                for (int i = 0; i < 60; i++)
                {
                    try { Process.GetProcessById(oldPid); Thread.Sleep(250); }
                    catch (ArgumentException) { break; }   // 进程已不存在
                }

                string finalPath = ComputeRenamedPath(oldExePath, newVersion);
                bool samePath = string.Equals(finalPath, oldExePath, StringComparison.OrdinalIgnoreCase);

                // 目标路径若已存在，先清只读属性以便覆盖（旧进程刚退出时留一点重试窗口给杀软/Explorer 释放句柄）
                DeleteWithRetry(finalPath);
                File.Copy(SelfExePath, finalPath, true);

                if (!samePath)
                    DeleteWithRetry(oldExePath);

                // 以正常方式启动新版本，并顺手清理临时下载的 SelfExePath
                string selfCopy = SelfExePath;
                string args = string.Equals(selfCopy, finalPath, StringComparison.OrdinalIgnoreCase)
                    ? ""
                    : "--cleanup-temp \"" + selfCopy + "\"";
                Process.Start(new ProcessStartInfo
                {
                    FileName = finalPath,
                    Arguments = args,
                    UseShellExecute = true
                });
                return 0;
            }
            catch (Exception ex)
            {
                try { File.WriteAllText(logPath, "replace-self failed: " + ex); } catch { }
                return 1;
            }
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
                catch
                {
                    Thread.Sleep(200);
                }
            }
        }

        /// <summary>
        /// 计算新版本号对应的目标路径，例如
        ///   SP2Chinese-Setup-v1.8.0.exe → SP2Chinese-Setup-v1.8.2.exe
        /// 文件名里没有版本号时原样返回。
        /// </summary>
        private static string ComputeRenamedPath(string exePath, string version)
        {
            try
            {
                if (string.IsNullOrEmpty(version)) return exePath;
                string dir = Path.GetDirectoryName(exePath) ?? "";
                string name = Path.GetFileNameWithoutExtension(exePath);
                string ext = Path.GetExtension(exePath);

                var m = System.Text.RegularExpressions.Regex.Match(
                    name, @"v\d+(?:\.\d+)+", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (!m.Success) return exePath;

                string renamed = name.Substring(0, m.Index) + "v" + version
                               + name.Substring(m.Index + m.Length);
                return Path.Combine(dir, renamed + ext);
            }
            catch { return exePath; }
        }

        /// <summary>当前正在运行的 exe 路径（--replace-self 模式下 = 新下载的那个）。</summary>
        internal static string SelfExePath
        {
            get { return Process.GetCurrentProcess().MainModule.FileName; }
        }

        /// <summary>检查并下载比本地更新的词库；没有更新或网络失败时 HasUpdate=false。</summary>
        internal static async Task<Result> CheckAsync(long localBuild, string localSha)
        {
            var outcome = new Result();
            try
            {
                string json = await FetchManifestAsync(ManifestUrls).ConfigureAwait(false);
                if (string.IsNullOrEmpty(json)) { outcome.Message = "manifest 不可达或签名无效，跳过词库更新"; return outcome; }

                Manifest remote = Manifest.Parse(json);
                if (remote.DictBuild > 0 && remote.DictBuild <= localBuild)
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
                if (!IsAllowed(remote.UpdateDictionary))
                {
                    outcome.Message = "词库地址不在允许列表，已拒绝";
                    return outcome;
                }

                byte[] body = await FetchBytesAsync(remote.UpdateDictionary).ConfigureAwait(false);
                if (body == null)
                {
                    outcome.Message = "词库下载失败";
                    return outcome;
                }

                string actual = Payload.Sha256OfBytes(body);
                if (!string.Equals(actual, remote.DictSha256, StringComparison.OrdinalIgnoreCase))
                {
                    outcome.Message = "词库哈希不符，已丢弃";
                    return outcome;
                }

                outcome.HasUpdate = true;
                outcome.Dictionary = body;
                outcome.Sha256 = actual;
                outcome.Build = remote.DictBuild;
                outcome.Message = "已获取新词库（" + (body.Length / 1024) + " KB）";
                return outcome;
            }
            catch (Exception ex)
            {
                outcome.Message = "更新检查失败：" + ex.Message;
                return outcome;
            }
        }

        private static bool IsAllowed(string url)
        {
            Uri u;
            if (!Uri.TryCreate(url, UriKind.Absolute, out u)) return false;
            if (u.Scheme != Uri.UriSchemeHttps) return false;
            string host = u.Host.ToLowerInvariant();
            return host == "raw.githubusercontent.com" || host == "github.com"
                || host == "gitee.com" || host == "foruda.gitee.com"
                || host.EndsWith(".jsdelivr.net", StringComparison.Ordinal);
        }

        private static HttpClient NewClient(bool AllowRedirect = true)
        {
            var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                AllowAutoRedirect = AllowRedirect
            };
            var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "SP2Chinese-Setup");
            return http;
        }

        /// <summary>
        /// 取 manifest 并强制验签：manifest.json 与 manifest.json.sig 从同一个源取，
        /// 任何字节改动都会让 RSA 校验失败。验签失败换下一个源；全部失败返回 null。
        /// </summary>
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
                        if (!string.IsNullOrEmpty(text) && text.TrimEnd().EndsWith("}")
                            && text.Contains("\"dictSha256\""))
                            return text;
                    }
                }
                catch { /* 换下一个源 */ }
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
                catch { /* 换下一个源 */ }
            }
            return null;
        }

        private static async Task<byte[]> FetchBytesAsync(string url)
        {
            try
            {
                using (HttpClient http = NewClient())
                using (var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
                {
                    if (!resp.IsSuccessStatusCode) return null;
                    long? declared = resp.Content.Headers.ContentLength;
                    if (declared.HasValue && declared.Value > MaxBytes) return null;

                    using (Stream s = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    using (var ms = new MemoryStream())
                    {
                        var buf = new byte[64 * 1024];
                        int n;
                        while ((n = await s.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false)) > 0)
                        {
                            if (ms.Length + n > MaxBytes) return null;
                            ms.Write(buf, 0, n);
                        }
                        return ms.ToArray();
                    }
                }
            }
            catch { return null; }
        }
    }
}
