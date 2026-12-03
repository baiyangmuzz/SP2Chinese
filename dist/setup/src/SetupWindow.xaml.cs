using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace SP2Chinese.Setup
{
    /// <summary>
    /// 主視窗（WPF）。
    ///
    /// 相比 WinForms 版的關鍵差異：
    ///   · 無邊框視窗 + 整窗圓角 + 柔和陰影（現代桌面的通行做法）
    ///   · 向量渲染，任意縮放下文字都清晰
    ///   · 進度條與狀態條帶動畫，不是瞬間跳變
    ///   · 單色系三層背景（視窗 / 卡片 / 日誌），有明確層級感
    /// </summary>
    public partial class SetupWindow : Window
    {
        private readonly Payload _payload;
        private readonly Manifest _manifest;

        private string _gameDir;
        private bool _busy;
        private double _progress;

        internal SetupWindow(Payload payload, Manifest manifest, bool hideVersion = false)
        {
            _payload = payload;
            _manifest = manifest;
            InitializeComponent();

            // 兩行資訊要分清：
            //   · v1.6.3 是這個 exe 自身的版本，詞庫更新不會替換安裝器/DLL，永遠不變
            //   · build 是「當前 exe 打包時帶的詞庫版本」，裝完可能已被換成更新的
            // 所以更新成功後要重新整理這一行，並明確標出「已更新」，否則使用者會以為沒生效。
            RefreshSubtitle(null);
            DictInfoRun.Text = _manifest.DictRows + " 條 · Build " + _manifest.DictBuild;
            // 徽標在 XAML 裡是佔位文字，必須按實際 manifest 版本改寫，
            // 否則 1.7.0 的包也會顯示成寫死的舊版本號。
            VersionBadge.Text = "v" + _manifest.ModVersion;
            // 宣傳圖模式：整塊隱藏，截圖不會因為版本號過時而作廢
            if (hideVersion && VersionBadgeBox != null)
                VersionBadgeBox.Visibility = Visibility.Collapsed;

            InstallButton.Click += async (s, e) => await DoInstallAsync();
            UpdateButton.Click += async (s, e) => await DoUpdateCheckAsync();
            RollbackButton.Click += (s, e) => DoRollback();
            UninstallButton.Click += async (s, e) => await DoUninstallAsync();
            SelfUpdateButton.Click += async (s, e) => await DoSelfUpdateAsync();
            BrowseButton.Click += (s, e) => { if (!_busy) ChooseGameDirManually(); };
            CopyLogButton.Click += (s, e) => CopyConsoleLog();
            MinButton.Click += (s, e) => WindowState = WindowState.Minimized;
            CloseButton.Click += (s, e) => { if (!_busy) Close(); };

            // 無邊框視窗：Header 拖動 + 雙擊最大化由 XAML 的
            // MouseLeftButtonDown="HeaderGrid_OnMouseLeftButtonDown" 註冊。
            // 這裡不能再 +=（會一次點選觸發兩次 DragMove，第二次滑鼠已鬆開會拋異常）。

            // 無邊框視窗：整個 Header 區域都可拖動（日誌區滾動不能搶拖動，
            // 所以不用整窗 MouseLeftButtonDown，只認 Header 內的空白區）。
            // 簡化實現：標題文字與徽標所在的 Grid 命中測試即可。
        }

        /// <summary>
        /// 重新整理頂部副標題。
        ///
        /// installedBuild 為 null 時顯示「這個 exe 自帶」的詞庫版本；
        /// 傳入實際值說明詞庫已被更新，需要如實顯示並標註，避免使用者看到舊 build
        /// 以為更新沒生效（舊版 exe 更新詞庫後頂部仍顯示 202611011750 的 bug）。
        /// </summary>
        private void RefreshSubtitle(long? installedBuild)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(() => RefreshSubtitle(installedBuild)));
                return;
            }

            long builtIn = _manifest.DictBuild;
            if (!installedBuild.HasValue || installedBuild.Value == builtIn)
            {
                DictInfoRun.Text = _manifest.DictRows + " 條 · Build " + builtIn;
            }
            else
            {
                DictInfoRun.Text = _manifest.DictRows + " 條 · Build " + installedBuild.Value
                    + "（已更新，原 " + builtIn + "）";
            }
        }

        protected override async void OnContentRendered(EventArgs e)
        {
            base.OnContentRendered(e);
            AppendLog("歡迎使用 SimplePlanes 2 繁體中文漢化安裝程式");
            await LocateGameDirAsync();
        }

        // ────────────────────────────────────────────────────────────
        // 找遊戲目錄
        // ────────────────────────────────────────────────────────────

        private async System.Threading.Tasks.Task LocateGameDirAsync()
        {
            SetBusy(true, "正在查詢遊戲目錄…", "Muted");
            string found = await System.Threading.Tasks.Task.Run(() => GameLocator.Find());
            SetBusy(false);

            if (found != null) { ApplyGameDir(found); return; }

            SetStatus("沒能自動找到遊戲目錄", "Warn");
            AppendLog("沒能自動找到遊戲目錄，請手動選擇。");
            ChooseGameDirManually();
        }

        private void ApplyGameDir(string dir)
        {
            _gameDir = dir;
            SetStatus("已找到遊戲目錄，可以開始安裝", "Ok");
            PathText.Text = dir;
            AppendLog("遊戲目錄：" + dir);
            InstallButton.IsEnabled = true;
        }

        /// <summary>
        /// 用 Win32 SHBrowseForFolder 選目錄（不依賴 WinForms，避免多引一個 UI 框架）。
        /// 取消或失敗則讓玩家走「手動輸入」路徑。
        /// </summary>
        private void ChooseGameDirManually()
        {
            string picked = PickFolder("請選擇 SimplePlanes 2 的安裝資料夾（裡面應有 SimplePlanes 2.exe）");

            if (picked != null)
            {
                if (GameLocator.IsGameDir(picked)) { ApplyGameDir(picked); return; }
                string fixedPath = TryFix(picked);
                if (fixedPath != null) { ApplyGameDir(fixedPath); return; }
                MessageBox.Show(this,
                    "這個資料夾裡沒有 SimplePlanes 2.exe。\n\n請選擇包含它的一層，不是 SimplePlanes 2_Data，也不是 Steam 的 common 資料夾。",
                    "目錄不對", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            else
            {
                SetStatus("未選擇遊戲目錄", "Warn");
                AppendLog("已取消選擇。可以點「開始安裝」重新選擇。");
            }
        }

        [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern IntPtr SHBrowseForFolder(ref BROWSEINFO lpbi);

        [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern bool SHGetPathFromIDList(IntPtr pidl, System.Text.StringBuilder pszPath);

        [System.Runtime.InteropServices.DllImport("ole32.dll")]
        private static extern void CoTaskMemFree(IntPtr pv);

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private struct BROWSEINFO
        {
            public IntPtr hwndOwner;
            public IntPtr pidlRoot;
            public IntPtr pszDisplayName;
            public string lpszTitle;
            public uint ulFlags;
            public IntPtr lpfn;
            public IntPtr lParam;
            public int iImage;
        }

        private string PickFolder(string title)
        {
            IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            var bi = new BROWSEINFO
            {
                hwndOwner = hwnd,
                lpszTitle = title,
                ulFlags = 0x00000001 | 0x00000040   // BIF_RETURNONLYFSDIRS | BIF_NEWDIALOGSTYLE
            };

            IntPtr pidl = SHBrowseForFolder(ref bi);
            if (pidl == IntPtr.Zero) return null;

            try
            {
                var sb = new System.Text.StringBuilder(260);
                if (SHGetPathFromIDList(pidl, sb)) return sb.ToString();
                return null;
            }
            finally { CoTaskMemFree(pidl); }
        }

        private static string TryFix(string path)
        {
            try
            {
                string parent = Path.GetDirectoryName(path.TrimEnd('\\'));
                if (!string.IsNullOrEmpty(parent) && GameLocator.IsGameDir(parent)) return parent;
                foreach (string child in Directory.GetDirectories(path))
                    if (GameLocator.IsGameDir(child)) return child;
            }
            catch { }
            return null;
        }

        // ────────────────────────────────────────────────────────────
        // 安裝 / 解除安裝
        // ────────────────────────────────────────────────────────────

        private async System.Threading.Tasks.Task DoInstallAsync()
        {
            if (_busy) return;
            if (string.IsNullOrEmpty(_gameDir) || !GameLocator.IsGameDir(_gameDir))
            {
                ChooseGameDirManually();
                if (string.IsNullOrEmpty(_gameDir)) return;
            }

            if (IsGameRunning())
            {
                var r = MessageBox.Show(this,
                    "遊戲正在執行，安裝會覆蓋正在使用的檔案。\n\n請先在遊戲裡儲存進度並完全退出。\n\n要現在強制關閉遊戲嗎？",
                    "遊戲正在執行", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning);
                if (r == MessageBoxResult.Cancel) return;
                if (r == MessageBoxResult.Yes && !KillGame()) { AppendLog("關閉遊戲失敗，請手動退出後重試。"); return; }
            }

            SetBusy(true, "正在安裝…", "Accent");
            ResetProgress();
            AppendLog("");
            AppendLog("開始安裝：" + _gameDir);

            var installer = new Installer(_payload, _manifest,
                (p, s) => Dispatcher.BeginInvoke(new Action(() => { SetProgress(p); if (s != null) StatusText.Text = s; })),
                s => Dispatcher.BeginInvoke(new Action(() => AppendLog(s))));

            string gameDir = _gameDir;
            // 安裝本身在後臺執行緒跑（有磁碟 IO），但回撥統一由 Installer 的
            // progress/log 委託轉到 UI 執行緒，不會跨執行緒碰控制元件。
            Installer.Outcome outcome = await System.Threading.Tasks.Task.Run(
                () => installer.Install(gameDir));

            foreach (string note in outcome.Notes) AppendLog(note);

            // 詞庫更新後如實重新整理頂部版本號；同時讀取安裝後遊戲目錄裡真實的
            // dict.build（keepDict 保留本地較新詞庫時它比包內值大，也要顯示出來）
            long? effectiveBuild = null;
            if (outcome.Success)
            {
                long? updated = await ApplyNewerDictAsync(gameDir);
                effectiveBuild = updated ?? Installer.ReadBuildFile(
                    Path.Combine(gameDir, "BepInEx", "plugins", "SP2Chinese"));
            }
            RefreshSubtitle(effectiveBuild);

            SetBusy(false);

            if (outcome.Success)
            {
                SetProgress(100);
                SetStatus("安裝完成，可以啟動遊戲了", "Ok");
                AppendLog("");
                AppendLog("=== 安裝完成 ===");
                if (!string.IsNullOrEmpty(outcome.BackupName))
                    AppendLog("舊版備份：BepInEx\\_mod_backups\\" + outcome.BackupName);
                InstallButton.Content = "重新安裝";

                // Star 提示只在「真的裝好了」之後出現一次，別在開啟時就打擾
                ShowStarHint();
            }
            else
            {
                SetStatus("安裝未完成", "Err");
                AppendLog("!!! " + outcome.Message);
                MessageBox.Show(this,
                    "安裝沒有完成：\n\n" + outcome.Message +
                    "\n\n遊戲目錄已保持安裝前狀態。如果反覆失敗，請把日誌發給 QQ 群 1128992783。",
                    "安裝失敗", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>
        /// 安裝成功後順帶取一次最新詞庫。
        ///
        /// 注意整個方法在 UI 執行緒上跑：網路請求本身是 await 的（不阻塞介面），
        /// 而它內部的 AppendLog 就不會與安裝階段的日誌回撥交錯。
        /// </summary>
        /// <returns>更新後的詞庫 build；沒有更新返回 null。</returns>
        private async System.Threading.Tasks.Task<long?> ApplyNewerDictAsync(string gameDir)
        {
            try
            {
                string dictPath = Path.Combine(gameDir, Installer.DictRel.Replace('/', '\\'));
                string pluginDir = Path.GetDirectoryName(dictPath);
                long localBuild = Installer.ReadBuildFile(pluginDir);
                string localSha = File.Exists(dictPath)
                    ? Payload.Sha256OfFile(dictPath).Substring(0, 12) : "";

                Updater.Result up = await Updater.CheckAsync(localBuild, localSha);
                if (!string.IsNullOrEmpty(up.Message)) AppendLog(up.Message);
                if (!up.HasUpdate) return null;

                string tmp = dictPath + ".incoming";
                File.WriteAllBytes(tmp, up.Dictionary);
                if (File.Exists(dictPath)) { try { File.SetAttributes(dictPath, FileAttributes.Normal); } catch { } }
                File.Delete(dictPath);
                File.Move(tmp, dictPath);
                File.WriteAllText(Path.Combine(pluginDir, "dict.build"), up.Build + "\n");
                AppendLog("已順帶更新到最新詞庫（build " + up.Build + "）");
                AppendLog("注意：詞庫已更新，但安裝器/外掛本體仍是 v" + _manifest.ModVersion
                        + "，如需新功能請到 Releases 下載新安裝包。");
                return up.Build > 0 ? up.Build : (long?)null;
            }
            catch (Exception ex)
            {
                AppendLog("詞庫更新跳過：" + ex.Message);
                return null;
            }
        }

        private async System.Threading.Tasks.Task DoUninstallAsync()
        {
            if (_busy) return;
            if (string.IsNullOrEmpty(_gameDir) || !GameLocator.IsGameDir(_gameDir))
            {
                ChooseGameDirManually();
                if (string.IsNullOrEmpty(_gameDir)) return;
            }

            var confirm = MessageBox.Show(this,
                "確定要解除安裝漢化嗎？\n\n外掛目錄會被移到 BepInEx\\_mod_backups，不會刪除檔案。\nBepInEx 本體和其它模組不受影響。",
                "解除安裝漢化", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;

            SetBusy(true, "正在解除安裝…", "Warn");
            ResetProgress();

            string gameDir = _gameDir;
            var installer = new Installer(_payload, _manifest,
                (p, s) => Dispatcher.BeginInvoke(new Action(() => SetProgress(p))),
                s => Dispatcher.BeginInvoke(new Action(() => AppendLog(s))));

            Installer.Outcome outcome = await System.Threading.Tasks.Task.Run(() => installer.Uninstall(gameDir));
            SetBusy(false);

            if (outcome.NothingToDo)
            {
                // 本來就沒裝：中性提示，不該顯示成「失敗」
                SetProgress(100);
                SetStatus("沒有安裝漢化，無需解除安裝", "Muted");
                AppendLog(outcome.Message);
            }
            else if (outcome.Success)
            {
                SetProgress(100);
                SetStatus("已解除安裝，外掛目錄保留在 _mod_backups", "Ok");
                AppendLog(outcome.Message);
            }
            else
            {
                SetStatus("解除安裝未完成", "Err");
                AppendLog("!!! " + outcome.Message);
            }
        }

        /// <summary>
        /// 回滾：列出歷史備份 → 讓玩家選一份 → 恢復。
        ///
        /// 互動分兩步是為了避免誤操作：選擇視窗裡明確顯示時間、版本、備份型別，
        /// 確認後才動檔案。回滾本身會把當前版本先備份，隨時能再滾回來。
        /// </summary>
        private void DoRollback()
        {
            if (_busy) return;
            if (string.IsNullOrEmpty(_gameDir) || !GameLocator.IsGameDir(_gameDir))
            {
                ChooseGameDirManually();
                if (string.IsNullOrEmpty(_gameDir)) return;
            }

            string gameDir = _gameDir;
            var history = Installer.ListHistory(gameDir);

            var dlg = new HistoryWindow(history) { Owner = this };
            bool? picked = dlg.ShowDialog();
            if (picked != true || string.IsNullOrEmpty(dlg.SelectedName)) return;

            string chosen = dlg.SelectedName;
            var confirm = MessageBox.Show(this,
                "確定回滾到以下版本嗎？\n\n" + chosen +
                "\n\n當前版本會先自動備份到 _mod_backups，隨時可以再滾回來。",
                "確認回滾", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;

            SetBusy(true, "正在回滾…", "Warn");
            ResetProgress();
            AppendLog("");
            AppendLog("回滾到：" + chosen);

            var installer = new Installer(_payload, _manifest,
                (p, s) => Dispatcher.BeginInvoke(new Action(() => SetProgress(p))),
                s => Dispatcher.BeginInvoke(new Action(() => AppendLog(s))));

            Installer.Outcome outcome = null;
            System.Threading.Tasks.Task.Run(() =>
            {
                outcome = installer.RollbackTo(gameDir, chosen);
            }).ContinueWith(t =>
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    SetBusy(false);
                    if (outcome != null && outcome.Success)
                    {
                        SetProgress(100);
                        SetStatus("已回滾到 " + chosen, "Ok");
                        AppendLog("=== 回滾完成 ===");
                        // 回滾後詞庫版本可能變了，如實重新整理頂部
                        long real = Installer.ReadBuildFile(
                            Path.Combine(gameDir, "BepInEx", "plugins", "SP2Chinese"));
                        RefreshSubtitle(real > 0 ? real : (long?)null);
                    }
                    else
                    {
                        SetStatus("回滾失敗", "Err");
                        AppendLog("!!! " + (outcome == null ? "未知錯誤" : outcome.Message));
                    }
                }));
            });
        }

        /// <summary>
        /// 檢查更新。
        ///
        /// 三類檢查：外掛本體 / 詞庫 / 安裝器自身。
        /// 收尾必須顯式設定狀態與進度 —— 否則「已是最新」這條路徑會把介面
        /// 停在「正在檢查更新…」，使用者以為卡死了。
        /// </summary>
        private async System.Threading.Tasks.Task DoUpdateCheckAsync()
        {
            if (_busy) return;

            SetBusy(true, "正在檢查更新…", "Accent");
            ResetProgress();
            AppendLog("");
            AppendLog("正在檢查更新…");

            string localVersion = _manifest.ModVersion;
            long localBuild = _manifest.DictBuild;
            string localSha = _manifest.DictVersion;

            Updater.RemoteVersion ver = null;
            Updater.Result dict = null;
            Updater.NewInstaller instUpd = null;

            try
            {
                SetProgress(15);
                ver = await Updater.CheckVersionAsync(localVersion);
                SetProgress(40);
                dict = await Updater.CheckAsync(localBuild, localSha);
                SetProgress(65);
                instUpd = await Updater.CheckInstallerUpdateAsync(localVersion);
                SetProgress(85);
            }
            catch (Exception ex)
            {
                SetStatus("檢查更新失敗", "Err");
                AppendLog("!!! " + ex.Message);
                SetBusy(false);
                return;
            }

            bool dictUpdate = false;
            bool pluginUpdate = false;

            // —— 外掛本體 ——
            if (ver != null && ver.Online)
            {
                if (ver.Message.StartsWith("新版"))
                {
                    pluginUpdate = true;
                    AppendLog("外掛：" + ver.Message + "（詞庫安裝後已自動帶上，無需單獨操作）");
                }
                else
                {
                    AppendLog("外掛：已是 v" + localVersion + "（最新）");
                }
            }
            else
            {
                AppendLog("外掛：無法連線更新伺服器（" + (ver == null ? "未知原因" : ver.Message) + "）");
            }

            // —— 詞庫 ——
            if (dict != null)
            {
                AppendLog("詞庫：" + dict.Message);
                if (dict.HasUpdate)
                {
                    dictUpdate = true;
                    AppendLog("      詞庫有更新，點「開始安裝」會自動換成新詞庫（不會重灌 BepInEx）");
                }
            }

            // —— 安裝器自更新 ——
            string finalStatus = null;
            string finalTone = "Warn";

            if (instUpd != null && instUpd.Available)
            {
                _installerUpdate = instUpd;
                SelfUpdateText.Text = "安裝器有新版本 v" + instUpd.Version
                    + "（當前 v" + localVersion + "，"
                    + (instUpd.Size / 1024.0 / 1024.0).ToString("F2") + " MB）";
                SelfUpdateBar.Visibility = Visibility.Visible;
                AppendLog("安裝器：" + instUpd.Message);
                AppendLog("      點「立即更新」會下載並自動替換重啟。");
                finalStatus = "安裝器有新版本 v" + instUpd.Version + "，點「立即更新」";
            }
            else if (instUpd != null && instUpd.Online
                     && !string.IsNullOrEmpty(instUpd.Version)
                     && CompareVersionStrings(instUpd.Version, localVersion) > 0)
            {
                finalStatus = "安裝器有新版本 v" + instUpd.Version + "（需手動下載）";
                AppendLog("安裝器：" + instUpd.Message);
                AppendLog("      " + instUpd.DownloadUrl);
            }
            else
            {
                if (instUpd != null && !string.IsNullOrEmpty(instUpd.Message))
                    AppendLog("安裝器：" + instUpd.Message);
            }

            // —— 收尾：一定要給狀態和進度一個明確終值 ——
            SetProgress(100);
            if (finalStatus != null)
            {
                SetStatus(finalStatus, finalTone);
            }
            else if (dictUpdate)
            {
                SetStatus("發現新詞庫（build " + dict.Build + "），點「開始安裝」即可更新", "Warn");
            }
            else if (pluginUpdate)
            {
                SetStatus("發現新版本 v" + (ver != null ? ver.ModVersion : "") + "，點「開始安裝」即可更新", "Warn");
            }
            else
            {
                SetStatus("已是最新版本（v" + localVersion + "）", "Ok");
            }

            SetBusy(false);
        }

        private static int CompareVersionStrings(string a, string b)
        {
            Version va, vb;
            if (!Version.TryParse(a, out va)) return 0;
            if (!Version.TryParse(b, out vb)) return 0;
            return va.CompareTo(vb);
        }

        /// <summary>
        /// 「立即更新」：下載新版安裝器 → 校驗 → 寫替換指令碼 → 退出。
        /// 指令碼會在本程序退出後完成覆蓋並重啟新版。
        /// </summary>
        private async System.Threading.Tasks.Task DoSelfUpdateAsync()
        {
            if (_busy || _installerUpdate == null || !_installerUpdate.Available) return;

            SetBusy(true, "正在下載新版安裝器…", "Accent");
            ResetProgress();
            AppendLog("");
            AppendLog("下載新版安裝器 v" + _installerUpdate.Version + " …");

            string path = await Updater.DownloadInstallerAsync(_installerUpdate);
            if (path == null)
            {
                SetBusy(false);
                SetStatus("下載失敗，請稍後重試或到 Releases 手動下載", "Err");
                AppendLog("!!! 下載失敗：" + _installerUpdate.DownloadUrl);
                return;
            }

            SetProgress(60);
            AppendLog("已下載並校驗透過：" + path);
            AppendLog("即將退出並由新版本接管（自動替換、自動重啟）……");

            SetProgress(100);
            Updater.ScheduleSelfReplace(path, _installerUpdate.Version);
            // 給新程序一點啟動時間，然後退出本程序；新程序會等我們退出後完成覆蓋
            await System.Threading.Tasks.Task.Delay(800);
            Application.Current.Shutdown();
        }

        // ────────────────────────────────────────────────────────────
        // 視覺狀態
        // ────────────────────────────────────────────────────────────

        private void SetStatus(string text, string tone)
        {
            // 所有 UI 寫入都要求 UI 執行緒；後臺回撥可能直接調到這裡
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(() => SetStatus(text, tone)));
                return;
            }

            StatusText.Text = text;
            string key;
            switch (tone)
            {
                case "Ok": key = "OkBrush"; break;
                case "Warn": key = "WarnBrush"; break;
                case "Err": key = "ErrBrush"; break;
                case "Accent": key = "AccentBrush"; break;
                default: key = "MutedBrush"; break;
            }
            var brush = TryFindResource(key) as Brush ?? Brushes.Gray;
            StatusText.Foreground = brush;
            StatusDot.Fill = brush;
        }

        /// <summary>
        /// 進度條寬度按比例設定。
        ///
        /// 之前這裡有個 bug：安裝完成後進度條停在 100%，緊接著點解除安裝時它還是滿的，
        /// 看起來像「解除安裝沒開始」。所以每次新操作開始前必須顯式 ResetProgress()。
        /// </summary>
        private void SetProgress(int percent)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(() => SetProgress(percent)));
                return;
            }

            _progress = Math.Max(0, Math.Min(100, percent));

            double total = ProgressTrack.ActualWidth;
            if (total <= 0) total = 300;   // 佈局尚未完成時的兜底（匹配左側卡片內寬）
            double target = _progress / 100.0 * total;

            double from = ProgressFill.Width;
            if (double.IsNaN(from) || from < 0) from = 0;

            var anim = new DoubleAnimation(from, target, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            };
            anim.Completed += (s, e) =>
            {
                try
                {
                    ProgressFill.BeginAnimation(WidthProperty, null);
                    ProgressFill.Width = target;
                }
                catch { }
            };
            ProgressFill.BeginAnimation(WidthProperty, anim);
        }

        /// <summary>新操作開始前把進度條清零（帶動畫，避免突然跳回）。</summary>
        private void ResetProgress()
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(ResetProgress));
                return;
            }
            SetProgress(0);
        }

        private void OnTrackSizeChanged(object sender, SizeChangedEventArgs e)
        {
            // 視窗尺寸變化後按當前百分比重算寬度，否則進度條會按舊軌道寬度縮放
            SetProgress((int)_progress);
        }

        private void AppendLog(string line)
        {
            // 後臺執行緒會經由 Installer 的回撥打日誌，必須切回 UI 執行緒
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(() => AppendLog(line)));
                return;
            }

            string text = LogText.Text ?? "";
            if (string.IsNullOrEmpty(line))
            {
                LogText.Text = text + Environment.NewLine;
            }
            else
            {
                // 日誌過長會拖慢渲染，只保留最後約 300 行
                if (text.Length > 20000)
                {
                    int cut = text.IndexOf('\n', text.Length - 8000);
                    if (cut > 0) text = text.Substring(cut + 1);
                }
                LogText.Text = text.Length == 0 ? line : text + Environment.NewLine + line;
            }
            LogScroll.ScrollToEnd();
        }

        private void SetBusy(bool busy, string statusIfBusy = null, string tone = null)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(() => SetBusy(busy, statusIfBusy, tone)));
                return;
            }

            _busy = busy;
            InstallButton.IsEnabled = !busy;
            UpdateButton.IsEnabled = !busy;
            RollbackButton.IsEnabled = !busy;
            UninstallButton.IsEnabled = !busy;
            BrowseButton.IsEnabled = !busy;
            CloseButton.IsEnabled = !busy;
            Cursor = busy ? Cursors.AppStarting : Cursors.Arrow;
            // 只控制可用性，不改按鈕文字：
            // 安裝完成後按鈕是「重新安裝」，若這裡改回「開始安裝」會誤導使用者。
            if (busy && statusIfBusy != null) SetStatus(statusIfBusy, tone ?? "Muted");
        }

        private const string QqGroup = "1128992783";
        private const string RepoUrl = "https://github.com/baiyangmuzz/SP2Chinese";

        private Updater.NewInstaller _installerUpdate;   // 檢查到的安裝器新版本
        private bool _maximized;

        /// <summary>
        /// 視窗拖動（手動實現，不用 DragMove）。
        ///
        /// DragMove 依賴系統模態移動迴圈，在無邊框 + AllowsTransparency 視窗上
        /// 表現不穩定；改成自己捕獲滑鼠、實時改 Left/Top，行為可預測且可自動化驗證。
        /// 掛在根容器上，所以要排除按鈕 / 滾動區 / 連結，避免誤觸。
        /// </summary>
        private bool _dragging;
        private Point _dragStartScreen;
        private Point _windowStart;

        private void RootGrid_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (IsInteractiveSource(e.OriginalSource as DependencyObject)) return;

            if (e.ClickCount == 2) { ToggleMaximize(); return; }
            if (e.LeftButton != MouseButtonState.Pressed || _busy) return;

            _dragging = true;
            _dragStartScreen = PointToScreen(e.GetPosition(this));
            _windowStart = new Point(Left, Top);
            RootGrid.CaptureMouse();
            e.Handled = true;
        }

        private void RootGrid_OnMouseMove(object sender, MouseEventArgs e)
        {
            if (!_dragging) return;
            Point now = PointToScreen(e.GetPosition(this));
            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            Left = _windowStart.X + (now.X - _dragStartScreen.X) / dpi.DpiScaleX;
            Top = _windowStart.Y + (now.Y - _dragStartScreen.Y) / dpi.DpiScaleY;
        }

        private void RootGrid_OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_dragging) return;
            _dragging = false;
            RootGrid.ReleaseMouseCapture();
        }

        /// <summary>點選源是否落在應自行處理滑鼠的控制元件內。</summary>
        private static bool IsInteractiveSource(DependencyObject d)
        {
            while (d != null)
            {
                if (d is ButtonBase || d is ScrollBar || d is TextBox) return true;
                if (d is ScrollViewer) return true;   // 日誌區 / 歷史列表
                d = System.Windows.Media.VisualTreeHelper.GetParent(d);
            }
            return false;
        }

        /// <summary>雙擊切換最大化。</summary>
        private void ToggleMaximize()
        {
            if (_maximized)
            {
                WindowState = WindowState.Normal;
                _maximized = false;
            }
            else
            {
                MaxWidth = double.PositiveInfinity;
                MaxHeight = double.PositiveInfinity;
                WindowState = WindowState.Maximized;
                _maximized = true;
            }
        }

        /// <summary>安裝成功後顯示 Star 提示（只此一處，避免打擾）。</summary>
        private void ShowStarHint()
        {
            if (StarHint != null) StarHint.Visibility = Visibility.Visible;
        }

        private void RepoLink_OnClick(object sender, MouseButtonEventArgs e) { OpenRepo(); }
        private void QqLink_OnClick(object sender, MouseButtonEventArgs e) { CopyQqGroup(); }

        private void CopyConsoleLog()
        {
            string text = LogText.Text ?? "";
            if (string.IsNullOrWhiteSpace(text)) return;
            try
            {
                Clipboard.SetText(text);
                CopyLogButton.Content = "已複製";
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1600) };
                timer.Tick += (s, e) =>
                {
                    timer.Stop();
                    CopyLogButton.Content = "複製日誌";
                };
                timer.Start();
            }
            catch (Exception ex)
            {
                AppendLog("複製日誌失敗：" + ex.Message);
            }
        }

        /// <summary>複製群號到剪貼簿，給一個輕量反饋而不是彈框打斷。</summary>
        private void CopyQqGroup()
        {
            try
            {
                Clipboard.SetText(QqGroup);
                SetStatus("已複製 QQ 群號：" + QqGroup + "（免費，謹防收費詐騙）", "Ok");
            }
            catch (Exception ex)
            {
                // 剪貼簿偶爾被其它程序佔用
                SetStatus("複製失敗，群號：" + QqGroup, "Warn");
                AppendLog("複製剪貼簿失敗：" + ex.Message);
            }
        }

        private void OpenRepo()
        {
            try { Process.Start(new ProcessStartInfo(RepoUrl) { UseShellExecute = true }); }
            catch (Exception ex) { AppendLog("開啟瀏覽器失敗：" + ex.Message); }
        }

        private bool IsGameRunning()
        {
            try { return Process.GetProcessesByName("SimplePlanes 2").Length > 0; }
            catch { return false; }
        }

        private bool KillGame()
        {
            try
            {
                foreach (var p in Process.GetProcessesByName("SimplePlanes 2"))
                    try { p.Kill(); p.WaitForExit(5000); } catch { }
                System.Threading.Thread.Sleep(1500);
                return !IsGameRunning();
            }
            catch { return false; }
        }
    }
}
