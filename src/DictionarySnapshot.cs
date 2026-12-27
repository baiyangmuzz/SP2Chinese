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
        private sealed class DictionarySnapshot
        {
            internal readonly Dictionary<string, string> Map = new Dictionary<string, string>();
            internal readonly Dictionary<string, string> Cache = new Dictionary<string, string>();
            internal readonly Dictionary<char, List<FormatEntry>> Formats =
                new Dictionary<char, List<FormatEntry>>();
            internal readonly Dictionary<char, List<SegmentEntry>> Segments =
                new Dictionary<char, List<SegmentEntry>>();
            internal readonly Dictionary<char, List<ShortcutEntry>> Shortcuts =
                new Dictionary<char, List<ShortcutEntry>>();
            internal readonly Dictionary<string, string> Trimmed = new Dictionary<string, string>();
            internal readonly Dictionary<string, string[]> Blocks = new Dictionary<string, string[]>(StringComparer.Ordinal);
            internal readonly Dictionary<string, List<ContextRule>> ContextRules =
                new Dictionary<string, List<ContextRule>>(StringComparer.Ordinal);

            internal static DictionarySnapshot Read(string path)
            {
                var next = new DictionarySnapshot();
                using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var reader = new StreamReader(input, new UTF8Encoding(false, true), false))
                {
                    var number = 0;
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        number++;
                        if (number == 1) line = line.TrimStart('\uFEFF');
                        if (line.Length == 0) continue;
                        var tab = line.IndexOf('\t');
                        if (tab <= 0 || tab == line.Length - 1 || tab != line.LastIndexOf('\t'))
                            throw new InvalidDataException($"词库第 {number} 行格式错误");
                        var key = Unescape(line.Substring(0, tab));
                        var value = Unescape(line.Substring(tab + 1));
                        next.Add(key, value == "保留" ? key : value, number);
                    }
                }
                if (next.Map.Count == 0) throw new InvalidDataException("词库缺少普通词条");
                next.SortTemplates();
                return next;
            }

            private void Add(string key, string value, int line)
            {
                if (key.StartsWith(ContextPrefix, StringComparison.Ordinal))
                {
                    var split = key.IndexOf("::", ContextPrefix.Length, StringComparison.Ordinal);
                    if (split < 0 || split + 2 >= key.Length)
                        throw new InvalidDataException($"词库第 {line} 行上下文格式错误");
                    var scope = key.Substring(ContextPrefix.Length, split - ContextPrefix.Length).Trim();
                    var rules = Bucket(ContextRules, key.Substring(split + 2));
                    if (scope.Length == 0 || rules.Exists(r => string.Equals(r.Scope, scope, StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidDataException($"词库第 {line} 行上下文为空或重复");
                    rules.Add(new ContextRule { Scope = scope, Value = value });
                    return;
                }

                if (Map.ContainsKey(key)) throw new InvalidDataException($"词库第 {line} 行重复");
                Map.Add(key, value);
                IndexBlock(key, value);
                var trimmed = key.Trim();
                if (trimmed.Length > 0 && trimmed != key && !Trimmed.ContainsKey(trimmed))
                    Trimmed.Add(trimmed, value);

                if (key.IndexOf("Shortcut", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    var slot = Shortcut.Match(key);
                    if (slot.Success)
                    {
                        var suffix = key.Substring(slot.Index + slot.Length);
                        var prefix = key.Substring(0, slot.Index);
                        if (!Shortcut.IsMatch(suffix))
                            Bucket(Shortcuts, BucketOf(prefix)).Add(new ShortcutEntry
                            {
                                Prefix = prefix, Suffix = suffix, Value = value, Slot = slot.Value
                            });
                    }
                }

                IndexFormatRow(key, value);
                if (key.IndexOf(Wildcard, StringComparison.Ordinal) < 0) return;
                var parts = key.Split(WildcardSep, StringSplitOptions.None);
                var translations = value.Split(WildcardSep, StringSplitOptions.None);
                if (parts.Length != translations.Length)
                    throw new InvalidDataException($"词库第 {line} 行通配符不匹配");
                Bucket(Segments, BucketOf(parts[0])).Add(new SegmentEntry
                {
                    Parts = parts, ValueParts = translations, AllowNewline = key.IndexOf('\n') >= 0
                });
            }

            private void IndexBlock(string key, string value)
            {
                if (!IsBlock(key) || key == value) return;
                var source = BlockLines(key);
                var target = BlockLines(value);
                if (source.Length != target.Length) return;
                for (var i = 0; i < source.Length; i++)
                {
                    var original = ColorTag.Matches(source[i]);
                    var translated = ColorTag.Matches(target[i]);
                    if (original.Count != translated.Count) return;
                    for (var j = 0; j < original.Count; j++)
                        if (original[j].Value != translated[j].Value) return;
                }
                var signature = BlockSignature(source);
                // 版式归一化后存在多种译文时，仅允许精确匹配。
                if (Blocks.TryGetValue(signature, out var previous) &&
                    (previous == null || BlockSignature(previous) != BlockSignature(target)))
                    target = null;
                Blocks[signature] = target;
            }

            private static List<T> Bucket<K, T>(Dictionary<K, List<T>> index, K key)
            {
                if (!index.TryGetValue(key, out var items))
                    index.Add(key, items = new List<T>());
                return items;
            }

            private void SortTemplates()
            {
                foreach (var rules in ContextRules.Values)
                    rules.Sort((a, b) => b.Scope.Length.CompareTo(a.Scope.Length));
                foreach (var kv in Segments)
                    kv.Value.Sort((a, b) => FixedLength(b).CompareTo(FixedLength(a)));
                foreach (var kv in Shortcuts)
                    kv.Value.Sort((a, b) => (b.Prefix.Length + b.Suffix.Length)
                        .CompareTo(a.Prefix.Length + a.Suffix.Length));
                foreach (var kv in Formats)
                    kv.Value.Sort((a, b) =>
                    {
                        var byAnchor = b.AnchorChars.CompareTo(a.AnchorChars);
                        return byAnchor != 0 ? byAnchor : b.FixedLength.CompareTo(a.FixedLength);
                    });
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
                    var isFirstOccurrence = !slotGroup.TryGetValue(slot, out groupIndex);
                    if (isFirstOccurrence)
                    {
                        groupIndex = nextGroup;
                        slotGroup[slot] = groupIndex;
                    }
                    if (isFirstOccurrence && m.Index > 0 && IsAsciiLetter(key[m.Index - 1]))
                        pluralGroups.Add(groupIndex);

                    var numeric = IsNumericFormatSpecifier(m.Value);
                    pattern.Append('(').Append(numeric ? NumericRenderedValue : RenderedValue);
                    if (numeric && m.Value.IndexOf(":P", StringComparison.OrdinalIgnoreCase) >= 0)
                        pattern.Append("%?");
                    pattern.Append(')');
                    nextGroup++;
                    pos = m.Index + m.Length;
                    if (numeric && pos < key.Length && IsAsciiLetter(key[pos]))
                        pattern.Append(@"[ \t\u00a0\u202f]*");
                }
                pattern.Append(Regex.Escape(key.Substring(pos))).Append('$');

                // 纯 {0}/{1} 模板要求足够长的固定锚点，避免短键（如 "{0}HP"）进入正则回溯或误匹配自由文本。
                if (plain && pluralGroups.Count == 0 && anchorChars < 16) return;

                Regex rx;
                try
                {
                    // 长模板首次匹配时的即时编译可能耗尽匹配时限。
                    rx = new Regex(pattern.ToString(), RegexOptions.CultureInvariant, FormatRegexTimeout);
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
                if (leadingHole) Bucket(Formats, '\0').Add(entry);
                var ownBucket = BucketOf(key);
                if (!leadingHole && ownBucket != '\0') Bucket(Formats, ownBucket).Add(entry);
            }
        }
    }
}
