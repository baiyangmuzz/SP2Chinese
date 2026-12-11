using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace SP2Chinese
{
    public class Translator
    {
        public static Translator I;

        private readonly Dictionary<string, string> _map = new Dictionary<string, string>();
        private readonly HashSet<string> _logged = new HashSet<string>();
        private int _logCount;
        private readonly string _logPath;

        private static readonly Regex Tag = new Regex(@"<[^>]+>", RegexOptions.Compiled);
        private static readonly Regex Number = new Regex(@"[-+]?\d+(?:[.,]\d+)?(?:[eE][-+]?\d+)?", RegexOptions.Compiled);
        private static readonly Regex NameOf = new Regex(@"^[A-Za-z_][A-Za-z0-9_.]*$", RegexOptions.Compiled);
        private static readonly Regex SelfClose = new Regex(@"^<[^>]+/>$", RegexOptions.Compiled);

        public Translator(string dictPath, string logPath)
        {
            _logPath = logPath;
            Load(dictPath);
            I = this;
        }

        public void Load(string path)
        {
            _map.Clear();
            foreach (var line in File.ReadAllLines(path))
            {
                if (string.IsNullOrEmpty(line)) continue;
                var p = line.IndexOf('\t');
                if (p <= 0) continue;
                var k = line.Substring(0, p);
                var v = line.Substring(p + 1);
                _map[k] = v;
            }
        }

        public string Apply(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            if (TryDirect(s, out var r)) return r;

            var core = Unwrap(s);
            if (core == null) return Miss(s);

            if (TryDirect(core, out r))
            {
                var prefix = s.Substring(0, (s.Length - core.Length) / 2);
                return prefix + r + prefix;
            }

            var key = Tag.Replace(core, "");
            key = Number.Replace(key, "0");
            if (TryDirect(key, out r))
            {
                var prefix = s.Substring(0, (s.Length - core.Length) / 2);
                return prefix + r + prefix;
            }
            return Miss(s);
        }

        private bool TryDirect(string key, out string r)
        {
            if (_map.TryGetValue(key, out r)) return true;
            var t = key.Trim();
            if (t != key && _map.TryGetValue(t, out r)) return true;
            r = null;
            return false;
        }

        private static string Unwrap(string s)
        {
            if (s.Length < 2 || s[0] != '<') return null;
            var depth = 0;
            for (var i = 0; i < s.Length; i++)
            {
                if (s[i] == '<')
                {
                    if (i + 1 < s.Length && s[i + 1] == '/') depth--;
                    else if (s[i] != '<' || i + 1 >= s.Length || s[i + 1] != '/') depth++;
                }
                if (depth == 0 && i < s.Length - 1) return null;
            }
            var inner = Tag.Replace(s, "");
            if (inner.Length == 0 || SelfClose.IsMatch(s)) return null;
            return s.Length == inner.Length ? null : inner;
        }

        private static string MaskNumbers(string s)
        {
            return Number.Replace(s, "0");
        }

        private string Miss(string s)
        {
            if (s.Length > 200) return s;
            if (NameOf.IsMatch(s) || SelfClose.IsMatch(s)) return s;
            if (_logged.Add(s) && _logCount < 500)
            {
                _logCount++;
                File.AppendAllText(_logPath, s.Replace("\r", " ").Replace("\n", " ") + Environment.NewLine);
            }
            return s;
        }
    }
}
