using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SP2Chinese.Setup
{
    internal sealed class Installer
    {
        internal const string PluginDirName = "SP2Chinese";
        internal const string DictRel = "BepInEx/plugins/SP2Chinese/dictionary_zh_cn.tsv";
        internal const string BuildRel = "BepInEx/plugins/SP2Chinese/dict.build";
        internal const string DllRel = "BepInEx/plugins/SP2Chinese/SP2Chinese.dll";
        internal const string NoticesRel = "BepInEx/plugins/SP2Chinese/THIRD-PARTY-NOTICES.md";
        internal const string LgplRel = "BepInEx/plugins/SP2Chinese/LICENSE-LGPL-2.1.txt";

        internal sealed class Outcome
        {
            public bool Success;
            public string Message = "";
            public string InstalledDir = "";
            public string BackupName = "";
            public bool KeptLocalDict;
            public bool NothingToDo;
            public readonly List<string> Notes = new List<string>();
        }

        private readonly Payload _payload;
        private readonly Manifest _manifest;
        private readonly Action<int, string> _progress;
        private readonly Action<string> _log;

        internal Installer(Payload payload, Manifest manifest,
                           Action<int, string> progress, Action<string> log)
        {
            _payload = payload;
            _manifest = manifest;
            _progress = progress ?? ((p, s) => { });
            _log = log ?? (s => { });
        }

        private static readonly string[] PluginFiles = { DllRel, NoticesRel, LgplRel };

        internal Outcome Install(string gameDir, DictionaryUpdate update = null)
        {
            var result = new Outcome { InstalledDir = gameDir };
            try
            {
                _progress(5, "检查安装包完整性…");
                _payload.ValidateAllPaths();
                VerifyPayloadIntegrity();
                EnsureFreeSpace(gameDir);

                using (var transaction = new InstallTransaction(gameDir, _log))
                {
                    _progress(20, "准备运行环境…");
                    bool installed = File.Exists(Path.Combine(gameDir, "BepInEx/core/BepInEx.dll"));
                    foreach (var item in _manifest.Files)
                    {
                        string rel = item.Key;
                        bool loader = rel == "winhttp.dll" || rel == "doorstop_config.ini" || rel == ".doorstop_version";
                        bool core = rel.StartsWith("BepInEx/core/", StringComparison.OrdinalIgnoreCase);
                        if (!loader && (!core || installed)) continue;
                        string target = SafeCombine(gameDir, rel, "运行环境");
                        if (File.Exists(target))
                        {
                            if (!installed && !Matches(target, item.Value.Sha256))
                                throw new IOException("发现不同版本的加载器或运行库，请先确认现有环境：" + rel);
                            continue;
                        }
                        transaction.StageRuntime(target, _payload.Read(rel), item.Value.Sha256);
                    }
                    if (installed) result.Notes.Add("沿用已安装的 BepInEx，仅补齐缺失的引导文件");

                    _progress(35, "准备插件和词库…");
                    foreach (string rel in PluginFiles)
                        StageFile(transaction.StagedPlugin, rel, _payload.Read(rel), _manifest.Files[rel].Sha256);
                    StageDictionary(transaction, update, result);
                    _progress(75, "应用已校验的文件…");
                    result.BackupName = transaction.Commit("SP2Chinese-", () => _progress(95, "确认安装结果…"));
                }
                PruneHistory(gameDir);
                result.Success = true;
                result.Message = "安装完成";
                _progress(100, "完成");
            }
            catch (Exception ex)
            {
                result.Message = ex.Message;
            }
            return result;
        }

        private void StageDictionary(InstallTransaction transaction, DictionaryUpdate update, Outcome result)
        {
            string source = transaction.PluginDir;
            string target = transaction.StagedPlugin;
            string dict = Path.Combine(source, Path.GetFileName(DictRel));
            long local = File.Exists(dict) ? ReadBuildFile(source) : 0;
            long available = Math.Max(_manifest.DictBuild, update?.Build ?? 0);
            if (local > _manifest.DictBuild && local >= available)
            {
                foreach (string rel in new[] { DictRel, BuildRel })
                {
                    string file = Path.Combine(source, Path.GetFileName(rel));
                    StageFile(target, rel, File.ReadAllBytes(file), Payload.Sha256OfFile(file));
                }
                result.KeptLocalDict = true;
                result.Notes.Add("已保留本地词库与构建号 " + local);
                return;
            }
            if (available > _manifest.DictBuild)
            {
                StageFile(target, DictRel, update.Bytes, update.Sha256);
                var build = System.Text.Encoding.UTF8.GetBytes(available.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\n");
                StageFile(target, BuildRel, build, Payload.Sha256OfBytes(build));
                result.Notes.Add("已安装在线词库，构建号 " + available);
                return;
            }
            foreach (string rel in new[] { DictRel, BuildRel })
                StageFile(target, rel, _payload.Read(rel), _manifest.Files[rel].Sha256);
        }

        private static void StageFile(string directory, string rel, byte[] bytes, string hash)
        {
            string target = Path.Combine(directory, Path.GetFileName(rel));
            File.WriteAllBytes(target, bytes);
            if (!Matches(target, hash)) throw new InvalidDataException("文件写入校验失败：" + rel);
        }

        private static bool Matches(string path, string expected)
        {
            return string.Equals(Payload.Sha256OfFile(path), expected, StringComparison.OrdinalIgnoreCase);
        }

        private void VerifyPayloadIntegrity()
        {
            foreach (string rel in PluginFiles.Concat(new[] { DictRel, BuildRel }))
                if (!_manifest.Files.ContainsKey(rel)) throw new InvalidDataException("清单缺少 " + rel);
            var bad = new List<string>();
            int i = 0, total = _manifest.Files.Count;
            foreach (var kv in _manifest.Files)
            {
                i++;
                if (i % 4 == 0) _progress(5 + (int)(10.0 * i / Math.Max(1, total)), "校验 " + i + "/" + total);

                if (!_payload.Contains(kv.Key)) { bad.Add(kv.Key + "（包内缺失）"); continue; }
                string expect = kv.Value.Sha256;
                if (string.IsNullOrEmpty(expect)) { bad.Add(kv.Key + "（清单缺哈希）"); continue; }

                string actual = Payload.Sha256OfBytes(_payload.Read(kv.Key));
                if (!string.Equals(actual, expect, StringComparison.OrdinalIgnoreCase))
                    bad.Add(kv.Key + "（内容不符）");
            }
            if (bad.Count > 0)
                throw new InvalidDataException("安装包已损坏，请重新下载：" + string.Join("；", bad.Take(5)));
        }

        private void EnsureFreeSpace(string gameDir)
        {
            try
            {
                string root = Path.GetPathRoot(Path.GetFullPath(gameDir));
                if (string.IsNullOrEmpty(root)) return;

                var drive = new DriveInfo(root);
                if (!drive.IsReady) return;

                long need = _payload.Size * 3 + 20L * 1024 * 1024;
                if (drive.AvailableFreeSpace < need)
                {
                    throw new IOException(string.Format(
                        "磁盘空间不足：{0} 还剩 {1:N0} MB，安装需要约 {2:N0} MB。\n请清理后重试。",
                        root, drive.AvailableFreeSpace / 1048576, need / 1048576));
                }
            }
            catch (IOException) { throw; }
            catch { /* 读不到盘信息时不阻塞安装 */ }
        }

        private static string SafeCombine(string gameDir, string rel, string what)
        {
            if (string.IsNullOrEmpty(rel)) throw new InvalidDataException(what + " 路径为空");

            // 绝对路径、盘符、UNC 一律拒绝
            if (rel.StartsWith("\\\\") || rel.StartsWith("/")
                || (rel.Length >= 2 && rel[1] == ':')
                || Path.IsPathRooted(rel))
                throw new InvalidDataException(what + " 使用了绝对路径：" + rel);

            // 逐段检查 ".." —— 不能只查子串，否则 "..hidden" 会被误判
            foreach (string seg in rel.Split('/', '\\'))
            {
                if (seg == "..")
                    throw new InvalidDataException(what + " 含上级目录引用：" + rel);
            }

            string root = Path.GetFullPath(gameDir);
            string full = Path.GetFullPath(Path.Combine(root, rel.Replace('/', '\\')));

            // 去掉末尾分隔符再比前缀，避免 "C:\game-evil" 误判为 "C:\game" 的子路径
            if (!full.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(what + " 越出游戏目录：" + rel);

            PathSafety.EnsureNoReparsePoint(full, what);
            return full;
        }

        internal sealed class HistoryItem
        {
            public string Name { get; set; } = "";
            public string FullPath { get; set; } = "";
            public DateTime Time { get; set; }
            public string Version { get; set; } = "";
            public long Build { get; set; }
            public string Kind { get; set; } = "";
            public string Display { get; set; } = "";
        }

        internal static List<HistoryItem> ListHistory(string gameDir)
        {
            string ignored;
            return ListHistory(gameDir, out ignored);
        }

        internal static List<HistoryItem> ListHistory(string gameDir, out string error)
        {
            error = null;
            var result = new List<HistoryItem>();
            try
            {
                string root = Path.Combine(gameDir, "BepInEx", "_mod_backups");
                if (!Directory.Exists(root)) return result;

                foreach (DirectoryInfo d in new DirectoryInfo(root).GetDirectories("SP2Chinese-*"))
                {
                    if (!File.Exists(Path.Combine(d.FullName, "SP2Chinese.dll")) ||
                        !File.Exists(Path.Combine(d.FullName, "dictionary_zh_cn.tsv"))) continue;

                    var item = new HistoryItem
                    {
                        Name = d.Name,
                        FullPath = d.FullName,
                        Time = d.LastWriteTime,
                        Build = ReadBuildFile(d.FullName)
                    };

                    if (d.Name.StartsWith("SP2Chinese-uninstalled-", StringComparison.OrdinalIgnoreCase))
                        item.Kind = "卸载备份";
                    else if (d.Name.StartsWith("SP2Chinese-pre-rollback-", StringComparison.OrdinalIgnoreCase))
                        item.Kind = "回滚前备份";
                    else
                        item.Kind = "安装备份";

                    // 版本信息优先从 loaded-build.txt 第一列读
                    string lb = Path.Combine(d.FullName, "loaded-build.txt");
                    if (File.Exists(lb))
                    {
                        try
                        {
                            string first = File.ReadAllText(lb).Split('\t')[0].Trim();
                            if (first.Length > 0) item.Version = "v" + first;
                        }
                        catch { }
                    }
                    if (item.Version.Length == 0)
                        item.Version = item.Build > 0 ? "build " + item.Build : "版本未知";

                    item.Display = string.Format("{0:yyyy-MM-dd HH:mm}   {1}   {2}",
                        item.Time, item.Version, item.Kind);
                    result.Add(item);
                }
                result.Sort((a, b) => b.Time.CompareTo(a.Time));
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
            return result;
        }

        internal Outcome RollbackTo(string gameDir, string backupName)
        {
            var outcome = new Outcome { InstalledDir = gameDir };
            try
            {
                var selected = ListHistory(gameDir).Find(item => item.Name == backupName);
                if (selected == null) throw new IOException("选中的备份不存在或不完整");
                using (var transaction = new InstallTransaction(gameDir, _log))
                {
                    _progress(25, "准备历史版本…");
                    CopyDirectory(selected.FullPath, transaction.StagedPlugin);
                    outcome.BackupName = transaction.Commit("SP2Chinese-pre-rollback-", () => _progress(90, "确认回滚结果…"));
                }
                PruneHistory(gameDir);
                outcome.Success = true;
                outcome.Message = "已回滚到 " + backupName;
                _progress(100, "完成");
            }
            catch (Exception ex)
            {
                outcome.Message = ex.Message;
            }
            return outcome;
        }

        private static void CopyDirectory(string src, string dst)
        {
            PathSafety.EnsureNoReparsePoint(src, "历史备份");
            Directory.CreateDirectory(dst);
            foreach (string file in Directory.GetFiles(src))
            {
                if (PathSafety.IsReparsePoint(file))
                    throw new IOException("历史备份包含符号链接文件，已拒绝回滚：" + Path.GetFileName(file));
                string name = Path.GetFileName(file);
                // 诊断日志不跟着回滚（那是当时那次运行产生的，不是版本内容）
                if (name == "untranslated.txt" || name == "font_missing.txt") continue;
                string dest = Path.Combine(dst, name);
                File.Copy(file, dest);
            }
            foreach (string dir in Directory.GetDirectories(src))
            {
                if (PathSafety.IsReparsePoint(dir))
                    throw new IOException("历史备份包含目录联接，已拒绝回滚：" + Path.GetFileName(dir));
                CopyDirectory(dir, Path.Combine(dst, Path.GetFileName(dir)));
            }
        }

        internal Outcome Uninstall(string gameDir)
        {
            var outcome = new Outcome { InstalledDir = gameDir };
            string pluginDir = Path.Combine(gameDir, "BepInEx", "plugins", PluginDirName);
            try
            {
                PathSafety.EnsureNoReparsePoint(gameDir, "游戏目录");
                if (!Directory.Exists(pluginDir))
                {
                    // 「本来就没装」是正常状态，不是失败
                    outcome.Success = true;
                    outcome.NothingToDo = true;
                    outcome.Message = "没有安装汉化，无需卸载";
                    return outcome;
                }

                PathSafety.EnsureNoReparsePoint(pluginDir, "插件目录");
                _progress(30, "移动插件目录…");
                string backupRoot = Path.Combine(gameDir, "BepInEx", "_mod_backups");
                PathSafety.EnsureNoReparsePoint(backupRoot, "备份目录");
                Directory.CreateDirectory(backupRoot);
                string dest = UniqueDir(backupRoot,
                    "SP2Chinese-uninstalled-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
                PathSafety.MoveDirectoryWithRetry(pluginDir, dest);
                try { Directory.SetLastWriteTimeUtc(dest, DateTime.UtcNow); }
                catch (Exception ex) { _log("备份时间记录失败：" + ex.Message); }

                // 卸载也清理一次：反复「卸载 → 重装」会不断堆积备份
                PruneHistory(gameDir);

                outcome.Success = true;
                outcome.Message = "已卸载（移入 BepInEx\\_mod_backups，没有删除）";
                _log("插件目录已移到 " + Path.GetFileName(dest));
                _progress(100, "完成");
                return outcome;
            }
            catch (Exception ex)
            {
                outcome.Success = false;
                outcome.Message = ex.Message;
                return outcome;
            }
        }

        private void PruneHistory(string gameDir)
        {
            try
            {
                var root = new DirectoryInfo(Path.Combine(gameDir, "BepInEx", "_mod_backups"));
                if (!root.Exists || PathSafety.HasReparsePoint(root.FullName)) return;
                // 用户手动保存的目录不参与自动轮换。
                var names = new System.Text.RegularExpressions.Regex(
                    @"^SP2Chinese-(uninstalled-|pre-rollback-)?\d{8}-\d{6}(-\d+)?$");
                var groups = root.GetDirectories("SP2Chinese-*")
                    .Where(d => names.IsMatch(d.Name))
                    .GroupBy(d => names.Match(d.Name).Groups[1].Value);
                foreach (var group in groups)
                {
                    int keep = group.Key == "pre-rollback-" ? 2 : 3;
                    foreach (var dir in group.OrderByDescending(d => d.LastWriteTimeUtc).Skip(keep))
                        PathSafety.SafeDeleteDirectory(dir.FullName);
                }
            }
            catch (Exception ex) { _log("清理历史备份失败：" + ex.Message); }
        }

        internal static string UniqueDir(string root, string baseName)
        {
            string path = Path.Combine(root, baseName);
            if (!Directory.Exists(path) && !File.Exists(path)) return path;

            for (int i = 2; i < 1000; i++)
            {
                path = Path.Combine(root, baseName + "-" + i);
                if (!Directory.Exists(path) && !File.Exists(path)) return path;
            }
            // 极端情况：用完整时间戳兜底
            return Path.Combine(root, baseName + "-" + DateTime.Now.ToString("fffffff"));
        }

        internal static long ReadBuildFile(string pluginDir)
        {
            try
            {
                string p = Path.Combine(pluginDir, "dict.build");
                if (!File.Exists(p)) return 0;
                long v;
                return long.TryParse(File.ReadAllText(p).Trim(), System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out v) ? v : 0;
            }
            catch { return 0; }
        }
    }
}
