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
    /// <summary>主窗口（WPF）。</summary>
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

            RefreshSubtitle(null);
            DictInfoRun.Text = _manifest.DictRows + " 条 · Build " + _manifest.DictBuild;
            VersionBadge.Text = "v" + _manifest.ModVersion;
            if (hideVersion && VersionBadgeBox != null)
                VersionBadgeBox.Visibility = Visibility.Collapsed;

            InstallButton.Click += async (s, e) => await DoInstallAsync();
            UpdateButton.Click += async (s, e) => await DoUpdateCheckAsync();
            RollbackButton.Click += async (s, e) => await DoRollbackAsync();
            UninstallButton.Click += async (s, e) => await DoUninstallAsync();
            SelfUpdateButton.Click += async (s, e) => await DoSelfUpdateAsync();
            BrowseButton.Click += (s, e) => { if (!_busy) ChooseGameDirManually(); };
            CopyLogButton.Click += (s, e) => CopyConsoleLog();
            MinButton.Click += (s, e) => WindowState = WindowState.Minimized;
            CloseButton.Click += (s, e) => { if (!_busy) Close(); };
        }

        /// <summary>刷新顶部副标题（installedBuild 为 null 时显示安装包内置词库版本）。</summary>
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
                DictInfoRun.Text = _manifest.DictRows + " 条 · Build " + builtIn;
            }
            else
            {
                DictInfoRun.Text = _manifest.DictRows + " 条 · Build " + installedBuild.Value
                    + "（已更新，原 " + builtIn + "）";
            }
        }

        protected override async void OnContentRendered(EventArgs e)
        {
            base.OnContentRendered(e);
            AppendLog("欢迎使用 SimplePlanes 2 简体中文汉化安装程序");
            await LocateGameDirAsync();
        }

        // 找游戏目录

        private async System.Threading.Tasks.Task LocateGameDirAsync()
        {
            SetBusy(true, "正在查找游戏目录…", "Muted");
            string found = await System.Threading.Tasks.Task.Run(() => GameLocator.Find());
            SetBusy(false);

            if (found != null) { ApplyGameDir(found); return; }

            SetStatus("没能自动找到游戏目录", "Warn");
            AppendLog("没能自动找到游戏目录，请手动选择。");
            ChooseGameDirManually();
        }

        private void ApplyGameDir(string dir)
        {
            _gameDir = dir;
            SetStatus("已找到游戏目录，可以开始安装", "Ok");
            PathText.Text = dir;
            AppendLog("游戏目录：" + dir);
            InstallButton.IsEnabled = true;

            long installedBuild = Installer.ReadBuildFile(
                Path.Combine(dir, "BepInEx", "plugins", Installer.PluginDirName));
            if (installedBuild > 0) RefreshSubtitle(installedBuild);
        }

        /// <summary>
        /// 用 Win32 SHBrowseForFolder 选目录（不依赖 WinForms，避免多引一个 UI 框架）。
        /// 取消或失败则让玩家走「手动输入」路径。
        /// </summary>
        private void ChooseGameDirManually()
        {
            string picked = PickFolder("请选择 SimplePlanes 2 的安装文件夹（里面应有 SimplePlanes 2.exe）");

            if (picked != null)
            {
                if (GameLocator.IsGameDir(picked)) { ApplyGameDir(picked); return; }
                string fixedPath = TryFix(picked);
                if (fixedPath != null) { ApplyGameDir(fixedPath); return; }
                MessageBox.Show(this,
                    "这个文件夹里没有 SimplePlanes 2.exe。\n\n请选择包含它的一层，不是 SimplePlanes 2_Data，也不是 Steam 的 common 文件夹。",
                    "目录不对", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            else
            {
                SetStatus("未选择游戏目录", "Warn");
                AppendLog("已取消选择。可以点「开始安装」重新选择。");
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

        // 安装 / 卸载

        private bool EnsureGameStopped(string actionLabel)
        {
            if (!IsGameRunning()) return true;
            var r = MessageBox.Show(this,
                "游戏正在运行，" + actionLabel + "会改动正在使用的文件。\n\n请先在游戏里保存进度并完全退出。\n\n要现在强制关闭游戏并继续吗？（选「否」将取消本次操作）",
                "游戏正在运行", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (r != MessageBoxResult.Yes)
            {
                AppendLog("游戏仍在运行，已取消" + actionLabel + "。请先退出游戏后重试。");
                return false;
            }
            if (!KillGame())
            {
                AppendLog("关闭游戏失败，请手动退出后重试。");
                return false;
            }
            return true;
        }

        private async System.Threading.Tasks.Task DoInstallAsync()
        {
            if (_busy) return;
            if (string.IsNullOrEmpty(_gameDir) || !GameLocator.IsGameDir(_gameDir))
            {
                ChooseGameDirManually();
                if (string.IsNullOrEmpty(_gameDir)) return;
            }

            if (!EnsureGameStopped("安装")) return;

            SetBusy(true, "正在安装…", "Accent");
            ResetProgress();
            AppendLog("");
            AppendLog("开始安装：" + _gameDir);

            var installer = new Installer(_payload, _manifest,
                (p, s) => Dispatcher.BeginInvoke(new Action(() => { SetProgress(p); if (s != null) StatusText.Text = s; })),
                s => Dispatcher.BeginInvoke(new Action(() => AppendLog(s))));

            string gameDir = _gameDir;
            // 安装本身在后台线程跑（有磁盘 IO），但回调统一由 Installer 的
            // progress/log 委托转到 UI 线程，不会跨线程碰控件。
            Installer.Outcome outcome = await System.Threading.Tasks.Task.Run(
                () => installer.Install(gameDir));

            foreach (string note in outcome.Notes) AppendLog(note);

            if (outcome.Success)
            {
                long? updated = await ApplyNewerDictAsync(gameDir);
                long? effectiveBuild = updated ?? Installer.ReadBuildFile(
                    Path.Combine(gameDir, "BepInEx", "plugins", "SP2Chinese"));
                RefreshSubtitle(effectiveBuild);
            }

            SetBusy(false);

            if (outcome.Success)
            {
                SetProgress(100);
                SetStatus("安装完成，可以启动游戏了", "Ok");
                AppendLog("");
                AppendLog("=== 安装完成 ===");
                if (!string.IsNullOrEmpty(outcome.BackupName))
                    AppendLog("旧版备份：BepInEx\\_mod_backups\\" + outcome.BackupName);
                InstallButton.Content = "重新安装";

                // Star 提示只在「真的装好了」之后出现一次，别在打开时就打扰
                ShowStarHint();
            }
            else
            {
                SetStatus("安装未完成", "Err");
                AppendLog("!!! " + outcome.Message);
                MessageBox.Show(this,
                    "安装没有完成：\n\n" + outcome.Message +
                    "\n\n游戏目录已保持安装前状态。如果反复失败，请把日志发给 QQ 群 1128992783。",
                    "安装失败", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private async System.Threading.Tasks.Task<long?> ApplyNewerDictAsync(string gameDir)
        {
            string dictPath = Path.Combine(gameDir, Installer.DictRel.Replace('/', '\\'));
            string pluginDir = Path.GetDirectoryName(dictPath);
            try
            {
                long localBuild = Installer.ReadBuildFile(pluginDir);
                string localSha = File.Exists(dictPath)
                    ? Payload.Sha256OfFile(dictPath).Substring(0, 12) : "";

                Updater.Result up = await Updater.CheckAsync(localBuild, localSha);
                if (!string.IsNullOrEmpty(up.Message)) AppendLog(up.Message);
                if (!up.HasUpdate) return null;

                if (!Installer.ApplyDownloadedDictionary(pluginDir, up.Dictionary, up.Build, AppendLog))
                    return null;

                AppendLog("已顺带更新到最新词库（build " + up.Build + "）");
                AppendLog("注意：词库已更新，但安装器/插件本体仍是 v" + _manifest.ModVersion
                        + "，如需新功能请到 Releases 下载新安装包。");
                return up.Build > 0 ? up.Build : (long?)null;
            }
            catch (Exception ex)
            {
                AppendLog("词库更新跳过：" + ex.Message);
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

            if (!EnsureGameStopped("卸载")) return;

            var confirm = MessageBox.Show(this,
                "确定要卸载汉化吗？\n\n插件目录会被移到 BepInEx\\_mod_backups，不会删除文件。\nBepInEx 本体和其它模组不受影响。",
                "卸载汉化", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;

            SetBusy(true, "正在卸载…", "Warn");
            ResetProgress();

            string gameDir = _gameDir;
            var installer = new Installer(_payload, _manifest,
                (p, s) => Dispatcher.BeginInvoke(new Action(() => SetProgress(p))),
                s => Dispatcher.BeginInvoke(new Action(() => AppendLog(s))));

            Installer.Outcome outcome = await System.Threading.Tasks.Task.Run(() => installer.Uninstall(gameDir));
            SetBusy(false);

            if (outcome.NothingToDo)
            {
                // 本来就没装：中性提示，不该显示成「失败」
                SetProgress(100);
                SetStatus("没有安装汉化，无需卸载", "Muted");
                AppendLog(outcome.Message);
            }
            else if (outcome.Success)
            {
                SetProgress(100);
                SetStatus("已卸载，插件目录保留在 _mod_backups", "Ok");
                AppendLog(outcome.Message);
            }
            else
            {
                SetStatus("卸载未完成", "Err");
                AppendLog("!!! " + outcome.Message);
            }
        }

        private async System.Threading.Tasks.Task DoRollbackAsync()
        {
            if (_busy) return;
            if (string.IsNullOrEmpty(_gameDir) || !GameLocator.IsGameDir(_gameDir))
            {
                ChooseGameDirManually();
                if (string.IsNullOrEmpty(_gameDir)) return;
            }

            if (!EnsureGameStopped("回滚")) return;

            string gameDir = _gameDir;
            string historyError;
            var history = Installer.ListHistory(gameDir, out historyError);
            if (!string.IsNullOrEmpty(historyError))
                AppendLog("读取历史备份目录异常：" + historyError);

            var dlg = new HistoryWindow(history) { Owner = this };
            bool? picked = dlg.ShowDialog();
            if (picked != true || string.IsNullOrEmpty(dlg.SelectedName)) return;

            string chosen = dlg.SelectedName;
            var confirm = MessageBox.Show(this,
                "确定回滚到以下版本吗？\n\n" + chosen +
                "\n\n当前版本会先自动备份到 _mod_backups，随时可以再滚回来。",
                "确认回滚", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;

            SetBusy(true, "正在回滚…", "Warn");
            ResetProgress();
            AppendLog("");
            AppendLog("回滚到：" + chosen);

            var installer = new Installer(_payload, _manifest,
                (p, s) => Dispatcher.BeginInvoke(new Action(() => SetProgress(p))),
                s => Dispatcher.BeginInvoke(new Action(() => AppendLog(s))));

            Installer.Outcome outcome = await System.Threading.Tasks.Task.Run(
                () => installer.RollbackTo(gameDir, chosen));

            SetBusy(false);
            if (outcome != null && outcome.Success)
            {
                SetProgress(100);
                SetStatus("已回滚到 " + chosen, "Ok");
                AppendLog("=== 回滚完成 ===");
                long real = Installer.ReadBuildFile(
                    Path.Combine(gameDir, "BepInEx", "plugins", Installer.PluginDirName));
                RefreshSubtitle(real > 0 ? real : (long?)null);
            }
            else
            {
                SetStatus("回滚失败", "Err");
                AppendLog("!!! " + (outcome == null ? "未知错误" : outcome.Message));
            }
        }

        private async System.Threading.Tasks.Task DoUpdateCheckAsync()
        {
            if (_busy) return;

            SetBusy(true, "正在检查更新…", "Accent");
            ResetProgress();
            _installerUpdate = null;
            SelfUpdateBar.Visibility = Visibility.Collapsed;
            AppendLog("");
            AppendLog("正在检查更新…");

            string localVersion = _manifest.ModVersion;
            long localBuild = _manifest.DictBuild;
            string localSha = _manifest.DictVersion;

            // 已定位到游戏目录且已装词库时，以本地真实 dict.build / 文件哈希为准，避免忽略游戏内热更新。
            if (!string.IsNullOrEmpty(_gameDir))
            {
                string pluginDir = Path.Combine(_gameDir, "BepInEx", "plugins", Installer.PluginDirName);
                string dictPath = Path.Combine(pluginDir, "dictionary_zh_cn.tsv");
                long installedBuild = Installer.ReadBuildFile(pluginDir);
                if (installedBuild > 0)
                {
                    localBuild = installedBuild;
                    RefreshSubtitle(installedBuild);
                }
                if (File.Exists(dictPath))
                {
                    string fileSha = Payload.Sha256OfFile(dictPath);
                    if (!string.IsNullOrEmpty(fileSha) && fileSha.Length >= 12)
                        localSha = fileSha.Substring(0, 12);
                }
            }

            Updater.CheckSummary summary;
            try
            {
                SetProgress(25);
                summary = await Updater.CheckAllAsync(localVersion, localBuild, localSha);
                SetProgress(85);
            }
            catch (Exception ex)
            {
                SetStatus("检查更新失败", "Err");
                AppendLog("!!! " + ex.Message);
                SetBusy(false);
                return;
            }

            var ver = summary.Plugin;
            var dict = summary.Dict;
            var instUpd = summary.Installer;

            bool dictUpdate = dict != null && dict.HasUpdate;
            bool pluginUpdate = ver != null && ver.Online && ver.HasUpdate;

            if (ver != null && ver.Online)
            {
                if (pluginUpdate)
                    AppendLog("插件：" + ver.Message);
                else
                    AppendLog("插件：已是 v" + localVersion + "（最新）");
            }
            else
            {
                AppendLog("插件：无法连接更新服务器（" + (ver == null ? "未知原因" : ver.Message) + "）");
            }

            if (dict != null && !string.IsNullOrEmpty(dict.Message))
            {
                AppendLog("词库：" + dict.Message);
                if (dictUpdate)
                    AppendLog("      词库有更新，点「开始安装」会自动拉取最新词库（不会重装 BepInEx）");
            }

            string finalStatus = null;
            string finalTone = "Warn";

            if (instUpd != null && instUpd.Available)
            {
                _installerUpdate = instUpd;
                SelfUpdateText.Text = "安装器有新版本 v" + instUpd.Version
                    + "（当前 v" + localVersion + "，"
                    + (instUpd.Size / 1024.0 / 1024.0).ToString("F2") + " MB）";
                SelfUpdateBar.Visibility = Visibility.Visible;
                AppendLog("安装器：" + instUpd.Message);
                AppendLog("      点「立即更新」会下载并自动替换重启。");
                finalStatus = "安装器有新版本 v" + instUpd.Version + "，点「立即更新」";
            }
            else if (instUpd != null && instUpd.Online
                     && !string.IsNullOrEmpty(instUpd.Version)
                     && Updater.TryCompareVersions(instUpd.Version, localVersion, out int instCmp)
                     && instCmp > 0)
            {
                finalStatus = "发现新版本 v" + instUpd.Version + "，请到 Releases / QQ 群下载新版安装包";
                AppendLog("安装器：" + instUpd.Message);
                if (!string.IsNullOrEmpty(instUpd.DownloadUrl))
                    AppendLog("      " + instUpd.DownloadUrl);
            }
            else
            {
                if (instUpd != null && !string.IsNullOrEmpty(instUpd.Message))
                    AppendLog("安装器：" + instUpd.Message);
            }

            SetProgress(100);
            if (finalStatus != null)
            {
                SetStatus(finalStatus, finalTone);
            }
            else if (pluginUpdate)
            {
                SetStatus("发现新版本 v" + ver.ModVersion + "，请到 Releases / QQ 群下载新版安装包", "Warn");
                AppendLog("      当前安装包内嵌的是旧版插件，请下载 v" + ver.ModVersion + " 新安装包进行升级。");
            }
            else if (dictUpdate)
            {
                SetStatus("发现新词库（build " + dict.Build + "），点「开始安装」即可更新", "Warn");
            }
            else if (ver != null && ver.Online)
            {
                SetStatus("已是最新版本（v" + localVersion + "）", "Ok");
            }
            else
            {
                SetStatus("无法连接更新服务器", "Err");
            }

            SetBusy(false);
        }

        /// <summary>「立即更新」：下载新版安装器 → 校验 → 触发 --replace-self 自替换并退出。</summary>
        private async System.Threading.Tasks.Task DoSelfUpdateAsync()
        {
            if (_busy || _installerUpdate == null || !_installerUpdate.Available) return;

            SetBusy(true, "正在下载新版安装器…", "Accent");
            ResetProgress();
            AppendLog("");
            AppendLog("下载新版安装器 v" + _installerUpdate.Version + " …");

            string path = await Updater.DownloadInstallerAsync(_installerUpdate);
            if (path == null)
            {
                SetBusy(false);
                SetStatus("下载失败，请稍后重试或到 Releases 手动下载", "Err");
                AppendLog("!!! 下载失败：" + _installerUpdate.DownloadUrl);
                return;
            }

            SetProgress(60);
            AppendLog("已下载并校验通过：" + path);
            AppendLog("即将退出并由新版本接管（自动替换、自动重启）……");

            SetProgress(100);
            try
            {
                Updater.ScheduleSelfReplace(path, _installerUpdate.Version);
            }
            catch (Exception ex)
            {
                SetBusy(false);
                SetStatus("启动新版安装器失败，请手动运行或到 Releases 下载", "Err");
                AppendLog("!!! 启动自更新进程失败：" + ex.Message);
                return;
            }
            await System.Threading.Tasks.Task.Delay(800);
            Application.Current.Shutdown();
        }

        // 视觉状态

        private void SetStatus(string text, string tone)
        {
            // 所有 UI 写入都要求 UI 线程；后台回调可能直接调到这里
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

        /// <summary>按比例设置进度条宽度；每次新操作开始前须显式调用 ResetProgress()。</summary>
        private void SetProgress(int percent)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(() => SetProgress(percent)));
                return;
            }

            _progress = Math.Max(0, Math.Min(100, percent));

            double total = ProgressTrack.ActualWidth;
            if (total <= 0) total = 300;   // 布局尚未完成时的兜底（匹配左侧卡片内宽）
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

        /// <summary>新操作开始前把进度条清零（带动画，避免突然跳回）。</summary>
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
            // 窗口尺寸变化后按当前百分比重算宽度，否则进度条会按旧轨道宽度缩放
            SetProgress((int)_progress);
        }

        private void AppendLog(string line)
        {
            // 后台线程会经由 Installer 的回调打日志，必须切回 UI 线程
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
                // 日志过长会拖慢渲染，只保留最后约 300 行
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
            // 只控制可用性，不改按钮文字：
            // 安装完成后按钮是「重新安装」，若这里改回「开始安装」会误导用户。
            if (busy && statusIfBusy != null) SetStatus(statusIfBusy, tone ?? "Muted");
        }

        private const string QqGroup = "1128992783";
        private const string RepoUrl = "https://github.com/baiyangmuzz/SP2Chinese";

        private Updater.NewInstaller _installerUpdate;   // 检查到的安装器新版本
        private bool _maximized;

        /// <summary>
        /// 窗口拖动（手动实现，不用 DragMove）。
        ///
        /// DragMove 依赖系统模态移动循环，在无边框 + AllowsTransparency 窗口上
        /// 表现不稳定；改成自己捕获鼠标、实时改 Left/Top，行为可预测且可自动化验证。
        /// 挂在根容器上，所以要排除按钮 / 滚动区 / 链接，避免误触。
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

        /// <summary>点击源是否落在应自行处理鼠标的控件内。</summary>
        private static bool IsInteractiveSource(DependencyObject d)
        {
            while (d != null)
            {
                if (d is ButtonBase || d is ScrollBar || d is TextBox) return true;
                if (d is ScrollViewer) return true;   // 日志区 / 历史列表
                d = System.Windows.Media.VisualTreeHelper.GetParent(d);
            }
            return false;
        }

        /// <summary>双击切换最大化。</summary>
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

        /// <summary>安装成功后显示 Star 提示（只此一处，避免打扰）。</summary>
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
                CopyLogButton.Content = "已复制";
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1600) };
                timer.Tick += (s, e) =>
                {
                    timer.Stop();
                    CopyLogButton.Content = "复制日志";
                };
                timer.Start();
            }
            catch (Exception ex)
            {
                AppendLog("复制日志失败：" + ex.Message);
            }
        }

        /// <summary>复制群号到剪贴板，给一个轻量反馈而不是弹框打断。</summary>
        private void CopyQqGroup()
        {
            try
            {
                Clipboard.SetText(QqGroup);
                SetStatus("已复制 QQ 群号：" + QqGroup + "（免费，谨防收费诈骗）", "Ok");
            }
            catch (Exception ex)
            {
                // 剪贴板偶尔被其它进程占用
                SetStatus("复制失败，群号：" + QqGroup, "Warn");
                AppendLog("复制剪贴板失败：" + ex.Message);
            }
        }

        private void OpenRepo()
        {
            // 安装器以管理员权限运行；经由普通权限的 explorer.exe 打开链接，避免把 Edge 拉成管理员实例。
            try { Process.Start(new ProcessStartInfo("explorer.exe", RepoUrl) { UseShellExecute = false }); }
            catch
            {
                try { Process.Start(new ProcessStartInfo(RepoUrl) { UseShellExecute = true }); }
                catch (Exception ex) { AppendLog("打开浏览器失败：" + ex.Message); }
            }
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
