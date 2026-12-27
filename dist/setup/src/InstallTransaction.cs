using System;
using System.Collections.Generic;
using System.IO;

namespace SP2Chinese.Setup
{
    // BepInEx 会递归扫描 plugins，暂存目录和历史版本必须在其外部。
    internal sealed class InstallTransaction : IDisposable
    {
        private readonly string _history;
        private readonly string _stage;
        private readonly Action<string> _log;
        private readonly List<KeyValuePair<string, string>> _runtime = new List<KeyValuePair<string, string>>();
        internal string PluginDir { get; }
        internal string StagedPlugin { get; }

        internal InstallTransaction(string gameDir, Action<string> log)
        {
            _log = log ?? (_ => { });
            PathSafety.EnsureNoReparsePoint(gameDir, "游戏目录");
            _history = Path.Combine(gameDir, "BepInEx", "_mod_backups");
            PluginDir = Path.Combine(gameDir, "BepInEx", "plugins", Installer.PluginDirName);
            PathSafety.EnsureNoReparsePoint(_history, "备份目录");
            PathSafety.EnsureNoReparsePoint(PluginDir, "插件目录");
            CleanupStaleStages();
            _stage = Path.Combine(_history, ".install-" + Guid.NewGuid().ToString("N"));
            StagedPlugin = Path.Combine(_stage, Installer.PluginDirName);
            Directory.CreateDirectory(StagedPlugin);
        }

        private void CleanupStaleStages()
        {
            try
            {
                if (!Directory.Exists(_history)) return;
                foreach (string stale in Directory.GetDirectories(_history, ".install-*"))
                {
                    try { PathSafety.SafeDeleteDirectory(stale); }
                    catch { }
                }
            }
            catch { }
        }

        internal void StageRuntime(string target, byte[] bytes, string hash)
        {
            PathSafety.EnsureNoReparsePoint(target, "运行环境");
            string source = Path.Combine(_stage, _runtime.Count.ToString());
            File.WriteAllBytes(source, bytes);
            if (!string.Equals(Payload.Sha256OfFile(source), hash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("运行环境写入校验失败：" + target);
            _runtime.Add(new KeyValuePair<string, string>(source, target));
        }

        internal string Commit(string prefix, Action reportProgress)
        {
            var undo = new Stack<Action>();
            string backup = "";
            try
            {
                foreach (var item in _runtime)
                {
                    string target = item.Value;
                    string parent = Path.GetDirectoryName(target);
                    PathSafety.EnsureNoReparsePoint(parent, "运行环境");
                    Directory.CreateDirectory(parent);
                    PathSafety.MoveFileWithRetry(item.Key, target);
                    undo.Push(() => PathSafety.DeleteFileWithRetry(target));
                }

                string pluginsRoot = Path.GetDirectoryName(PluginDir);
                PathSafety.EnsureNoReparsePoint(pluginsRoot, "插件目录");
                Directory.CreateDirectory(pluginsRoot);
                if (Directory.Exists(PluginDir))
                {
                    PathSafety.EnsureNoReparsePoint(PluginDir, "插件目录");
                    backup = Installer.UniqueDir(_history, prefix + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
                    PathSafety.MoveDirectoryWithRetry(PluginDir, backup);
                    undo.Push(() => PathSafety.MoveDirectoryWithRetry(backup, PluginDir));
                    Directory.SetLastWriteTimeUtc(backup, DateTime.UtcNow);
                }

                PathSafety.MoveDirectoryWithRetry(StagedPlugin, PluginDir);
                undo.Push(() => PathSafety.MoveDirectoryWithRetry(PluginDir, StagedPlugin));
                reportProgress();
                if (!File.Exists(Path.Combine(PluginDir, "SP2Chinese.dll")) ||
                    !File.Exists(Path.Combine(PluginDir, "dictionary_zh_cn.tsv")))
                    throw new IOException("插件目录不完整");
                return Path.GetFileName(backup);
            }
            catch (Exception failure)
            {
                var errors = new List<string>();
                while (undo.Count > 0)
                {
                    try { undo.Pop()(); }
                    catch (Exception ex) { errors.Add(ex.Message); }
                }
                if (errors.Count > 0)
                    throw new IOException(failure.Message + "。恢复未完成，请检查 " + _history + "：" +
                        string.Join("；", errors), failure);
                throw;
            }
        }

        public void Dispose()
        {
            try { PathSafety.SafeDeleteDirectory(_stage); }
            catch (Exception ex) { _log("暂存目录清理失败：" + ex.Message); }
        }
    }
}
