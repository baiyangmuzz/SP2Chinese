using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SP2Chinese
{
    [BepInPlugin("sp2.zh", "SimplePlanes 2 繁體中文 by anonTokyo", "1.8.1")]
    public class Plugin : BaseUnityPlugin
    {
        private string _dictPath;
        private string _logPath;
        private string _buildPath;
        private DateTime _mtime;

        // 全部计时改用不受帧率影响的真实时间（原先 _frame % 60 / % 300 / _updateDelay -= 1
        // 都隐含 60 FPS 假设：144Hz 时延迟只有约 6 秒，30Hz 时长达 30 秒）。
        private float _nextTick;               // realtimeSinceStartup，每秒一次的门控
        private float _nextRetry;              // 检查失败后的下一次重试时间（0 = 不重试）
        private int _updateAttempts;
        private const float RetryInterval = 120f;     // 失败后 2 分钟重试
        private const int MaxUpdateAttempts = 3;

        private DictionaryUpdater.Download _pendingHandled;
        private string _lastUpdateStatus;
        private ConfigEntry<bool> _autoUpdate;
        private ConfigEntry<string> _testRemoteVersion;
        private string _lastRemoteMod;

        private void Awake()
        {
            var dir = Path.GetDirectoryName(Info.Location);
            _dictPath = Path.Combine(dir, "dictionary_zh_cn.tsv");
            _logPath = Path.Combine(dir, "untranslated.txt");
            _buildPath = Path.Combine(dir, "loaded-build.txt");

            // The miss log used to be appended across sessions, so it accumulated strings that
            // had been translated months earlier and buried the real gaps. Start each run clean.
            try { if (File.Exists(_logPath)) File.Delete(_logPath); }
            catch { /* read-only install dir; keep appending instead */ }

            var translator = new Translator(_dictPath, _logPath);
            var localVersion = Info.Metadata.Version.ToString();

            _autoUpdate = Config.Bind("更新", "自動檢查詞庫更新", true,
                "外掛載入後立即檢查 GitHub 是否發布了新詞庫。只下載詞典（資料檔），不會下載或替換程式本體。");
            // 仅用于本地验证新闻面板里的更新提示：填 9.9.9 后游戏原生新闻面板会显示提示。
            _testRemoteVersion = Config.Bind("更新", "測試用遠端版本", "",
                "本地測試用：填一個高於目前版本的版本號（如 9.9.9），遊戲原生新聞面板會顯示更新提示。正式使用請留空。");

            MachineIdentifiers.Load();
            _mtime = File.GetLastWriteTime(_dictPath);

            if (_autoUpdate.Value)
            {
                // 先用上次检查结果，进菜单就能看到提示；后台同时刷新。
                var cached = DictionaryUpdater.LoadCachedMod(_dictPath, localVersion);
                if (!string.IsNullOrEmpty(cached))
                {
                    DictionaryUpdater.RemoteModVersion = cached;
                    Logger.LogInfo("[更新] 使用上次检查结果 " + cached + "，后台刷新中");
                }
                // 在游戏新闻请求之前就把提示设好，NewsScript 写入时由 Prefix 直接带上。
                var earlyRemote = ResolveRemoteMod(cached);
                if (!string.IsNullOrEmpty(earlyRemote))
                {
                    _lastRemoteMod = earlyRemote;
                    NewsNotice.SetNotice(localVersion, earlyRemote);
                }
                DictionaryUpdater.Kick(_dictPath, localVersion);
            }
            else
            {
                var testRemote = ResolveRemoteMod(null);
                if (!string.IsNullOrEmpty(testRemote))
                {
                    _lastRemoteMod = testRemote;
                    NewsNotice.SetNotice(localVersion, testRemote);
                }
            }

            // A single bad patch target used to abort the whole chain: v1.4.3 shipped a patch
            // pointing at TMPro.TMP_Text.Awake, which does not exist, and the mod loaded fine
            // while every hook stayed unapplied - the UI came up fully English. Attaching the
            // classes one by one means a future mistake costs one feature, not the whole mod.
            var patches = PatchAllSafe();
            NewsNotice.Install();

            // Written after patching so the file also records whether the hooks really attached.
            try
            {
                File.WriteAllText(_buildPath,
                    localVersion + "\t" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") +
                    "\tidentifiers=" + MachineIdentifiers.Count +
                    "\tpatches=" + patches + Environment.NewLine,
                    new UTF8Encoding(false));
            }
            catch { /* never let diagnostics break startup */ }

            FontLoader.MissingPath = Path.Combine(dir, "font_missing.txt");
            // Setup() 会访问 TMP_Settings；游戏资源尚未就绪或系统字体缺失时不能让它
            // 把异常抛到 Awake 外面，否则 sceneLoaded 不会被订阅、启动横幅也不会打印。
            try
            {
                FontLoader.Setup(translator.UsedCharacters);
            }
            catch (Exception e)
            {
                Logger.LogWarning("font setup failed, UI may show tofu boxes: " + e.Message);
            }
            Logger.LogInfo(FontLoader.Assets.Count > 0
                ? "font ready: " + FontLoader.Assets.Count + " atlas(es), " + FontLoader.TotalGlyphs + " glyphs"
                : "font fallback missing");

            SceneManager.sceneLoaded += OnSceneLoaded;
            var now = Time.realtimeSinceStartup;
            _nextTick = now + 1f;
            Logger.LogInfo("SP2 Traditional Chinese " + localVersion + " by anonTokyo | based on SP2Chinese | " +
                "github.com/7884857/SP2-TraditionalChinese | " + MachineIdentifiers.Count + " identifiers, patches " + patches);
        }

        private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            TmpHook.ScanActiveScene();
            NewsNotice.OnSceneLoaded(scene.name);
        }

        private string ResolveRemoteMod(string fallback)
        {
            var testRemote = _testRemoteVersion != null ? _testRemoteVersion.Value.Trim() : "";
            return !string.IsNullOrEmpty(testRemote) ? testRemote : fallback;
        }

        /// <summary>Applies every HarmonyPatch class in this assembly independently.</summary>
        private string PatchAllSafe()
        {
            var harmony = new Harmony("sp2.zh");
            var applied = 0;
            var failed = new List<string>();

            Type[] types;
            try { types = typeof(Plugin).Assembly.GetTypes(); }
            catch (Exception e) { Logger.LogError("cannot enumerate types: " + e.Message); return "0/0"; }

            foreach (var type in types)
            {
                if (type == null || !type.IsClass) continue;
                if (type.GetCustomAttributes(typeof(HarmonyPatch), true).Length == 0) continue;
                try
                {
                    harmony.CreateClassProcessor(type).Patch();
                    applied++;
                }
                catch (Exception e)
                {
                    failed.Add(type.Name);
                    Logger.LogWarning("[SP2Chinese] patch " + type.Name + " skipped: " + e.Message);
                }
            }

            return applied + "/" + (applied + failed.Count) +
                   (failed.Count > 0 ? " (failed: " + string.Join(",", failed.ToArray()) + ")" : "");
        }

        private void Update()
        {
            // 按键检测必须每帧执行，不能受 1 秒节流门控影响。
            ToggleKey.Update();

            // 每秒一次的门控，用真实时间而非帧计数。
            var nowRt = Time.realtimeSinceStartup;
            if (nowRt < _nextTick) return;
            _nextTick = nowRt + 1f;

            PollDictionaryUpdater(nowRt);
            PollLocalHotReload();

            // 漏译日志在内存里攒批，避免每条 miss 都同步开关文件。
            Translator.I.FlushLogIfDue();

            // 有新插件版本时把提示写进游戏原生新闻面板与启动提示框（不创建按钮、不打开浏览器）。
            var remoteMod = ResolveRemoteMod(DictionaryUpdater.RemoteModVersion);
            if (!string.IsNullOrEmpty(remoteMod) && remoteMod != _lastRemoteMod)
            {
                _lastRemoteMod = remoteMod;
                NewsNotice.SetNotice(Info.Metadata.Version.ToString(), remoteMod);
            }
            NewsNotice.Tick();
        }

        private void PollDictionaryUpdater(float nowRt)
        {
            if (_autoUpdate == null || !_autoUpdate.Value) return;

            // 更新检查跑在后台线程，状态在主线程统一落日志，出问题时至少能查到原因。
            var status = DictionaryUpdater.LastStatus;
            if (!string.IsNullOrEmpty(status) && status != _lastUpdateStatus)
            {
                _lastUpdateStatus = status;
                Logger.LogInfo("[更新] " + status);
                // 明确的终态（成功/已是最新）不再重试；网络类失败则安排一次重试。
                if (status.StartsWith("manifest 獲取失敗") || status.StartsWith("词库下载失败") || status.StartsWith("詞庫下載失敗") ||
                    status.StartsWith("更新检查异常") || status.StartsWith("更新檢查異常"))
                {
                    if (_updateAttempts < MaxUpdateAttempts)
                    {
                        _nextRetry = nowRt + RetryInterval;
                        _updateAttempts++;
                    }
                }
                else
                {
                    _nextRetry = 0f;
                }
            }

            if (_nextRetry > 0f && nowRt >= _nextRetry)
            {
                _nextRetry = 0f;
                DictionaryUpdater.Retry(_dictPath, Info.Metadata.Version.ToString());
            }

            var pending = DictionaryUpdater.Pending;
            if (pending != null && !ReferenceEquals(pending, _pendingHandled))
            {
                _pendingHandled = pending;
                ApplyDownloadedDictionary(pending);
                // 消费后由主线程释放引用，避免同一份下载被重复安装。
                DictionaryUpdater.Pending = null;
            }
        }

        private void PollLocalHotReload()
        {
            var now = File.GetLastWriteTime(_dictPath);
            if (now == _mtime) return;
            _mtime = now;
            Translator.I.Load(_dictPath);
            // Without this the new values render as tofu boxes until the next restart:
            // the atlas is only built in Awake, and hot reload used to skip it.
            FontLoader.Ensure(Translator.I.UsedCharacters);
            TmpHook.ScanActiveScene();
        }

        private void OnApplicationQuit()
        {
            try { if (Translator.I != null) Translator.I.FlushLog(); } catch { }
        }

        /// <summary>
        /// 把已校验的下载字节换上去并热重载。字节直接来自后台线程校验过的内存对象，
        /// 安装前再复验一次哈希，用「临时文件 + File.Replace」原子替换；任何一步失败
        /// 都从 .bak-auto 回滚，不留半截词典。旧文件保留一份 .bak-auto。
        /// </summary>
        private void ApplyDownloadedDictionary(DictionaryUpdater.Download dl)
        {
            var bak = _dictPath + ".bak-auto";
            var tmp = _dictPath + ".installing";
            var buildPath = Path.Combine(Path.GetDirectoryName(_dictPath), "dict.build");
            var bakBuild = buildPath + ".bak-auto";
            var replaced = false;
            try
            {
                // 防御性复验：下载对象发布后、安装前，字节不应再被改动。
                var actual = DictionaryUpdater.Sha256OfBytes(dl.Bytes);
                if (!string.Equals(actual, dl.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    Logger.LogWarning("dictionary auto-update aborted: bytes changed after verification");
                    return;
                }

                if (File.Exists(_dictPath)) File.Copy(_dictPath, bak, true);
                if (File.Exists(buildPath)) File.Copy(buildPath, bakBuild, true);

                File.WriteAllBytes(tmp, dl.Bytes);
                // 原子换入（同分区）。失败时 tmp 会被清理，_dictPath 保持原样。
                if (File.Exists(_dictPath))
                    File.Replace(tmp, _dictPath, bak);
                else
                    File.Move(tmp, _dictPath);
                replaced = true;
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }

                // 构建号和词库一起更新，否则下次比较时本地 build 仍落后于自己的词库。
                if (!string.IsNullOrEmpty(dl.Build))
                    File.WriteAllText(buildPath, dl.Build, new UTF8Encoding(false));

                Translator.I.Load(_dictPath);
                FontLoader.Ensure(Translator.I.UsedCharacters);
                _mtime = File.GetLastWriteTime(_dictPath);
                TmpHook.ScanActiveScene();

                Logger.LogInfo("dictionary auto-updated: " + Translator.I.Count + " entries");
            }
            catch (Exception e)
            {
                Logger.LogWarning("dictionary auto-update failed, rolling back: " + e.Message);
                try
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                    if (replaced && File.Exists(bak))
                    {
                        File.Copy(bak, _dictPath, true);
                        if (File.Exists(bakBuild)) File.Copy(bakBuild, buildPath, true);
                        Translator.I.Load(_dictPath);
                        FontLoader.Ensure(Translator.I.UsedCharacters);
                        _mtime = File.GetLastWriteTime(_dictPath);
                        TmpHook.ScanActiveScene();
                    }
                }
                catch (Exception e2) { Logger.LogWarning("rollback failed: " + e2.Message); }
            }
        }
    }

    /// <summary>
    /// 修复 BepInEx Doorstop（游戏根目录 winhttp.dll）在 Windows 上导致
    /// Application.OpenURL 拉起 explorer.exe 时误加载代理 DLL 报 0xc0000142 的问题。
    /// 仅接管 http/https 链接，将子进程工作目录切到 System32 后交由系统默认浏览器打开。
    /// </summary>
    [HarmonyPatch(typeof(Application), "OpenURL", new Type[] { typeof(string) })]
    internal static class OpenUrlDoorstopPatch
    {
        private static bool Prefix(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return true;
            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                return true;

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = url,
                    UseShellExecute = true,
                    WorkingDirectory = Environment.SystemDirectory
                });
                return false;
            }
            catch (Exception e)
            {
                UnityEngine.Debug.LogWarning("[SP2Chinese] OpenURL workaround failed: " + e.Message);
                return true;
            }
        }
    }
}
