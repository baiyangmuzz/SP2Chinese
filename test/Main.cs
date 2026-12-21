using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using SP2Chinese;

internal static class Program
{
    private static int Main(string[] args)
    {
        var dict = args.Length > 0 ? args[0] : throw new ArgumentException("dict path required");
        var probe = args.Length > 1 ? args[1] : null;
        var log = Path.Combine(Path.GetTempPath(), "sp2zh_miss.txt");
        if (File.Exists(log)) File.Delete(log);

        _benchDict = dict;
        var t = new Translator(dict, log);
        Console.OutputEncoding = Encoding.UTF8;
        Console.WriteLine("entries: " + t.Count);

        if (probe == "--manifest")
        {
            var json = File.ReadAllText(args[2]);
            var m = MiniJson.Parse(json);
            Console.WriteLine("parse: " + (m != null ? "OK" : "FAILED"));
            if (m == null) return 1;

            object v;
            Console.WriteLine("  modVersion  = " + (m.TryGet("modVersion", out v) ? v : "<none>"));
            Console.WriteLine("  dictVersion = " + (m.TryGet("dictVersion", out v) ? v : "<none>"));
            Console.WriteLine("  dictRows    = " + (m.TryGet("dictRows", out v) ? v : "<none>"));
            Console.WriteLine("  author      = " + (m.TryGet("author", out v) ? v : "<none>"));
            if (m.TryGet("update", out v) && v is MiniJson up && up.TryGet("dictionary", out var u))
                Console.WriteLine("  dict url    = " + u);

            // 回归断言：manifest.json 里的 dictBuild / dictRows 是 JSON 数字（无引号）。
            // 早期 MiniJson 把数字解析成 double，而 Str()/Long() 用 `as string` 读取，
            // 导致 dictBuild 恒为 0、游戏内词库自更新被永久跳过。任何让数字字段
            // 重新变成不可读的改动都应让这里失败。
            long build = 0, rows = 0;
            if (m.TryGet("dictBuild", out v) && v != null)
                long.TryParse(Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture), out build);
            if (m.TryGet("dictRows", out v) && v != null)
                long.TryParse(Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture), out rows);
            Console.WriteLine("  dictBuild   = " + build);
            var ok = build > 0 && rows > 0;
            Console.WriteLine(ok ? "RESULT: manifest numeric fields OK"
                                 : "RESULT: FAILED - dictBuild/dictRows unreadable");
            return ok ? 0 : 1;
        }

        if (probe == "--format")
        {
            return FormatRegression(t, dict);
        }

        if (probe == "--sig")
        {
            if (args.Length < 4)
            {
                Console.WriteLine("usage: trtest <dict> --sig <manifest.json> <manifest.json.sig>");
                return 2;
            }
            var data = File.ReadAllBytes(args[2]);
            var sig = File.ReadAllText(args[3]);
            var good = ManifestSignature.Verify(data, sig);
            var tampered = (byte[])data.Clone();
            tampered[tampered.Length / 2] ^= 0x20;
            var bad = ManifestSignature.Verify(tampered, sig);
            var empty = ManifestSignature.Verify(data, null);
            Console.WriteLine("valid signature   : " + good);
            Console.WriteLine("tampered rejected : " + (!bad));
            Console.WriteLine("missing sig       : " + (!empty));
            var ok = good && !bad && !empty;
            Console.WriteLine(ok ? "RESULT: manifest signature OK"
                                 : "RESULT: FAILED - manifest signature check broken");
            return ok ? 0 : 1;
        }

        if (probe == "--diag")
        {
            Diag(t);
            return 0;
        }

        if (probe == "--bench")
        {
            Bench(t);
            return 0;
        }

        if (probe == "--context")
        {
            var cases = new[]
            {
                new[] { "Gas", "", "油门" },
                new[] { "Gas", "PartProperties", "油门" },
                new[] { "Gas", "Root/TexturePicker:TexturePickerScript", "小心毒气" },
                new[] { "Magnet", "", "磁铁" },
                new[] { "Magnet", "Root/TexturePicker:TexturePickerScript", "小心磁场" },
            };
            var fail = 0;
            foreach (var c in cases)
            {
                var got = string.IsNullOrEmpty(c[1]) ? t.Apply(c[0]) : t.Apply(c[0], () => c[1]);
                if (got != c[2])
                {
                    fail++;
                    Console.WriteLine("CTX FAIL [" + c[0] + " @ " + c[1] + "] expect=[" + c[2] + "] got=[" + got + "]");
                }
            }
            Console.WriteLine(fail == 0 ? "RESULT: context overrides OK" : "RESULT: FAILED - " + fail + " case(s)");
            return fail == 0 ? 0 : 1;
        }

        if (probe == null)
        {
            // sanity: dictionary round trip and placeholder audit
            var bad = 0;
            foreach (var line in File.ReadAllLines(dict))
            {
                var i = line.IndexOf('\t');
                if (i <= 0) continue;
                var key = Translator.Unescape(line.Substring(0, i));
                var val = Translator.Unescape(line.Substring(i + 1));
                var k = Args(key);
                var v = Args(val);
                if (k.Count != v.Count)
                {
                    if (bad < 40) Console.WriteLine("PLACEHOLDER MISMATCH: [" + key.Replace("\n", "\\n") + "] -> [" + val.Replace("\n", "\\n") + "]  " + string.Join(",", k) + " vs " + string.Join(",", v));
                    bad++;
                }
                if (t.Apply(key) != val && t.Apply(key) != key)
                {
                    if (bad < 40) Console.WriteLine("ROUNDTRIP FAIL: [" + key.Replace("\n", "\\n") + "] => [" + t.Apply(key).Replace("\n", "\\n") + "]");
                    bad++;
                }
            }
            Console.WriteLine("problems: " + bad);
            return 0;
        }

        var lines = File.ReadAllLines(probe);
        var hit = 0;
        foreach (var raw in lines)
        {
            var text = raw.Replace("\\r", "\r").Replace("\\n", "\n");
            var res = t.Apply(text);
            var ok = res != text;
            if (ok) hit++;
            Console.WriteLine((ok ? "HIT  " : "MISS ") + Quote(raw) + (ok ? "  =>  " + Quote(res.Replace("\n", "\\n")) : ""));
        }
        Console.WriteLine("hit " + hit + "/" + lines.Length);
        return 0;
    }

    private static List<string> Args(string s)
    {
        var res = new List<string>();
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] != '{') continue;
            var j = s.IndexOf('}', i);
            if (j < 0) continue;
            var inner = s.Substring(i + 1, j - i - 1);
            var colon = inner.IndexOf(':');
            var name = colon >= 0 ? inner.Substring(0, colon) : inner;
            res.Add(name);
            i = j;
        }
        return res;
    }

    private static string Quote(string s)
    {
        return s.Replace("\r", "\\r").Replace("\n", "\\n");
    }

    // Matches {2:F0} / {0,9} / {Name} / {0} in dictionary keys.
    private static readonly System.Text.RegularExpressions.Regex FmtTok =
        new System.Text.RegularExpressions.Regex(
            @"\{(?:\d+(?:,-?\d+)?(?::[^}]*)?|[A-Za-z_][A-Za-z0-9_]*)\}");

    /// <summary>
    /// Regression for the format-template fallback: keys whose rendered form MaskNumbers can
    /// never reproduce (non-zero indices, format specifiers, literal digits, named slots) must
    /// still translate. Generates a numeric runtime string for each such key and asserts a HIT.
    /// </summary>
    private static int FormatRegression(Translator t, string dict)
    {
        Console.WriteLine("indexed format templates: " + t.FormatTemplateCount);
        var rows = File.ReadAllLines(dict);
        var tested = 0;
        var miss = 0;
        var skipped = 0;
        foreach (var line in rows)
        {
            var i = line.IndexOf('\t');
            if (i <= 0) continue;
            var key = Translator.Unescape(line.Substring(0, i));
            var val = Translator.Unescape(line.Substring(i + 1));
            if (key == val || key.IndexOf("{*}", StringComparison.Ordinal) >= 0 ||
                key.IndexOf('[') >= 0) continue;   // handled by the wildcard / shortcut paths
            var ms = FmtTok.Matches(key);
            if (ms.Count == 0) continue;
            var fixedText = FmtTok.Replace(key, "");
            var plain = true;
            for (var c = 0; c < fixedText.Length; c++)
                if (char.IsDigit(fixedText[c])) { plain = false; break; }
            for (var m = 0; m < ms.Count && plain; m++)
                if (ms[m].Value != "{" + m + "}") plain = false;
            if (plain) continue;   // MaskNumbers path, not this fallback

            // A date/custom format renders text, not a bare number; those rows are verified by
            // the exact/shortcut paths instead.
            var hasTextFormat = false;
            foreach (System.Text.RegularExpressions.Match m in ms)
                if (m.Value.IndexOf(":yyyy", StringComparison.Ordinal) >= 0 ||
                    m.Value.IndexOf(":G", StringComparison.Ordinal) >= 0) hasTextFormat = true;
            if (hasTextFormat) { skipped++; continue; }

            // Rows whose only literal text is a single character ("{0:n0}d ") are deliberately
            // not indexed: one literal char is too weak an anchor to claim arbitrary text. They
            // also carry no real translation (the value is the key with the trailing space
            // trimmed), so skipping them cannot lose a translation.
            var anchor = 0;
            for (var c = 0; c < fixedText.Length; c++)
                if (!char.IsWhiteSpace(fixedText[c])) anchor++;
            if (anchor < 2) { skipped++; continue; }

            var runtime = FmtTok.Replace(key, delegate (System.Text.RegularExpressions.Match m)
            {
                var tok = m.Value;
                if (tok.IndexOf("P0", StringComparison.Ordinal) >= 0 ||
                    tok.IndexOf("P1", StringComparison.Ordinal) >= 0) return "50%";
                return "12.5";
            });
            tested++;
            var res = t.Apply(runtime);
            if (res == runtime)
            {
                miss++;
                if (miss <= 15) Console.WriteLine("MISS [" + runtime.Replace("\n", "\\n") + "]");
            }
        }
        Console.WriteLine("format probes: " + tested + ", miss " + miss + ", skipped " + skipped);

        // 运行时游戏先把 "point{2}" / "Mech{1}" 里的 {n} 替换成 "" 或 "s"，
        // 再由插件匹配。中文没有复数词尾，这些 "s" 必须被丢掉，否则会出现「机甲s」。
        var pluralCases = new[]
        {
            new[] { "3 Mechs Remaining", "剩余 3 机甲" },
            new[] { "1 Mech Remaining", "剩余 1 机甲" },
            new[] { "Player scored 3 points", "获得 3 分" },
            new[] { "Player scored 1 point", "获得 1 分" },
            new[] { "(3 frames)", "（3 帧）" },
            new[] { " and 3 other symmetric connections", "对称连接" },
        };
        var pluralMiss = 0;
        foreach (var c in pluralCases)
        {
            var res = t.Apply(c[0]);
            if (res.IndexOf(c[1], StringComparison.Ordinal) < 0 ||
                res.EndsWith("s", StringComparison.Ordinal) ||
                res.IndexOf("s" + c[1], StringComparison.Ordinal) >= 0)
            {
                pluralMiss++;
                Console.WriteLine("PLURAL MISS [" + c[0] + "] => [" + res + "]");
            }
        }
        Console.WriteLine("plural probes: " + pluralCases.Length + ", miss " + pluralMiss);

        // 回归：数值格式说明符（{0:n0} parts）不得吞普通英文句子；纯数字/符号直接短路保留。
        var guardCases = new[]
        {
            new[] { "1,234 parts", "1,234 个部件" },
            new[] { "F-16 custom parts", "F-16 custom parts" },
            new[] { "NovaTheFloof> and i have NO xml modded parts", "NovaTheFloof> and i have NO xml modded parts" },
            new[] { "248.3", "248.3" },
            new[] { "-12.5°", "-12.5°" },
            new[] { "19,995", "19,995" },
            new[] { "Tiger had a bad landing", "Tiger 着陆不太理想" },
            new[] { "Tiger was yeeted by Sunset", "Tiger 被 Sunset 直接甩飞出去" },
            new[] { "Peregrine was wrecked by 白杨_木", "Peregrine 被 白杨_木 击成残骸" },
            new[] { "白杨_木 had a bad landing", "白杨_木 着陆不太理想" },
            new[] { "Fox Three（主动弹发射）", "Fox Three（主动弹发射）" },
            new[] { "Target broke lock on 77 - ARH", "目标已摆脱 77 - ARH 的锁定" },
            new[] { "You unlocked the Babushka!\n4/48 Hidden Crafts", "已解锁 Babushka！\n隐藏载具 4/48" },
            new[] { "You unlocked the Zephyr Mk II!\n12/48 Hidden Crafts", "已解锁 Zephyr Mk II！\n隐藏载具 12/48" },
            new[] { "You unlocked the Babushka!", "已解锁 Babushka！" },
            new[] { "You unlocked the door and left", "You unlocked the door and left" },
            new[] { "Max Range", "最大长度" },
            new[] { "Start Range", "起始长度" },
            new[] { "Plume Tuning", "尾焰调校" },
            new[] { "Toggle Cutting Outlines", "切换切割轮廓" },
            new[] { "Show or hide outlines around cutting parts.", "显示或隐藏切割部件周围的轮廓。" },
            new[] { "Tail Mode: HeadingHold", "尾桨模式：航向保持" },
            new[] { "Tail Mode: Rate", "尾桨模式：角速率" },
            new[] { "Tail Mode: CustomMode", "尾桨模式：CustomMode" },
            new[] { "Fast Forward Disabled", "已关闭快进" },
            new[] { "Slow Motion Disabled", "已关闭慢动作" },
            new[] { "AIR-TO-AIR weapon selected", "已选择空对空武器" },
            new[] { "Part concealment set to: X-Ray (interactable)", "部件隐藏模式：透视（可交互）" },
            new[] { "Camera Mode: Rotation", "相机模式：旋转" },
            new[] { "Symmetry mode set to Radial3x", "对称模式已设为：径向 3 倍" },
            new[] { "Part Manipulation Mode: Rotation X-Axis", "部件操作模式：绕 X 轴旋转" },
            new[] { "Activity Unlocked: Alpine Race", "活动已解锁：Alpine Race" },
            new[] { "Location Discovered: Maywar", "已发现地点：Maywar" },
            new[] { "Caution: Engine 1 overspeeding (4500rpm)", "注意：Engine 1 超速（4500 转/分）" },
            new[] { "Engine 1 returned to safe RPM (3200rpm)", "Engine 1 已恢复安全转速（3200 转/分）" },
            new[] { "Differential #42 is not connected correctly and will not function properly.", "Differential #42 连接不正确，将无法正常工作。" },
            new[] { "Your Score: 1,250", "您的得分：1,250" },
            new[] { "MEM AVAIL: 4.2 GB", "可用内存：4.2 GB" },
            // TrySegment 防 {*} 注入：前一个捕获值含字面量 {*} 时不得干扰后续替换。
            new[] { "{*} was wrecked by Sunset", "{*} 被 Sunset 击成残骸" },
            // Unwrap 非对称首尾标签保护与正常配对标签保留。
            new[] { "<b>Fuel Tank</b>", "<b>油箱</b>" },
            new[] { "<b>Fuel Tank</b> and <b>Wing</b>", "<b>Fuel Tank</b> and <b>Wing</b>" },
            // 结构性漏译回归：投票踢出、机翼统计卡片、多人房间详情、部件 #ID 标题、展开后教程模板。
            new[] { "Null> The vote kick for player 'ZmHLOoveU' failed", "<color=#ffffff>系统></color> 踢出玩家「ZmHLOoveU」的投票未通过" },
            new[] { "The vote kick for player 'ZmHLOoveU' passed", "踢出玩家「ZmHLOoveU」的投票已通过" },
            new[]
            {
                "<line-height=0%><align=\"left\">Wingspan\r\n<line-height=100%><align=\"right\">3.5m\r\n<line-height=0%><align=\"left\">Wing Area\r\n<line-height=100%><align=\"right\">12.4m²\r\n<line-height=0%><align=\"left\">Section Count\r\n<line-height=100%><align=\"right\">3\r",
                "<line-height=0%><align=\"left\">翼展\n<line-height=100%><align=\"right\">3.5m\n<line-height=0%><align=\"left\">机翼面积\n<line-height=100%><align=\"right\">12.4m²\n<line-height=0%><align=\"left\">段数\n<line-height=100%><align=\"right\">3"
            },
            new[]
            {
                "Game Version: 0.7.10.102\nPeacefulMode: True\n\nWelcome to my server!",
                "游戏版本：0.7.10.102\n和平模式：开启\n\nWelcome to my server!"
            },
            new[] { "Body  <color=#ffffff50><size=90%>#444", "Body  <color=#ffffff50><size=90%>#444" },
            new[] { "Fuel Tank  <color=#ffffff50><size=90%>#66", "Fuel Tank  <color=#ffffff50><size=90%>#66" },
            new[]
            {
                "Body  <color=#ffffff50><size=90%>#444</color><size=100%> - Fuel Tank",
                "Body  <color=#ffffff50><size=90%>#444</color><size=100%> - 油箱"
            },
            new[]
            {
                "We want this part mirrored. Click the symmetry button to turn it on. Shortcut: 'Ctrl + M'",
                "我们希望这个部件镜像。点击对称按钮将其开启。快捷键：「Ctrl + M」"
            },
            new[]
            {
                "You can also zoom in and out with the mouse wheel. Go ahead and try it out.",
                "您也可以用鼠标滚轮缩放。试试看。"
            },
        };
        var guardMiss = 0;
        foreach (var c in guardCases)
        {
            var res = t.Apply(c[0]);
            if (res != c[1])
            {
                guardMiss++;
                Console.WriteLine("GUARD MISS [" + c[0] + "] => [" + res + "] (want [" + c[1] + "])");
            }
        }
        // 回归：IndexFormatRow 重复槽位（{0} ... {0} ... {1}）的捕获组索引不得错位。
        var dupSlotDict = Path.Combine(Path.GetTempPath(), "sp2zh_dupslot_test.tsv");
        try
        {
            File.WriteAllText(dupSlotDict,
                "Range {0:F0} to {0:F0} meters for {1}\t距离 {0} 至 {0} 米，目标 {1}\n",
                new UTF8Encoding(false));
            var dt = new Translator(dupSlotDict, null);
            var got = dt.Apply("Range 10 to 10 meters for Alpha");
            if (got != "距离 10 至 10 米，目标 Alpha")
            {
                guardMiss++;
                Console.WriteLine("DUP SLOT MISS => [" + got + "]");
            }
        }
        finally
        {
            try { if (File.Exists(dupSlotDict)) File.Delete(dupSlotDict); } catch { }
        }
        Console.WriteLine("guard probes: " + (guardCases.Length + 1) + ", miss " + guardMiss);

        var ok = t.FormatTemplateCount > 0 && miss == 0 && pluralMiss == 0 && guardMiss == 0;
        Console.WriteLine(ok ? "RESULT: format templates OK"
                             : "RESULT: FAILED - " + miss + " format row(s) never match, " +
                               pluralMiss + " plural probe(s) failed, " + guardMiss + " guard probe(s) failed");
        return ok ? 0 : 1;
    }

    /// <summary>
    /// Cold pass = first sighting of each string (regex pipeline).
    /// Hot pass = the steady state the game actually runs in once memoization is in place.
    /// </summary>
    /// <summary>Dumps the private lookup tables so a silent indexing bug is visible.</summary>
    private static void Diag(Translator t)
    {
        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        foreach (var name in new[] { "_segmentIndex", "_shortcutIndex" })
        {
            var f = typeof(Translator).GetField(name, flags);
            if (f == null) { Console.WriteLine(name + ": FIELD MISSING"); continue; }
            var dict = f.GetValue(t) as System.Collections.IDictionary;
            if (dict == null) { Console.WriteLine(name + ": null"); continue; }
            Console.WriteLine(name + ": " + dict.Count + " bucket(s)");
            foreach (System.Collections.DictionaryEntry e in dict)
            {
                var list = e.Value as System.Collections.IEnumerable;
                Console.WriteLine("   '" + e.Key + "' bucket:");
                if (list == null) continue;
                foreach (var item in list)
                {
                    var tp = item.GetType();
                    var pre = tp.GetField("Prefix", flags);
                    var suf = tp.GetField("Suffix", flags);
                    var parts = tp.GetField("Parts", flags);
                    if (pre != null)
                        Console.WriteLine("      shortcut prefix=[" + pre.GetValue(item) + "] suffix=[" + suf.GetValue(item) + "]");
                    else if (parts != null)
                        Console.WriteLine("      segment parts=[" + string.Join(" || ", (string[])parts.GetValue(item)) + "]");
                }
            }
        }

        var probes = new[] { "Loaded 'Kicking Fish'", "Part damaged: Fuselage", "白杨木 tried to defy gravity and lost" };
        foreach (var p in probes)
            Console.WriteLine("APPLY [" + p + "] => [" + t.Apply(p) + "]");

        var ts = typeof(Translator).GetMethod("TrySegment", flags);
        var tc = typeof(Translator).GetMethod("TryShortcut", flags);
        if (ts != null)
            foreach (var p in probes)
                Console.WriteLine("  TrySegment[" + p + "] => [" + (ts.Invoke(t, new object[] { p }) ?? "<null>") + "]");
        if (tc != null)
            foreach (var p in probes)
                Console.WriteLine("  TryShortcut[" + p + "] => [" + (tc.Invoke(t, new object[] { p }) ?? "<null>") + "]");
    }

    private static void Bench(Translator t)
    {
        var staticText = new List<string>();
        foreach (var line in File.ReadAllLines(_benchDict))
        {
            var i = line.IndexOf('\t');
            if (i <= 0) continue;
            var v = line.Substring(i + 1).TrimEnd('\r', '\n');
            if (v.Length > 0 && v != line.Substring(0, i) && staticText.Count < 60)
                staticText.Add(line.Substring(0, i));
        }
        var dynamicText = new List<string>();
        for (var i = 0; i < 20; i++)
            dynamicText.Add(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "THR{0}", i * 137 % 100));
        dynamicText.Add("Wind Speed: 12mph");
        dynamicText.Add("Fuel: 87.5%");
        var missText = new List<string> { "zzz-untranslated-a", "zzz-untranslated-b" };

        var samples = new List<string>();
        samples.AddRange(staticText);
        samples.AddRange(dynamicText);
        samples.AddRange(missText);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        foreach (var s in samples) t.Apply(s);
        sw.Stop();
        Console.WriteLine("cold  : {0} strings in {1} ms  ({2:F1} us/string)",
            samples.Count, sw.Elapsed.TotalMilliseconds,
            sw.Elapsed.TotalMilliseconds * 1000 / samples.Count);

        const int rounds = 200;
        sw.Restart();
        for (var r = 0; r < rounds; r++)
            foreach (var s in samples) t.Apply(s);
        sw.Stop();
        var total = (long)samples.Count * rounds;
        Console.WriteLine("hot   : {0} calls in {1} ms  ({2:F3} us/string)",
            total, sw.Elapsed.TotalMilliseconds, sw.Elapsed.TotalMilliseconds * 1000 / total);
        Console.WriteLine("cache : hits={0} misses={1}", t.CacheHits, t.CacheMisses);
    }

    private static string _benchDict;
}
