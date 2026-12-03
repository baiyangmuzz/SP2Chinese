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
    /// 安裝時順帶檢查有沒有更新的詞庫。
    ///
    /// 直接登入器裡做這件事的意義：玩家裝一次就拿到最新詞庫，不用先進遊戲等熱更新。
    /// 網路不通時靜默跳過，絕不阻塞安裝。
    /// 實現用 HttpClient（不再 depend 系統 curl.exe），並強制 TLS 校驗。
    /// </summary>
    internal static class Updater
    {
        private static readonly string[] ManifestUrls =
        {
            // 國內優先走 Gitee 映象；映象不可達時再回落 GitHub / jsDelivr。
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

        /// <summary>線上版本資訊，用於提示「有新版本安裝包」。</summary>
        internal sealed class RemoteVersion
        {
            public bool Online;              // 是否成功取到 manifest
            public string ModVersion = "";
            public string ReleaseUrl = "";
            public string Message = "";
        }

        /// <summary>
        /// 只查版本號，不下載任何東西。
        /// 外掛本體（DLL）改了必須換整個安裝包，所以這裡只提示，不自動替換。
        ///
        /// overrideManifestUrl 僅供測試：指向本地假 manifest 就能驗證
        /// 「有新版本 / 已是最新 / 網路失敗」三種分支，不必真去改線上檔案。
        /// </summary>
        internal static async Task<RemoteVersion> CheckVersionAsync(string localVersion, string overrideManifestUrl = null)
        {
            var r = new RemoteVersion();
            try
            {
                string json = overrideManifestUrl != null
                    ? await FetchTextFromUrlAsync(overrideManifestUrl).ConfigureAwait(false)
                    : await FetchManifestAsync(ManifestUrls).ConfigureAwait(false);

                if (string.IsNullOrEmpty(json)) { r.Message = "網路不可用或 manifest 簽名無效"; return r; }

                Manifest remote = Manifest.Parse(json);
                r.Online = true;
                r.ModVersion = remote.ModVersion;
                r.ReleaseUrl = "https://github.com/baiyangmuzz/SP2Chinese/releases/latest";

                if (CompareVersions(remote.ModVersion, localVersion) > 0)
                    r.Message = "新版 " + remote.ModVersion + " 可用（當前 " + localVersion + "）";
                else
                    r.Message = "已是最新版本（" + localVersion + "）";
                return r;
            }
            catch (Exception ex)
            {
                r.Message = "版本檢查失敗：" + ex.Message;
                return r;
            }
        }

        /// <summary>測試用：從任意 URL 取文字（支援 file:// 便於離線驗證）。</summary>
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

        /// <summary>語義化版本比較：a &gt; b 返回正數。解析失敗按相等處理，避免誤報。</summary>
        private static int CompareVersions(string a, string b)
        {
            Version va, vb;
            if (!Version.TryParse(Normalize(a), out va)) return 0;
            if (!Version.TryParse(Normalize(b), out vb)) return 0;
            return va.CompareTo(vb);
        }

        /// <summary>把 "1.6.3" 補成可解析的 "1.6.3.0"。</summary>
        private static string Normalize(string v)
        {
            if (string.IsNullOrEmpty(v)) return "0.0.0.0";
            int dots = 0;
            foreach (char c in v) if (c == '.') dots++;
            while (dots < 3) { v += ".0"; dots++; }
            return v;
        }

        // ════════════════════════════════════════════════════════════
        // 安裝器自更新
        //
        // 米哈遊啟動器能自動更新，靠的是「下載新程式 → 退出 → 替換 → 重啟」。
        // Windows 不允許覆蓋正在執行的 exe，所以替換必須由一個第三方程序
        // 在本程序退出後完成 —— 標準做法是寫一個 cmd 指令碼：
        //   等待舊程序退出 → 覆蓋 → 刪除自身 → 啟動新 exe
        //
        // 下載源用 GitHub Releases 的 latest 直鏈（瀏覽器會 302 到實際檔案）。
        // 必須校驗雜湊：下載的是即將執行的程式，比詞庫更敏感。
        // ════════════════════════════════════════════════════════════

        private const string ReleaseApi =
            "https://api.github.com/repos/baiyangmuzz/SP2Chinese/releases/latest";

        /// <summary>
        /// 查「最新安裝器版本 + 可校驗的下載地址」。
        ///
        /// 更新檢查優先走 Gitee，GitHub 只做兜底：
        ///   1. manifest 的 setup 段 —— Gitee 映象優先，失敗再走 raw.githubusercontent / jsDelivr；
        ///      帶 sha256，可以安全自動下載。
        ///   2. api.github.com —— 資訊最全，但國內經常不可達。
        ///   3. github.com/releases/latest 的重定向 —— 只能拿到版本號，無雜湊，
        ///      僅提示使用者手動下載（fail-closed：沒有雜湊絕不自動替換）。
        /// </summary>
        internal static async Task<NewInstaller> CheckInstallerUpdateAsync(
            string localVersion, string overrideManifestUrl = null)
        {
            // 1) manifest 的 setup 段：Gitee 優先，且帶 sha256
            var viaManifest = await CheckInstallerViaManifest(localVersion, overrideManifestUrl)
                .ConfigureAwait(false);
            if (viaManifest.Available || viaManifest.Online) return viaManifest;

            // 2) 官方 API：Gitee manifest 不可達時的兜底
            var viaApi = await CheckInstallerViaApi(localVersion).ConfigureAwait(false);
            if (viaApi.Available || viaApi.Online) return viaApi;

            // 3) github.com 重定向：只能拿到版本號，無雜湊 → 只提示手動下載
            var viaHtml = await CheckInstallerViaHtml(localVersion).ConfigureAwait(false);
            if (viaHtml != null) return viaHtml;

            // 全部失敗：把資訊量最大的說明帶回去
            if (!string.IsNullOrEmpty(viaManifest.Message)) return viaManifest;
            if (string.IsNullOrEmpty(viaApi.Message)) viaApi.Message = "所有更新源都不可達";
            return viaApi;
        }

        /// <summary>
        /// 來源 3：github.com 的 /releases/latest 重定向。
        /// 這裡拿不到附件雜湊，所以即使發現新版也標 Available=false，
        /// 只把版本號告訴使用者，讓他自己去頁面下載 —— 沒有雜湊絕不自動替換。
        /// </summary>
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
                            Message = "新版 " + ver + " 可用（API 不可達，請到 Releases 頁面手動下載）",
                            DownloadUrl = "https://github.com/baiyangmuzz/SP2Chinese/releases/latest"
                        };
                    }
                    return new NewInstaller
                    {
                        Online = true,
                        Version = ver,
                        Message = "安裝器已是最新（" + localVersion + "）"
                    };
                }
            }
            catch { return null; }
        }

        /// <summary>
        /// 來源 2：manifest.json 的 setup 段。
        ///
        /// 為什麼放在 API 之後、HTML 之前：api.github.com 被牆時這裡仍然可達
        /// （raw.githubusercontent / jsDelivr），而且帶 sha256 —— 有了雜湊就能
        /// 安全地自動下載並替換，不必讓使用者自己去瀏覽器翻 Releases。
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
                if (string.IsNullOrEmpty(json)) { r.Message = "manifest 不可達或簽名無效"; return r; }

                Manifest remote = Manifest.Parse(json);
                r.Online = true;

                if (string.IsNullOrEmpty(remote.SetupVersion))
                {
                    // 清單可達但還沒寫 setup 段（釋出端尚未帶上安裝器資訊）。
                    // 標 Online=false 讓呼叫方繼續走 HTML 兜底，而不是停在這裡。
                    r.Online = false;
                    r.Message = "manifest 無 setup 段（釋出端未寫入安裝器資訊）";
                    return r;
                }
                r.Version = remote.SetupVersion;

                if (CompareVersions(remote.SetupVersion, localVersion) <= 0)
                {
                    r.Message = "安裝器已是最新（" + localVersion + "）";
                    return r;
                }

                // 沒有雜湊或地址就不允許自動更新（fail-closed）
                if (string.IsNullOrEmpty(remote.SetupSha256) ||
                    (string.IsNullOrEmpty(remote.SetupUrl) && string.IsNullOrEmpty(remote.SetupUrlGitee)))
                {
                    r.Online = false;
                    r.Message = "新版 " + remote.SetupVersion + " 可用，但缺雜湊/地址，無法自動更新";
                    return r;
                }
                // 下載優先 Gitee，缺失或不在白名單時回落 GitHub 地址。
                string url = remote.SetupUrlGitee;
                if (string.IsNullOrEmpty(url) || !IsAllowed(url)) url = remote.SetupUrl;
                if (!IsAllowed(url))
                {
                    r.Online = false;
                    r.Message = "新版 " + remote.SetupVersion + " 的下載地址不在允許列表";
                    return r;
                }

                r.Available = true;
                r.DownloadUrl = url;
                r.Sha256 = remote.SetupSha256;
                r.Size = remote.SetupSize;
                r.Message = "安裝器新版 " + remote.SetupVersion + " 可用";
                return r;
            }
            catch (Exception ex)
            {
                r.Message = "manifest 檢查失敗：" + ex.Message;
                return r;
            }
        }

        /// <summary>來源 1：api.github.com 的結構化資料。</summary>
        private static async Task<NewInstaller> CheckInstallerViaApi(string localVersion)
        {
            var r = new NewInstaller();
            try
            {
                string json = await FetchTextAsync(new[] { ReleaseApi + "?per_page=1" })
                    .ConfigureAwait(false);
                if (string.IsNullOrEmpty(json)) { r.Message = "api.github.com 不可達"; return r; }

                r.Online = true;
                MiniJson release = MiniJson.Parse(json) as MiniJson;
                if (release == null) { r.Message = "Releases 返回格式異常"; return r; }

                object tagObj;
                if (!release.TryGet("tag_name", out tagObj)) { r.Message = "Releases 無 tag"; return r; }
                string tag = Convert.ToString(tagObj);
                r.Version = tag.TrimStart('v', 'V');

                if (CompareVersions(r.Version, localVersion) <= 0)
                {
                    r.Message = "安裝器已是最新（" + localVersion + "）";
                    return r;
                }

                MiniJson assets = SubArray(release, "assets");
                if (assets == null) { r.Message = "Releases 無附件"; return r; }
                foreach (var kv in assets.Items)
                {
                    MiniJson a = kv.Value as MiniJson;
                    if (a == null) continue;
                    string name = (Str2(a, "name") ?? "").ToLowerInvariant();
                    if (!name.StartsWith("sp2chinese-setup-") || !name.EndsWith(".exe")) continue;

                    r.Available = true;
                    r.DownloadUrl = Str2(a, "browser_download_url");
                    r.Size = Long2(a, "size");
                    string digest = Str2(a, "digest") ?? "";
                    if (digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                        r.Sha256 = digest.Substring(7);
                    break;
                }
                if (!r.Available) { r.Message = "新版本 " + r.Version + " 存在但沒有安裝器附件"; return r; }

                r.Message = "安裝器新版 " + r.Version + " 可用";
                return r;
            }
            catch (Exception ex)
            {
                r.Message = "檢查安裝器更新失敗：" + ex.Message;
                return r;
            }
        }

        internal sealed class NewInstaller
        {
            public bool Available;
            public bool Online;              // 至少連上了一個來源（哪怕拿不到附件明細）
            public string Version = "";
            public string DownloadUrl = "";
            public long Size;
            public string Sha256 = "";      // GitHub API 的 digest 欄位（sha256:xxx）
            public string Message = "";
        }

        /// <summary>查 Releases 上有沒有比本地新的安裝器 exe。</summary>
        // （舊版 CheckInstallerUpdateAsync 已由上面的 API+HTML 雙來源版本取代）


        /// <summary>下載新版安裝器到臨時目錄並校驗雜湊。失敗返回 null。</summary>
        internal static async Task<string> DownloadInstallerAsync(NewInstaller info)
        {
            try
            {
                byte[] body = await FetchBytesAsync(info.DownloadUrl).ConfigureAwait(false);
                if (body == null || body.Length == 0) return null;
                if (info.Size > 0 && body.Length != info.Size) return null;
                if (!string.IsNullOrEmpty(info.Sha256)
                    && !string.Equals(Payload.Sha256OfBytes(body), info.Sha256, StringComparison.OrdinalIgnoreCase))
                    return null;

                string path = Path.Combine(Path.GetTempPath(),
                    "SP2Chinese-Setup-" + info.Version + ".exe");
                File.WriteAllBytes(path, body);
                return path;
            }
            catch { return null; }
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

        /// <summary>
        /// 下載完成後的自替換流程（v2，不再用 cmd 指令碼）。
        ///
        /// 舊方案的三個失敗點：
        ///   1. cmd 由提權程序啟動，但 UAC 下子程序不一定繼承提權，copy 寫
        ///      Program Files 會靜默失敗；
        ///   2. 指令碼按 ANSI 編碼寫，中文路徑亂碼；
        ///   3. tasklist|find 按 PID 子串匹配不可靠。
        ///
        /// 新方案：啟動「新 exe 自己」並傳 --replace-self 引數，由新程序完成：
        ///   等舊程序退出 → 覆蓋 → 用新身份重啟。全程 C#，許可權繼承明確
        ///   （新程序由本程序啟動，繼承管理員令牌），沒有指令碼編碼問題。
        /// </summary>
        internal static void ScheduleSelfReplace(string newExePath, string newVersion)
        {
            string current = Process.GetCurrentProcess().MainModule.FileName;

            var psi = new ProcessStartInfo
            {
                FileName = newExePath,
                Arguments = "--replace-self \"" + current + "\" "
                          + Process.GetCurrentProcess().Id + " \"" + newVersion + "\"",
                UseShellExecute = true          // 走 shell，繼承當前提權令牌
            };
            Process.Start(psi);
        }

        /// <summary>
        /// --replace-self 模式：等舊程序退出後，用它自己覆蓋舊 exe，再以正常方式啟動。
        ///
        /// 覆蓋後還會把檔名裡的版本號改成新版本：原地覆蓋只換內容不換名字，
        /// 否則會出現「檔名寫著 v1.6.2、實際已經是 v1.6.3」的困惑。
        /// </summary>
        internal static int RunReplaceSelf(string oldExePath, string oldPidStr,
                                           string newVersion, string logPath)
        {
            try
            {
                if (!int.TryParse(oldPidStr, out int oldPid)) return 1;

                // 等舊程序完全退出（最多 15 秒）
                for (int i = 0; i < 60; i++)
                {
                    try { Process.GetProcessById(oldPid); Thread.Sleep(250); }
                    catch (ArgumentException) { break; }   // 程序已不存在
                }

                // 覆蓋：先刪舊（退出後允許），再把新檔案移過去
                if (File.Exists(oldExePath))
                {
                    try { File.SetAttributes(oldExePath, FileAttributes.Normal); } catch { }
                    File.Delete(oldExePath);
                }
                File.Move(SelfExePath, oldExePath);

                string finalPath = RenameWithVersion(oldExePath, newVersion);

                // 以正常方式啟動新版本（不帶 --replace-self）
                Process.Start(new ProcessStartInfo
                {
                    FileName = finalPath,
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

        /// <summary>
        /// 把檔名裡的 vX.Y.Z 換成新版本，例如
        ///   SP2Chinese-Setup-v1.6.2-OLD-TEST.exe → SP2Chinese-Setup-v1.6.3-OLD-TEST.exe
        /// 檔名裡沒有版本號時原樣返回。
        /// </summary>
        private static string RenameWithVersion(string exePath, string version)
        {
            try
            {
                if (string.IsNullOrEmpty(version)) return exePath;
                string dir = Path.GetDirectoryName(exePath) ?? "";
                string name = Path.GetFileNameWithoutExtension(exePath);
                string ext = Path.GetExtension(exePath);

                var m = System.Text.RegularExpressions.Regex.Match(name, @"v\d+(?:\.\d+)+");
                if (!m.Success) return exePath;

                string renamed = name.Substring(0, m.Index) + "v" + version
                               + name.Substring(m.Index + m.Length);
                string target = Path.Combine(dir, renamed + ext);
                if (string.Equals(target, exePath, StringComparison.OrdinalIgnoreCase)) return exePath;

                if (File.Exists(target)) { try { File.Delete(target); } catch { } }
                File.Move(exePath, target);
                return target;
            }
            catch { return exePath; }
        }

        /// <summary>當前正在執行的 exe 路徑（--replace-self 模式下 = 新下載的那個）。</summary>
        internal static string SelfExePath
        {
            get { return Process.GetCurrentProcess().MainModule.FileName; }
        }

        /// <summary>檢查並下載比本地更新的詞庫；沒有更新或網路失敗時 HasUpdate=false。</summary>
        internal static async Task<Result> CheckAsync(long localBuild, string localSha)
        {
            var outcome = new Result();
            try
            {
                string json = await FetchManifestAsync(ManifestUrls).ConfigureAwait(false);
                if (string.IsNullOrEmpty(json)) { outcome.Message = "manifest 不可達或簽名無效，跳過詞庫更新"; return outcome; }

                Manifest remote = Manifest.Parse(json);
                if (remote.DictBuild > 0 && remote.DictBuild <= localBuild)
                {
                    outcome.Message = "詞庫已是本地較新版本";
                    return outcome;
                }
                if (!string.IsNullOrEmpty(remote.DictVersion)
                    && string.Equals(remote.DictVersion, localSha, StringComparison.OrdinalIgnoreCase))
                {
                    outcome.Message = "詞庫已是最新";
                    return outcome;
                }
                if (string.IsNullOrEmpty(remote.DictSha256))
                {
                    outcome.Message = "線上清單缺少雜湊，拒絕未校驗的詞庫";
                    return outcome;
                }
                if (!IsAllowed(remote.UpdateDictionary))
                {
                    outcome.Message = "詞庫地址不在允許列表，已拒絕";
                    return outcome;
                }

                byte[] body = await FetchBytesAsync(remote.UpdateDictionary).ConfigureAwait(false);
                if (body == null)
                {
                    outcome.Message = "詞庫下載失敗";
                    return outcome;
                }

                string actual = Payload.Sha256OfBytes(body);
                if (!string.Equals(actual, remote.DictSha256, StringComparison.OrdinalIgnoreCase))
                {
                    outcome.Message = "詞庫雜湊不符，已丟棄";
                    return outcome;
                }

                outcome.HasUpdate = true;
                outcome.Dictionary = body;
                outcome.Sha256 = actual;
                outcome.Build = remote.DictBuild;
                outcome.Message = "已獲取新詞庫（" + (body.Length / 1024) + " KB）";
                return outcome;
            }
            catch (Exception ex)
            {
                outcome.Message = "更新檢查失敗：" + ex.Message;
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
        /// 取 manifest 並強制驗籤：manifest.json 與 manifest.json.sig 從同一個源取，
        /// 任何位元組改動都會讓 RSA 校驗失敗。驗籤失敗換下一個源；全部失敗返回 null。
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
                catch { /* 換下一個源 */ }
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
                        if (!string.IsNullOrEmpty(text) && text.TrimEnd().EndsWith("}")
                            && text.Contains("\"dictSha256\""))
                            return text;
                    }
                }
                catch { /* 換下一個源 */ }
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
