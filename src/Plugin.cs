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
    [BepInPlugin("sp2.zh", "SimplePlanes 2 \u7b80\u4f53\u4e2d\u6587 by \u767d\u6768\u6728", "1.9.9")]
    public class Plugin : BaseUnityPlugin
    {
        private string _dictPath;
        private string _buildPath;
        private DateTime _mtime;

        private float _nextTick;
        private float _nextRetry;
        private int _updateAttempts;
        private const float RetryInterval = 120f;
        private const int MaxUpdateAttempts = 3;

        private int _lastUpdateSeq;
        private DictionaryUpdater.Download _deferredDownload;
        private bool _loggedMissingDict;
        private ConfigEntry<bool> _autoUpdate;
        private ConfigEntry<bool> _logUntranslated;
        private string _lastRemoteMod;

        private void Awake()
        {
            var dir = Path.GetDirectoryName(Info.Location);
            _dictPath = Path.Combine(dir, "dictionary_zh_cn.tsv");
            _buildPath = Path.Combine(dir, "loaded-build.txt");

            _autoUpdate = Config.Bind("更新", "自动检查词库更新", true,
                "插件加载后检查是否发布了新词库。只下载词典（数据文件），不会下载或替换程序本体。");
            _logUntranslated = Config.Bind("调试", "记录未翻译文本", false,
                "仅维护者排查漏译时开启：将未命中的界面文本写入插件目录 untranslated.txt。普通玩家请保持关闭。");

            var logPath = _logUntranslated.Value ? Path.Combine(dir, "untranslated.txt") : null;
            var translator = Translator.Initialize(logPath);
            TryLoadLocalDictionary();
            var localVersion = Info.Metadata.Version.ToString();

            MachineIdentifiers.Load();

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

            try
            {
                FontLoader.Setup(translator.CollectNonAsciiValueChars());
            }
            catch (Exception e)
            {
                Logger.LogWarning("font setup failed, UI may show tofu boxes: " + e.Message);
            }
            Logger.LogInfo(FontLoader.Assets.Count > 0
                ? "font ready: " + FontLoader.Assets.Count + " atlas(es), " + FontLoader.TotalGlyphs + " glyphs"
                : "font fallback missing");

            SceneManager.sceneLoaded += OnSceneLoaded;
            _nextTick = Time.realtimeSinceStartup + 1f;
            Logger.LogInfo("SP2 chinese " + localVersion + " by \u767d\u6768\u6728 | QQ\u7fa4 1128992783 | " +
                "github.com/baiyangmuzz/SP2Chinese | " + MachineIdentifiers.Count + " identifiers, patches " + patches);
        }

        private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            TmpHook.ScanActiveScene();
            NewsNotice.OnSceneLoaded(scene.name);
        }

        private string ResolveRemoteMod(string fallback)
        {
            var testRemote = Environment.GetEnvironmentVariable("SP2_TEST_REMOTE_VERSION");
            if (testRemote != null) testRemote = testRemote.Trim();
            return !string.IsNullOrEmpty(testRemote) ? testRemote : fallback;
        }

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
                try
                {
                    if (type.GetCustomAttributes(typeof(HarmonyPatch), true).Length == 0) continue;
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
            ToggleKey.Update();

            var nowRt = Time.realtimeSinceStartup;
            if (nowRt < _nextTick) return;
            _nextTick = nowRt + 1f;

            PollDictionaryUpdater(nowRt);
            PollLocalHotReload();
            Translator.I.FlushLogIfDue();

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

            var seq = DictionaryUpdater.StatusSeq;
            if (seq != _lastUpdateSeq)
            {
                _lastUpdateSeq = seq;
                Logger.LogInfo("[更新] " + DictionaryUpdater.LastStatus);
                var pending = DictionaryUpdater.TakePending();
                bool retry = DictionaryUpdater.LastErrorRetryable;
                if (pending != null)
                {
                    if (!TryInstallDownload(pending))
                    {
                        _deferredDownload = pending;
                        retry = true;
                    }
                    else
                    {
                        _deferredDownload = null;
                    }
                }

                _nextRetry = retry && _updateAttempts < MaxUpdateAttempts ? nowRt + RetryInterval : 0f;
                if (!retry) _updateAttempts = 0;
            }

            if (_nextRetry > 0f && nowRt >= _nextRetry)
            {
                _nextRetry = 0f;
                _updateAttempts++;
                if (_deferredDownload != null)
                {
                    if (TryInstallDownload(_deferredDownload))
                    {
                        _deferredDownload = null;
                        _updateAttempts = 0;
                    }
                    else if (_updateAttempts < MaxUpdateAttempts)
                    {
                        _nextRetry = nowRt + RetryInterval;
                    }
                    else
                    {
                        _deferredDownload = null;
                    }
                    return;
                }
                DictionaryUpdater.Retry(_dictPath, Info.Metadata.Version.ToString());
            }
        }

        private bool TryInstallDownload(DictionaryUpdater.Download download)
        {
            try
            {
                Translator.I.Install(_dictPath, download);
                _mtime = File.GetLastWriteTimeUtc(_dictPath);
                _loggedMissingDict = false;
                RefreshTranslations();
                Logger.LogInfo("词库更新完成，构建号 " + download.Build);
                return true;
            }
            catch (Exception ex)
            {
                Logger.LogWarning("词库更新失败：" + ex.Message);
                return false;
            }
        }

        private DateTime _nextLocalAttempt;

        private bool TryLoadLocalDictionary()
        {
            try
            {
                if (!File.Exists(_dictPath))
                {
                    if (!_loggedMissingDict)
                    {
                        _loggedMissingDict = true;
                        Logger.LogWarning("未找到本地词库文件：" + _dictPath);
                    }
                    _nextLocalAttempt = DateTime.UtcNow.AddSeconds(5);
                    return false;
                }
                _loggedMissingDict = false;
                var modified = File.GetLastWriteTimeUtc(_dictPath);
                if (modified == _mtime) return false;
                Translator.I.Load(_dictPath);
                _mtime = modified;
                return true;
            }
            catch (Exception ex)
            {
                _nextLocalAttempt = DateTime.UtcNow.AddSeconds(5);
                Logger.LogWarning("词库读取失败，保留当前翻译并稍后重试：" + ex.Message);
                return false;
            }
        }

        private void PollLocalHotReload()
        {
            if (DateTime.UtcNow >= _nextLocalAttempt && TryLoadLocalDictionary()) RefreshTranslations();
        }

        private void RefreshTranslations()
        {
            try
            {
                FontLoader.Ensure(Translator.I.CollectNonAsciiValueChars());
                TmpHook.ScanActiveScene();
            }
            catch (Exception ex)
            {
                Logger.LogWarning("词库已加载，刷新界面失败：" + ex.Message);
            }
        }

        private void OnApplicationQuit()
        {
            Translator.I?.FlushLog();
        }
    }

    /// <summary>
    /// 修复 BepInEx Doorstop（游戏根目录 winhttp.dll）导致 Application.OpenURL 拉起
    /// explorer.exe 时误加载代理 DLL 报 0xc0000142 的问题。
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
