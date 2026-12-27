using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace SP2Chinese
{
    public partial class Translator
    {
        public static Translator I { get; private set; }

        private readonly HashSet<string> _logged = new HashSet<string>();
        private int _logCount;
        private readonly string _logPath;

        private readonly List<string> _pendingLog = new List<string>();
        private DateTime _lastFlushUtc = DateTime.UtcNow;
        private const int LogFlushThreshold = 64;
        private static readonly TimeSpan LogFlushInterval = TimeSpan.FromSeconds(5);

        private long _cacheHits;
        private long _cacheMisses;

        private static readonly Regex Tag = new Regex(@"</?[a-zA-Z][^<>\r\n]*>", RegexOptions.Compiled);
        private static readonly Regex Number = new Regex("-?\\d+(?:\\.\\d+)?", RegexOptions.Compiled);
        private static readonly Regex NameOf = new Regex("^<\\s*/?\\s*([a-zA-Z0-9-]+)", RegexOptions.Compiled);
        private static readonly char[] Digits = { '0', '1', '2', '3', '4', '5', '6', '7', '8', '9' };
        private static readonly string[] WildcardSep = { Wildcard };
        private static readonly Regex BlankLineSep = new Regex(@"\n[ \t]*\n", RegexOptions.Compiled);

        // 游戏样式表 PartNameFormat 输出 "<部件名>  <color=#...><size=...>#<编号>"（可选附带 " - <子项>"）。
        private static readonly Regex PartNumberHeading = new Regex(
            @"^([^\r\n<]+?)(  <color=[^>]+><size=[^>]+>#\d+(?:</color><size=[^>]+> - ([^\r\n<]+))?)$",
            RegexOptions.Compiled);

        // 游戏在渲染前会把 "[SaveAircraft]" 替换为实际按键（如 "Ctrl + S"），因此按固定前后缀匹配。
        private static readonly Regex Shortcut = new Regex(@"\[[A-Za-z][A-Za-z0-9]*\]", RegexOptions.Compiled);

        private const string Wildcard = "{*}";

        private static readonly Regex FormatToken = new Regex(
            @"\{(?:\d+(?:,-?\d+)?(?::[^}]*)?|[A-Za-z_][A-Za-z0-9_]*)\}", RegexOptions.Compiled);

        private static readonly TimeSpan FormatRegexTimeout = TimeSpan.FromMilliseconds(50);
        private const int MaxFormatTimeoutsPerCall = 2;
        private const int MaxFormatInputLength = 2048;
        private const int MaxShortTemplateInputLength = 512;

        // 上下文作用域覆盖（@ctx:<scope>::<key>\t<value>），仅命中规则的词触发 UI 上下文查询。
        private const string ContextPrefix = "@ctx:";

        private sealed class ContextRule
        {
            internal string Scope;
            internal string Value;
        }

        private sealed class FormatEntry
        {
            internal Regex Pattern;
            internal string[] ValueParts;
            internal int[] ValueGroups;
            internal HashSet<int> PluralGroups;
            internal int FixedLength;
            internal int AnchorChars;
        }

        private sealed class ShortcutEntry
        {
            internal string Prefix;
            internal string Suffix;
            internal string Value;
            internal string Slot;
        }

        private sealed class SegmentEntry
        {
            internal string[] Parts;
            internal string[] ValueParts;
            internal bool AllowNewline;
        }

        private static readonly HashSet<string> SelfClose = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "br", "page", "sprite", "nobr", "mspace", "pos"
        };

        private const int CacheLimit = 8192;

        private volatile DictionarySnapshot _snapshot;

        private Translator(string logPath, DictionarySnapshot snapshot)
        {
            _logPath = logPath;
            _snapshot = snapshot;
            SeedLoggedFromDisk();
            I = this;
        }

        internal static Translator Initialize(string logPath) => new Translator(logPath, new DictionarySnapshot());

        public Translator(string dictPath, string logPath) : this(logPath, DictionarySnapshot.Read(dictPath)) { }

        public void Load(string path)
        {
            _snapshot = DictionarySnapshot.Read(path);
        }

        internal int ShortcutBuckets => _snapshot.Shortcuts.Count;
        internal int SegmentBuckets => _snapshot.Segments.Count;

        public int Count => _snapshot.Map.Count;
        public long CacheHits => _cacheHits;
        public long CacheMisses => _cacheMisses;

        public int FormatTemplateCount
        {
            get
            {
                var snapshot = _snapshot;
                var seen = new HashSet<FormatEntry>();
                foreach (var kv in snapshot.Formats)
                    foreach (var e in kv.Value) seen.Add(e);
                return seen.Count;
            }
        }

        public List<int> CollectNonAsciiValueChars()
        {
            var snapshot = _snapshot;
            var seen = new HashSet<int>();
            var list = new List<int>(2048);
            foreach (var kv in snapshot.Map)
            {
                var val = kv.Value;
                if (string.IsNullOrEmpty(val) || val == kv.Key) continue;
                CollectNonAsciiCodePoints(val, seen, list);
            }
            foreach (var kv in snapshot.ContextRules)
            {
                var rules = kv.Value;
                for (var r = 0; r < rules.Count; r++)
                {
                    var val = rules[r].Value;
                    if (!string.IsNullOrEmpty(val))
                        CollectNonAsciiCodePoints(val, seen, list);
                }
            }
            return list;
        }

        private static void CollectNonAsciiCodePoints(string val, HashSet<int> seen, List<int> list)
        {
            for (var i = 0; i < val.Length; i++)
            {
                int cp = val[i];
                if (char.IsHighSurrogate(val[i]) && i + 1 < val.Length && char.IsLowSurrogate(val[i + 1]))
                {
                    cp = char.ConvertToUtf32(val[i], val[i + 1]);
                    i++;
                }
                else if (char.IsSurrogate(val[i]))
                {
                    continue;
                }
                if (cp > 127 && seen.Add(cp)) list.Add(cp);
            }
        }

        private static int FixedLength(SegmentEntry e)
        {
            var n = 0;
            for (var i = 0; i < e.Parts.Length; i++) n += e.Parts[i].Length;
            return n;
        }

        private const string RenderedValue = @"[^\r\n]*?";
        // 数值格式说明符仅匹配数字，防止 "{0:n0} parts" 吞掉含 "parts" 的自由英文句子。
        private const string NumericRenderedValue = @"[ \t]*[-+]?[0-9]+(?:,[0-9]+)*(?:\.[0-9]+)?";

        private static bool IsNumericFormatSpecifier(string token)
        {
            var colon = token.IndexOf(':');
            if (colon < 0 || colon + 2 >= token.Length) return false;
            var fmt = token.Substring(colon + 1, token.Length - colon - 2);
            if (fmt.Length == 0) return false;

            var c0 = fmt[0];
            if (c0 == 'n' || c0 == 'N' || c0 == 'f' || c0 == 'F' ||
                c0 == 'd' || c0 == 'D' || c0 == 'p' || c0 == 'P' ||
                c0 == 'e' || c0 == 'E' || c0 == 'c' || c0 == 'C')
            {
                for (var i = 1; i < fmt.Length; i++)
                    if (fmt[i] < '0' || fmt[i] > '9') return false;
                return true;
            }

            var hasDigitToken = false;
            for (var i = 0; i < fmt.Length; i++)
            {
                var c = fmt[i];
                if (c == '0' || c == '#') hasDigitToken = true;
                else if (c != '.' && c != ',' && c != '%' && c != ';' && c != '+' && c != '-')
                    return false;
            }
            return hasDigitToken;
        }

        private static bool IsAsciiLetter(char c)
        {
            return (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z');
        }

        private static string SlotId(string token)
        {
            var id = token.Substring(1, token.Length - 2);
            var colon = id.IndexOf(':');
            var comma = id.IndexOf(',');
            var cut = colon >= 0 ? colon : (comma >= 0 ? comma : id.Length);
            return id.Substring(0, cut);
        }

        private string TryFormat(DictionarySnapshot snapshot, string s)
        {
            var own = BucketOf(s);
            var timeouts = 0;
            for (var pass = 0; pass < 2; pass++)
            {
                var key = pass == 0 ? own : '\0';
                if (pass == 1 && key == own) break;

                List<FormatEntry> list;
                if (!snapshot.Formats.TryGetValue(key, out list)) continue;
                for (var i = 0; i < list.Count; i++)
                {
                    var e = list[i];
                    if (e.AnchorChars < 2) continue;
                    Match m;
                    try { m = e.Pattern.Match(s); }
                    catch (RegexMatchTimeoutException)
                    {
                        if (++timeouts >= MaxFormatTimeoutsPerCall) return null;
                        continue;
                    }
                    if (!m.Success) continue;
                    var sb = new StringBuilder();
                    for (var p = 0; p < e.ValueGroups.Length; p++)
                    {
                        sb.Append(e.ValueParts[p]);
                        var g = e.ValueGroups[p];
                        if (g > 0 && g < m.Groups.Count)
                        {
                            var captured = m.Groups[g].Value;
                            if (e.PluralGroups != null && e.PluralGroups.Contains(g) &&
                                (captured == "s" || captured == "es" ||
                                 captured == "S" || captured == "ES"))
                                captured = string.Empty;
                            sb.Append(captured);
                        }
                    }
                    sb.Append(e.ValueParts[e.ValueParts.Length - 1]);
                    return sb.ToString();
                }
            }
            return null;
        }

        public static string Unescape(string s)
        {
            if (s.IndexOf('\\') < 0) return s;
            var sb = new StringBuilder(s.Length);
            for (var i = 0; i < s.Length; i++)
            {
                var c = s[i];
                if (c != '\\' || i + 1 >= s.Length)
                {
                    sb.Append(c);
                    continue;
                }

                switch (s[i + 1])
                {
                    case 'n': sb.Append('\n'); i++; break;
                    case 'r': sb.Append('\r'); i++; break;
                    case 't': sb.Append('\t'); i++; break;
                    case '\\': sb.Append('\\'); i++; break;
                    default: sb.Append(c); break;
                }
            }
            return sb.ToString();
        }

        internal static bool ContainsCjk(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            for (var i = 0; i < s.Length; i++)
                if (IsCjkChar(s[i])) return true;
            return false;
        }

        internal static bool ContainsCjk(StringBuilder sb)
        {
            if (sb == null) return false;
            for (var i = 0; i < sb.Length; i++)
                if (IsCjkChar(sb[i])) return true;
            return false;
        }

        private static bool IsCjkChar(char c)
        {
            return (c >= '\u2e80' && c <= '\u9fff') ||
                   (c >= '\uf900' && c <= '\ufaff') ||
                   (c >= '\uff00' && c <= '\uffef') ||
                   (c >= '\u3000' && c <= '\u303f');
        }

        private static bool TryGetContextRules(DictionarySnapshot snapshot, string text,
            out List<ContextRule> rules, out string indent)
        {
            rules = null;
            indent = null;
            if (snapshot.ContextRules.Count == 0 || string.IsNullOrEmpty(text)) return false;
            if (snapshot.ContextRules.TryGetValue(text, out rules)) return true;
            if (text[0] != ' ') return false;
            var trimmed = text.TrimStart(' ');
            if (trimmed.Length == 0 || !snapshot.ContextRules.TryGetValue(trimmed, out rules))
                return false;
            indent = text.Substring(0, text.Length - trimmed.Length);
            return true;
        }

        public bool HasContextOverride(string text)
        {
            return TryGetContextRules(_snapshot, text, out _, out _);
        }

        public string Apply(string text)
        {
            return Apply(text, null);
        }

        private static bool HasAsciiLetter(string s)
        {
            for (var i = 0; i < s.Length; i++)
                if (IsAsciiLetter(s[i])) return true;
            return false;
        }

        private static bool HasTranslatableSignal(string s)
        {
            for (var i = 0; i < s.Length; i++)
            {
                var c = s[i];
                if (IsAsciiLetter(c) || c == '(') return true;
            }
            return false;
        }

        private static bool TryApplyContext(DictionarySnapshot snapshot, string text,
            Func<string> contextProvider, out string translated)
        {
            translated = text;
            if (contextProvider == null || !TryGetContextRules(snapshot, text, out var rules, out var indent))
                return false;

            var ctx = contextProvider();
            if (string.IsNullOrEmpty(ctx)) return false;
            for (var r = 0; r < rules.Count; r++)
            {
                if (ctx.IndexOf(rules[r].Scope, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    translated = indent != null ? string.Concat(indent, rules[r].Value) : rules[r].Value;
                    return true;
                }
            }
            return false;
        }

        public string ApplyContextOnly(string text, Func<string> contextProvider)
        {
            return TryApplyContext(_snapshot, text, contextProvider, out var translated) ? translated : text;
        }

        public string Apply(string text, Func<string> contextProvider)
        {
            if (string.IsNullOrEmpty(text)) return text;
            var snapshot = _snapshot;
            if (!HasTranslatableSignal(text) && !snapshot.Map.ContainsKey(text)) return text;

            if (TryApplyContext(snapshot, text, contextProvider, out var ctxTranslated))
                return ctxTranslated;

            // 中英混排（如中文玩家名拼入英文击杀播报）继续走模板匹配，但不写入缓存也不记 Miss。
            var hasCjk = ContainsCjk(text);
            if (hasCjk && !HasAsciiLetter(text) && !snapshot.Map.ContainsKey(text)) return text;

            if (!hasCjk)
            {
                string cached;
                if (snapshot.Cache.TryGetValue(text, out cached))
                {
                    _cacheHits++;
                    return cached;
                }
            }

            _cacheMisses++;
            var result = ApplyUncached(snapshot, text);

            if (!hasCjk)
            {
                if (snapshot.Cache.Count >= CacheLimit) snapshot.Cache.Clear();
                snapshot.Cache[text] = result;
            }
            return result;
        }

        private string ApplyUncached(DictionarySnapshot snapshot, string text)
        {
            string translated;
            if (TryTranslateAtomic(snapshot, text, out translated))
                return translated;

            var viaAligned = TryTranslateAlignedCard(snapshot, text);
            if (viaAligned != null) return viaAligned;

            var parts = Unwrap(text);
            var prefix = parts.Item1;
            var core = parts.Item2;
            var suffix = parts.Item3;

            var viaHeading = TryTranslatePartHeading(snapshot, core);
            if (viaHeading != null) return string.Concat(prefix, viaHeading, suffix);

            var viaParagraphs = TryTranslateParagraphs(snapshot, core);
            if (viaParagraphs != null) return string.Concat(prefix, viaParagraphs, suffix);

            var viaCard = TryTranslatePartCard(snapshot, core);
            if (viaCard != null) return string.Concat(prefix, viaCard, suffix);

            var viaMeta = TryTranslateMetadataBlock(snapshot, core);
            if (viaMeta != null) return string.Concat(prefix, viaMeta, suffix);

            if (!ContainsCjk(text)) Miss(text);
            return text;
        }

        private static readonly Regex ColorTag = new Regex(
            @"<color=#(?:[0-9a-fA-F]{6}|[0-9a-fA-F]{8})>", RegexOptions.Compiled);

        private static bool IsBlock(string text) =>
            text.IndexOf('\n') >= 0 || text.IndexOf("<color=#", StringComparison.Ordinal) >= 0;

        private static string[] BlockLines(string text) =>
            Array.FindAll(Array.ConvertAll(text.Split('\n'), line => line.Trim()), line => line.Length != 0);

        private static string BlockSignature(string[] lines) =>
            ColorTag.Replace(string.Join("\n", lines), "<color=#>");

        private static bool TryTranslateBlock(DictionarySnapshot snapshot, string text, out string result)
        {
            result = null;
            if (!IsBlock(text) || text.Length > 16384) return false;
            var signature = BlockSignature(BlockLines(text));
            if (!snapshot.Blocks.TryGetValue(signature, out var translated) || translated == null)
                return false;

            var lines = text.Split('\n');
            var index = 0;
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                var content = line.Trim();
                if (content.Length == 0) continue;
                var offset = line.Length - line.TrimStart().Length;
                var colors = ColorTag.Matches(content);
                var target = translated[index++];
                if (colors.Count != ColorTag.Matches(target).Count) return false;
                var color = 0;
                var localized = ColorTag.Replace(target, _ => colors[color++].Value);
                lines[i] = line.Substring(0, offset) + localized + line.Substring(offset + content.Length);
            }
            result = string.Join("\n", lines);
            return true;
        }

        private bool TryTranslateAtomic(DictionarySnapshot snapshot, string text, out string result)
        {
            string direct;
            if (TryDirect(snapshot, text, out direct)) { result = direct; return true; }

            string identity;
            if (snapshot.Map.TryGetValue(text, out identity) && identity == text)
            {
                result = text;
                return true;
            }

            var parts = Unwrap(text);
            var prefix = parts.Item1;
            var core = parts.Item2;
            var suffix = parts.Item3;

            if (core != text && TryDirect(snapshot, core, out direct))
            {
                result = string.Concat(prefix, direct, suffix);
                return true;
            }
            if (core != text && snapshot.Map.TryGetValue(core, out identity) && identity == core)
            {
                result = text;
                return true;
            }

            var normalized = core.Replace("\r\n", "\n");
            if (TryTranslateBlock(snapshot, core, out direct) ||
                (normalized != core && TryDirect(snapshot, normalized, out direct)))
            {
                result = string.Concat(prefix, direct, suffix);
                return true;
            }
            var rendered = TranslateTemplate(snapshot, normalized);
            if (rendered == null && normalized.IndexOf('<') >= 0)
                rendered = TranslateStyledTemplate(snapshot, normalized);
            result = rendered == null ? null : string.Concat(prefix, rendered, suffix);
            return result != null;
        }

        private static bool IsSelfClosingTag(string tagText)
        {
            if (tagText.EndsWith("/>", StringComparison.Ordinal)) return true;
            var m = NameOf.Match(tagText);
            return m.Success && SelfClose.Contains(m.Groups[1].Value);
        }

        private string TranslateStyledTemplate(DictionarySnapshot snapshot, string source)
        {
            var lines = source.Split('\n');
            var plain = Array.ConvertAll(lines, line => Tag.Replace(line, ""));
            var stripped = string.Join("\n", plain);
            if (stripped == source) return null;
            var rendered = TranslateTemplate(snapshot, stripped);
            if (rendered == null) return null;
            var target = rendered.Split('\n');
            if (lines.Length != target.Length) return null;
            for (var i = 0; i < lines.Length; i++)
            {
                if (lines[i] == plain[i]) continue;
                var (before, content, after) = Unwrap(lines[i]);
                if (content == plain[i])
                {
                    target[i] = before + target[i] + after;
                    continue;
                }

                // 仅在译文中能唯一定位受强调的原值时移动内嵌标签。
                var tags = Tag.Matches(content);
                var position = 0;
                var output = new StringBuilder(before);
                for (var j = 0; j < tags.Count;)
                {
                    if (IsSelfClosingTag(tags[j].Value)) { j++; continue; }
                    var start = tags[j].Index;
                    var depth = 0;
                    var end = start;
                    do
                    {
                        if (j >= tags.Count) return null;
                        var tag = tags[j++];
                        if (!IsSelfClosingTag(tag.Value))
                            depth += tag.Value[1] == '/' ? -1 : 1;
                        if (depth < 0) return null;
                        end = tag.Index + tag.Length;
                    } while (depth != 0);
                    var span = content.Substring(start, end - start);
                    var (open, value, close) = Unwrap(span);
                    if (open.Length == 0 || close.Length == 0 || value.Length == 0 || Tag.IsMatch(value))
                        return null;
                    var index = target[i].IndexOf(value, StringComparison.Ordinal);
                    if (index < position || target[i].LastIndexOf(value, StringComparison.Ordinal) != index)
                        return null;
                    output.Append(target[i], position, index - position).Append(span);
                    position = index + value.Length;
                }
                target[i] = output.Append(target[i].Substring(position)).Append(after).ToString();
            }
            return string.Join("\n", target);
        }

        private string TranslateTemplate(DictionarySnapshot snapshot, string text)
        {
            var trimmed = text.Trim();
            if (trimmed.Length > 0 && trimmed.Length != text.Length)
            {
                string trimmedHit;
                if (snapshot.Trimmed.TryGetValue(trimmed, out trimmedHit))
                    return trimmedHit;
            }

            if (text.Length <= MaxFormatInputLength)
            {
                var formatted = TryFormatMaskedNumbers(snapshot, text) ?? TryFormat(snapshot, text);
                if (formatted != null) return formatted;
            }
            return text.Length <= MaxShortTemplateInputLength
                ? TryShortcut(snapshot, text) ?? TrySegment(snapshot, text)
                : null;
        }

        private static string TryFormatMaskedNumbers(DictionarySnapshot snapshot, string stripped)
        {
            var masked = MaskNumbers(stripped);
            if (masked.Item1 == stripped) return null;
            string template;
            if (!snapshot.Map.TryGetValue(masked.Item1, out template) || template == masked.Item1)
                return null;

            try
            {
                var args = new object[masked.Item2.Length];
                for (var a = 0; a < masked.Item2.Length; a++)
                {
                    var raw = masked.Item2[a];
                    decimal dec;
                    args[a] = decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out dec)
                        ? (object)dec
                        : raw;
                }
                return string.Format(CultureInfo.InvariantCulture, template, args);
            }
            catch
            {
                try { return string.Format(CultureInfo.InvariantCulture, template, masked.Item2); }
                catch { return null; }
            }
        }

        private static string TryTranslatePartHeading(DictionarySnapshot snapshot, string core)
        {
            if (core.IndexOf('#') < 0 || core.IndexOf("  <color=", StringComparison.Ordinal) < 0)
                return null;
            var m = PartNumberHeading.Match(core);
            if (!m.Success) return null;

            // PartNameFormat 的名称段来自玩家可编辑的 PartData.Name，保留原名，仅翻译可选的子项后缀。
            if (m.Groups[3].Success)
            {
                var sub = m.Groups[3].Value;
                string translatedSub;
                if (TryDirect(snapshot, sub, out translatedSub))
                {
                    var tail = m.Groups[2].Value;
                    var cut = tail.Length - sub.Length;
                    return string.Concat(m.Groups[1].Value, tail.Substring(0, cut), translatedSub);
                }
            }

            return core;
        }

        private static string TryTranslateAlignedCard(DictionarySnapshot snapshot, string core)
        {
            if (core.IndexOf('\n') < 0) return null;
            if (!core.StartsWith("<line-height=", StringComparison.OrdinalIgnoreCase) &&
                !core.StartsWith("<align=", StringComparison.OrdinalIgnoreCase))
                return null;

            var normalized = core.Replace("\r\n", "\n").TrimEnd('\r');
            var lines = normalized.Split('\n');
            var changed = false;
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i].TrimEnd('\r');
                var parts = Unwrap(line);
                var body = parts.Item2;
                if (string.IsNullOrEmpty(body) || !HasAsciiLetter(body))
                {
                    lines[i] = line;
                    continue;
                }

                string hit;
                if (TryDirect(snapshot, body, out hit))
                {
                    lines[i] = string.Concat(parts.Item1, hit, parts.Item3);
                    changed = true;
                }
                else
                {
                    lines[i] = line;
                }
            }
            return changed ? string.Join("\n", lines) : null;
        }

        /// <summary>
        /// 部件悬浮提示按 "part.Name\npart.Description" 拼接；缺少整卡键但两行分别已在词库中时自动组合，
        /// 避免新部件因漏合双份键而整卡回退英文（第一行允许刻意保留英文的部件名）。
        /// </summary>
        private static string TryTranslatePartCard(DictionarySnapshot snapshot, string core)
        {
            var nl = core.IndexOf('\n');
            if (nl <= 0 || nl == core.Length - 1 || core.IndexOf('\n', nl + 1) >= 0) return null;
            var title = core.Substring(0, nl).TrimEnd('\r');
            var desc = core.Substring(nl + 1).TrimEnd('\r');
            if (title.Length == 0 || desc.Length == 0 || title.Length > 48 ||
                title.IndexOf('.') >= 0 || title.IndexOf(':') >= 0)
                return null;
            string translatedTitle, translatedDesc;
            if (!snapshot.Map.TryGetValue(title, out translatedTitle)) return null;
            if (!TryDirect(snapshot, desc, out translatedDesc)) return null;
            return string.Concat(translatedTitle, "\n", translatedDesc);
        }

        private string TryTranslateMetadataBlock(DictionarySnapshot snapshot, string block)
        {
            if (block.IndexOf('\n') < 0 || block.IndexOf(':') < 0) return null;
            var normalized = block.IndexOf('\r') >= 0 ? block.Replace("\r\n", "\n") : block;
            var lines = normalized.Split('\n');
            var changed = false;

            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                if (string.IsNullOrWhiteSpace(line) || !HasAsciiLetter(line)) continue;
                if (line.IndexOf(':') <= 0) return null;

                string hit;
                if (!TryTranslateAtomic(snapshot, line, out hit)) return null;
                if (hit != line)
                {
                    lines[i] = hit;
                    changed = true;
                }
            }
            return changed ? string.Join("\n", lines) : null;
        }

        private string TryTranslateParagraphs(DictionarySnapshot snapshot, string core)
        {
            if (string.IsNullOrEmpty(core)) return null;
            var normalized = core.IndexOf('\r') >= 0 ? core.Replace("\r\n", "\n") : core;
            var matches = BlankLineSep.Matches(normalized);
            if (matches.Count == 0) return null;

            var paragraphs = new string[matches.Count + 1];
            var separators = new string[matches.Count];
            var pos = 0;
            for (var i = 0; i < matches.Count; i++)
            {
                var m = matches[i];
                paragraphs[i] = normalized.Substring(pos, m.Index - pos);
                separators[i] = m.Value;
                pos = m.Index + m.Length;
            }
            paragraphs[matches.Count] = normalized.Substring(pos);

            var changed = false;
            var sawNonEmpty = false;
            var keepUnmatchedTail = false;

            for (var i = 0; i < paragraphs.Length; i++)
            {
                var p = paragraphs[i];
                if (string.IsNullOrWhiteSpace(p) || !HasAsciiLetter(p)) continue;
                var isFirstNonEmpty = !sawNonEmpty;
                sawNonEmpty = true;

                string translated = TranslateSingleParagraph(snapshot, p);
                if (translated == null)
                {
                    var meta = TryTranslateMetadataBlock(snapshot, p);
                    if (meta != null)
                    {
                        paragraphs[i] = meta;
                        changed = true;
                        if (isFirstNonEmpty) keepUnmatchedTail = true;
                        continue;
                    }
                    // 首段已命中元数据头或完整提示句时（如房间简介、警告弹窗），保留后续动态段落不回滚首段。
                    if (keepUnmatchedTail)
                    {
                        var partial = TranslateTrailingLines(snapshot, p);
                        if (partial != null)
                        {
                            paragraphs[i] = partial;
                            changed = true;
                        }
                        continue;
                    }
                    return null;
                }

                if (translated != p)
                {
                    paragraphs[i] = translated;
                    changed = true;
                    if (isFirstNonEmpty && p.Trim().Length >= 24) keepUnmatchedTail = true;
                }
            }
            if (!changed) return null;
            var sb = new StringBuilder(normalized.Length + 32);
            sb.Append(paragraphs[0]);
            for (var i = 0; i < separators.Length; i++)
                sb.Append(separators[i]).Append(paragraphs[i + 1]);
            return sb.ToString();
        }

        private static string TranslateTrailingLines(DictionarySnapshot snapshot, string p)
        {
            if (p.IndexOf('\n') < 0) return null;
            var lines = p.Split('\n');
            var changed = false;
            for (var i = lines.Length - 1; i >= 0; i--)
            {
                var line = lines[i];
                if (string.IsNullOrWhiteSpace(line)) continue;
                string hit;
                if (!TryDirect(snapshot, line.Trim(), out hit)) break;
                lines[i] = hit;
                changed = true;
            }
            return changed ? string.Join("\n", lines) : null;
        }

        private string TranslateSingleParagraph(DictionarySnapshot snapshot, string p)
        {
            string hit;
            if (TryTranslateAtomic(snapshot, p, out hit)) return hit;

            var parts = Unwrap(p);
            var trimmed = parts.Item2.Trim();
            if (trimmed.Length > 0 && trimmed.Length != parts.Item2.Length)
            {
                if (TryDirect(snapshot, trimmed, out hit))
                    return string.Concat(parts.Item1, hit, parts.Item3);
                if (snapshot.Trimmed.TryGetValue(trimmed, out hit))
                    return string.Concat(parts.Item1, hit, parts.Item3);
            }
            return null;
        }

        private static string TryShortcut(DictionarySnapshot snapshot, string s)
        {
            var own = BucketOf(s);
            for (var pass = 0; pass < 2; pass++)
            {
                var key = pass == 0 ? own : '\0';
                if (pass == 1 && key == own) break;

                List<ShortcutEntry> list;
                if (!snapshot.Shortcuts.TryGetValue(key, out list)) continue;
                for (var i = 0; i < list.Count; i++)
                {
                    var e = list[i];
                    var inner = s.Length - e.Prefix.Length - e.Suffix.Length;
                    if (inner <= 0) continue;
                    if (!s.StartsWith(e.Prefix, StringComparison.Ordinal)) continue;
                    if (!s.EndsWith(e.Suffix, StringComparison.Ordinal)) continue;
                    var actual = s.Substring(e.Prefix.Length, inner);
                    return e.Value.Replace(e.Slot, actual);
                }
            }
            return null;
        }

        private static string TrySegment(DictionarySnapshot snapshot, string s)
        {
            var own = BucketOf(s);
            for (var pass = 0; pass < 2; pass++)
            {
                var key = pass == 0 ? own : '\0';
                if (pass == 1 && key == own) break;

                List<SegmentEntry> list;
                if (!snapshot.Segments.TryGetValue(key, out list)) continue;
                for (var i = 0; i < list.Count; i++)
                {
                    var e = list[i];
                    // 单行 {*} 模板不得跨行吞并多行文本，避免 "Game Version: {*}" 吃掉后续段落。
                    if (!e.AllowNewline && s.IndexOf('\n') >= 0) continue;
                    var segs = e.Parts;
                    var tail = segs[segs.Length - 1];
                    if (!s.StartsWith(segs[0], StringComparison.Ordinal)) continue;
                    if (!s.EndsWith(tail, StringComparison.Ordinal)) continue;
                    var tailStart = s.Length - tail.Length;
                    var pos = segs[0].Length;
                    if (tailStart < pos) continue;

                    var caps = new List<string>(segs.Length - 1);
                    var matched = true;

                    for (var p = 1; p < segs.Length - 1; p++)
                    {
                        var at = s.IndexOf(segs[p], pos, StringComparison.Ordinal);
                        if (at < 0 || at > tailStart) { matched = false; break; }
                        caps.Add(s.Substring(pos, at - pos));
                        pos = at + segs[p].Length;
                    }
                    if (!matched) continue;
                    caps.Add(s.Substring(pos, tailStart - pos));

                    // 按译文分段直接拼装，避免捕获值本身包含字面量 "{*}" 时被后续替换错位注入。
                    var valParts = e.ValueParts;
                    var sb = new StringBuilder(s.Length + 16);
                    sb.Append(valParts[0]);
                    for (var c = 1; c < valParts.Length; c++)
                    {
                        if (c - 1 < caps.Count) sb.Append(caps[c - 1]);
                        sb.Append(valParts[c]);
                    }
                    return sb.ToString();
                }
            }
            return null;
        }

        private static char BucketOf(string s)
        {
            return string.IsNullOrEmpty(s) ? '\0' : char.ToLowerInvariant(s[0]);
        }

        private static bool TryDirect(DictionarySnapshot snapshot, string key, out string value)
        {
            if (snapshot.Map.TryGetValue(key, out value) && value != key) return true;
            value = null;
            return false;
        }

        private static (string, string, string) Unwrap(string s)
        {
            var prefix = "";
            var suffix = "";
            while (s.Length > 0 && s[0] == '<')
            {
                var gt = s.IndexOf('>');
                if (gt < 0) break;
                var tag = s.Substring(0, gt + 1);
                var m = NameOf.Match(tag);
                if (!m.Success) break;
                if (tag.IndexOf("</", StringComparison.Ordinal) >= 0) break;
                if (tag.EndsWith("/>", StringComparison.Ordinal)) break;
                var name = m.Groups[1].Value;
                if (SelfClose.Contains(name)) break;

                var close = "</" + name + ">";
                if (s.Length >= tag.Length + close.Length &&
                    s.EndsWith(close, StringComparison.OrdinalIgnoreCase))
                {
                    var closeStart = s.Length - close.Length;
                    if (!IsOuterTagPaired(s, name, tag.Length, closeStart))
                        break;
                    var actualClose = s.Substring(closeStart);
                    prefix += tag;
                    suffix = actualClose + suffix;
                    s = s.Substring(tag.Length, closeStart - tag.Length);
                }
                else if (s.IndexOf(close, tag.Length, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    prefix += tag;
                    s = s.Substring(tag.Length);
                }
                else
                {
                    break;
                }
            }
            return (prefix, s, suffix);
        }

        /// <summary>校验开头标签是否真正与末尾闭合标签成对，防止剥离 "<b>A</b> and <b>B</b>"。</summary>
        private static bool IsOuterTagPaired(string s, string tagName, int bodyStart, int bodyEnd)
        {
            var depth = 1;
            var pos = bodyStart;
            while (pos < bodyEnd)
            {
                var lt = s.IndexOf('<', pos);
                if (lt < 0 || lt >= bodyEnd) break;
                var gt = s.IndexOf('>', lt + 1);
                if (gt < 0 || gt >= bodyEnd) break;

                var innerStart = lt + 1;
                var isClose = innerStart < gt && s[innerStart] == '/';
                if (isClose) innerStart++;

                if (gt - innerStart >= tagName.Length &&
                    string.Compare(s, innerStart, tagName, 0, tagName.Length, StringComparison.OrdinalIgnoreCase) == 0)
                {
                    var nextIdx = innerStart + tagName.Length;
                    var boundary = nextIdx == gt || s[nextIdx] == '=' || s[nextIdx] == ' ' ||
                                   s[nextIdx] == '/' || s[nextIdx] == '\t' || s[nextIdx] == '\n';
                    if (boundary)
                    {
                        if (isClose)
                        {
                            depth--;
                            if (depth == 0) return false;
                        }
                        else if (s[gt - 1] != '/')
                        {
                            depth++;
                        }
                    }
                }
                pos = gt + 1;
            }
            return depth == 1;
        }

        private static (string, string[]) MaskNumbers(string s)
        {
            var digits = new List<string>();
            var masked = Number.Replace(s, m =>
            {
                digits.Add(m.Value);
                return "{" + (digits.Count - 1).ToString(CultureInfo.InvariantCulture) + "}";
            });
            return (masked, digits.ToArray());
        }

        private void SeedLoggedFromDisk()
        {
            if (string.IsNullOrEmpty(_logPath) || !File.Exists(_logPath)) return;
            try
            {
                using (var sr = new StreamReader(_logPath, Encoding.UTF8))
                {
                    string line;
                    while ((line = sr.ReadLine()) != null)
                    {
                        if (string.IsNullOrEmpty(line)) continue;
                        if (_logged.Add(Unescape(line)))
                            _logCount++;
                    }
                }
            }
            catch { }
        }

        private void Miss(string text)
        {
            if (string.IsNullOrEmpty(_logPath)) return;
            if (_logCount >= 20000) return;
            if (!_logged.Add(text)) return;
            _logCount++;
            _pendingLog.Add(text.Replace("\\", "\\\\").Replace("\r", "\\r").Replace("\n", "\\n"));
            if (_pendingLog.Count >= LogFlushThreshold) FlushLog();
        }

        public void FlushLogIfDue()
        {
            if (string.IsNullOrEmpty(_logPath) || _pendingLog.Count == 0) return;
            if (DateTime.UtcNow - _lastFlushUtc >= LogFlushInterval) FlushLog();
        }

        public void FlushLog()
        {
            _lastFlushUtc = DateTime.UtcNow;
            if (string.IsNullOrEmpty(_logPath) || _pendingLog.Count == 0) return;
            var sb = new StringBuilder(_pendingLog.Count * 24);
            for (var i = 0; i < _pendingLog.Count; i++) sb.Append(_pendingLog[i]).Append('\n');
            _pendingLog.Clear();
            try
            {
                File.AppendAllText(_logPath, sb.ToString());
            }
            catch { }
        }
    }
}
