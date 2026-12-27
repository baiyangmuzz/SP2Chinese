using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

namespace SP2Chinese.Setup
{
    /// <summary>
    /// exe 内置自测：在临时目录里模拟一个游戏目录，跑完整安装 → 校验 → 卸载。
    ///
    /// 为什么要有它：单看「能编译、能开窗」不足以证明发布包可用 ——
    /// 真正会出问题的是 payload 与 manifest 对不上、dict.build 换行符不对、
    /// 已经有 BepInEx 时覆盖了别人的文件。这些只有真跑一遍才知道。
    ///
    /// 用法：SP2Chinese-Setup.exe --selftest &lt;输出日志路径&gt;
    /// 退出码 0 表示全部通过。
    /// </summary>
    internal static class SelfTest
    {
        private static int _failed;
        private static readonly List<string> Out = new List<string>();

        internal static int Run(string logPath)
        {
            try
            {
                Line("=== SP2Chinese 安装器自测 ===");
                Line("exe: " + Assembly.GetExecutingAssembly().Location);

                Manifest manifest = LoadManifest();
                Payload payload = Payload.Open();
                Line(string.Format("manifest: v{0}, {1} 条, build {2}, {3} 个文件",
                    manifest.ModVersion, manifest.DictRows, manifest.DictBuild, manifest.Files.Count));

                TestEmbeddedSignature();
                TestFreshInstall(payload, manifest);
                TestExistingBepInEx(payload, manifest);
                TestUninstall(payload, manifest);
                TestRollback(payload, manifest);
                TestTampered(payload);
                TestDictionaryTransaction(payload, manifest);
                TestUpdaterGuards();

                Line("");
                Line(_failed == 0 ? "RESULT: ALL PASSED" : "RESULT: " + _failed + " FAILED");
            }
            catch (Exception ex)
            {
                _failed++;
                Line("!!! 自测异常中断：" + ex);
            }

            try { File.WriteAllLines(logPath, Out.ToArray(), new System.Text.UTF8Encoding(false)); } catch { }
            return _failed == 0 ? 0 : 1;
        }

        private static void TestFreshInstall(Payload payload, Manifest manifest)
        {
            Line("");
            Line("-- 场景 1：全新安装 --");
            string game = NewFakeGame();
            try
            {
                var inst = new Installer(payload, manifest, (p, s) => { }, s => Line("   " + s));
                Installer.Outcome o = inst.Install(game);

                Check("安装成功", o.Success, o.Message);
                if (!o.Success) return;

                Check("词典存在", File.Exists(Path.Combine(game, "BepInEx/plugins/SP2Chinese/dictionary_zh_cn.tsv")));
                Check("插件 DLL 存在", File.Exists(Path.Combine(game, "BepInEx/plugins/SP2Chinese/SP2Chinese.dll")));
                Check("BepInEx core 就位", File.Exists(Path.Combine(game, "BepInEx/core/BepInEx.dll")));
                Check("winhttp 就位", File.Exists(Path.Combine(game, "winhttp.dll")));

                string dict = Path.Combine(game, "BepInEx/plugins/SP2Chinese/dictionary_zh_cn.tsv");
                if (File.Exists(dict))
                {
                    string sha = Payload.Sha256OfFile(dict);
                    Check("词典哈希匹配", string.Equals(sha, manifest.DictSha256, StringComparison.OrdinalIgnoreCase));
                }

                string bp = Path.Combine(game, "BepInEx/plugins/SP2Chinese/dict.build");
                if (File.Exists(bp))
                    Check("dict.build 与 manifest 一致",
                        File.ReadAllText(bp).Trim() == manifest.DictBuild.ToString());
            }
            finally { SafeDelete(game); }
        }

        private static void TestExistingBepInEx(Payload payload, Manifest manifest)
        {
            Line("");
            Line("-- 场景 2：已装 BepInEx（不能覆盖别人的）--");
            string game = NewFakeGame();
            try
            {
                string core = Path.Combine(game, "BepInEx/core");
                Directory.CreateDirectory(core);
                File.WriteAllText(Path.Combine(core, "BepInEx.dll"), "EXISTING-BEPINEX-DO-NOT-TOUCH");
                File.WriteAllText(Path.Combine(core, "OtherMod.dll"), "keep-me");

                var inst = new Installer(payload, manifest, (p, s) => { }, s => { });
                Installer.Outcome o = inst.Install(game);
                Check("安装成功", o.Success, o.Message);
                if (!o.Success) return;

                Check("未覆盖已有 BepInEx",
                    File.ReadAllText(Path.Combine(core, "BepInEx.dll")) == "EXISTING-BEPINEX-DO-NOT-TOUCH");
                Check("别的模组保留", File.Exists(Path.Combine(core, "OtherMod.dll")));
                Check("汉化仍装上", File.Exists(Path.Combine(game, "BepInEx/plugins/SP2Chinese/SP2Chinese.dll")));
            }
            finally { SafeDelete(game); }
        }

        private static void TestUninstall(Payload payload, Manifest manifest)
        {
            Line("");
            Line("-- 场景 3：卸载 --");
            string game = NewFakeGame();
            try
            {
                var inst = new Installer(payload, manifest, (p, s) => { }, s => { });
                inst.Install(game);

                string pluginDir = Path.Combine(game, "BepInEx/plugins/SP2Chinese");
                Check("卸载前插件存在", Directory.Exists(pluginDir));

                Installer.Outcome o = inst.Uninstall(game);
                Check("卸载成功", o.Success, o.Message);
                Check("插件目录已移走", !Directory.Exists(pluginDir));
                Check("BepInEx 本体保留", File.Exists(Path.Combine(game, "BepInEx/core/BepInEx.dll")));

                bool hasBackup = false;
                string backups = Path.Combine(game, "BepInEx/_mod_backups");
                if (Directory.Exists(backups))
                    foreach (string d in Directory.GetDirectories(backups))
                        if (Path.GetFileName(d).Contains("uninstalled")) hasBackup = true;
                Check("卸载备份存在", hasBackup);
            }
            finally { SafeDelete(game); }
        }

        private static void TestRollback(Payload payload, Manifest manifest)
        {
            Line("");
            Line("-- 场景 4：回滚与失败保护 --");
            string game = NewFakeGame();
            try
            {
                var inst = new Installer(payload, manifest, (p, s) => { }, s => { });
                inst.Install(game);
                inst.Install(game);

                var history = Installer.ListHistory(game);
                Check("存在历史备份", history.Count >= 1);
                if (history.Count == 0) return;

                // 缺失字典的损坏备份必须在回滚失败后自动恢复当前插件目录。
                string brokenDir = Path.Combine(game, "BepInEx", "_mod_backups", "SP2Chinese-broken-test");
                Directory.CreateDirectory(brokenDir);
                File.WriteAllText(Path.Combine(brokenDir, "SP2Chinese.dll"), "stub");

                Installer.Outcome bad = inst.RollbackTo(game, "SP2Chinese-broken-test");
                Check("损坏备份回滚被拒绝", !bad.Success);
                Check("回滚失败后原插件完好", File.Exists(Path.Combine(game, "BepInEx/plugins/SP2Chinese/dictionary_zh_cn.tsv")));

                Installer.Outcome ok = inst.RollbackTo(game, history[0].Name);
                Check("正常历史备份回滚成功", ok.Success, ok.Message);
                Check("回滚后 DLL 与词库均完整",
                    File.Exists(Path.Combine(game, "BepInEx/plugins/SP2Chinese/SP2Chinese.dll")) &&
                    File.Exists(Path.Combine(game, "BepInEx/plugins/SP2Chinese/dictionary_zh_cn.tsv")));
            }
            finally { SafeDelete(game); }
        }

        private static void TestDictionaryTransaction(Payload payload, Manifest manifest)
        {
            string game = NewFakeGame();
            try
            {
                var installer = new Installer(payload, manifest, null, null);
                var bytes = System.Text.Encoding.UTF8.GetBytes("Gas\t油门\n");
                var update = new DictionaryUpdate(bytes, manifest.DictBuild + 1, Payload.Sha256OfBytes(bytes));
                string path = Path.Combine(game, Installer.DictRel);
                string plugin = Path.GetDirectoryName(path);
                Check("在线词库与构建号同时安装", installer.Install(game, update).Success &&
                    Payload.Sha256OfFile(path) == update.Sha256 && Installer.ReadBuildFile(plugin) == update.Build);
                var corrupt = new DictionaryUpdate(new byte[] { 0 }, update.Build + 1, update.Sha256);
                Check("拒绝损坏的在线词库并保留原版本", !installer.Install(game, corrupt).Success &&
                    Payload.Sha256OfFile(path) == update.Sha256 && Installer.ReadBuildFile(plugin) == update.Build);
                using (File.Open(Path.Combine(plugin, "dict.build"), FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    var newer = new DictionaryUpdate(bytes, update.Build + 1, update.Sha256);
                    Check("构建号被占用时保持原版本", !installer.Install(game, newer).Success &&
                        Installer.ReadBuildFile(plugin) == update.Build && Payload.Sha256OfFile(path) == update.Sha256);
                }
            }
            finally { SafeDelete(game); }
        }

        private static void TestTampered(Payload payload)
        {
            Line("");
            Line("-- 场景 5：坏包必须被拒绝 --");
            string game = NewFakeGame();
            try
            {
                var badManifest = LoadManifest();
                badManifest.Files[Installer.DllRel].Sha256 = new string('0', 64);
                var inst = new Installer(payload, badManifest, null, null);
                Installer.Outcome o = inst.Install(game);

                Check("坏包被拒绝", !o.Success);
                Check("未写入插件目录", !Directory.Exists(Path.Combine(game, "BepInEx/plugins/SP2Chinese")));
                Check("未写入 core", !File.Exists(Path.Combine(game, "BepInEx/core/BepInEx.dll")));
            }
            finally { SafeDelete(game); }
        }


        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

        private static void TestUpdaterGuards()
        {
            Line("");
            Line("-- 场景 6：更新器安全边界、事务恢复与自替换校验 --");
            Check("允许项目 jsDelivr @main",
                Updater.IsAllowed("https://fastly.jsdelivr.net/gh/baiyangmuzz/SP2Chinese@main/dictionary_zh_cn.tsv"));
            Check("拒绝同前缀仿冒仓库 jsDelivr",
                !Updater.IsAllowed("https://fastly.jsdelivr.net/gh/baiyangmuzz/SP2ChineseEvil@main/x"));
            Check("拒绝 foruda 临时附件域进入白名单",
                !Updater.IsAllowed("https://foruda.gitee.com/attach_file/123/SP2Chinese-Setup-v1.9.4.exe"));
            Check("拒绝带 Query 参数的 URL",
                !Updater.IsAllowed("https://raw.githubusercontent.com/baiyangmuzz/SP2Chinese/main/x?redirect=https://evil.com"));
            Check("拒绝带 UserInfo 的 URL",
                !Updater.IsAllowed("https://user:pass@raw.githubusercontent.com/baiyangmuzz/SP2Chinese/main/x"));
            Check("拒绝编码路径穿越",
                !Updater.IsAllowed("https://raw.githubusercontent.com/baiyangmuzz/SP2Chinese/main/%2e%2e/x"));
            Check("允许 Gitee 原始文件重定向到 raw.giteeusercontent.com",
                Updater.IsAllowedRedirect(new Uri("https://raw.giteeusercontent.com/baiyangmuzz/sp2-chinese/raw/master/manifest.json?signature=abc"), false));
            Check("拒绝 manifest 重定向到任意域名",
                !Updater.IsAllowedRedirect(new Uri("https://evil.example/manifest.json"), false));
            Check("拒绝 manifest 重定向降级到 HTTP",
                !Updater.IsAllowedRedirect(new Uri("http://gitee.com/baiyangmuzz/sp2-chinese/raw/master/manifest.json"), false));
            Check("拒绝非默认端口白名单 URL",
                !Updater.IsAllowed("https://gitee.com:8443/baiyangmuzz/sp2-chinese/raw/master/manifest.json"));
            Check("发行包下载允许重定向至官方附件域名",
                Updater.IsAllowedRedirect(new Uri("https://release-assets.githubusercontent.com/github-production-release-asset/1/2?sig=x"), true));
            Check("发行包下载拒绝重定向至未知域名",
                !Updater.IsAllowedRedirect(new Uri("https://evil.example/SP2Chinese-Setup.exe"), true));
            Check("正式版高于同号预发布版",
                UpdatePolicy.TryCompareVersions("1.9.4", "1.9.4-beta", out int c1) && c1 > 0);
            Check("拒绝双 v 前缀版本号",
                !UpdatePolicy.TryCompareVersions("vv1.9.4", "1.9.4", out _));
            Check("预发布版按 SemVer 排序",
                UpdatePolicy.TryCompareVersions("1.9.4-alpha", "1.9.4-beta", out int c2) && c2 < 0);
            Check("支持四段以上版本比较",
                UpdatePolicy.TryCompareVersions("1.9.4.1", "1.9.4", out int c3) && c3 > 0);
            Check("非法版本号返回 false",
                !UpdatePolicy.TryCompareVersions("garbage", "1.9.4", out _));
            string escaped = Updater.JoinArguments(new[] { "--path", @"D:\Steam Library\SP2\" });
            Check("转义含空格与末尾反斜杠参数",
                escaped == "--path \"D:\\Steam Library\\SP2\\\\\"", escaped);

            // 真实演练 RunReplaceSelf 越权拦截、超时中止与合法同路径替换。
            string simDir = Path.Combine(Path.GetTempPath(), "sp2rself-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(simDir);
            try
            {
                string errLog = Path.Combine(simDir, "err.log");

                string otherExe = Path.Combine(simDir, "notepad-fake.exe");
                File.WriteAllText(otherExe, "THIRD-PARTY-EXE");
                int rcOther = Updater.RunReplaceSelf(otherExe, "2147483646", "1.9.4", errLog,
                    waitTimeoutMs: 300, showUiOnError: false, launchFinal: false, requireTempSelf: false);
                Check("拒绝覆盖非本项目命名 EXE", rcOther == 1 && File.ReadAllText(otherExe) == "THIRD-PARTY-EXE");

                string fakeNamed = Path.Combine(simDir, "SP2Chinese-Setup-fake.exe");
                File.WriteAllText(fakeNamed, "NOT-A-PE-BINARY");
                int rcFake = Updater.RunReplaceSelf(fakeNamed, "2147483646", "1.9.4", errLog,
                    waitTimeoutMs: 300, showUiOnError: false, launchFinal: false, requireTempSelf: false);
                Check("拒绝覆盖非本项目 PE 的同名文件", rcFake == 1 && File.ReadAllText(fakeNamed) == "NOT-A-PE-BINARY");

                string sysTarget = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SP2Chinese-Setup.exe");
                int rcSys = Updater.RunReplaceSelf(sysTarget, "2147483646", "1.9.4", errLog,
                    waitTimeoutMs: 300, showUiOnError: false, launchFinal: false, requireTempSelf: false);
                Check("拒绝写入系统目录路径", rcSys == 1);

                // 硬链接防绕过：即使硬链接指向合法安装器 PE，也必须因 NumberOfLinks > 1 被拒绝。
                string hardOrigin = Path.Combine(simDir, "origin-installer.exe");
                string hardLink = Path.Combine(simDir, "SP2Chinese-Setup-hard.exe");
                File.Copy(Updater.SelfExePath, hardOrigin, true);
                if (CreateHardLinkW(hardLink, hardOrigin, IntPtr.Zero))
                {
                    int rcHard = Updater.RunReplaceSelf(hardLink, "2147483646", "1.9.4", errLog,
                        waitTimeoutMs: 300, showUiOnError: false, launchFinal: false, requireTempSelf: false);
                    Check("拒绝覆盖带 NTFS 硬链接的目标 EXE", rcHard == 1);
                }

                string targetExe = Path.Combine(simDir, "SP2Chinese-Setup.exe");
                File.Copy(Updater.SelfExePath, targetExe, true);
                long origLen = new FileInfo(targetExe).Length;

                string currentPid = System.Diagnostics.Process.GetCurrentProcess().Id.ToString();
                int rcRunning = Updater.RunReplaceSelf(targetExe, currentPid, "1.9.4", errLog,
                    waitTimeoutMs: 300, showUiOnError: false, launchFinal: false, requireTempSelf: false);
                Check("旧进程未退出时 RunReplaceSelf 安全中止", rcRunning == 1);
                Check("中止后原安装器完好无损", new FileInfo(targetExe).Length == origLen);

                int rcOk = Updater.RunReplaceSelf(targetExe, "2147483646", "1.9.4", errLog,
                    waitTimeoutMs: 300, showUiOnError: false, launchFinal: false, requireTempSelf: false);
                Check("旧进程退出后同路径替换成功", rcOk == 0);
                Check("替换后不再残留 .bak-*", Directory.GetFiles(simDir, "*.bak-*").Length == 0);
                Check("替换后目标大小与当前 exe 一致",
                    new FileInfo(targetExe).Length == new FileInfo(Updater.SelfExePath).Length);

                // 跨版本重命名升级：旧版 SP2Chinese-Setup-v1.9.7.exe 应平滑替换为 SP2Chinese-Setup-v1.9.8.exe 并清理旧文件。
                string oldVerExe = Path.Combine(simDir, "SP2Chinese-Setup-v1.9.7.exe");
                string newVerExe = Path.Combine(simDir, "SP2Chinese-Setup-v1.9.8.exe");
                File.Copy(Updater.SelfExePath, oldVerExe, true);
                int rcRename = Updater.RunReplaceSelf(oldVerExe, "2147483646", "1.9.8", errLog,
                    waitTimeoutMs: 300, showUiOnError: false, launchFinal: false, requireTempSelf: false);
                Check("跨版本重命名替换成功", rcRename == 0 && File.Exists(newVerExe) && !File.Exists(oldVerExe));

                // 原文件被锁导致移动失败时，即使同目录存在陈旧 .bak-selfupdate，也不得误删或覆盖原安装器。
                string lockedExe = Path.Combine(simDir, "SP2Chinese-Setup-locked.exe");
                string staleBak = lockedExe + ".bak-selfupdate";
                File.Copy(Updater.SelfExePath, lockedExe, true);
                File.WriteAllText(staleBak, "STALE-BACKUP");
                using (new FileStream(lockedExe, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    int rcLocked = Updater.RunReplaceSelf(lockedExe, "2147483646", "1.9.8", errLog,
                        waitTimeoutMs: 300, showUiOnError: false, launchFinal: false, requireTempSelf: false);
                    Check("目标被占用失败时原文件保持完好且不被陈旧备份覆盖",
                        rcLocked == 1 && new FileInfo(lockedExe).Length == new FileInfo(Updater.SelfExePath).Length);
                }

                // 验证并发自替换互斥锁：在另一线程持有锁时，后发调用必须立即返回且不触碰目标文件。
                using (var acquired = new System.Threading.ManualResetEventSlim(false))
                using (var release = new System.Threading.ManualResetEventSlim(false))
                {
                    bool holderLocked = false;
                    var t = new System.Threading.Thread(() =>
                    {
                        using (var holder = new System.Threading.Mutex(true, Updater.ReplaceSelfMutexName, out bool gotLock))
                        {
                            holderLocked = gotLock;
                            acquired.Set();
                            if (gotLock)
                            {
                                release.Wait(5000);
                                try { holder.ReleaseMutex(); } catch { }
                            }
                        }
                    });
                    t.IsBackground = true;
                    t.Start();
                    acquired.Wait(5000);
                    try
                    {
                        if (holderLocked)
                        {
                            // 若未触发互斥拦截，传入不存在的假路径将返回 1；被互斥锁拦截则直接返回 0。
                            int rcDup = Updater.RunReplaceSelf(Path.Combine(simDir, "not-exist.exe"),
                                "2147483646", "1.9.4", errLog,
                                waitTimeoutMs: 300, showUiOnError: false, launchFinal: false,
                                requireTempSelf: false, useSingleInstanceMutex: true);
                            Check("并发自替换被互斥锁拦截直接退出", rcDup == 0);
                        }
                    }
                    finally
                    {
                        release.Set();
                        t.Join(5000);
                    }
                }

            }
            finally { SafeDelete(simDir); }
        }

        private static string NewFakeGame()
        {
            string root = Path.Combine(Path.GetTempPath(),
                "sp2selftest-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(Path.Combine(root, "SimplePlanes 2_Data"));
            File.WriteAllText(Path.Combine(root, "SimplePlanes 2.exe"), "stub");
            return root;
        }

        private static Manifest LoadManifest()
        {
            Assembly asm = Assembly.GetExecutingAssembly();
            foreach (string n in asm.GetManifestResourceNames())
                if (n.EndsWith("manifest.json", StringComparison.OrdinalIgnoreCase))
                    using (Stream s = asm.GetManifestResourceStream(n))
                    using (var r = new StreamReader(s, System.Text.Encoding.UTF8, true))
                        return Manifest.Parse(r.ReadToEnd());
            throw new InvalidOperationException("缺少内嵌 manifest");
        }

        /// <summary>验证内嵌 manifest 的签名，顺带覆盖 ManifestSignature 的真实路径。</summary>
        private static void TestEmbeddedSignature()
        {
            Line("");
            Line("-- 内嵌 manifest 签名 --");
            try
            {
                Assembly asm = Assembly.GetExecutingAssembly();
                byte[] raw = null;
                string sig = null;
                foreach (string n in asm.GetManifestResourceNames())
                {
                    if (n.EndsWith("manifest.json.sig", StringComparison.OrdinalIgnoreCase))
                    {
                        using (Stream s = asm.GetManifestResourceStream(n))
                        using (var r = new StreamReader(s, System.Text.Encoding.UTF8, true))
                            sig = r.ReadToEnd();
                    }
                    else if (n.EndsWith("manifest.json", StringComparison.OrdinalIgnoreCase))
                    {
                        using (Stream s = asm.GetManifestResourceStream(n))
                        using (var ms = new MemoryStream())
                        {
                            s.CopyTo(ms);
                            raw = ms.ToArray();
                        }
                    }
                }
                if (raw == null || string.IsNullOrEmpty(sig == null ? null : sig.Trim()))
                {
                    Line("  [SKIP] 构建机未提供私钥，内嵌 manifest 未签名");
                    return;
                }
                Check("签名有效", ManifestSignature.Verify(raw, sig));
                byte[] tampered = (byte[])raw.Clone();
                tampered[tampered.Length / 2] ^= 0x20;
                Check("篡改被拒绝", !ManifestSignature.Verify(tampered, sig));
            }
            catch (Exception ex)
            {
                Check("签名自测执行失败", false, ex.Message);
            }
        }

        private static void Check(string name, bool ok, string detail = null)
        {
            Line("  [" + (ok ? "PASS" : "FAIL") + "] " + name + (string.IsNullOrEmpty(detail) ? "" : "  (" + detail + ")"));
            if (!ok) _failed++;
        }

        private static void Line(string s) { Out.Add(s); }

        private static void SafeDelete(string dir)
        {
            for (int i = 0; i < 3; i++)
            {
                try { Directory.Delete(dir, true); return; }
                catch { System.Threading.Thread.Sleep(100); }
            }
        }
    }
}
