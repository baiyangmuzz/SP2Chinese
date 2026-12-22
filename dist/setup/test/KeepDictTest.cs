using System;
using System.IO;
using SP2Chinese.Setup;

internal static class KeepDictTest
{
    private static int _failed;

    private static int Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        if (args.Length < 3)
        {
            Console.WriteLine("用法: KeepDictTest <旧payload.zip> <旧manifest> <新词库文件>");
            return 2;
        }

        string oldZip = args[0], oldManifest = args[1], newDict = args[2];
        Manifest m = Manifest.Load(oldManifest);
        Payload p = Payload.OpenFromFile(oldZip);

        Console.WriteLine("=== 场景：旧包 + 机器上已有更新词库 ===");
        Console.WriteLine("旧包声明: build " + m.DictBuild + ", dict " + m.DictSha256.Substring(0, 12));
        string newDictSha = Payload.Sha256OfFile(newDict);
        Console.WriteLine("本地新词库: " + newDictSha.Substring(0, 12) + " (" + new FileInfo(newDict).Length + " 字节)");
        Console.WriteLine();

        string game = Path.Combine(Path.GetTempPath(), "sp2keep-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        Directory.CreateDirectory(Path.Combine(game, "SimplePlanes 2_Data"));
        File.WriteAllText(Path.Combine(game, "SimplePlanes 2.exe"), "stub");

        try
        {
            string pluginDir = Path.Combine(game, "BepInEx/plugins/SP2Chinese");
            Directory.CreateDirectory(pluginDir);
            File.Copy(newDict, Path.Combine(pluginDir, "dictionary_zh_cn.tsv"), true);
            File.WriteAllText(Path.Combine(pluginDir, "dict.build"),
                (m.DictBuild + 100000).ToString() + "\n");
            File.WriteAllText(Path.Combine(pluginDir, "SP2Chinese.dll"), "OLD-DLL-PLACEHOLDER");

            Console.WriteLine("-- 用旧包安装（应保留较新词库，不报校验失败）--");
            var inst = new Installer(p, m, (x, s) => { }, s => Console.WriteLine("   " + s));
            var online = new DictionaryUpdate(File.ReadAllBytes(newDict), m.DictBuild + 1, newDictSha);
            Installer.Outcome o = inst.Install(game, online);

            Check("安装成功", o.Success, o.Message);
            Check("标记了保留本地词库", o.KeptLocalDict);

            string dict = Path.Combine(pluginDir, "dictionary_zh_cn.tsv");
            Check("词库仍然存在", File.Exists(dict));
            if (File.Exists(dict))
            {
                string sha = Payload.Sha256OfFile(dict);
                Check("保留的是较新的本地词库", sha == newDictSha, sha.Substring(0, 12));
            }

            string bp = Path.Combine(pluginDir, "dict.build");
            Check("构建号文件存在", File.Exists(bp));
            if (File.Exists(bp))
            {
                string txt = File.ReadAllText(bp).Trim();
                Check("dict.build 跟随本地较大值", txt == (m.DictBuild + 100000).ToString(), txt);
            }

            string dll = Path.Combine(pluginDir, "SP2Chinese.dll");
            Check("插件 DLL 已更新", Payload.Sha256OfFile(dll) == m.Files[Installer.DllRel].Sha256);
            File.WriteAllText(bp, "1\n");
            Check("较新在线词库与构建号一起安装", inst.Install(game, online).Success &&
                Installer.ReadBuildFile(pluginDir) == online.Build && Payload.Sha256OfFile(dict) == online.Sha256);
            var corrupt = new DictionaryUpdate(new byte[] { 0 }, online.Build + 1, online.Sha256);
            Check("在线词库校验失败保留已安装版本", !inst.Install(game, corrupt).Success &&
                Installer.ReadBuildFile(pluginDir) == online.Build && Payload.Sha256OfFile(dict) == online.Sha256);
        }
        finally
        {
            try { Directory.Delete(game, true); } catch { }
        }

        Console.WriteLine();
        Console.WriteLine(_failed == 0 ? "RESULT: ALL PASSED" : "RESULT: " + _failed + " FAILED");
        return _failed == 0 ? 0 : 1;
    }

    private static void Check(string name, bool ok, string detail = null)
    {
        Console.WriteLine("  [" + (ok ? "PASS" : "FAIL") + "] " + name +
                          (string.IsNullOrEmpty(detail) ? "" : "  (" + detail + ")"));
        if (!ok) _failed++;
    }
}
