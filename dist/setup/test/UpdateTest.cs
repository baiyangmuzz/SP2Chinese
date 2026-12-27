using System;
using System.IO;
using SP2Chinese;
using SP2Chinese.Setup;

internal static class UpdateTest
{
    private static int _failed;

    private static int Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Console.WriteLine("=== 检查更新 · 离线测试 ===");
        Console.WriteLine();

        string dir = Path.Combine(Path.GetTempPath(), "sp2upd-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        Directory.CreateDirectory(dir);

        try
        {
            Check("预发布版本顺序", UpdatePolicy.IsNewer("1.9.6-beta.10", "1.9.6-beta.2"));
            Check("拒绝双 v 前缀版本", !UpdatePolicy.TryCompareVersions("vv1.9.6", "1.9.6", out _));
            Check("禁止非默认端口白名单 URL", !Updater.IsAllowed("https://gitee.com:8443/baiyangmuzz/sp2-chinese/raw/master/manifest.json"));
            Check("允许 Gitee raw 签名重定向", Updater.IsAllowedRedirect(new Uri("https://raw.giteeusercontent.com/baiyangmuzz/sp2-chinese/raw/master/manifest.json?signature=1"), false));
            Check("拒绝任意域名重定向", !Updater.IsAllowedRedirect(new Uri("https://evil.example/manifest.json"), false));
            Check("拒绝 HTTP 重定向降级", !Updater.IsAllowedRedirect(new Uri("http://gitee.com/baiyangmuzz/sp2-chinese/raw/master/manifest.json"), false));
            Check("新版插件对应词库暂缓更新", UpdatePolicy.DictionaryUnavailableReason("2.0", "1.9", 3, 2, "a", "b") != null);
            Check("禁止词库降级", UpdatePolicy.DictionaryUnavailableReason("1.9", "1.9", 2, 3, "a", "b") != null);
            Check("同版本新词库可用", UpdatePolicy.DictionaryUnavailableReason("1.9", "1.9", 3, 2, "a", "b") == null);
            TestNewer(dir);
            TestSame(dir);
            TestOlder(dir);
            TestMalformedVersion(dir);
            TestUnreachable(dir);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }

        Console.WriteLine();
        Console.WriteLine(_failed == 0 ? "RESULT: ALL PASSED" : "RESULT: " + _failed + " FAILED");
        return _failed == 0 ? 0 : 1;
    }

    private static void TestNewer(string dir)
    {
        Console.WriteLine("-- 分支 1：线上有更新的插件版本 --");
        string mf = WriteManifest(dir, "1.6.4", 202611150000);
        Updater.RemoteVersion r = Updater.CheckVersionAsync("1.6.3", ToUrl(mf)).GetAwaiter().GetResult();

        Check("联网成功", r.Online);
        Check("读到线上版本 1.6.4", r.ModVersion == "1.6.4", r.ModVersion);
        Check("提示有新版本", r.Message.Contains("新版"), r.Message);
        Check("包含 Releases 链接", !string.IsNullOrEmpty(r.ReleaseUrl));
    }

    private static void TestSame(string dir)
    {
        Console.WriteLine();
        Console.WriteLine("-- 分支 2：版本相同 --");
        string mf = WriteManifest(dir, "1.6.3", 202611080911);
        Updater.RemoteVersion r = Updater.CheckVersionAsync("1.6.3", ToUrl(mf)).GetAwaiter().GetResult();

        Check("联网成功", r.Online);
        Check("提示已是最新", r.Message.Contains("已是最新"), r.Message);
    }

    private static void TestOlder(string dir)
    {
        Console.WriteLine();
        Console.WriteLine("-- 分支 3：线上版本反而更低（不能当成有更新）--");
        string mf = WriteManifest(dir, "1.6.2", 202611010000);
        Updater.RemoteVersion r = Updater.CheckVersionAsync("1.6.3", ToUrl(mf)).GetAwaiter().GetResult();

        Check("联网成功", r.Online);
        // 注意不能只用 Contains("新版") 判断：「已是最新版本」里也含「新版」二字。
        // 正确的判据是「新版本号出现在提示里」。
        Check("不提示有新版本", !r.Message.Contains("1.6.2"), r.Message);
        Check("提示已是最新", r.Message.Contains("已是最新"), r.Message);
    }

    private static void TestMalformedVersion(string dir)
    {
        Console.WriteLine();
        Console.WriteLine("-- 分支 3.5：畸形线上版本号（不能伪报已是最新）--");
        string mf = WriteManifest(dir, "garbage", 202611010000);
        Updater.RemoteVersion r = Updater.CheckVersionAsync("1.6.3", ToUrl(mf)).GetAwaiter().GetResult();

        Check("联网成功", r.Online);
        Check("不提示有新版本", !r.HasUpdate);
        Check("明确提示版本号格式异常", r.Message.Contains("异常"), r.Message);
    }

    private static void TestUnreachable(string dir)
    {
        Console.WriteLine();
        Console.WriteLine("-- 分支 4：拿不到 manifest --");
        string missing = Path.Combine(dir, "not-exist.json");
        Updater.RemoteVersion r = Updater.CheckVersionAsync("1.6.3", ToUrl(missing)).GetAwaiter().GetResult();

        Check("离线判定", !r.Online);
        Check("给出可读原因", !string.IsNullOrEmpty(r.Message), r.Message);
        Check("不误报有新版", !r.Message.Contains("新版"));
    }

    private static string WriteManifest(string dir, string version, long build)
    {
        string path = Path.Combine(dir, "manifest-" + version + ".json");
        string json =
            "{\"modVersion\":\"" + version + "\"," +
            "\"dictVersion\":\"32e94b7e9372\"," +
            "\"dictBuild\":" + build + "," +
            "\"dictRows\":10393," +
            "\"dictSha256\":\"32e94b7e9372f00ea1569bd4011271aaffc86368c07b43084da2a08179a5a853\"," +
            "\"files\":{}}";
        File.WriteAllText(path, json, new System.Text.UTF8Encoding(false));
        return path;
    }

    private static string ToUrl(string path)
    {
        return new Uri(path).AbsoluteUri;
    }

    private static void Check(string name, bool ok, string detail = null)
    {
        Console.WriteLine("  [" + (ok ? "PASS" : "FAIL") + "] " + name +
                          (string.IsNullOrEmpty(detail) ? "" : "  (" + detail + ")"));
        if (!ok) _failed++;
    }
}
