using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using SP2Chinese;

internal static class Program
{
    private static int Main(string[] args)
    {
        var dict = args.Length > 0 ? args[0] : throw new ArgumentException("dict path required");
        var probe = args.Length > 1 ? args[1] : null;
        _benchDict = dict;
        var t = new Translator(dict, null);
        Console.OutputEncoding = new UTF8Encoding(false);
        if (probe == "--batch")
        {
            MachineIdentifiers.Load();
            var requests = JsonSerializer.Deserialize<string[][]>(Console.OpenStandardInput());
            var results = Array.ConvertAll(requests, request =>
                MachineIdentifiers.Contains(request[1])
                    ? t.ApplyContextOnly(request[1], () => request[0])
                    : t.Apply(request[1], () => request[0]));
            Console.WriteLine(JsonSerializer.Serialize(results));
            return 0;
        }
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
            return t.SegmentBuckets > 0 && t.ShortcutBuckets > 0 && t.FormatTemplateCount > 0 ? 0 : 1;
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
                new[] { "Gear", "Root/FlightUI", "起落架" },
                new[] { "Gear", "", "挡位" },
                new[] { "Pitch Range", "Root/PartProperties_GyroscopeData", "俯仰范围" },
                new[] { "Pitch Range", "Root/PartProperties_PropEngineAdvancedData", "桨距范围" },
                new[] { "Trim", "PartProperties_GaugeData", "饰边样式" },
                new[] { "Trim", "PartProperties_ControlSurfaceData", "配平" },
                new[] { "Power", "PartProperties_MagnetData", "磁力" },
                new[] { "Power", "PartProperties_CarEngineData", "发动机功率" },
                new[] { "Floor", "Root#autocomplete-value", "Floor（向下取整）" },
                new[] { "Floor", "PartList", "地板" },
                new[] { "Floor", "Root/CustomInputDialog", "Floor（向下取整）" },
                new[] { "Log", "VariableSettersDialog", "Log（对数）" },
                new[] { "Round", "CustomInputDialog", "Round（取最近整数）" },
                new[] { "Log", "Root#autocomplete-value", "Log（对数）" },
                new[] { "Log", "Root", "日志" },
                new[] { "Activate1", "Root#autocomplete-value", "Activate1（激活组 1）" },
                new[] { "Activate1", "CustomInputDialog", "Activate1" },
                new[] { "Speed", "PartProperties_WinchData", "收放速度" },
                new[] { "Speed", "PartProperties_PistonData", "伸缩速度" },
                new[] { "Color", "Root/PartProperties", "颜色" },
                new[] { "Color", "Root", "Color" },
                new[] { "Float", "Root/PartProperties", "烟羽浮升" },
                new[] { "Float", "Root/VariableOutputsDialog", "浮点数" },
                new[] { "Float", "Root", "Float" },
                new[] { "True", "SettingsDialog", "开启" },
                new[] { "True", "PartProperties", "是" },
                new[] { "True", "CustomInputDialog", "真" },
                new[] { "Zoom", "ControlSettingsDialogScript", "缩放视图" },
                new[] { "Infinitykg/m^2", "flyout-craft-properties", "不适用" },
                new[] { "Infinitykg/m^2", "", "Infinitykg/m^2" },
                new[] { "Run", "ControlSettingsDialogScript", "奔跑" },
                new[] { "Left Mouse Button", "", "鼠标左键" },
                new[] { "Right Mouse Button", "ControlSettingsDialogScript", "鼠标右键" },
                new[] { "Right Mouse Button", "", "鼠标右键" },
                new[] { "Mouse Button 3", "", "鼠标中键" },
                new[] { "Mouse Button 4", "FlightUI", "鼠标 4 键" },
                new[] { "Mouse Button 5", "", "鼠标 5 键" },
                new[] { "Mouse Wheel", "", "鼠标滚轮" },
                new[] { "Mouse Wheel Down", "Designer", "滚轮向下" },
                new[] { "Mouse Wheel Left", "", "滚轮向左" },
                new[] { "mousewheel+", "", "mousewheel+" },
                new[] { "MouseButton3", "", "MouseButton3" },
                new[] { "Keypad +", "", "小键盘 +" },
                new[] { "Run", "JFuselageShape", "纵延" },
                new[] { "Run", "Root", "运行" },
                new[] { "massScale", "OverloadPanel", "massScale（质量倍率）" },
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

        if (probe == "--reload") return ReloadRegression(t);
        if (probe == null)
        {
            int bad = 0, translated = 0, identity = 0, contexts = 0;
            var lineNo = 0;
            foreach (var rawLine in File.ReadLines(dict))
            {
                lineNo++;
                var line = lineNo == 1 ? rawLine.TrimStart('\uFEFF') : rawLine;
                if (line.Length == 0) continue;
                var tab = line.IndexOf('\t');
                if (tab <= 0 || tab == line.Length - 1 || tab != line.LastIndexOf('\t'))
                {
                    if (bad++ < 40) Console.WriteLine($"FAIL line {lineNo}: invalid TSV row");
                    continue;
                }
                var key = Translator.Unescape(line.Substring(0, tab));
                var expected = Translator.Unescape(line.Substring(tab + 1));
                string scope = null;
                if (key.StartsWith("@ctx:", StringComparison.Ordinal))
                {
                    var split = key.IndexOf("::", StringComparison.Ordinal);
                    scope = key.Substring(5, split - 5);
                    key = key.Substring(split + 2);
                    contexts++;
                }
                else if (key == expected) identity++;
                else translated++;

                var result = scope == null ? t.Apply(key) : t.Apply(key, () => scope);
                var sourceArgs = Args(key);
                var targetArgs = Args(expected);
                sourceArgs.Sort(StringComparer.Ordinal);
                targetArgs.Sort(StringComparer.Ordinal);
                if (result != expected || !System.Linq.Enumerable.SequenceEqual(sourceArgs, targetArgs))
                {
                    if (bad++ < 40) Console.WriteLine($"FAIL [{scope}] {Quote(key)} => {Quote(result)} expected {Quote(expected)}");
                }
            }
            Console.WriteLine($"translated: {translated}, identity: {identity}, contexts: {contexts}, problems: {bad}");
            return bad == 0 ? 0 : 1;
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
            var comma = inner.IndexOf(',');
            var cut = colon >= 0 && comma >= 0 ? Math.Min(colon, comma)
                    : (colon >= 0 ? colon : (comma >= 0 ? comma : inner.Length));
            res.Add(inner.Substring(0, cut));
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
            new[] { "3 Mechs Remaining", "剩余 3 台机甲" },
            new[] { "1 Mech Remaining", "剩余 1 台机甲" },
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
            new[] { "Toggle Cutting Outlines", "切换开孔轮廓" },
            new[] { "Show or hide outlines around cutting parts.", "显示或隐藏开孔部件的轮廓。" },
            new[] { "Tail Mode: HeadingHold", "尾桨模式：航向保持" },
            new[] { "Tail Mode: Rate", "尾桨模式：角速率" },
            new[] { "Tail Mode: CustomMode", "尾桨模式：CustomMode" },
            new[] { "Fast Forward Disabled", "已关闭快进" },
            new[] { "Slow Motion Disabled", "已关闭慢动作" },
            new[] { "AIR-TO-AIR weapon selected", "已选择空对空武器" },
            new[] { "Part concealment set to: X-Ray (interactable)", "部件隐藏模式：X 光（可交互）" },
            new[] { "Joe stole an orb from Ann!", "Joe 从 Ann 处偷走了一颗光球！" },
            new[] { "Joe stole 3 orbs from Ann!", "Joe 偷走了 3 颗光球，失主是 Ann！" },
            new[] { "You grabbed another orb! You have 3 orbs now!", "你又抓到了一颗光球！现在共有 3 颗！" },
            new[] { "You are too damaged to grab any more orbs", "载具受损严重，无法再抓取光球" },
            new[] { "The position of the shock. Purely cosmetic.", "减震器的安装位置。仅影响外观。" },
            new[] { "Disarm", "给武器上保险" },
            new[] { "More elevator authority", "增强升降舵效能" },
            new[] { "Pitch Angle", "俯仰角" },
            new[] { "PitchAngle", "桨距角" },
            new[] { "Selected Part Cost", "所选部件性能开销" },
            new[] { "Camera Mode: Rotation", "相机模式：旋转" },
            new[] { "Symmetry mode set to Radial3x", "对称模式已设为：径向 3 倍" },
            new[] { "Part Manipulation Mode: Rotation X-Axis", "部件操作模式：绕 X 轴旋转" },
            new[] { "Activity Unlocked: Alpine Race", "活动已解锁：Alpine Race" },
            new[] { "Location Discovered: Maywar", "已发现地点：Maywar" },
            new[] { "Caution: Engine 1 overspeeding (4500rpm)", "注意：Engine 1 超速（4500 转/分）" },
            new[] { "Engine 1 returned to safe RPM (3200rpm)", "Engine 1 已恢复安全转速（3200 转/分）" },
            new[] { "Differential #42 is not connected correctly and will not function properly.", "Differential #42 连接不正确，将无法正常工作。" },
            new[] { "Your Score: 1,250", "你的得分：1,250" },
            new[] { "Laser Target\n5.2km", "激光目标\n5.2 km" },
            new[] { "G\nE\nA\nR", "起\n落\n架" },
            new[] { "Laser Target\n5.2 km", "激光目标\n5.2 km" },
            new[] { "Laser Target\n5.2\u00a0km", "激光目标\n5.2 km" },
            new[] { "Laser Target\n<color=#ffffff>5.2km</color>", "激光目标\n<color=#ffffff>5.2 km</color>" },
            new[] { "Laser Target\n<b><color=#abcdef>12.3 km</color></b>", "激光目标\n<b><color=#abcdef>12.3 km</color></b>" },
            new[] { "Laser Target\n<color=red>5.2</color>km", "激光目标\n<color=red>5.2</color> km" },
            new[] { "Laser Target\n<b><color=orange>5.2</color></b>km", "激光目标\n<b><color=orange>5.2</color></b> km" },
            new[] { "<b>738</b> drag points", "<b>738</b> 阻力点" },
            new[] { "<b>738</b> drag points<br>", "<b>738</b> 阻力点" },
            new[] { "Laser Target\n15%km", "Laser Target\n15%km" },
            new[] { "Laser Target\n12km extra", "Laser Target\n12km extra" },
            new[] { "Laser Target\r\n765m", "激光目标\n765 m" },
            new[] { "Laser Target\n1,820ft", "激光目标\n1,820 ft" },
            new[] { "Laser Target\nuserkm", "Laser Target\nuserkm" },
            new[] { "738 drag points", "738 阻力点" },
            new[] { "1 drag point", "1 阻力点" },
            new[] { "pilot drag points", "pilot drag points" },
            new[] { "Pitch + Trim * 0.5", "Pitch + Trim * 0.5" },
            new[] { "Activate1 ? Pitch : 0", "Activate1 ? Pitch : 0" },
            new[] { "Clamp01(Activate8 ? Pitch : 0)", "Clamp01(Activate8 ? Pitch : 0)" },
            new[]
            {
                "Little Gebie\r\nBy: Walv!s\r\n\r\n\r\n AG1: Toggle Taxi Mode",
                "Little Gebie\r\n作者：Walv!s\r\n\r\n\r\n AG1: 切换滑行模式"
            },
            new[]
            {
                "Little Gebie\nBy: Walv!s\n\nAG2: Toggle Taxi Mode",
                "Little Gebie\nBy: Walv!s\n\nAG2: Toggle Taxi Mode"
            },
            new[]
            {
                "Example 1: Mix pitch input with trim, scaled down by half.\r\n  <color=#BADA55FF>Pitch + Trim * 0.5</color>",
                "示例 1：将配平输入减半，再与俯仰输入相加。\r\n  <color=#BADA55FF>Pitch + Trim * 0.5</color>"
            },
            new[]
            {
                "Example 2: Use Pitch while Activation Group 1 is on, otherwise zero.\n<color=#28a745>Activate1 ? Pitch : 0</color>",
                "示例 2：激活组 1 开启时输出俯仰输入，否则输出 0。\n<color=#28a745>Activate1 ? Pitch : 0</color>"
            },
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
                "点击「对称」按钮，开启部件镜像。快捷键：「Ctrl + M」"
            },
            new[]
            {
                "You can also zoom in and out with the mouse wheel. Go ahead and try it out.",
                "滚动鼠标滚轮就能缩放视角。试试看吧。"
            },
            new[]
            {
                "You can also pan the view around by right clicking and dragging or by using J and K. Go ahead and give it a try.",
                "按住鼠标右键拖动，或用 J 和 K 平移视角。试试看吧。"
            },
            new[]
            {
                "An error occurred with the tutorial. Select the back of the fuselage to continue.",
                "教程出错了。请选择机身后段再继续。"
            },
            new[]
            {
                "Select the 'Wings' category in the part list flyout on the left to expand its parts list.",
                "在左侧部件列表中展开「机翼」。"
            },
            new[]
            {
                "Change the value of the 'Turning Angle' property to '30'.",
                "把「转向角」设为「30」。"
            },
            new[] { "Disabled Powertrain View", "已关闭动力系统视图" },
            new[] { "Enabled Powertrain View", "已开启动力系统视图" },
            new[] { "Group 1 Activated", "激活组 1 已开启" },
            new[] { "Group 1 De-activated", "激活组 1 已关闭" },
            new[] { "Auto flip in 2.5s...", "2.5 秒后自动翻转……" },
            new[] { "Titan's shields have been disabled", "Titan 的护盾已关闭" },
            new[] { "Now press a button or move an axis to assign it to Pitch.", "请按下按钮或移动控制轴，将其绑定到 Pitch。" },
            new[] { "Move an axis to assign it to Pitch.", "请移动控制轴，将其绑定到 Pitch。" },
            new[] { "Center or zero Pitch and press any button or wait for the timer to finish.", "将 Pitch 回中或归零，然后按任意按钮或等待计时器结束。" },
            new[] { "Removed connection to 'Fuselage (ID: 8)'", "已移除与“Fuselage（ID：8）”的连接" },
            new[] { "Removed connection to 'Fuselage (ID: 8)' and 2 other symmetric connections", "已移除与「Fuselage（ID：8）」的连接及另外 2 条对称连接" },
            new[]
            {
                "A non-symmetric control surface has been attached to a symmetric wing.\r\nSymmetry has been disabled for these wings and attached control surfaces.",
                "非对称操纵面已安装到对称机翼上。\r\n已为这些机翼及其操纵面关闭对称。"
            },
            new[] { "The 'Cockpit' part cannot be rotated at this time.", "当前无法旋转部件「Cockpit」。" },
            new[] { "Confirm that you wish to delete the subassembly 'LandingGear'.", "确定要删除子组件「LandingGear」吗？" },
            new[] { "Damage Visualizer Enabled", "已开启损伤可视化" },
            new[] { "The host, Alice, has ended the 'Mech Invasion' activity.", "房主 Alice 已结束「Mech Invasion」活动。" },
            new[]
            {
                "You have modified properties that have a high risk of breaking something.\nPlease read the warnings below and confirm whether you want to make these changes.\n\n<color=#ffae00>Warning line 1</color>",
                "你修改了部分风险较高的属性，可能导致载具异常。\n请阅读以下警告，并确认是否继续应用更改。\n\n<color=#ffae00>Warning line 1</color>"
            },
            new[]
            {
                "There are warnings for some settings you changed:\n\nSome warning\nDo you still wish to apply settings?",
                "你更改的部分设置有警告：\n\nSome warning\n仍要应用设置吗？"
            },
            new[]
            {
                "Leaf Spring Axle\nA solid axle on old-school leaf springs. Simple, sturdy, and right at home under trucks and trailers.",
                "钢板弹簧整体桥\n采用传统钢板弹簧的整体桥。结构简单坚固，非常适合卡车与拖车。"
            },
            new[]
            {
                "Solid Axle\nA solid axle on coilovers with a built-in differential.",
                "整体桥\n配有螺旋弹簧减震器的整体桥，内置差速器。"
            },
            new[] { "Spawning Hostile on team '1':Fighter", "正在队伍「1」生成敌对 AI：Fighter" },
            new[] { "Spawning on team '0':Fighter", "正在队伍「0」生成 AI：Fighter" },
            new[]
            {
                "Press any button or move an axis on the controller you would like to use. \n \n5.00",
                "请按下想使用的控制器上的任意按钮，或移动控制轴。\n \n5.00"
            },
            new[]
            {
                "Are you sure you want to kick 'Troll' from the game?  This will also kick any NPCs or aircraft spawned by their local client.\n\nKicked players will not be able to rejoin the game or any other multiplayer game you host for the duration of your game session. Banned players are permanently banned from multiplayer games you host. Banned and temp-banned players can be unbanned in the multiplayer settings flyout.",
                "确定要将「Troll」踢出游戏吗？这也会一并踢出其本地客户端生成的所有 NPC 或载具。\n\n被踢出的玩家在你的游戏会话期间无法重新加入游戏或你创建的任何多人游戏。被封禁的玩家将被永久禁止加入你创建的多人游戏。被封禁和临时封禁的玩家可在多人游戏设置弹出面板中解除封禁。"
            },
            new[]
            {
                "Mirroring enabled for part 'Pylon (Id: 79)' and 12 other parts.\nAutomatically linked 1 existing sets of mirrored parts.\nAutomatically created 12 mirrored parts.",
                "已为部件 'Pylon (Id: 79)' 及另外 12 个部件开启镜像。\n自动链接了 1 组已有的镜像部件。\n自动创建了 12 个镜像部件。"
            },
            new[]
            {
                "Symmetry enabled for part '测试机翼 (Id: 123)' and 2 other parts.\nAutomatically linked 0 existing sets of symmetric parts.\nAutomatically created 2 symmetric parts.",
                "已为部件 '测试机翼 (Id: 123)' 及另外 2 个部件开启对称。\n自动链接了 0 组已有的对称部件。\n自动创建了 2 个对称部件。"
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
        var dupSlotDict = Path.GetTempFileName();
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

    private static int ReloadRegression(Translator t)
    {
        var file = Path.GetTempFileName();
        try
        {
            const string valid = "Gas\t油门\n@ctx:picker::Gas\t毒气\nShip {*}\t飞船 {*}\n";
            File.WriteAllText(file, valid);
            t.Load(file);
            var initial = t.Apply("Gas");
            foreach (var invalid in new[] { null, "", "Gas\t新值\nbroken", valid + valid, "Ship {*}\t船", "@ctx:::Gas\tX" })
            {
                if (invalid == null) File.Delete(file);
                else File.WriteAllText(file, invalid);
                try { t.Load(file); return 1; }
                catch (FileNotFoundException) when (invalid == null) { }
                catch (InvalidDataException) { }
                if (initial != "油门" || t.Apply("Gas") != initial ||
                    t.Apply("Gas", () => "picker") != "毒气" || t.Apply("Ship A") != "飞船 A") return 1;
            }
            File.WriteAllText(file, "Gas\t气体\n");
            t.Load(file);
            if (t.Apply("Gas") != "气体" || t.HasContextOverride("Gas") || t.Apply("Ship A") != "Ship A") return 1;
            string folder = Directory.CreateTempSubdirectory("sp2-reload-").FullName;
            try
            {
                string path = Path.Combine(folder, "dictionary_zh_cn.tsv");
                string build = Path.Combine(folder, "dict.build");
                File.Copy(file, path);
                File.WriteAllText(build, "1\n");
                var bytes = Encoding.UTF8.GetBytes(valid);
                var download = new DictionaryUpdater.Download(bytes, 2, DictionaryUpdater.Sha256OfBytes(bytes));
                var malformed = Encoding.UTF8.GetBytes("broken");
                var invalid = new DictionaryUpdater.Download(malformed, 2, DictionaryUpdater.Sha256OfBytes(malformed));
                try { t.Install(path, invalid); return 1; }
                catch (InvalidDataException) { }
                File.Delete(build);
                Directory.CreateDirectory(build);
                try { t.Install(path, download); return 1; }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                Directory.Delete(build);
                if (File.ReadAllText(path) != File.ReadAllText(file) || t.Apply("Gas") != "气体") return 1;
                File.WriteAllText(build, "1\n");
                t.Install(path, download);
                if (t.Apply("Gas") != "油门" || File.ReadAllText(build) != "2\n" ||
                    File.ReadAllText(path + ".bak-auto") != File.ReadAllText(file)) return 1;
                try { t.Install(path, download); return 1; }
                catch (InvalidDataException) { }
                if (Directory.GetFiles(folder, "*.installing").Length > 0) return 1;
            }
            finally { Directory.Delete(folder, true); }
            Console.WriteLine("RESULT: reload OK");
            return 0;
        }
        finally { File.Delete(file); }
    }

    private static void Diag(Translator t)
    {
        Console.WriteLine($"segment buckets: {t.SegmentBuckets}, shortcut buckets: {t.ShortcutBuckets}, formats: {t.FormatTemplateCount}");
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
