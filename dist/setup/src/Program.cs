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

        /// <summary>以管理員許可權重啟自己；使用者取消 UAC 時返回 false。</summary>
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
                return false;   // 使用者拒絕 UAC，安靜退出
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

        /// <summary>已有例項可能還在 UAC/初始化階段，等它的視窗出現再切過去。</summary>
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

            // 自測模式：不顯示介面，直接跑一遍安裝核心邏輯。
            // 用於 CI / 打包後自動驗證「exe 裡的 payload 與安裝程式碼真的能用」，
            // 而不只是「能編譯、能開窗」。
            bool selfTest = args.Length >= 2 && args[0] == "--selftest";

            // 清單是 asInvoker：安裝/更新需要管理員，安裝器自己提權；
            // --selftest 只寫臨時目錄，普通許可權即可（否則 CI 無法自動跑）。
            if (!selfTest && !IsElevated() && !RelaunchElevated(args)) return 1;

            if (selfTest)
                return SelfTest.Run(args[1]);

            // 自替換：由「新 exe」啟動，等舊程序退出後覆蓋舊 exe 並重啟。
            // args: --replace-self <舊exe路徑> <舊PID> <新版本號>
            if (args.Length >= 4 && args[0] == "--replace-self")
                return Updater.RunReplaceSelf(args[1], args[2], args[3],
                    Path.Combine(Path.GetTempPath(), "sp2-selfupdate-error.txt"));

            // 渲染宣傳圖用：隱藏版本徽標，截圖不會因版本變化而過時
            foreach (string a in args)
                if (a == "--no-version") HideVersionBadge = true;

            // 回滾視窗預覽（開發驗證用）：列出指定遊戲目錄的歷史備份並彈出選擇框
            if (args.Length >= 2 && args[0] == "--show-history")
                return ShowHistoryPreview(args[1]);

            // 單例項保護：兩個安裝器同時跑會互相覆蓋檔案，還可能爭搶備份目錄。
            // 用命名互斥體攔住第二個例項，把已有的視窗叫到前臺。
            bool createdNew;
            using (var mutex = new System.Threading.Mutex(true, MutexName, out createdNew))
            {
                bool ownsMutex = createdNew;
                if (!createdNew)
                {
                    // 前一個例項可能剛釋放、也可能是崩潰後留下的 abandoned mutex。
                    // 只有確實還被人持有，才算「已在執行」。
                    try { ownsMutex = mutex.WaitOne(0); }
                    catch (System.Threading.AbandonedMutexException) { ownsMutex = true; }
                    bool otherInstaller = HasOtherInstallerProcess();
                    LogInstance("existing mutex, owned=" + ownsMutex
                        + ", otherInstaller=" + otherInstaller);

                    if (!ownsMutex)
                    {
                        // 鎖存在但找不到實際安裝器程序：可能是別的 Windows 會話/別的程式
                        // 佔用了同名物件，不能因此把本會話的首次啟動擋死。
                        if (!otherInstaller)
                        {
                            LogInstance("mutex held but no installer process; continuing");
                            return RunGui();
                        }

                        // 舊例項可能還在 UAC 或初始化，視窗尚未建立；等它出現後切過去，
                        // 不要立即彈一個「已經在執行」的死路提示。
                        if (TryActivateExistingWindow(10000)) return 0;

                        MessageBox.Show(
                            "另一個安裝器正在啟動或執行，但視窗暫時沒有出現。\n\n"
                            + "請稍等幾秒再從工作列開啟；如果一直找不到，"
                            + "請在工作管理員結束「SP2Chinese-Setup」後重試。",
                            "SimplePlanes 2 繁體中文漢化",
                            MessageBoxButton.OK, MessageBoxImage.Information);
                        return 0;
                    }
                    LogInstance("acquired released/abandoned mutex");
                }
                try { return RunGui(); }
                finally { if (ownsMutex) try { mutex.ReleaseMutex(); } catch { } }
            }
        }

        /// <summary>渲染宣傳圖時隱藏版本徽標（--no-version），避免截圖隨版本過時。</summary>
        internal static bool HideVersionBadge;

        /// <summary>
        /// 只攔當前 Windows 會話：跨會話的舊程序/舊鎖無法把視窗切出來，
        /// 卻會讓本會話首次啟動誤報「已經在執行」。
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

        /// <summary>開發用：直接彈出歷史版本選擇視窗，驗證佈局與列表內容。</summary>
        private static int ShowHistoryPreview(string gameDir)
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var items = Installer.ListHistory(gameDir);
            try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "sp2-history-dir.txt"),
                "gameDir=" + gameDir + "\r\nitems=" + items.Count); } catch { }
            Console.WriteLine("[show-history] " + items.Count + " backups");

            var win = new HistoryWindow(items);
            // 把列表資料寫成文字，證明繫結源本身正確（RenderTargetBitmap 對
            // ListBox 虛擬化項的抓取有已知侷限，文字可能不出現在點陣圖裡）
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
                    // 必須等佈局完成 + 強制重新整理一次，否則 ListBox 的虛擬化項
                    // 還沒生成，RenderTargetBitmap 只能抓到空的選中條。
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
                            // 留 4 秒供 UIAutomation / 人工核對，之後自動退出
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
            throw new InvalidOperationException("安裝包不完整：缺少內嵌 manifest.json");
        }

        private static void ShowFatal(Exception ex)
        {
            string msg = ex == null ? "未知錯誤" : ex.Message;
            MessageBox.Show(
                "安裝程式遇到問題：\n\n" + msg +
                "\n\n請截圖發給 QQ 群 1128992783，或到 GitHub 提 Issue。",
                "SimplePlanes 2 繁體中文漢化",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
