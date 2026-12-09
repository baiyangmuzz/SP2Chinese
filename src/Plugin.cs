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
    [BepInPlugin("sp2.zh", "SimplePlanes 2 繁體中文 by anonTokyo", "1.9.0")]
    public class Plugin : BaseUnityPlugin
    {
        private string _dictPath;
        private string _logPath;
        private string _buildPath;
        private DateTime _mtime;

        private float _nextTick;
        private float _nextRetry;
        private int _updateAttempts;
        private const float RetryInterval = 120f;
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

            try { if (File.Exists(_logPath)) File.Delete(_logPath); }
            catch { }

            var translator = new Translator(_dictPath, _logPath);
            var localVersion = Info.Metadata.Version.ToString();

            _autoUpdate = Config.Bind("更新", "自動檢查詞庫更新", true,
                "外掛載入後立即檢查 GitHub 是否發布了新詞庫。只下載詞典（資料檔），不會下載或替換程式本體。");
            _testRemoteVersion = Config.Bind("更新", "測試用遠端版本", "",
                "本地測試用：填一個高於目前版本的版本號（如 9.9.9），遊戲原生新聞面板會顯示更新提示。正式使用請留空。");

            MachineIdentifiers.Load();
            _mtime = File.GetLastWriteTime(_dictPath);

            if (_autoUpdate.Value)
            {
                var cached = DictionaryUpdater.LoadCachedMod(_dictPath, localVersion);
                if (!string.IsNullOrEmpty(cached))
                {
                    DictionaryUpdater.RemoteModVersion = cached;
                    Logger.LogInfo("[更新] 使用上次检查结果 " + cached + "，后台刷新中");
                }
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

            var patches = PatchAllSafe();
            NewsNotice.Install();

            try
            {
                File.WriteAllText(_buildPath,
                    localVersion + "\t" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") +
                    "\tidentifiers=" + MachineIdentifiers.Count +
                    "\tpatches=" + patches + Environment.NewLine,
                    new UTF8Encoding(false));
            }
            catch { }

            FontLoader.MissingPath = Path.Combine(dir, "font_missing.txt");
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

        private void Update()
        {
            ToggleKey.Tick();
            var nowRt = Time.realtimeSinceStartup;
            if (nowRt < _nextTick) return;
            _nextTick = nowRt + 1f;

            PollDictionaryUpdater(nowRt);
            PollLocalHotReload();

            var remoteMod = ResolveRemoteMod(DictionaryUpdater.RemoteModVersion);
            if (!string.IsNullOrEmpty(remoteMod) && remoteMod != _lastRemoteMod)
            {
                _lastRemoteMod = remoteMod;
                NewsNotice.SetNotice(Info.Metadata.Version.ToString(), remoteMod);
            }
        }

        private void PollDictionaryUpdater(float nowRt)
        {
            var status = DictionaryUpdater.LastStatus;
            if (!string.IsNullOrEmpty(status) && status != _lastUpdateStatus)
            {
                _lastUpdateStatus = status;
                Logger.LogInfo("[更新] " + status);
                if (status.StartsWith("manifest 獲取失敗") || status.StartsWith("词库下载失败") || status.StartsWith("詞庫下載失敗") ||
                    status.StartsWith("更新检查异常") || status.StartsWith("更新檢查異常"))
                {
                    if (_updateAttempts < MaxUpdateAttempts && nowRt >= _nextRetry)
                    {
                        _updateAttempts++;
                        _nextRetry = nowRt + RetryInterval;
                        DictionaryUpdater.Retry(_dictPath, Info.Metadata.Version.ToString());
                    }
                }
            }

            var pending = DictionaryUpdater.Pending;
            if (pending != null && !ReferenceEquals(pending, _pendingHandled))
            {
                _pendingHandled = pending;
                ApplyDownloadedDictionary(pending);
                DictionaryUpdater.Pending = null;
            }
        }

        private void PollLocalHotReload()
        {
            var now = File.GetLastWriteTime(_dictPath);
            if (now == _mtime) return;
            _mtime = now;
            Translator.I.Load(_dictPath);
            FontLoader.Ensure(Translator.I.UsedCharacters);
            Logger.LogInfo("dictionary reloaded: " + Translator.I.Count + " entries");
        }

        private string ResolveRemoteMod(string remote)
        {
            var test = _testRemoteVersion != null ? _testRemoteVersion.Value : null;
            if (!string.IsNullOrEmpty(test)) return test.Trim();
            return remote;
        }

        private void ApplyDownloadedDictionary(DictionaryUpdater.Download download)
        {
            try
            {
                var tmp = _dictPath + ".download";
                var bak = _dictPath + ".bak-auto";
                File.WriteAllBytes(tmp, download.Bytes);
                if (File.Exists(_dictPath))
                {
                    try { File.Copy(_dictPath, bak, true); } catch { }
                }
                if (File.Exists(_dictPath))
                    File.Replace(tmp, _dictPath, null);
                else
                    File.Move(tmp, _dictPath);
                try
                {
                    var buildFile = Path.Combine(Path.GetDirectoryName(_dictPath), "dict.build");
                    File.WriteAllText(buildFile, download.Build ?? "", new UTF8Encoding(false));
                }
                catch { }
                Translator.I.Load(_dictPath);
                FontLoader.Ensure(Translator.I.UsedCharacters);
                _mtime = File.GetLastWriteTime(_dictPath);
                Logger.LogInfo("dictionary auto-updated: " + Translator.I.Count + " entries");
            }
            catch (Exception e)
            {
                Logger.LogWarning("dictionary auto-update failed: " + e.Message);
            }
        }

        private int PatchAllSafe()
        {
            var harmony = new Harmony("sp2.zh");
            var count = 0;
            System.Type[] types;
            try { types = typeof(Plugin).Assembly.GetTypes(); }
            catch (ReflectionTypeLoadException e) { types = e.Types; }
            if (types == null) return 0;
            foreach (var type in types)
            {
                if (type == null) continue;
                try
                {
                    var processors = harmony.CreateClassProcessor(type).Patch();
                    if (processors != null && processors.Count > 0) count += processors.Count;
                }
                catch (Exception e)
                {
                    Logger.LogWarning("[SP2Chinese] patch " + type.Name + " skipped: " + e.Message);
                }
            }
            return count;
        }
    }

    [HarmonyPatch]
    internal static class OpenUrlPatch
    {
        static bool Prepare() { return true; }

        static System.Reflection.MethodBase TargetMethod()
        {
            return AccessTools.Method(typeof(Application), "OpenURL", new[] { typeof(string) });
        }

        static bool Prefix(string url)
        {
            if (string.IsNullOrEmpty(url)) return true;
            if (!url.StartsWith("http://", System.StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("https://", System.StringComparison.OrdinalIgnoreCase))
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
