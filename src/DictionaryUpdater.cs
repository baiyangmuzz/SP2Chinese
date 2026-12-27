using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SP2Chinese
{
    /// <summary>
    /// 词库自动热更新：仅在签名校验与 SHA256 校验全部通过后，将内存字节整体交给主线程原子替换；
    /// 所有网络失败均静默降级到本地词库，绝不阻塞游戏启动。
    /// </summary>
    internal static class DictionaryUpdater
    {
        private static readonly string[] ManifestUrls =
        {
            "https://gitee.com/baiyangmuzz/sp2-chinese/raw/master/manifest.json",
            "https://raw.githubusercontent.com/baiyangmuzz/SP2Chinese/main/manifest.json",
            "https://fastly.jsdelivr.net/gh/baiyangmuzz/SP2Chinese@main/manifest.json",
            "https://cdn.jsdelivr.net/gh/baiyangmuzz/SP2Chinese@main/manifest.json",
        };

        private const string GiteeDictionaryUrl =
            "https://gitee.com/baiyangmuzz/sp2-chinese/raw/master/dictionary_zh_cn.tsv";

        internal sealed class Download
        {
            internal readonly byte[] Bytes;
            internal readonly long Build;
            internal readonly string Sha256;

            internal Download(byte[] bytes, long build, string sha256)
            {
                Bytes = bytes;
                Build = build;
                Sha256 = sha256;
            }
        }

        private static Download _pending;
        internal static Download TakePending() => Interlocked.Exchange(ref _pending, null);
        internal static volatile string LastStatus;
        internal static volatile string RemoteModVersion;
        internal static volatile bool LastErrorRetryable;

        private static int _statusSeq;
        internal static int StatusSeq => Volatile.Read(ref _statusSeq);

        // 0 = Idle, 1 = Running；严格串行保护 Kick 与 Retry，避免并发覆盖状态或漏掉重试。
        private static int _running;

        private static readonly HttpClient SharedHttp = CreateSharedClient();
        private const int MaxManifestBytes = 256 * 1024;
        private const int MaxSignatureBytes = 4 * 1024;
        private const int MaxDictionaryBytes = 8 * 1024 * 1024;
        private const int MaxRedirects = 3;

        private static HttpClient CreateSharedClient()
        {
            var handler = new HttpClientHandler { AllowAutoRedirect = false };
            var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "SP2Chinese-Updater");
            return http;
        }

        internal static void Kick(string localDictPath, string localVersion)
        {
            StartCheck(localDictPath, localVersion, false);
        }

        internal static void Retry(string localDictPath, string localVersion)
        {
            StartCheck(localDictPath, localVersion, true);
        }

        private static void StartCheck(string localDictPath, string localVersion, bool isRetry)
        {
            if (Volatile.Read(ref _pending) != null) return;
            if (Interlocked.CompareExchange(ref _running, 1, 0) != 0) return;
            if (isRetry)
            {
                LastErrorRetryable = false;
                LastStatus = null;
            }
            Task.Run(() => RunAsync(localDictPath, localVersion));
        }

        private static async Task RunAsync(string localDictPath, string localVersion)
        {
            RemoteModVersion = null;
            LastErrorRetryable = false;
            try
            {
                var fetched = await FetchManifestAsync().ConfigureAwait(false);
                if (string.IsNullOrEmpty(fetched.Text))
                {
                    // 任何验签失败的清单绝不采用；但允许有限退避重试，避免镜像同步窗口或单节点旧缓存锁死整局更新。
                    LastErrorRetryable = true;
                    LastStatus = fetched.SignatureFailed
                        ? "manifest 签名校验失败，已拒绝更新（稍后重试）"
                        : "manifest 获取失败，使用本地词库";
                    return;
                }

                MiniJson manifest;
                try { manifest = MiniJson.Parse(fetched.Text); }
                catch (Exception e)
                {
                    LastStatus = "manifest 解析失败：" + e.Message;
                    return;
                }
                if (manifest == null)
                {
                    LastStatus = "manifest 解析失败";
                    return;
                }

                var remoteMod = Str(manifest, "modVersion");
                if (!string.IsNullOrEmpty(remoteMod) && UpdatePolicy.IsNewer(remoteMod, localVersion))
                {
                    RemoteModVersion = remoteMod;
                    SaveCachedMod(localDictPath, remoteMod);
                    LastStatus = "有新版本插件 " + remoteMod + "（当前 " + localVersion +
                                 "），请到 QQ 群 1128992783 或 Releases 下载完整包";
                    return;
                }

                if (UpdatePolicy.TryCompareVersions(remoteMod, localVersion, out var modOrder) && modOrder <= 0)
                    ClearCachedMod(localDictPath);
                var remoteDictId = Str(manifest, "dictVersion");
                var localDictId = Sha256OfFile(localDictPath);
                if (localDictId != null && localDictId.Length > 12) localDictId = localDictId.Substring(0, 12);

                var remoteBuild = Long(manifest, "dictBuild");
                var localBuild = localDictId == null ? 0 : ReadLocalBuild(localDictPath);
                var reason = UpdatePolicy.DictionaryUnavailableReason(remoteMod, localVersion,
                    remoteBuild, localBuild, remoteDictId, localDictId);
                if (reason != null)
                {
                    LastStatus = reason;
                    return;
                }

                var primaryUrl = DictUrl(manifest, "dictionary");
                if (string.IsNullOrEmpty(primaryUrl))
                {
                    LastStatus = "manifest 里没有字典地址";
                    return;
                }
                if (!IsAllowedDictionaryUrl(primaryUrl))
                {
                    LastStatus = "字典地址不在允许列表，已拒绝下载";
                    return;
                }

                var expect = Str(manifest, "dictSha256");
                if (string.IsNullOrEmpty(expect))
                {
                    var dictMeta = Sub(manifest, "files");
                    var entry = Sub(dictMeta, "BepInEx/plugins/SP2Chinese/dictionary_zh_cn.tsv");
                    expect = Str(entry, "sha256");
                }
                if (string.IsNullOrEmpty(expect))
                {
                    LastStatus = "manifest 缺少字典哈希，拒绝安装未校验的词库";
                    return;
                }

                var candidates = BuildDictionaryCandidates(manifest, primaryUrl);
                byte[] matchedBody = null;
                string lastActualHash = null;
                foreach (var candidateUrl in candidates)
                {
                    var body = await FetchBytesAsync(candidateUrl, 20, MaxDictionaryBytes, CancellationToken.None).ConfigureAwait(false);
                    if (body == null || body.Length == 0) continue;
                    var actual = Sha256OfBytes(body);
                    if (string.Equals(expect, actual, StringComparison.OrdinalIgnoreCase))
                    {
                        matchedBody = body;
                        break;
                    }
                    lastActualHash = actual;
                }

                if (matchedBody == null)
                {
                    LastErrorRetryable = true;
                    LastStatus = lastActualHash != null
                        ? "词库哈希不符（期望 " + Short(expect) + "，实际 " + Short(lastActualHash) + "），可能镜像缓存未刷新"
                        : "词库下载失败或超过大小上限，继续用本地版本";
                    return;
                }

                Interlocked.Exchange(ref _pending, new Download(matchedBody, remoteBuild, expect));
                LastStatus = "已下载新词库 " + remoteDictId + "（" + (matchedBody.Length / 1024) + " KB），等待热重载";
            }
            catch (Exception e)
            {
                LastErrorRetryable = true;
                LastStatus = "更新检查异常：" + e.GetType().Name + "：" + e.Message;
            }
            finally
            {
                if (!string.IsNullOrEmpty(LastStatus))
                    Interlocked.Increment(ref _statusSeq);
                Interlocked.Exchange(ref _running, 0);
            }
        }

        private static List<string> BuildDictionaryCandidates(MiniJson manifest, string primaryUrl)
        {
            var urls = new List<string>(4);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void Add(string u)
            {
                if (!string.IsNullOrEmpty(u) && IsAllowedDictionaryUrl(u) && seen.Add(u))
                    urls.Add(u);
            }

            // 国内优先从 Gitee 同源拉取词库，避免 Gitee manifest 与 jsDelivr @main 缓存产生哈希撕裂。
            Add(DictUrl(manifest, "dictionaryGitee"));
            Add(GiteeDictionaryUrl);
            Add(primaryUrl);
            Add(MirrorUrl(primaryUrl, "fastly.jsdelivr.net"));
            Add(MirrorUrl(primaryUrl, "cdn.jsdelivr.net"));
            return urls;
        }

        private static string Short(string s)
        {
            return string.IsNullOrEmpty(s) || s.Length <= 8 ? s : s.Substring(0, 8);
        }

        private static string DictUrl(MiniJson manifest, string key)
        {
            var update = Sub(manifest, "update");
            return Str(update, key);
        }

        private static MiniJson Sub(MiniJson node, string key)
        {
            if (node == null) return null;
            object v;
            return node.TryGet(key, out v) ? v as MiniJson : null;
        }

        private static string Str(MiniJson node, string key)
        {
            if (node == null) return null;
            object v;
            if (!node.TryGet(key, out v) || v == null) return null;
            var s = v as string;
            if (s != null) return s;
            if (v is long) return ((long)v).ToString(CultureInfo.InvariantCulture);
            if (v is double) return ((double)v).ToString("R", CultureInfo.InvariantCulture);
            if (v is bool) return (bool)v ? "true" : "false";
            return null;
        }

        private sealed class ManifestFetch
        {
            internal string Text;
            internal bool SawManifest;
            internal bool SignatureFailed;
        }

        private static async Task<ManifestFetch> FetchManifestAsync()
        {
            using (var winnerCts = new CancellationTokenSource())
            {
                var ct = winnerCts.Token;
                var pending = new List<Task<ManifestFetch>>(ManifestUrls.Length);
                var sawManifest = false;

                // Gitee 优先 700ms，超时或失败再并行拉其余源，不拖慢整体。
                var gitee = FetchOneManifestAsync(ManifestUrls[0], ct);
                pending.Add(gitee);
                using (var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    if (await Task.WhenAny(gitee, Task.Delay(700, delayCts.Token)).ConfigureAwait(false) == gitee)
                    {
                        delayCts.Cancel();
                        var giteeResult = await gitee.ConfigureAwait(false);
                        if (giteeResult.SawManifest) sawManifest = true;
                        if (!string.IsNullOrEmpty(giteeResult.Text))
                            return giteeResult;
                        pending.Remove(gitee);
                    }
                }

                for (var i = 1; i < ManifestUrls.Length; i++)
                    pending.Add(FetchOneManifestAsync(ManifestUrls[i], ct));

                while (pending.Count > 0)
                {
                    var done = await Task.WhenAny(pending).ConfigureAwait(false);
                    pending.Remove(done);
                    var result = await done.ConfigureAwait(false);
                    if (result.SawManifest) sawManifest = true;
                    if (!string.IsNullOrEmpty(result.Text))
                    {
                        winnerCts.Cancel();
                        return result;
                    }
                }

                return new ManifestFetch { SawManifest = sawManifest, SignatureFailed = sawManifest };
            }
        }

        private static async Task<ManifestFetch> FetchOneManifestAsync(string url, CancellationToken parentToken)
        {
            var result = new ManifestFetch();
            try
            {
                var bodyTask = FetchBytesAsync(url, 4, MaxManifestBytes, parentToken);
                var sigTask = FetchTextAsync(url + ".sig", 4, MaxSignatureBytes, parentToken);
                await Task.WhenAll(bodyTask, sigTask).ConfigureAwait(false);

                var bytes = bodyTask.Result;
                if (bytes == null || bytes.Length == 0) return result;
                result.SawManifest = true;

                if (!ManifestSignature.Verify(bytes, sigTask.Result)) return result;
                var text = Encoding.UTF8.GetString(StripBom(bytes));
                if (!string.IsNullOrEmpty(text)) result.Text = text;
            }
            catch { }
            return result;
        }

        private static byte[] StripBom(byte[] data)
        {
            if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF)
            {
                var rest = new byte[data.Length - 3];
                Array.Copy(data, 3, rest, 0, rest.Length);
                return rest;
            }
            return data;
        }

        private static async Task<string> FetchTextAsync(string url, int timeoutSeconds, int maxBytes, CancellationToken parentToken)
        {
            var bytes = await FetchBytesAsync(url, timeoutSeconds, maxBytes, parentToken).ConfigureAwait(false);
            return bytes == null || bytes.Length == 0 ? null : Encoding.UTF8.GetString(StripBom(bytes));
        }

        private static bool IsRedirectStatus(int statusCode)
        {
            return statusCode == 301 || statusCode == 302 || statusCode == 303 ||
                   statusCode == 307 || statusCode == 308;
        }

        private static async Task<byte[]> FetchBytesAsync(string url, int timeoutSeconds, int maxBytes, CancellationToken parentToken)
        {
            if (!IsAllowedDictionaryUrl(url)) return null;
            try
            {
                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(parentToken))
                {
                    cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
                    var current = new Uri(url, UriKind.Absolute);
                    for (var hop = 0; hop <= MaxRedirects; hop++)
                    {
                        using (var resp = await SharedHttp.GetAsync(
                            current, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false))
                        {
                            var code = (int)resp.StatusCode;
                            if (IsRedirectStatus(code))
                            {
                                if (hop == MaxRedirects || resp.Headers.Location == null) return null;
                                var next = resp.Headers.Location.IsAbsoluteUri
                                    ? resp.Headers.Location
                                    : new Uri(current, resp.Headers.Location);
                                if (!IsAllowedRedirectUrl(next)) return null;
                                current = next;
                                continue;
                            }

                            resp.EnsureSuccessStatusCode();
                            var declared = resp.Content.Headers.ContentLength;
                            if (declared.HasValue && declared.Value > maxBytes) return null;

                            using (var stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                            using (cts.Token.Register(() => { try { stream.Close(); } catch { } }))
                            using (var ms = new MemoryStream())
                            {
                                var buf = new byte[Math.Min(64 * 1024, maxBytes)];
                                int n;
                                while ((n = await stream.ReadAsync(buf, 0, buf.Length, cts.Token).ConfigureAwait(false)) > 0)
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
            catch
            {
                return null;
            }
        }

        /// <summary>只接受 https、默认端口、无 UserInfo/Query/Fragment 且属于本项目仓库路径前缀的地址。</summary>
        private static bool IsAllowedDictionaryUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            if (HasUnsafePathSegment(url)) return false;

            Uri u;
            if (!Uri.TryCreate(url, UriKind.Absolute, out u)) return false;
            if (u.Scheme != Uri.UriSchemeHttps || !u.IsDefaultPort) return false;
            if (!string.IsNullOrEmpty(u.UserInfo) || !string.IsNullOrEmpty(u.Query) || !string.IsNullOrEmpty(u.Fragment))
                return false;

            return IsAllowedRepoHostAndPath(u.Host.ToLowerInvariant(), u.AbsolutePath, allowGiteeCdn: false);
        }

        /// <summary>受控重定向目标校验：仅允许 HTTPS 默认端口的白名单仓库主机或 Gitee 签名直链域名。</summary>
        private static bool IsAllowedRedirectUrl(Uri u)
        {
            if (u == null || !u.IsAbsoluteUri) return false;
            if (u.Scheme != Uri.UriSchemeHttps || !u.IsDefaultPort) return false;
            if (!string.IsNullOrEmpty(u.UserInfo) || !string.IsNullOrEmpty(u.Fragment)) return false;
            if (HasUnsafePathSegment(u.AbsolutePath)) return false;

            var host = u.Host.ToLowerInvariant();
            var isGiteeCdn = host == "raw.giteeusercontent.com";
            if (!isGiteeCdn && !string.IsNullOrEmpty(u.Query)) return false;
            return IsAllowedRepoHostAndPath(host, u.AbsolutePath, allowGiteeCdn: isGiteeCdn);
        }

        private static bool HasUnsafePathSegment(string value)
        {
            return value.IndexOf("..", StringComparison.Ordinal) >= 0
                || value.IndexOf("%2e", StringComparison.OrdinalIgnoreCase) >= 0
                || value.IndexOf('\\') >= 0
                || value.IndexOf("%5c", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsAllowedRepoHostAndPath(string host, string path, bool allowGiteeCdn)
        {
            if (host == "raw.githubusercontent.com" || host == "github.com")
                return path.StartsWith("/baiyangmuzz/SP2Chinese/", StringComparison.OrdinalIgnoreCase);
            if (host == "gitee.com" || (allowGiteeCdn && host == "raw.giteeusercontent.com"))
                return path.StartsWith("/baiyangmuzz/sp2-chinese/", StringComparison.OrdinalIgnoreCase);
            if (host == "cdn.jsdelivr.net" || host == "fastly.jsdelivr.net")
                return path.StartsWith("/gh/baiyangmuzz/SP2Chinese/", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith("/gh/baiyangmuzz/SP2Chinese@", StringComparison.OrdinalIgnoreCase);
            return false;
        }

        private static string MirrorUrl(string url, string cdnHost)
        {
            const string marker = "/SP2Chinese/";
            var i = url.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (i < 0) return null;

            var rest = url.Substring(i + marker.Length);
            if (rest.StartsWith("raw/main/", StringComparison.OrdinalIgnoreCase))
                rest = rest.Substring("raw/main/".Length);
            else if (rest.StartsWith("main/", StringComparison.OrdinalIgnoreCase))
                rest = rest.Substring("main/".Length);
            else
                return null;

            return "https://" + cdnHost + "/gh/baiyangmuzz/SP2Chinese@main/" + rest;
        }

        private static string CachePath(string localDictPath)
        {
            return Path.Combine(Path.GetDirectoryName(localDictPath), "update-cache.txt");
        }

        internal static string LoadCachedMod(string localDictPath, string localVersion)
        {
            try
            {
                var path = CachePath(localDictPath);
                if (!File.Exists(path)) return null;
                var remote = File.ReadAllText(path).Trim();
                return UpdatePolicy.IsNewer(remote, localVersion) ? remote : null;
            }
            catch { return null; }
        }

        private static void SaveCachedMod(string localDictPath, string remoteMod)
        {
            try { File.WriteAllText(CachePath(localDictPath), remoteMod, new UTF8Encoding(false)); }
            catch { }
        }

        private static void ClearCachedMod(string localDictPath)
        {
            try
            {
                var path = CachePath(localDictPath);
                if (File.Exists(path)) File.Delete(path);
            }
            catch { }
        }

        internal static long ReadLocalBuild(string localDictPath)
        {
            try
            {
                var p = Path.Combine(Path.GetDirectoryName(localDictPath), "dict.build");
                if (!File.Exists(p)) return 0;
                long v;
                return long.TryParse(File.ReadAllText(p).Trim(), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out v) ? v : 0;
            }
            catch { return 0; }
        }

        private static long Long(MiniJson node, string key)
        {
            var s = Str(node, key);
            long v;
            return long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ? v : 0;
        }

        private static string Sha256OfFile(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                using (var sha = SHA256.Create())
                using (var fs = File.OpenRead(path))
                    return Hex(sha.ComputeHash(fs));
            }
            catch { return null; }
        }

        internal static string Sha256OfBytes(byte[] data)
        {
            using (var sha = SHA256.Create())
                return Hex(sha.ComputeHash(data));
        }

        private static string Hex(byte[] hash)
        {
            var sb = new StringBuilder(hash.Length * 2);
            for (var i = 0; i < hash.Length; i++) sb.Append(hash[i].ToString("x2"));
            return sb.ToString();
        }
    }

    internal sealed class MiniJson
    {
        private readonly Dictionary<string, object> _map =
            new Dictionary<string, object>(StringComparer.Ordinal);

        internal bool TryGet(string key, out object value) => _map.TryGetValue(key, out value);

        internal static MiniJson Parse(string text)
        {
            var i = 0;
            var v = ParseValue(text, ref i, 0);
            SkipWs(text, ref i);
            if (i != text.Length) throw new FormatException("trailing data after JSON at " + i);
            return v as MiniJson;
        }

        private const int MaxDepth = 32;

        private static object ParseValue(string s, ref int i, int depth)
        {
            if (depth > MaxDepth) throw new FormatException("manifest JSON nesting too deep");
            SkipWs(s, ref i);
            if (i >= s.Length) return null;

            switch (s[i])
            {
                case '{': return ParseObject(s, ref i, depth + 1);
                case '[': return ParseArray(s, ref i, depth + 1);
                case '"': return ParseString(s, ref i);
                case 't': Expect(s, ref i, "true"); return true;
                case 'f': Expect(s, ref i, "false"); return false;
                case 'n': Expect(s, ref i, "null"); return null;
                default: return ParseNumber(s, ref i);
            }
        }

        private static void Expect(string s, ref int i, string literal)
        {
            if (i + literal.Length > s.Length ||
                string.CompareOrdinal(s, i, literal, 0, literal.Length) != 0)
                throw new FormatException("invalid JSON literal at " + i);
            i += literal.Length;
        }

        private static MiniJson ParseObject(string s, ref int i, int depth)
        {
            var obj = new MiniJson();
            i++;
            SkipWs(s, ref i);
            if (i < s.Length && s[i] == '}') { i++; return obj; }

            while (i < s.Length)
            {
                var key = ParseString(s, ref i);
                SkipWs(s, ref i);
                if (i >= s.Length || s[i] != ':') throw new FormatException("expected ':' at " + i);
                i++;
                var val = ParseValue(s, ref i, depth);
                if (key != null) obj._map[key] = val;
                SkipWs(s, ref i);
                if (i < s.Length && s[i] == ',') { i++; continue; }
                if (i < s.Length && s[i] == '}') { i++; break; }
                throw new FormatException("expected ',' or '}' at " + i);
            }
            return obj;
        }

        private static List<object> ParseArray(string s, ref int i, int depth)
        {
            var list = new List<object>();
            i++;
            SkipWs(s, ref i);
            if (i < s.Length && s[i] == ']') { i++; return list; }

            while (i < s.Length)
            {
                list.Add(ParseValue(s, ref i, depth));
                SkipWs(s, ref i);
                if (i < s.Length && s[i] == ',') { i++; continue; }
                if (i < s.Length && s[i] == ']') { i++; break; }
                throw new FormatException("expected ',' or ']' at " + i);
            }
            return list;
        }

        private static string ParseString(string s, ref int i)
        {
            SkipWs(s, ref i);
            if (i >= s.Length || s[i] != '"') return null;
            i++;
            var sb = new StringBuilder();
            var closed = false;
            while (i < s.Length)
            {
                var c = s[i++];
                if (c == '"') { closed = true; break; }
                if (c != '\\') { sb.Append(c); continue; }
                if (i >= s.Length) throw new FormatException("unterminated escape sequence in JSON string");
                var e = s[i++];
                switch (e)
                {
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'u':
                        if (i + 4 > s.Length) throw new FormatException("truncated unicode escape in JSON string");
                        var hex = s.Substring(i, 4);
                        int code;
                        if (int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out code))
                            sb.Append((char)code);
                        i += 4;
                        break;
                    default: sb.Append(e); break;
                }
            }
            if (!closed) throw new FormatException("unterminated JSON string");
            return sb.ToString();
        }

        private static object ParseNumber(string s, ref int i)
        {
            var start = i;
            while (i < s.Length && "+-0123456789.eE".IndexOf(s[i]) >= 0) i++;
            var token = s.Substring(start, i - start);
            if (token.Length == 0) throw new FormatException("expected number at " + start);
            long l;
            if (long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out l))
                return l;
            double d;
            if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out d))
                return d;
            throw new FormatException("invalid number '" + token + "' at " + start);
        }

        private static void SkipWs(string s, ref int i)
        {
            while (i < s.Length && (s[i] == ' ' || s[i] == '\t' || s[i] == '\r' || s[i] == '\n')) i++;
        }
    }
}
