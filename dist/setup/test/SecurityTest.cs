using System;
using System.IO;
using System.IO.Compression;
using SP2Chinese.Setup;

internal static class SecurityTest
{
    private static int _failed;

    private static int Main()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        string tmp = Path.Combine(Path.GetTempPath(), "sp2sec-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        Directory.CreateDirectory(tmp);

        try
        {
            Console.WriteLine("=== 1. 恶意 payload 必须被拒绝 ===");

            string evilZip = Path.Combine(tmp, "evil.zip");
            using (var fs = File.Create(evilZip))
            using (var z = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                WriteEntry(z, "BepInEx/plugins/SP2Chinese/SP2Chinese.dll", "MZ-fake");
                WriteEntry(z, "BepInEx/plugins/SP2Chinese/dictionary_zh_cn.tsv", "k\tv\n");

                WriteEntry(z, "../../escaped.txt", "should never be written");
            }

            string game = Path.Combine(tmp, "game");
            Directory.CreateDirectory(game);
            File.WriteAllText(Path.Combine(game, "SimplePlanes 2.exe"), "stub");

            var payload = Payload.OpenFromFile(evilZip);
            bool rejected = false;
            string msg = "";
            try
            {
                var m = Manifest.Parse(MakeManifestJson());
                var inst = new Installer(payload, m, (x, s) => { }, s => { });
                var outcome = inst.Install(game);
                rejected = !outcome.Success;
                msg = outcome.Message;
            }
            catch (Exception ex)
            {
                rejected = true;
                msg = ex.Message;
            }

            Check("含 ../ 的包被拒绝", rejected && msg.Contains("上级目录"), msg);

            string escaped = Path.Combine(tmp, "escaped.txt");
            Check("没有文件被写到游戏目录外", !File.Exists(escaped));

            Console.WriteLine();
            Console.WriteLine("=== 2. 正常包仍然能装 ===");
            string okZip = Path.Combine(tmp, "ok.zip");
            using (var fs = File.Create(okZip))
            using (var z = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                WriteEntry(z, "BepInEx/plugins/SP2Chinese/SP2Chinese.dll", "MZ-fake");
                WriteEntry(z, "BepInEx/plugins/SP2Chinese/dictionary_zh_cn.tsv", "k\tv\n");
                WriteEntry(z, "BepInEx/plugins/SP2Chinese/THIRD-PARTY-NOTICES.md", "notice\n");
                WriteEntry(z, "winhttp.dll", "loader");
                WriteEntry(z, "BepInEx/core/BepInEx.dll", "core");
                WriteEntry(z, "BepInEx/plugins/SP2Chinese/dict.build", "202611140000\n");
                WriteEntry(z, "BepInEx/plugins/SP2Chinese/LICENSE-LGPL-2.1.txt", "lgpl\n");
            }
            var p2 = Payload.OpenFromFile(okZip);
            var m2 = Manifest.Parse(MakeManifestJson());
            var inst2 = new Installer(p2, m2, (x, s) => { }, s => { });
            string loader = Path.Combine(game, "winhttp.dll");
            string plugin = Path.Combine(game, "BepInEx/plugins/SP2Chinese");
            string original = Path.Combine(plugin, "original.txt");
            Directory.CreateDirectory(plugin);
            File.WriteAllText(original, "keep");
            File.WriteAllText(loader, "foreign");
            Check("冲突加载器阻止安装", !inst2.Install(game).Success && File.ReadAllText(loader) == "foreign");
            File.Delete(loader);
            var failing = new Installer(p2, m2, (percent, status) =>
            {
                if (percent == 95) throw new IOException("模拟提交后失败");
            }, null);
            Check("安装失败恢复整个插件目录", !failing.Install(game).Success && File.ReadAllText(original) == "keep");
            Check("撤销新增运行库", !File.Exists(loader) && !File.Exists(Path.Combine(game, "BepInEx/core/BepInEx.dll")));
            File.WriteAllText(loader, "loader");
            Check("失败保留原有相同文件", !failing.Install(game).Success && File.ReadAllText(loader) == "loader");
            var o2 = inst2.Install(game);
            Check("正常包安装成功", o2.Success, o2.Message);
            Check("插件目录已创建",
                Directory.Exists(Path.Combine(game, "BepInEx", "plugins", "SP2Chinese")));

            Console.WriteLine();
            Console.WriteLine("=== 3. 目录联接（ReparsePoint）防护与安全删除 ===");
            string outside = Path.Combine(tmp, "outside-secret");
            Directory.CreateDirectory(outside);
            string secretFile = Path.Combine(outside, "keep.txt");
            File.WriteAllText(secretFile, "DO-NOT-DELETE");

            string juncGame = Path.Combine(tmp, "junc-game");
            Directory.CreateDirectory(Path.Combine(juncGame, "BepInEx", "plugins"));
            string juncPlugin = Path.Combine(juncGame, "BepInEx", "plugins", "SP2Chinese");
            var mk = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c mklink /J \"" + juncPlugin + "\" \"" + outside + "\"",
                CreateNoWindow = true,
                UseShellExecute = false
            });
            mk.WaitForExit(5000);
            if (Directory.Exists(juncPlugin))
            {
                var jOut = inst2.Install(juncGame);
                Check("插件目录为目录联接时拒绝安装", !jOut.Success);
                Check("目录联接目标文件完好无损", File.Exists(secretFile) && File.ReadAllText(secretFile) == "DO-NOT-DELETE");
                PathSafety.SafeDeleteDirectory(juncGame);
                Check("SafeDeleteDirectory 拆除联接但不删目标目录内容", File.Exists(secretFile) && File.ReadAllText(secretFile) == "DO-NOT-DELETE");
            }

            Console.WriteLine();
            Console.WriteLine("=== 4. 磁盘检查方法存在（无法在测试中真的塞满盘）===");
            var mi = typeof(Installer).GetMethod("EnsureFreeSpace",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            Check("EnsureFreeSpace 已实现", mi != null);
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }

        Console.WriteLine();
        Console.WriteLine(_failed == 0 ? "RESULT: ALL PASSED" : "RESULT: " + _failed + " FAILED");
        return _failed == 0 ? 0 : 1;
    }

    private static void WriteEntry(ZipArchive z, string name, string content)
    {
        var e = z.CreateEntry(name);
        using (var w = new StreamWriter(e.Open(), new System.Text.UTF8Encoding(false)))
            w.Write(content);
    }

    private static string MakeManifestJson()
    {
        return @"{
  ""modVersion"": ""1.7.0"",
  ""dictVersion"": ""aaaaaaaaaaaa"",
  ""dictBuild"": 202611140000,
  ""dictRows"": 1,
  ""dictSha256"": ""aaaa"",
  ""files"": {
    ""BepInEx/plugins/SP2Chinese/dict.build"": { ""sha256"": ""19e59ca1e0ae07e19e8673b50d1802056159c81b927b1bb12c78d25924202ad8"", ""size"": 13 },
    ""BepInEx/core/BepInEx.dll"": { ""sha256"": ""0d45f5fd462b8c70bffb10021ac1bcff3f58f29b1faf7568595095427d42812c"", ""size"": 4 },
    ""winhttp.dll"": { ""sha256"": ""d47712cceb4c780603026e6325221c1bcff90679ebc076baa51c71ebe796717c"", ""size"": 6 },
    ""BepInEx/plugins/SP2Chinese/SP2Chinese.dll"": { ""sha256"": ""b4dfa38ae2092c22ca85b26cf3dd4d54b50682562e2ce3e617b4bac2c8cd9dd4"", ""size"": 7 },
    ""BepInEx/plugins/SP2Chinese/dictionary_zh_cn.tsv"": { ""sha256"": ""44164c6583de4f96a1f8d0906f7444e315fb15d5ef23b472285e5754e726f744"", ""size"": 4 },
    ""BepInEx/plugins/SP2Chinese/THIRD-PARTY-NOTICES.md"": { ""sha256"": ""5de37b4c620461f2b695f1cf6b8ee36e7d025da8334a3693c4ed9aa48a5c7d6a"", ""size"": 7 },
    ""BepInEx/plugins/SP2Chinese/LICENSE-LGPL-2.1.txt"": { ""sha256"": ""d2cc37fe4deacf4a02f18ba32983cf3ced33ee682bed88c63b90036a57687cd4"", ""size"": 5 }
  }
}";
    }

    private static void Check(string name, bool ok, string detail = null)
    {
        Console.WriteLine("  [" + (ok ? "PASS" : "FAIL") + "] " + name +
                          (string.IsNullOrEmpty(detail) ? "" : "  (" + detail + ")"));
        if (!ok) _failed++;
    }
}
