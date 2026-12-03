using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SP2Chinese.Setup
{
    /// <summary>
    /// 安裝/解除安裝核心。
    ///
    /// 關鍵約束（都是上一版 PowerShell 指令碼踩過坑總結出來的）：
    ///   1. 覆蓋寫盤之前先驗證 payload 自身完整 —— 壞包不能直接把舊版搬走
    ///   2. 校驗的期望值只能來自隨包 manifest，絕不能用「原始檔自身雜湊」自證
    ///   3. 舊版先移到 BepInEx\_mod_backups（不能留在 plugins 下，否則會被 BepInEx 二次載入）
    ///   4. 寫盤失敗要能回滾，不能留下「舊版搬走了、新版只拷一半」
    /// </summary>
    internal sealed class Installer
    {
        internal const string PluginDirName = "SP2Chinese";
        internal const string DictRel = "BepInEx/plugins/SP2Chinese/dictionary_zh_cn.tsv";
        internal const string BuildRel = "BepInEx/plugins/SP2Chinese/dict.build";
        internal const string DllRel = "BepInEx/plugins/SP2Chinese/SP2Chinese.dll";

        /// <summary>manifest 裡不列、但需要隨包複製的檔案（不寫入遊戲目錄語義不同，單獨處理）。</summary>
        private static readonly string[] ExtraFiles = { "BepInEx/config/BepInEx.cfg" };

        internal sealed class Outcome
        {
            public bool Success;
            public string Message = "";
            public string InstalledDir = "";
            public string BackupName = "";
            public bool KeptLocalDict;
            /// <summary>沒裝過 / 已經是最新 —— 不是錯誤，介面上不該標紅。</summary>
            public bool NothingToDo;
            /// <summary>部分非致命問題（例如已有 BepInEx 就跳過了 core）。</summary>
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

        // ────────────────────────────────────────────────────────────
        // 安裝
        // ────────────────────────────────────────────────────────────

        internal Outcome Install(string gameDir)
        {
            var outcome = new Outcome { InstalledDir = gameDir };
            string pluginDir = Path.Combine(gameDir, "BepInEx", "plugins", PluginDirName);

            try
            {
                _progress(5, "檢查安裝包完整性…");
                // 先掃一遍包裡所有條目路徑，再校驗雜湊。
                // 順序很重要：路徑檢查不依賴 manifest，即使清單被一起換掉也攔得住。
                _payload.ValidateAllPaths();
                VerifyPayloadIntegrity();
                EnsureFreeSpace(gameDir);

                bool hasBepInEx = File.Exists(Path.Combine(gameDir, "BepInEx", "core", "BepInEx.dll"));
                long pkgBuild = _manifest.DictBuild;
                long installedBuild = ReadBuildFile(pluginDir);
                bool hasDict = File.Exists(Path.Combine(pluginDir, "dictionary_zh_cn.tsv"));

                // 機器上已裝的詞庫比包內新（遊戲內熱更新過）就保留，不覆蓋
                bool keepDict = hasBepInEx && hasDict && installedBuild > pkgBuild;
                outcome.KeptLocalDict = keepDict;
                if (keepDict)
                    _log(string.Format("已裝詞庫 build {0} 比包內 {1} 新，保留", installedBuild, pkgBuild));

                _progress(20, "備份舊版本…");
                string backupPath = BackupExisting(pluginDir, outcome);

                _progress(35, "寫入檔案…");
                var written = new List<string>();
                try
                {
                    if (!hasBepInEx)
                        WriteBepInExCore(gameDir, written);
                    else
                        outcome.Notes.Add("檢測到已安裝 BepInEx，沿用現有版本（不改動 core）");

                    WritePlugin(gameDir, written, keepDict, backupPath, pluginDir);

                    _progress(75, "校驗寫入結果…");
                    VerifyWritten(gameDir, written);
                }
                catch
                {
                    _log("寫入失敗，正在回滾…");
                    Rollback(pluginDir, backupPath, written);
                    throw;
                }

                PruneHistory(gameDir);

                _progress(95, "收尾…");
                outcome.Success = true;
                outcome.Message = "安裝完成";
                if (!string.IsNullOrEmpty(backupPath)) outcome.BackupName = Path.GetFileName(backupPath);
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

        /// <summary>覆蓋之前先按 manifest 校驗整個 payload，壞包在這裡就攔下，遊戲目錄完全不動。</summary>
        private void VerifyPayloadIntegrity()
        {
            var bad = new List<string>();
            int i = 0, total = _manifest.Files.Count;
            foreach (var kv in _manifest.Files)
            {
                i++;
                if (i % 4 == 0) _progress(5 + (int)(10.0 * i / Math.Max(1, total)), "校驗 " + i + "/" + total);

                if (!_payload.Contains(kv.Key)) { bad.Add(kv.Key + "（包內缺失）"); continue; }
                string expect = kv.Value.Sha256;
                if (string.IsNullOrEmpty(expect)) { bad.Add(kv.Key + "（清單缺雜湊）"); continue; }

                string actual = Payload.Sha256OfBytes(_payload.Read(kv.Key));
                if (!string.Equals(actual, expect, StringComparison.OrdinalIgnoreCase))
                    bad.Add(kv.Key + "（內容不符）");
            }
            if (bad.Count > 0)
                throw new InvalidDataException("安裝包已損壞，請重新下載：" + string.Join("；", bad.Take(5)));
        }

        private string BackupExisting(string pluginDir, Outcome outcome)
        {
            if (!Directory.Exists(pluginDir)) return null;
            if (!Directory.EnumerateFileSystemEntries(pluginDir).Any()) return null;

            string backupRoot = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(pluginDir)), "_mod_backups");
            Directory.CreateDirectory(backupRoot);
            string dest = UniqueDir(backupRoot,
                "SP2Chinese-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            Directory.Move(pluginDir, dest);
            _log("舊版已備份到 BepInEx\\_mod_backups\\" + Path.GetFileName(dest));
            return dest;
        }

        private void WriteBepInExCore(string gameDir, List<string> written)
        {
            string[] roots =
            {
                "winhttp.dll", "doorstop_config.ini", ".doorstop_version",
                "BepInEx/core/", "BepInEx/config/"
            };

            foreach (var kv in _manifest.Files)
            {
                bool wanted = false;
                foreach (string r in roots)
                {
                    if (r.EndsWith("/") ? kv.Key.StartsWith(r, StringComparison.OrdinalIgnoreCase)
                                        : string.Equals(kv.Key, r, StringComparison.OrdinalIgnoreCase))
                    { wanted = true; break; }
                }
                if (!wanted) continue;

                string dest = SafeCombine(gameDir, kv.Key, "BepInEx 檔案");
                _payload.WriteTo(kv.Key, dest);
                written.Add(dest);
            }
            _log("BepInEx 執行環境已就位");
        }

        /// <summary>
        /// 檢查目標盤剩餘空間。
        ///
        /// 不檢查的後果：盤快滿時寫到一半失敗，回滾又要寫，可能連回滾都失敗，
        /// 留下半裝的目錄。要求「包體大小 × 3 + 20 MB」餘量：
        /// 一份用於解壓，一份用於備份，一份留給回滾和臨時檔案。
        /// </summary>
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
                        "磁碟空間不足：{0} 還剩 {1:N0} MB，安裝需要約 {2:N0} MB。\n請清理後重試。",
                        root, drive.AvailableFreeSpace / 1048576, need / 1048576));
                }
            }
            catch (IOException) { throw; }
            catch { /* 讀不到盤資訊時不阻塞安裝 */ }
        }

        /// <summary>
        /// 把包內相對路徑安全地拼到遊戲目錄下。
        ///
        /// 為什麼必須校驗：payload 裡的路徑來自 zip，如果包被替換成含
        /// "../../Windows/System32/xxx" 的條目，直接 Path.Combine 會把檔案寫到
        /// 遊戲目錄之外。SHA256 校驗只保證「包沒被改動」，不保證「路徑安全」，
        /// 所以這裡獨立做一次約束：結果必須仍在 gameDir 之內。
        /// </summary>
        private static string SafeCombine(string gameDir, string rel, string what)
        {
            if (string.IsNullOrEmpty(rel)) throw new InvalidDataException(what + " 路徑為空");

            // 絕對路徑、磁碟機代號、UNC 一律拒絕
            if (rel.StartsWith("\\\\") || rel.StartsWith("/")
                || (rel.Length >= 2 && rel[1] == ':')
                || Path.IsPathRooted(rel))
                throw new InvalidDataException(what + " 使用了絕對路徑：" + rel);

            // 逐段檢查 ".." —— 不能只查子串，否則 "..hidden" 會被誤判
            foreach (string seg in rel.Split('/', '\\'))
            {
                if (seg == "..")
                    throw new InvalidDataException(what + " 含上級目錄引用：" + rel);
            }

            string root = Path.GetFullPath(gameDir);
            string full = Path.GetFullPath(Path.Combine(root, rel.Replace('/', '\\')));

            // 去掉末尾分隔符再比字首，避免 "C:\game-evil" 誤判為 "C:\game" 的子路徑
            if (!full.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(what + " 越出遊戲目錄：" + rel);

            return full;
        }

        private void WritePlugin(string gameDir, List<string> written, bool keepDict,
                                 string backupPath, string pluginDir)
        {
            // dict.build 不在迴圈裡處理：它的值取決於「是否保留本地詞庫」，
            // 需要在末尾按單一規則寫一次，避免先寫包內值再覆蓋的重複邏輯。
            string[] pluginFiles = { DllRel, DictRel };

            foreach (string rel in pluginFiles)
            {
                string dest = SafeCombine(gameDir, rel, "外掛檔案");

                // 只保留「詞庫」相關檔案。DLL 始終用包內的：
                // 玩家拿舊 exe 重灌時，本來就是為了換上新的安裝器/外掛本體。
                if (keepDict && backupPath != null
                    && !rel.EndsWith("SP2Chinese.dll", StringComparison.OrdinalIgnoreCase))
                {
                    // 從備份裡把較新的本地詞庫撈回來
                    string fromBackup = Path.Combine(backupPath, Path.GetFileName(rel));
                    if (File.Exists(fromBackup))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(dest));
                        if (File.Exists(dest)) { try { File.SetAttributes(dest, FileAttributes.Normal); } catch { } }
                        File.Copy(fromBackup, dest, true);
                        // 記錄「這個檔案按它自己的來源校驗」，而不是按包內 manifest。
                        // 否則「保留本地較新詞庫」必然被判成內容不符：
                        // 包裡宣告的是舊雜湊，實際寫的是本地那份新詞庫。
                        _keptFromBackup[dest] = Payload.Sha256OfFile(fromBackup);
                        written.Add(dest);
                        continue;
                    }
                }

                if (!_payload.Contains(rel))
                    throw new FileNotFoundException("payload 缺少 " + rel);
                _payload.WriteTo(rel, dest);
                written.Add(dest);
            }

            // ── dict.build ──
            // 保留本地詞庫時沿用備份裡那個更大的 build；否則用包內值。
            // 兩種寫法都帶行尾 LF（manifest 裡的雜湊是對 "xxx\n" 算的）。
            string buildPath = SafeCombine(gameDir, BuildRel, "dict.build");
            Directory.CreateDirectory(Path.GetDirectoryName(buildPath));

            string buildText = _manifest.DictBuild + "\n";
            if (keepDict && backupPath != null)
            {
                string bakBuild = Path.Combine(backupPath, "dict.build");
                if (File.Exists(bakBuild))
                {
                    string local = File.ReadAllText(bakBuild).Trim();
                    if (local.Length > 0) buildText = local + "\n";
                }
            }
            File.WriteAllText(buildPath, buildText);
            written.Add(buildPath);

            // 若這個值是本地來的（不是包內 manifest 宣告的），按自身來源校驗
            if (keepDict && buildText.Trim() != _manifest.DictBuild.ToString())
                _keptFromBackup[buildPath] = Payload.Sha256OfBytes(
                    System.Text.Encoding.UTF8.GetBytes(buildText));
        }

        /// <summary>保留自備份的檔案 -> 它自己的雜湊，供 VerifyWritten 按來源校驗。</summary>
        private readonly Dictionary<string, string> _keptFromBackup =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>寫完後逐個核對雜湊。期望值來自 manifest，不用原始檔自證。</summary>
        private void VerifyWritten(string gameDir, List<string> written)
        {
            var bad = new List<string>();
            foreach (string dest in written)
            {
                if (!File.Exists(dest)) { bad.Add(Path.GetFileName(dest) + "（缺失）"); continue; }

                // 從備份撈回來的檔案按它自己的來源校驗（見 WritePlugin 裡的說明）
                string ownHash;
                if (_keptFromBackup.TryGetValue(dest, out ownHash))
                {
                    string got = Payload.Sha256OfFile(dest);
                    if (!string.Equals(got, ownHash, StringComparison.OrdinalIgnoreCase))
                        bad.Add(Path.GetFileName(dest) + "（複製損壞）");
                    continue;
                }

                string rel = MakeRelative(gameDir, dest).Replace('\\', '/');
                Manifest.FileHash expect;
                if (!_manifest.Files.TryGetValue(rel, out expect)) continue;   // 非清單檔案

                string actual = Payload.Sha256OfFile(dest);
                if (!string.Equals(actual, expect.Sha256, StringComparison.OrdinalIgnoreCase))
                    bad.Add(Path.GetFileName(dest) + "（內容不符）");
            }
            if (bad.Count > 0)
                throw new InvalidDataException("寫入後校驗失敗：" + string.Join("；", bad));
            _log("雜湊校驗透過（" + written.Count + " 個檔案）");
        }

        private void Rollback(string pluginDir, string backupPath, List<string> written)
        {
            try
            {
                foreach (string f in written)
                    try { if (File.Exists(f)) File.Delete(f); } catch { }

                if (backupPath != null && Directory.Exists(backupPath))
                {
                    if (Directory.Exists(pluginDir))
                        try { Directory.Delete(pluginDir, true); } catch { }
                    Directory.Move(backupPath, pluginDir);
                    _log("已恢復安裝前的版本");
                }
            }
            catch (Exception ex)
            {
                _log("回滾失敗：" + ex.Message + "，請到 BepInEx\\_mod_backups 手動恢復");
            }
        }

        // ────────────────────────────────────────────────────────────
        // 回滾 / 歷史
        // ────────────────────────────────────────────────────────────

        internal sealed class HistoryItem
        {
            // 必須是屬性而非公開欄位：WPF 的 {Binding} 只解析 CLR 屬性，
            // 綁到公開欄位會靜默失敗，列表裡只剩空的選中條（玩家看到的藍條無字）。
            // 每個引用型別屬性都要給初值：Version 曾因缺初始化為 null，
            // 在 ListHistory 裡 item.Version.Length 直接拋 NRE，導致整個列表返回空。
            public string Name { get; set; } = "";
            public string FullPath { get; set; } = "";
            public DateTime Time { get; set; }
            public string Version { get; set; } = "";
            public long Build { get; set; }
            public string Kind { get; set; } = "";
            public string Display { get; set; } = "";
        }

        /// <summary>
        /// 列出可回滾的歷史備份。
        ///
        /// 安裝備份、解除安裝備份、回滾前備份都能回滾 —— 它們內容一樣，都是完整外掛目錄。
        /// 解除安裝備份尤其有用：玩家解除安裝後想反悔，可以直接從那裡恢復。
        /// 按時間倒序（新的在前），並排除明顯損壞的（缺 SP2Chinese.dll）。
        /// </summary>
        internal static List<HistoryItem> ListHistory(string gameDir)
        {
            var result = new List<HistoryItem>();
            try
            {
                string root = Path.Combine(gameDir, "BepInEx", "_mod_backups");
                if (!Directory.Exists(root)) return result;

                foreach (DirectoryInfo d in new DirectoryInfo(root).GetDirectories("SP2Chinese-*"))
                {
                    if (!File.Exists(Path.Combine(d.FullName, "SP2Chinese.dll"))) continue;

                    var item = new HistoryItem
                    {
                        Name = d.Name,
                        FullPath = d.FullName,
                        Time = d.LastWriteTime,
                        Build = ReadBuildFile(d.FullName)
                    };

                    if (d.Name.Contains("-uninstalled-")) item.Kind = "解除安裝備份";
                    else if (d.Name.Contains("-pre-rollback-")) item.Kind = "回滾前備份";
                    else item.Kind = "安裝備份";

                    // 版本資訊優先從 loaded-build.txt 第一列讀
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
                // 不再靜默吞掉：ListHistory 返回空時介面會顯示「沒有歷史備份」，
                // 使用者無從判斷是「真的沒有」還是「讀取異常」。把原因暴露給診斷層。
                try
                {
                    File.WriteAllText(
                        Path.Combine(Path.GetTempPath(), "sp2-listhistory-error.txt"),
                        "ListHistory failed: " + ex);
                }
                catch { }
            }
            return result;
        }

        /// <summary>
        /// 回滾到指定備份。
        ///
        /// 關鍵：回滾本身不能變成不可逆操作 —— 先把當前外掛目錄挪到
        /// "-pre-rollback-" 備份，再把選中的歷史備份複製回來。
        /// 用複製而不是移動，這樣選中的那份歷史備份仍然留著，可以再次回滾。
        /// </summary>
        internal Outcome RollbackTo(string gameDir, string backupName)
        {
            var outcome = new Outcome { InstalledDir = gameDir };
            string pluginDir = Path.Combine(gameDir, "BepInEx", "plugins", PluginDirName);
            string backupRoot = Path.Combine(gameDir, "BepInEx", "_mod_backups");
            string source = Path.Combine(backupRoot, backupName);

            try
            {
                // 防目錄穿越：backupName 必須是 _mod_backups 下的直接子目錄名
                if (string.IsNullOrEmpty(backupName) || backupName.Contains("\\") || backupName.Contains("/")
                    || !Directory.Exists(source))
                {
                    outcome.Success = false;
                    outcome.Message = "選中的備份不存在";
                    return outcome;
                }
                if (!File.Exists(Path.Combine(source, "SP2Chinese.dll")))
                {
                    outcome.Success = false;
                    outcome.Message = "選中的備份不完整（缺少 SP2Chinese.dll）";
                    return outcome;
                }

                _progress(25, "備份當前版本…");
                Directory.CreateDirectory(backupRoot);
                if (Directory.Exists(pluginDir))
                {
                    string pre = UniqueDir(backupRoot,
                        "SP2Chinese-pre-rollback-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
                    Directory.Move(pluginDir, pre);
                    _log("當前版本已備份到 " + Path.GetFileName(pre));
                }

                _progress(60, "恢復選中的版本…");
                CopyDirectory(source, pluginDir);
                _progress(90, "整理備份…");
                PruneHistory(gameDir);

                // 校驗恢復結果
                if (!File.Exists(Path.Combine(pluginDir, "SP2Chinese.dll"))
                    || !File.Exists(Path.Combine(pluginDir, "dictionary_zh_cn.tsv")))
                    throw new IOException("回滾後檔案不完整");

                outcome.Success = true;
                outcome.Message = "已回滾到 " + backupName;
                _log("已回滾到 " + backupName + "（原版本仍保留在歷史備份裡）");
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

        private static void CopyDirectory(string src, string dst)
        {
            Directory.CreateDirectory(dst);
            foreach (string file in Directory.GetFiles(src))
            {
                string name = Path.GetFileName(file);
                // 診斷日誌不跟著回滾（那是當時那次執行產生的，不是版本內容）
                if (name == "untranslated.txt" || name == "font_missing.txt") continue;
                string dest = Path.Combine(dst, name);
                if (File.Exists(dest)) { try { File.SetAttributes(dest, FileAttributes.Normal); } catch { } }
                File.Copy(file, dest, true);
            }
            foreach (string dir in Directory.GetDirectories(src))
                CopyDirectory(dir, Path.Combine(dst, Path.GetFileName(dir)));
        }

        // ────────────────────────────────────────────────────────────
        // 解除安裝 / 歷史清理
        // ────────────────────────────────────────────────────────────

        internal Outcome Uninstall(string gameDir)
        {
            var outcome = new Outcome { InstalledDir = gameDir };
            string pluginDir = Path.Combine(gameDir, "BepInEx", "plugins", PluginDirName);
            try
            {
                if (!Directory.Exists(pluginDir))
                {
                    // 「本來就沒裝」是正常狀態，不是失敗
                    outcome.Success = true;
                    outcome.NothingToDo = true;
                    outcome.Message = "沒有安裝漢化，無需解除安裝";
                    return outcome;
                }

                _progress(30, "移動外掛目錄…");
                string backupRoot = Path.Combine(gameDir, "BepInEx", "_mod_backups");
                Directory.CreateDirectory(backupRoot);
                string dest = UniqueDir(backupRoot,
                    "SP2Chinese-uninstalled-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
                Directory.Move(pluginDir, dest);

                // 解除安裝也清理一次：反覆「解除安裝 → 重灌」會不斷堆積備份
                PruneHistory(gameDir);

                outcome.Success = true;
                outcome.Message = "已解除安裝（移入 BepInEx\\_mod_backups，沒有刪除）";
                _log("外掛目錄已移到 " + Path.GetFileName(dest));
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

        /// <summary>
        /// 清理歷史備份。
        ///
        /// 分三類處理，不能一刀切：
        ///   · 安裝備份（SP2Chinese-xxx）—— 留最近 3 份，用於「回滾到上一版」
        ///   · 解除安裝備份（-uninstalled-）—— 使用者主動解除安裝留下的，留最近 3 份
        ///     解除安裝 → 重灌 → 再解除安裝是常見操作，不清理會一直堆積（每份約 900 KB）
        ///   · 回滾前備份（-pre-rollback-）—— 只留最近 2 份
        ///
        /// 都不能刪光：清理只是控量，最後幾份要留給使用者手動找回。
        /// </summary>
        private void PruneHistory(string gameDir)
        {
            try
            {
                string root = Path.Combine(gameDir, "BepInEx", "_mod_backups");
                if (!Directory.Exists(root)) return;

                var all = new DirectoryInfo(root).GetDirectories("SP2Chinese-*")
                    .OrderByDescending(d => d.LastWriteTime)
                    .ToList();

                PruneKind(all, "-uninstalled-", 3);
                PruneKind(all, "-pre-rollback-", 2);

                // 其餘（普通安裝備份）留 3 份
                var installs = all.Where(d =>
                    !d.Name.Contains("-uninstalled-") && !d.Name.Contains("-pre-rollback-"))
                    .ToList();
                foreach (var d in installs.Skip(3))
                    try { d.Delete(true); } catch { }
            }
            catch { }
        }

        private static void PruneKind(List<DirectoryInfo> all, string marker, int keep)
        {
            var list = all.Where(d => d.Name.Contains(marker)).ToList();
            foreach (var d in list.Skip(keep))
                try { d.Delete(true); } catch { }
        }

        /// <summary>
        /// 生成不衝突的備份目錄名。
        ///
        /// 備份名用「秒級時間戳」，同一秒內連續操作（自動化測試、快速裝解除安裝）
        /// 會撞名，Directory.Move 拋「當檔案已存在時，無法建立該檔案」。
        /// 這裡在衝突時追加 -2、-3……直到不重名。
        /// </summary>
        private static string UniqueDir(string root, string baseName)
        {
            string path = Path.Combine(root, baseName);
            if (!Directory.Exists(path) && !File.Exists(path)) return path;

            for (int i = 2; i < 1000; i++)
            {
                path = Path.Combine(root, baseName + "-" + i);
                if (!Directory.Exists(path) && !File.Exists(path)) return path;
            }
            // 極端情況：用完整時間戳兜底
            return Path.Combine(root, baseName + "-" + DateTime.Now.ToString("fffffff"));
        }

        internal static long ReadBuildFile(string pluginDir)
        {
            try
            {
                string p = Path.Combine(pluginDir, "dict.build");
                if (!File.Exists(p)) return 0;
                long v;
                return long.TryParse(File.ReadAllText(p).Trim(), out v) ? v : 0;
            }
            catch { return 0; }
        }

        private static string MakeRelative(string baseDir, string full)
        {
            string b = baseDir.TrimEnd('\\') + "\\";
            return full.StartsWith(b, StringComparison.OrdinalIgnoreCase) ? full.Substring(b.Length) : full;
        }
    }
}
