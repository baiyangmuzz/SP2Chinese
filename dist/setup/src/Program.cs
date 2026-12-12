using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Windows;

namespace SP2Chinese.Setup
{
    internal static class Program
    {
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetProcessDPIAware();

        [DllImport("shcore.dll", SetLastError = true)]
        private static extern int SetProcessDpiAwareness(int value);

        private const int SW_RESTORE = 9;
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern void SwitchToThisWindow(IntPtr hWnd, bool fAltTab);

        [DllImport("user32.dll")]
        private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        private static void EnableDpiAwareness()
        {
            try { if (SetProcessDpiAwareness(2) == 0) return; } catch { }   // PER_MONITOR
            try { SetProcessDPIAware(); } catch { }
        }

        private static bool IsElevated()
        {
            try
            {
                using (var identity = WindowsIdentity.GetCurrent())
                    return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        /// <summary>以管理员权限重启自己；用户取消 UAC 时返回 false。</summary>
        private static bool RelaunchElevated(string[] args)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = Process.GetCurrentProcess().MainModule.FileName,
                    Arguments = JoinArguments(args),
                    UseShellExecute = true,
                    Verb = "runas",
                    WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory
                };
                Process.Start(psi);
                return true;
            }
            catch (Win32Exception)
            {
                return false;   // 用户拒绝 UAC，安静退出
            }
            catch (Exception ex)
            {
                ShowFatal(ex);
                return false;
            }
        }

        private static string JoinArguments(string[] args)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var a in args)
            {
                if (sb.Length > 0) sb.Append(' ');
                if (a.IndexOf(' ') >= 0 || a.IndexOf('\t') >= 0)
                    sb.Append('"').Append(a.Replace("\"", "\\\"")).Append('"');
                else
                    sb.Append(a);
            }
            return sb.ToString();
        }

        private static bool IsInstallerProcess(int pid)
        {
            try
            {
                using (var process = Process.GetProcessById(pid))
                {
                    if ((process.ProcessName ?? "").IndexOf(
                            "SP2Chinese", StringComparison.OrdinalIgnoreCase) >= 0)
                        return true;
                    try
                    {
                        string file = process.MainModule.FileName;
                        if (!string.IsNullOrEmpty(file) && file.IndexOf(
                                "SP2Chinese", StringComparison.OrdinalIgnoreCase) >= 0)
                            return true;
                    }
                    catch { }
                }
            }
            catch { }
            return false;
        }

        private static bool HasOtherInstallerProcess()
        {
            int currentPid = Process.GetCurrentProcess().Id;
            try
            {
                foreach (var process in Process.GetProcesses())
                {
                    try
                    {
                        if (process.Id != currentPid && IsInstallerProcess(process.Id))
                            return true;
                    }
                    finally { process.Dispose(); }
                }
            }
            catch { }
            return false;
        }

        private static IntPtr FindExistingInstallerWindow()
        {
            IntPtr found = IntPtr.Zero;
            int currentPid = Process.GetCurrentProcess().Id;
            EnumWindows((hWnd, lParam) =>
            {
                if (!IsWindowVisible(hWnd)) return true;
                var title = new StringBuilder(512);
                if (GetWindowText(hWnd, title, title.Capacity) <= 0) return true;
                if (title.ToString().IndexOf("SimplePlanes 2", StringComparison.OrdinalIgnoreCase) < 0)
                    return true;
                uint pid;
                GetWindowThreadProcessId(hWnd, out pid);
                if (pid == 0 || pid == currentPid) return true;
                if (!IsInstallerProcess((int)pid)) return true;
                found = hWnd;
                return false;
            }, IntPtr.Zero);
            return found;
        }

        private static void ActivateWindow(IntPtr hWnd)
        {
            ShowWindowAsync(hWnd, SW_RESTORE);
            uint targetThread = GetWindowThreadProcessId(hWnd, out _);
            uint currentThread = GetCurrentThreadId();
            bool attached = false;
            try
            {
                if (targetThread != 0 && targetThread != currentThread)
                    attached = AttachThreadInput(currentThread, targetThread, true);
            }
            catch { }
            try
            {
                SetForegroundWindow(hWnd);
                BringWindowToTop(hWnd);
                SwitchToThisWindow(hWnd, true);
            }
            finally
            {
                if (attached)
                {
                    try { AttachThreadInput(currentThread, targetThread, false); }
                    catch { }
                }
            }
        }

        /// <summary>已有实例可能还在 UAC/初始化阶段，等它的窗口出现再切过去。</summary>
        private static bool TryActivateExistingWindow(int timeoutMs)
        {
            var watch = Stopwatch.StartNew();
            do
            {
                IntPtr hWnd = FindExistingInstallerWindow();
                if (hWnd != IntPtr.Zero)
                {
                    ActivateWindow(hWnd);
                    LogInstance("activated existing window " + hWnd);
                    return true;
                }
                System.Threading.Thread.Sleep(200);
            } while (watch.ElapsedMilliseconds < timeoutMs);
            LogInstance("no existing window after " + timeoutMs + " ms");
            return false;
        }

        private static void LogInstance(string message)
        {
            try
            {
                File.AppendAllText(Path.Combine(Path.GetTempPath(), "sp2-single-instance.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                    + " pid=" + Process.GetCurrentProcess().Id + " " + message
                    + Environment.NewLine);
            }
            catch { }
        }

        [STAThread]
        private static int Main(string[] args)
        {
            EnableDpiAwareness();

            // 自测模式：不显示界面，直接跑一遍安装核心逻辑。
            // 用于 CI / 打包后自动验证「exe 里的 payload 与安装代码真的能用」，
            // 而不只是「能编译、能开窗」。
            bool selfTest = args.Length >= 2 && args[0] == "--selftest";

            // 清单是 asInvoker：安装/更新需要管理员，安装器自己提权；
            // --selftest 只写临时目录，普通权限即可（否则 CI 无法自动跑）。
            if (!selfTest && !IsElevated() && !RelaunchElevated(args)) return 1;

            if (selfTest)
                return SelfTest.Run(args[1]);

            // 自替换：由「新 exe」启动，等旧进程退出后覆盖旧 exe 并重启。
            // args: --replace-self <旧exe路径> <旧PID> <新版本号>
            if (args.Length >= 4 && args[0] == "--replace-self")
                return Updater.RunReplaceSelf(args[1], args[2], args[3],
                    Path.Combine(Path.GetTempPath(), "sp2-selfupdate-error.txt"));

            // 自替换完成后清理临时下载的 exe（仅允许删除 %TEMP% 下本安装器临时文件）。
            if (args.Length >= 2 && args[0] == "--cleanup-temp")
            {
                string tempExe = args[1];
                if (IsSafeTempInstallerPath(tempExe))
                {
                    System.Threading.ThreadPool.QueueUserWorkItem(_ =>
                    {
                        for (int i = 0; i < 15; i++)
                        {
                            try
                            {
                                if (!File.Exists(tempExe)) return;
                                File.Delete(tempExe);
                                return;
                            }
                            catch { System.Threading.Thread.Sleep(300); }
                        }
                    });
                }
            }

            // 渲染宣传图用：隐藏版本徽标，截图不会因版本变化而过时
            foreach (string a in args)
                if (a == "--no-version") HideVersionBadge = true;

            // 回滚窗口预览（开发验证用）：列出指定游戏目录的历史备份并弹出选择框
            if (args.Length >= 2 && args[0] == "--show-history")
                return ShowHistoryPreview(args[1]);

            // 单实例保护：两个安装器同时跑会互相覆盖文件，还可能争抢备份目录。
            // 用命名互斥体拦住第二个实例，把已有的窗口叫到前台。
            bool createdNew;
            using (var mutex = new System.Threading.Mutex(true, MutexName, out createdNew))
            {
                bool ownsMutex = createdNew;
                if (!createdNew)
                {
                    // 前一个实例可能刚释放、也可能是崩溃后留下的 abandoned mutex。
                    // 只有确实还被人持有，才算「已在运行」。
                    try { ownsMutex = mutex.WaitOne(0); }
                    catch (System.Threading.AbandonedMutexException) { ownsMutex = true; }
                    bool otherInstaller = HasOtherInstallerProcess();
                    LogInstance("existing mutex, owned=" + ownsMutex
                        + ", otherInstaller=" + otherInstaller);

                    if (!ownsMutex)
                    {
                        // 锁存在但找不到实际安装器进程：可能是别的 Windows 会话/别的程序
                        // 占用了同名对象，不能因此把本会话的首次启动挡死。
                        if (!otherInstaller)
                        {
                            LogInstance("mutex held but no installer process; continuing");
                            return RunGui();
                        }

                        // 旧实例可能还在 UAC 或初始化，窗口尚未创建；等它出现后切过去，
                        // 不要立即弹一个「已经在运行」的死路提示。
                        if (TryActivateExistingWindow(10000)) return 0;

                        MessageBox.Show(
                            "另一个安装器正在启动或运行，但窗口暂时没有出现。\n\n"
                            + "请稍等几秒再从任务栏打开；如果一直找不到，"
                            + "请在任务管理器结束「SP2Chinese-Setup」后重试。",
                            "SimplePlanes 2 简体中文汉化",
                            MessageBoxButton.OK, MessageBoxImage.Information);
                        return 0;
                    }
                    LogInstance("acquired released/abandoned mutex");
                }
                try { return RunGui(); }
                finally { if (ownsMutex) try { mutex.ReleaseMutex(); } catch { } }
            }
        }

        /// <summary>渲染宣传图时隐藏版本徽标（--no-version），避免截图随版本过时。</summary>
        internal static bool HideVersionBadge;

        /// <summary>
        /// 只拦当前 Windows 会话：跨会话的旧进程/旧锁无法把窗口切出来，
        /// 却会让本会话首次启动误报「已经在运行」。
        /// </summary>
        private const string MutexName = "Local\\SP2Chinese.Setup.Instance";

        private static int RunGui()
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
            app.DispatcherUnhandledException += (s, e) =>
            {
                ShowFatal(e.Exception);
                e.Handled = true;
            };
            AppDomain.CurrentDomain.UnhandledException += (s, e) => ShowFatal(e.ExceptionObject as Exception);

            try
            {
                Manifest manifest = LoadManifest();
                Payload payload = Payload.Open();
                app.Run(new SetupWindow(payload, manifest, HideVersionBadge));
                return 0;
            }
            catch (Exception ex)
            {
                ShowFatal(ex);
                return 1;
            }
        }

        /// <summary>开发用：直接弹出历史版本选择窗口，验证布局与列表内容。</summary>
        private static int ShowHistoryPreview(string gameDir)
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var items = Installer.ListHistory(gameDir);
            try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "sp2-history-dir.txt"),
                "gameDir=" + gameDir + "\r\nitems=" + items.Count); } catch { }
            Console.WriteLine("[show-history] " + items.Count + " backups");

            var win = new HistoryWindow(items);
            // 把列表数据写成文本，证明绑定源本身正确（RenderTargetBitmap 对
            // ListBox 虚拟化项的抓取有已知局限，文字可能不出现在位图里）
            try
            {
                var lines = new System.Text.StringBuilder();
                foreach (var it in items) lines.AppendLine(it.Display + "   |   " + it.Name);
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "sp2-history-data.txt"),
                    lines.ToString(), new System.Text.UTF8Encoding(false));
            }
            catch { }
            win.ContentRendered += (s, e) =>
            {
                try
                {
                    // 必须等布局完成 + 强制刷新一次，否则 ListBox 的虚拟化项
                    // 还没生成，RenderTargetBitmap 只能抓到空的选中条。
                    win.UpdateLayout();
                    win.Dispatcher.BeginInvoke(
                        System.Windows.Threading.DispatcherPriority.ApplicationIdle,
                        new Action(() =>
                        {
                            try
                            {
                                win.UpdateLayout();
                                var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(
                                    (int)win.ActualWidth, (int)win.ActualHeight, 96, 96,
                                    System.Windows.Media.PixelFormats.Pbgra32);
                                rtb.Render(win);
                                var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                                enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
                                string outPath = Path.Combine(Path.GetTempPath(), "sp2-history-preview.png");
                                using (var fs = File.Create(outPath)) enc.Save(fs);
                            }
                            catch (Exception ex) { Console.WriteLine("[show-history] render failed: " + ex.Message); }
                            // 留 4 秒供 UIAutomation / 人工核对，之后自动退出
                            var timer = new System.Windows.Threading.DispatcherTimer
                            {
                                Interval = TimeSpan.FromSeconds(4)
                            };
                            timer.Tick += (ts, te) => { timer.Stop(); app.Shutdown(); };
                            timer.Start();
                        }));
                }
                catch (Exception ex) { Console.WriteLine("[show-history] layout failed: " + ex.Message); app.Shutdown(); }
            };
            app.Run(win);
            return 0;
        }

        private static bool IsSafeTempInstallerPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            try
            {
                string full = Path.GetFullPath(path);
                string tempDir = Path.GetFullPath(Path.GetTempPath()).TrimEnd('\\', '/') + "\\";
                if (!full.StartsWith(tempDir, StringComparison.OrdinalIgnoreCase)) return false;
                string fileName = Path.GetFileName(full);
                return fileName.StartsWith("SP2Chinese-Setup-", StringComparison.OrdinalIgnoreCase)
                    && fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        private static Manifest LoadManifest()
        {
            Assembly asm = Assembly.GetExecutingAssembly();
            foreach (string n in asm.GetManifestResourceNames())
            {
                if (!n.EndsWith("manifest.json", StringComparison.OrdinalIgnoreCase)) continue;
                using (Stream s = asm.GetManifestResourceStream(n))
                using (var reader = new StreamReader(s, System.Text.Encoding.UTF8, true))
                    return Manifest.Parse(reader.ReadToEnd());
            }
            throw new InvalidOperationException("安装包不完整：缺少内嵌 manifest.json");
        }

        private static void ShowFatal(Exception ex)
        {
            string msg = ex == null ? "未知错误" : ex.Message;
            MessageBox.Show(
                "安装程序遇到问题：\n\n" + msg +
                "\n\n请截图发给 QQ 群 1128992783，或到 GitHub 提 Issue。",
                "SimplePlanes 2 简体中文汉化",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
