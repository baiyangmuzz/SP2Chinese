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
    [BepInPlugin("sp2.zh", "SimplePlanes 2 \u7b80\u4f53\u4e2d\u6587 by \u767d\u6768\u6728", "1.9.4")]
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

        private DictionaryUpdater.Download _pendingHandled;
        private int _lastUpdateSeq;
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
            var translator = new Translator(_dictPath, logPath);
            var localVersion = Info.Metadata.Version.ToString();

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
            var status = DictionaryUpdater.LastStatus;
            if (seq != _lastUpdateSeq && !string.IsNullOrEmpty(status))
            {
                _lastUpdateSeq = seq;
                Logger.LogInfo("[更新] " + status);
                if (DictionaryUpdater.LastErrorRetryable)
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
                    _updateAttempts = 0;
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
                DictionaryUpdater.Pending = null;
                if (!ApplyDownloadedDictionary(pending) && _updateAttempts < MaxUpdateAttempts)
                {
                    _nextRetry = nowRt + RetryInterval;
                    _updateAttempts++;
                }
            }
        }

        private void PollLocalHotReload()
        {
            var now = File.GetLastWriteTime(_dictPath);
            if (now == _mtime) return;
            _mtime = now;
            Translator.I.Load(_dictPath);
            FontLoader.Ensure(Translator.I.CollectNonAsciiValueChars());
            TmpHook.ScanActiveScene();
        }

        private void OnApplicationQuit()
        {
            try { if (Translator.I != null) Translator.I.FlushLog(); } catch { }
        }

        private bool ApplyDownloadedDictionary(DictionaryUpdater.Download dl)
        {
            var bak = _dictPath + ".bak-auto";
            var tmp = _dictPath + ".installing";
            var buildPath = Path.Combine(Path.GetDirectoryName(_dictPath), "dict.build");
            var tmpBuild = buildPath + ".installing";
            var bakBuild = buildPath + ".bak-auto";
            var hadDict = File.Exists(_dictPath);
            var hadBuild = File.Exists(buildPath);
            var backedUpBuild = false;
            var replaced = false;
            try
            {
                var actual = DictionaryUpdater.Sha256OfBytes(dl.Bytes);
                if (!string.Equals(actual, dl.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    Logger.LogWarning("dictionary auto-update aborted: bytes changed after verification");
                    return true;
                }

                if (hadBuild)
                {
                    File.Copy(buildPath, bakBuild, true);
                    backedUpBuild = true;
                }

                File.WriteAllBytes(tmp, dl.Bytes);
                if (hadDict)
                    File.Replace(tmp, _dictPath, bak);
                else
                    File.Move(tmp, _dictPath);
                replaced = true;

                if (!string.IsNullOrEmpty(dl.Build))
                {
                    File.WriteAllText(tmpBuild, dl.Build + "\n", new UTF8Encoding(false));
                    if (File.Exists(buildPath))
                        File.Replace(tmpBuild, buildPath, null);
                    else
                        File.Move(tmpBuild, buildPath);
                }

                Translator.I.Load(_dictPath);
                FontLoader.Ensure(Translator.I.CollectNonAsciiValueChars());
                _mtime = File.GetLastWriteTime(_dictPath);
                TmpHook.ScanActiveScene();

                Logger.LogInfo("dictionary auto-updated: " + Translator.I.Count + " entries");
                return true;
            }
            catch (Exception e)
            {
                Logger.LogWarning("dictionary auto-update failed, rolling back: " + e.Message);
                TryDelete(tmp);
                TryDelete(tmpBuild);
                if (replaced)
                {
                    var dictOk = RestoreAutoBackup(_dictPath, bak, hadDict);
                    var buildOk = RestoreAutoBackup(buildPath, bakBuild, hadBuild && backedUpBuild);
                    if (dictOk && buildOk)
                    {
                        try
                        {
                            Translator.I.Load(_dictPath);
                            FontLoader.Ensure(Translator.I.CollectNonAsciiValueChars());
                            _mtime = File.GetLastWriteTime(_dictPath);
                            TmpHook.ScanActiveScene();
                        }
                        catch (Exception reloadEx)
                        {
                            Logger.LogWarning("rollback reload failed: " + reloadEx.Message);
                        }
                    }
                    else
                    {
                        Logger.LogWarning("rollback incomplete; backups preserved at: " + bak);
                    }
                }
                return false;
            }
        }

        private bool RestoreAutoBackup(string targetPath, string backupPath, bool hadOriginal)
        {
            try
            {
                if (hadOriginal)
                {
                    if (!File.Exists(backupPath)) return false;
                    var expectLen = new FileInfo(backupPath).Length;
                    File.Copy(backupPath, targetPath, true);
                    return File.Exists(targetPath) && new FileInfo(targetPath).Length == expectLen;
                }
                if (File.Exists(targetPath)) File.Delete(targetPath);
                return !File.Exists(targetPath);
            }
            catch (Exception ex)
            {
                Logger.LogWarning("restore backup failed (" + Path.GetFileName(targetPath) + "): " + ex.Message);
                return false;
            }
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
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
