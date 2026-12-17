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
            try { if (SetProcessDpiAwareness(2) == 0) return; } catch { }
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

        private static bool RelaunchElevated(string[] args)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = Process.GetCurrentProcess().MainModule.FileName,
                    Arguments = Updater.JoinArguments(args),
                    UseShellExecute = true,
                    Verb = "runas",
                    WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory
                };
                Process.Start(psi);
                return true;
            }
            catch (Win32Exception)
            {
                return false;
            }
            catch (Exception ex)
            {
                ShowFatal(ex);
                return false;
            }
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

        private static bool TryActivateExistingWindow(int timeoutMs)
        {
            var watch = Stopwatch.StartNew();
            do
            {
                IntPtr hWnd = FindExistingInstallerWindow();
                if (hWnd != IntPtr.Zero)
                {
                    ActivateWindow(hWnd);
                    return true;
                }
                System.Threading.Thread.Sleep(200);
            } while (watch.ElapsedMilliseconds < timeoutMs);
            return false;
        }

        [STAThread]
        private static int Main(string[] args)
        {
            EnableDpiAwareness();

            bool selfTest = args.Length >= 2 && args[0] == "--selftest";
            // --selftest 只写临时目录，普通权限即可，供 CI 自动验证；
            // 提权拉起管理员新进程后，原非管理员进程必须立即退出，禁止双进程并发执行。
            if (!selfTest && !IsElevated())
                return RelaunchElevated(args) ? 0 : 1;

            if (selfTest)
                return SelfTest.Run(args[1]);

            if (args.Length >= 4 && args[0] == "--replace-self")
                return Updater.RunReplaceSelf(args[1], args[2], args[3],
                    Path.Combine(Path.GetTempPath(), "sp2-selfupdate-error.txt"));

            if (args.Length >= 2 && args[0] == "--cleanup-temp")
            {
                string tempExe = args[1];
                if (Updater.IsSafeTempInstallerPath(tempExe))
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

            foreach (string a in args)
                if (a == "--no-version") HideVersionBadge = true;

            // 单实例保护：防止并发安装争抢目录与备份。
            bool createdNew;
            using (var mutex = new System.Threading.Mutex(true, MutexName, out createdNew))
            {
                bool ownsMutex = createdNew;
                if (!createdNew)
                {
                    try { ownsMutex = mutex.WaitOne(0); }
                    catch (System.Threading.AbandonedMutexException) { ownsMutex = true; }

                    if (!ownsMutex)
                    {
                        if (!HasOtherInstallerProcess())
                            return RunGui();

                        if (TryActivateExistingWindow(10000)) return 0;

                        MessageBox.Show(
                            "另一个安装器正在启动或运行，但窗口暂时没有出现。\n\n"
                            + "请稍等几秒再从任务栏打开；如果一直找不到，"
                            + "请在任务管理器结束「SP2Chinese-Setup」后重试。",
                            "SimplePlanes 2 简体中文汉化",
                            MessageBoxButton.OK, MessageBoxImage.Information);
                        return 0;
                    }
                }
                try { return RunGui(); }
                finally { if (ownsMutex) try { mutex.ReleaseMutex(); } catch { } }
            }
        }

        internal static bool HideVersionBadge;

        // 仅限定当前 Windows 会话，避免跨会话同名锁误拦截。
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

        private static Manifest LoadManifest()
        {
            Assembly asm = Assembly.GetExecutingAssembly();
            foreach (string n in asm.GetManifestResourceNames())
            {
                if (!n.EndsWith("manifest.json", StringComparison.OrdinalIgnoreCase)) continue;
                using (Stream s = asm.GetManifestResourceStream(n))
                using (var reader = new StreamReader(s, Encoding.UTF8, true))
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
