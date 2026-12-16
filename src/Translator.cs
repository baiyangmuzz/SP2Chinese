using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace SP2Chinese
{
    public class Translator
    {
        public static Translator I { get; private set; }

        private Dictionary<string, string> _map = new Dictionary<string, string>();
        private readonly HashSet<string> _logged = new HashSet<string>();
        private int _logCount;
        private readonly string _logPath;

        private readonly List<string> _pendingLog = new List<string>();
        private DateTime _lastFlushUtc = DateTime.UtcNow;
        private const int LogFlushThreshold = 64;
        private static readonly TimeSpan LogFlushInterval = TimeSpan.FromSeconds(5);

        private readonly Dictionary<string, string> _cache = new Dictionary<string, string>();
        private long _cacheHits;
        private long _cacheMisses;

        private static readonly Regex Tag = new Regex("<[^>]*>", RegexOptions.Compiled);
        private static readonly Regex Number = new Regex("-?\\d+(?:\\.\\d+)?", RegexOptions.Compiled);
        private static readonly Regex NameOf = new Regex("^<\\s*/?\\s*([a-zA-Z0-9-]+)", RegexOptions.Compiled);
        private static readonly char[] Digits = { '0', '1', '2', '3', '4', '5', '6', '7', '8', '9' };
        private static readonly string[] WildcardSep = { Wildcard };

        // 游戏样式表 PartNameFormat 输出 "<部件名>  <color=#...><size=...>#<编号>"（可选附带 " - <子项>"）。
        private static readonly Regex PartNumberHeading = new Regex(
            @"^([^\r\n<]+?)(  <color=[^>]+><size=[^>]+>#\d+(?:</color><size=[^>]+> - ([^\r\n<]+))?)$",
            RegexOptions.Compiled);

        // 游戏在渲染前会把 "[SaveAircraft]" 替换为实际按键（如 "Ctrl + S"），因此按固定前后缀匹配。
        private static readonly Regex Shortcut = new Regex(@"\[[A-Za-z][A-Za-z0-9]*\]", RegexOptions.Compiled);
        private readonly Dictionary<char, List<ShortcutEntry>> _shortcutIndex =
            new Dictionary<char, List<ShortcutEntry>>();

        private const string Wildcard = "{*}";
        private readonly Dictionary<char, List<SegmentEntry>> _segmentIndex =
            new Dictionary<char, List<SegmentEntry>>();

        private static readonly Regex FormatToken = new Regex(
            @"\{(?:\d+(?:,-?\d+)?(?::[^}]*)?|[A-Za-z_][A-Za-z0-9_]*)\}", RegexOptions.Compiled);
        private readonly Dictionary<char, List<FormatEntry>> _formatIndex =
            new Dictionary<char, List<FormatEntry>>();

        private static readonly TimeSpan FormatRegexTimeout = TimeSpan.FromMilliseconds(250);
        private const int MaxFormatInputLength = 2048;
        private const int MaxShortTemplateInputLength = 512;

        // 上下文作用域覆盖（@ctx:<scope>::<key>\t<value>），仅命中规则的词触发 UI 上下文查询。
        private const string ContextPrefix = "@ctx:";
        private readonly Dictionary<string, List<ContextRule>> _contextRules =
            new Dictionary<string, List<ContextRule>>(StringComparer.Ordinal);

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

        private readonly Dictionary<string, string> _trimmedIndex = new Dictionary<string, string>();

        public Translator(string dictPath, string logPath)
        {
            _logPath = string.IsNullOrEmpty(logPath) ? null : logPath;
            Load(dictPath);
            I = this;
        }

        public int Count => _map.Count;
        public long CacheHits => _cacheHits;
        public long CacheMisses => _cacheMisses;

        public int FormatTemplateCount
        {
            get
            {
                var seen = new HashSet<FormatEntry>();
                foreach (var kv in _formatIndex)
                    foreach (var e in kv.Value) seen.Add(e);
                return seen.Count;
            }
        }

        public List<int> CollectNonAsciiValueChars()
        {
            var seen = new HashSet<int>();
            var list = new List<int>(2048);
            foreach (var kv in _map)
            {
                var val = kv.Value;
                if (string.IsNullOrEmpty(val) || val == kv.Key) continue;
                for (var i = 0; i < val.Length; i++)
                {
                    int c = val[i];
                    if (c > 127 && seen.Add(c)) list.Add(c);
                }
            }
            foreach (var kv in _contextRules)
            {
                var rules = kv.Value;
                for (var r = 0; r < rules.Count; r++)
                {
                    var val = rules[r].Value;
                    if (string.IsNullOrEmpty(val)) continue;
                    for (var i = 0; i < val.Length; i++)
                    {
                        int c = val[i];
                        if (c > 127 && seen.Add(c)) list.Add(c);
                    }
                }
            }
            return list;
        }

        public void Load(string path)
        {
            var map = new Dictionary<string, string>();
            _shortcutIndex.Clear();
            _segmentIndex.Clear();
            _formatIndex.Clear();
            _trimmedIndex.Clear();
            _contextRules.Clear();
            if (File.Exists(path))
            {
                using (var sr = new StreamReader(path, Encoding.UTF8))
                {
                    string line;
                    while ((line = sr.ReadLine()) != null)
                    {
                        var i = line.IndexOf('\t');
                        if (i <= 0) continue;
                        var key = Unescape(line.Substring(0, i));
                        var val = Unescape(line.Substring(i + 1));
                        if (val.Length == 0) continue;
                        if (val == "\u4fdd\u7559") val = key;

                        if (key.StartsWith(ContextPrefix, StringComparison.Ordinal))
                        {
                            var body = key.Substring(ContextPrefix.Length);
                            var sep = body.IndexOf("::", StringComparison.Ordinal);
                            if (sep > 0 && sep + 2 < body.Length)
                            {
                                var scope = body.Substring(0, sep).Trim();
                                var srcKey = body.Substring(sep + 2);
                                if (scope.Length > 0 && srcKey.Length > 0)
                                {
                                    List<ContextRule> rules;
                                    if (!_contextRules.TryGetValue(srcKey, out rules))
                                    {
                                        rules = new List<ContextRule>();
                                        _contextRules[srcKey] = rules;
                                    }
                                    rules.Add(new ContextRule { Scope = scope, Value = val });
                                }
                            }
                            continue;
                        }

                        map[key] = val;

                        var tk = key.Trim();
                        if (tk.Length > 0 && tk.Length != key.Length && !_trimmedIndex.ContainsKey(tk))
                            _trimmedIndex[tk] = val;

                        // 限定含 "Shortcut" 的键才走快捷键索引，防止 "[Error] ..." 类日志前缀误入空前缀桶。
                        var sm = key.IndexOf("Shortcut", StringComparison.OrdinalIgnoreCase) >= 0
                            ? Shortcut.Match(key)
                            : Match.Empty;
                        if (sm.Success)
                        {
                            var tail = key.Substring(sm.Index + sm.Length);
                            if (!Shortcut.IsMatch(tail))
                            {
                                var entry = new ShortcutEntry
                                {
                                    Prefix = key.Substring(0, sm.Index),
                                    Suffix = tail,
                                    Value = val,
                                    Slot = sm.Value
                                };
                                var bucket = BucketOf(entry.Prefix);
                                List<ShortcutEntry> list;
                                if (!_shortcutIndex.TryGetValue(bucket, out list))
                                {
                                    list = new List<ShortcutEntry>();
                                    _shortcutIndex[bucket] = list;
                                }
                                list.Add(entry);
                            }
                        }

                        IndexFormatRow(key, val);

                        if (key.IndexOf(Wildcard, StringComparison.Ordinal) >= 0)
                        {
                            var segs = key.Split(WildcardSep, StringSplitOptions.None);
                            if (segs.Length >= 2)
                            {
                                var seg = new SegmentEntry
                                {
                                    Parts = segs,
                                    ValueParts = val.Split(WildcardSep, StringSplitOptions.None),
                                    AllowNewline = key.IndexOf('\n') >= 0
                                };
                                var segBucket = BucketOf(segs[0]);
                                List<SegmentEntry> segList;
                                if (!_segmentIndex.TryGetValue(segBucket, out segList))
                                {
                                    segList = new List<SegmentEntry>();
                                    _segmentIndex[segBucket] = segList;
                                }
                                segList.Add(seg);
                            }
                        }
                    }
                }
            }
            _map = map;
            _cache.Clear();
            FlushLog();
            _logged.Clear();
            _logCount = 0;
            SeedLoggedFromDisk();

            foreach (var kv in _segmentIndex)
                kv.Value.Sort((a, b) => FixedLength(b).CompareTo(FixedLength(a)));
            foreach (var kv in _shortcutIndex)
                kv.Value.Sort((a, b) => (b.Prefix.Length + b.Suffix.Length)
                    .CompareTo(a.Prefix.Length + a.Suffix.Length));
            foreach (var kv in _formatIndex)
                kv.Value.Sort((a, b) =>
                {
                    var byAnchor = b.AnchorChars.CompareTo(a.AnchorChars);
                    return byAnchor != 0 ? byAnchor : b.FixedLength.CompareTo(a.FixedLength);
                });
        }

        private static int FixedLength(SegmentEntry e)
        {
            var n = 0;
            for (var i = 0; i < e.Parts.Length; i++) n += e.Parts[i].Length;
            return n;
        }

        private const string RenderedValue = @"[^\r\n]*?";
        // 数值格式说明符仅匹配数字，防止 "{0:n0} parts" 吞掉含 "parts" 的自由英文句子。
        private const string NumericRenderedValue = @"\s*[-+]?[\d,]+(?:\.\d+)?%?";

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

        private void IndexFormatRow(string key, string val)
        {
            var keyMatches = FormatToken.Matches(key);
            if (keyMatches.Count == 0 || key == val) return;

            var fixedText = FormatToken.Replace(key, "");
            var anchorChars = 0;
            for (var c = 0; c < fixedText.Length; c++)
                if (!char.IsWhiteSpace(fixedText[c])) anchorChars++;
            if (anchorChars < 2) return;

            var plain = fixedText.IndexOfAny(Digits) < 0;
            for (var i = 0; i < keyMatches.Count && plain; i++)
                if (keyMatches[i].Value != "{" + i.ToString(CultureInfo.InvariantCulture) + "}")
                    plain = false;

            // 每个正则捕获组顺序递增（即使同一槽位在原文重复出现），槽位映射到首次出现的捕获组序号。
            var slotGroup = new Dictionary<string, int>(StringComparer.Ordinal);
            var pluralGroups = new HashSet<int>();
            var pattern = new StringBuilder("^");
            var pos = 0;
            var nextGroup = 1;
            foreach (Match m in keyMatches)
            {
                pattern.Append(Regex.Escape(key.Substring(pos, m.Index - pos)));
                var slot = SlotId(m.Value);
                int groupIndex;
                if (!slotGroup.TryGetValue(slot, out groupIndex))
                {
                    groupIndex = nextGroup;
                    slotGroup[slot] = groupIndex;
                }
                if (m.Index > 0 && IsAsciiLetter(key[m.Index - 1]))
                    pluralGroups.Add(groupIndex);

                pattern.Append('(')
                       .Append(IsNumericFormatSpecifier(m.Value) ? NumericRenderedValue : RenderedValue)
                       .Append(')');
                nextGroup++;
                pos = m.Index + m.Length;
            }
            pattern.Append(Regex.Escape(key.Substring(pos))).Append('$');

            if (plain && pluralGroups.Count == 0) return;

            Regex rx;
            try
            {
                rx = new Regex(pattern.ToString(), RegexOptions.Compiled | RegexOptions.CultureInvariant,
                    FormatRegexTimeout);
            }
            catch (ArgumentException)
            {
                return;
            }

            var valueParts = new List<string>();
            var valueGroups = new List<int>();
            var vp = 0;
            foreach (Match m in FormatToken.Matches(val))
            {
                valueParts.Add(val.Substring(vp, m.Index - vp));
                int g;
                valueGroups.Add(slotGroup.TryGetValue(SlotId(m.Value), out g) ? g : 0);
                vp = m.Index + m.Length;
            }
            valueParts.Add(val.Substring(vp));

            var entry = new FormatEntry
            {
                Pattern = rx,
                ValueParts = valueParts.ToArray(),
                ValueGroups = valueGroups.ToArray(),
                PluralGroups = pluralGroups,
                FixedLength = fixedText.Length,
                AnchorChars = anchorChars
            };
            var leadingHole = key.StartsWith("{", StringComparison.Ordinal);
            if (leadingHole) AddFormatToBucket('\0', entry);
            var ownBucket = BucketOf(key);
            if (!leadingHole && ownBucket != '\0') AddFormatToBucket(ownBucket, entry);
        }

        private void AddFormatToBucket(char bucket, FormatEntry entry)
        {
            List<FormatEntry> list;
            if (!_formatIndex.TryGetValue(bucket, out list))
            {
                list = new List<FormatEntry>();
                _formatIndex[bucket] = list;
            }
            list.Add(entry);
        }

        private string TryFormat(string s)
        {
            var own = BucketOf(s);
            for (var pass = 0; pass < 2; pass++)
            {
                var key = pass == 0 ? own : '\0';
                if (pass == 1 && key == own) break;

                List<FormatEntry> list;
                if (!_formatIndex.TryGetValue(key, out list)) continue;
                for (var i = 0; i < list.Count; i++)
                {
                    var e = list[i];
                    if (e.AnchorChars < 2) continue;
                    Match m;
                    try { m = e.Pattern.Match(s); }
                    catch (RegexMatchTimeoutException) { continue; }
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

        public bool HasContextOverride(string text)
        {
            if (_contextRules.Count == 0 || string.IsNullOrEmpty(text)) return false;
            if (_contextRules.ContainsKey(text)) return true;
            return text[0] == ' ' && _contextRules.ContainsKey(text.TrimStart(' '));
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

        private bool TryApplyContext(string text, Func<string> contextProvider, out string translated)
        {
            translated = text;
            if (_contextRules.Count == 0 || contextProvider == null || string.IsNullOrEmpty(text))
                return false;

            string indent = null;
            List<ContextRule> rules;
            if (!_contextRules.TryGetValue(text, out rules))
            {
                if (text[0] != ' ') return false;
                var trimmed = text.TrimStart(' ');
                if (trimmed.Length == 0 || !_contextRules.TryGetValue(trimmed, out rules))
                    return false;
                indent = text.Substring(0, text.Length - trimmed.Length);
            }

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
            string translated;
            return TryApplyContext(text, contextProvider, out translated) ? translated : text;
        }

        public string Apply(string text, Func<string> contextProvider)
        {
            if (string.IsNullOrEmpty(text)) return text;
            if (!HasTranslatableSignal(text)) return text;

            string ctxTranslated;
            if (TryApplyContext(text, contextProvider, out ctxTranslated))
                return ctxTranslated;

            // 中英混排（如中文玩家名拼入英文击杀播报）继续走模板匹配，但不写入缓存也不记 Miss。
            var hasCjk = ContainsCjk(text);
            if (hasCjk && !HasAsciiLetter(text) && !_map.ContainsKey(text)) return text;

            if (!hasCjk)
            {
                string cached;
                if (_cache.TryGetValue(text, out cached))
                {
                    _cacheHits++;
                    return cached;
                }
            }

            _cacheMisses++;
            var result = ApplyUncached(text);

            if (!hasCjk)
            {
                if (_cache.Count >= CacheLimit) _cache.Clear();
                _cache[text] = result;
            }
            return result;
        }

        private string ApplyUncached(string text)
        {
            string translated;
            if (TryTranslateAtomic(text, out translated))
                return translated;

            var viaAligned = TryTranslateAlignedCard(text);
            if (viaAligned != null) return viaAligned;

            var parts = Unwrap(text);
            var prefix = parts.Item1;
            var core = parts.Item2;
            var suffix = parts.Item3;

            var viaHeading = TryTranslatePartHeading(core);
            if (viaHeading != null) return string.Concat(prefix, viaHeading, suffix);

            var viaParagraphs = TryTranslateParagraphs(core);
            if (viaParagraphs != null) return string.Concat(prefix, viaParagraphs, suffix);

            var viaMeta = TryTranslateMetadataBlock(core);
            if (viaMeta != null) return string.Concat(prefix, viaMeta, suffix);

            if (!ContainsCjk(text)) Miss(text);
            return text;
        }

        private bool TryTranslateAtomic(string text, out string result)
        {
            string direct;
            if (TryDirect(text, out direct)) { result = direct; return true; }

            string identity;
            if (_map.TryGetValue(text, out identity) && identity == text)
            {
                result = text;
                return true;
            }

            var parts = Unwrap(text);
            var prefix = parts.Item1;
            var core = parts.Item2;
            var suffix = parts.Item3;

            if (core != text && TryDirect(core, out direct))
            {
                result = string.Concat(prefix, direct, suffix);
                return true;
            }
            if (core != text && _map.TryGetValue(core, out identity) && identity == core)
            {
                result = text;
                return true;
            }

            if (core.IndexOf('\r') >= 0)
            {
                var normCore = core.Replace("\r\n", "\n");
                if (TryDirect(normCore, out direct))
                {
                    result = string.Concat(prefix, direct, suffix);
                    return true;
                }
            }

            var stripped = Tag.Replace(core, "");
            var trimmed = stripped.Trim();
            if (trimmed.Length > 0 && trimmed.Length != stripped.Length)
            {
                string trimmedHit;
                if (_trimmedIndex.TryGetValue(trimmed, out trimmedHit))
                {
                    result = string.Concat(prefix, trimmedHit, suffix);
                    return true;
                }
            }

            if (stripped.Length <= MaxFormatInputLength)
            {
                var viaMasked = TryFormatMaskedNumbers(stripped);
                if (viaMasked != null)
                {
                    result = string.Concat(prefix, viaMasked, suffix);
                    return true;
                }

                var viaFormat = TryFormat(stripped);
                if (viaFormat != null)
                {
                    result = string.Concat(prefix, viaFormat, suffix);
                    return true;
                }
            }

            if (stripped.Length <= MaxShortTemplateInputLength)
            {
                var viaShortcut = TryShortcut(stripped);
                if (viaShortcut != null)
                {
                    result = string.Concat(prefix, viaShortcut, suffix);
                    return true;
                }

                var viaSegment = TrySegment(stripped);
                if (viaSegment != null)
                {
                    result = string.Concat(prefix, viaSegment, suffix);
                    return true;
                }
            }

            result = null;
            return false;
        }

        private string TryFormatMaskedNumbers(string stripped)
        {
            var masked = MaskNumbers(stripped);
            if (masked.Item1 == stripped) return null;
            string template;
            if (!_map.TryGetValue(masked.Item1, out template) || template == masked.Item1)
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

        private string TryTranslatePartHeading(string core)
        {
            if (core.IndexOf('#') < 0 || core.IndexOf("  <color=", StringComparison.Ordinal) < 0)
                return null;
            var m = PartNumberHeading.Match(core);
            if (!m.Success) return null;

            var partName = m.Groups[1].Value;
            var tail = m.Groups[2].Value;
            var changed = false;

            string translatedPart;
            if (TryDirect(partName, out translatedPart))
            {
                partName = translatedPart;
                changed = true;
            }

            if (m.Groups[3].Success)
            {
                var sub = m.Groups[3].Value;
                string translatedSub;
                if (TryDirect(sub, out translatedSub))
                {
                    var cut = tail.Length - sub.Length;
                    tail = string.Concat(tail.Substring(0, cut), translatedSub);
                    changed = true;
                }
            }

            return changed ? string.Concat(partName, tail) : null;
        }

        private string TryTranslateAlignedCard(string core)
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
                if (TryDirect(body, out hit))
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

        private string TryTranslateMetadataBlock(string block)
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
                if (!TryTranslateAtomic(line, out hit)) return null;
                if (hit != line)
                {
                    lines[i] = hit;
                    changed = true;
                }
            }
            return changed ? string.Join("\n", lines) : null;
        }

        private string TryTranslateParagraphs(string core)
        {
            if (string.IsNullOrEmpty(core)) return null;
            var normalized = core.IndexOf('\r') >= 0 ? core.Replace("\r\n", "\n") : core;
            if (normalized.IndexOf("\n\n", StringComparison.Ordinal) < 0) return null;

            var paragraphs = normalized.Split(new[] { "\n\n" }, StringSplitOptions.None);
            var changed = false;
            var leadingMetadataTranslated = false;

            for (var i = 0; i < paragraphs.Length; i++)
            {
                var p = paragraphs[i];
                if (string.IsNullOrWhiteSpace(p) || !HasAsciiLetter(p)) continue;

                string translated = TranslateSingleParagraph(p);
                if (translated == null)
                {
                    var meta = TryTranslateMetadataBlock(p);
                    if (meta != null)
                    {
                        paragraphs[i] = meta;
                        changed = true;
                        if (i == 0) leadingMetadataTranslated = true;
                        continue;
                    }
                    // 房间详情页等场景中，首段为标准元数据头、后续为房主自由简介，保留后续原文不回滚首段。
                    if (leadingMetadataTranslated) continue;
                    return null;
                }

                if (translated != p)
                {
                    paragraphs[i] = translated;
                    changed = true;
                }
            }
            return changed ? string.Join("\n\n", paragraphs) : null;
        }

        private string TranslateSingleParagraph(string p)
        {
            string hit;
            if (TryTranslateAtomic(p, out hit)) return hit;

            var parts = Unwrap(p);
            var trimmed = parts.Item2.Trim();
            if (trimmed.Length > 0 && trimmed.Length != parts.Item2.Length)
            {
                if (TryDirect(trimmed, out hit))
                    return string.Concat(parts.Item1, hit, parts.Item3);
                if (_trimmedIndex.TryGetValue(trimmed, out hit))
                    return string.Concat(parts.Item1, hit, parts.Item3);
            }
            return null;
        }

        private string TryShortcut(string s)
        {
            var own = BucketOf(s);
            for (var pass = 0; pass < 2; pass++)
            {
                var key = pass == 0 ? own : '\0';
                if (pass == 1 && key == own) break;

                List<ShortcutEntry> list;
                if (!_shortcutIndex.TryGetValue(key, out list)) continue;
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

        private string TrySegment(string s)
        {
            var own = BucketOf(s);
            for (var pass = 0; pass < 2; pass++)
            {
                var key = pass == 0 ? own : '\0';
                if (pass == 1 && key == own) break;

                List<SegmentEntry> list;
                if (!_segmentIndex.TryGetValue(key, out list)) continue;
                for (var i = 0; i < list.Count; i++)
                {
                    var e = list[i];
                    // 单行 {*} 模板不得跨行吞并多行文本，避免 "Game Version: {*}" 吃掉后续段落。
                    if (!e.AllowNewline && s.IndexOf('\n') >= 0) continue;
                    var segs = e.Parts;
                    if (!s.StartsWith(segs[0], StringComparison.Ordinal)) continue;

                    var pos = segs[0].Length;
                    var caps = new List<string>(segs.Length - 1);
                    var matched = true;

                    for (var p = 1; p < segs.Length - 1; p++)
                    {
                        var at = s.IndexOf(segs[p], pos, StringComparison.Ordinal);
                        if (at < 0) { matched = false; break; }
                        caps.Add(s.Substring(pos, at - pos));
                        pos = at + segs[p].Length;
                    }
                    if (!matched) continue;

                    var tail = segs[segs.Length - 1];
                    if (!s.EndsWith(tail, StringComparison.Ordinal)) continue;
                    var tailStart = s.Length - tail.Length;
                    if (tailStart < pos) continue;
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

        private bool TryDirect(string key, out string value)
        {
            if (_map.TryGetValue(key, out value) && value != key) return true;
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
                    var boundary = nextIdx == gt || s[nextIdx] == '=' || s[nextIdx] == ' ' || s[nextIdx] == '/';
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
