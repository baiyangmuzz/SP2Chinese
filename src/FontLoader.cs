using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

namespace SP2Chinese
{
    /// <summary>
    /// 1024px 动态多图集中文字体加载器。
    /// 启动时一次性预热 ASCII、常用标点及词库实际用到的全部汉字（约 1,800 字，耗时低于 0.6 秒），
    /// 兼顾快速启动与全界面零补字顿挫；联机聊天或热更新产生的新字符由 EnsureText 动态补入。
    /// </summary>
    public static class FontLoader
    {
        public static readonly List<TMPro.TMP_FontAsset> Assets = new List<TMPro.TMP_FontAsset>();
        public static int TotalGlyphs;

        private const int SamplingPointSize = 45;
        private const int AtlasPadding = 4;
        private const int AtlasSize = 1024;
        private const int BatchSize = 128;

        private const string CommonPunctuation =
            "\u00b7\u00ae\u00b0\u2014\u2018\u2019\u201c\u201d\u2026\u2192\u25b2\u25bc\u00d7\u00f7" +
            "\u3001\u3002\uff01\uff08\uff09\uff0c\uff1a\uff1b\uff1f\u300a\u300b\u3010\u3011";

        private static TMPro.TMP_FontAsset _primary;
        private static readonly HashSet<int> KnownChars = new HashSet<int>();

        private static readonly string[] Files =
        {
            @"C:\Windows\Fonts\msyhbd.ttc",
            @"C:\Windows\Fonts\msyh.ttc",
            @"C:\Windows\Fonts\simhei.ttf",
            @"C:\Windows\Fonts\Deng.ttf",
            @"C:\Windows\Fonts\msyhl.ttc",
            @"C:\Windows\Fonts\simkai.ttf",
            @"C:\Windows\Fonts\STSONG.TTF"
        };

        public static void Setup()
        {
            Setup(null);
        }

        public static void Setup(IEnumerable<int> preloadChars)
        {
            var old = new HashSet<TMPro.TMP_FontAsset>(Assets);
            Assets.Clear();
            _primary = null;
            KnownChars.Clear();
            TotalGlyphs = 0;

            var path = PickFont();
            var asset = Make(path);
            if (asset == null)
            {
                Register(old);
                return;
            }

            _primary = asset;
            Assets.Add(asset);

            var warmup = new List<int>(2048);
            for (var c = 0x20; c <= 0x7E; c++)
            {
                if (KnownChars.Add(c)) warmup.Add(c);
            }
            for (var i = 0; i < CommonPunctuation.Length; i++)
            {
                var c = (int)CommonPunctuation[i];
                if (KnownChars.Add(c)) warmup.Add(c);
            }
            if (preloadChars != null)
            {
                foreach (var c in preloadChars)
                {
                    if (c > 127 && KnownChars.Add(c)) warmup.Add(c);
                }
            }

            TotalGlyphs += Populate(asset, warmup);

            Register(old);
            if (old.Count > 0) Repoint(old, asset);
        }

        public static void Ensure()
        {
            Ensure(null);
        }

        public static void Ensure(IEnumerable<int> preloadChars)
        {
            if (_primary == null || Assets.Count == 0)
            {
                Setup(preloadChars);
                return;
            }
            if (preloadChars == null) return;

            List<int> missing = null;
            foreach (var c in preloadChars)
                CollectMissingChar(c, ref missing);
            if (missing != null) TotalGlyphs += Populate(_primary, missing);
        }

        public static void EnsureText(string text)
        {
            if (string.IsNullOrEmpty(text) || _primary == null) return;
            List<int> missing = null;
            for (var i = 0; i < text.Length; i++)
                CollectMissingChar(text[i], ref missing);
            if (missing != null) TotalGlyphs += Populate(_primary, missing);
        }

        public static void EnsureText(StringBuilder sb)
        {
            if (sb == null || sb.Length == 0 || _primary == null) return;
            List<int> missing = null;
            for (var i = 0; i < sb.Length; i++)
                CollectMissingChar(sb[i], ref missing);
            if (missing != null) TotalGlyphs += Populate(_primary, missing);
        }

        private static void CollectMissingChar(int c, ref List<int> missing)
        {
            if (c <= 127 || !KnownChars.Add(c)) return;
            if (missing == null) missing = new List<int>();
            missing.Add(c);
        }

        private static string PickFont()
        {
            var custom = Environment.GetEnvironmentVariable("SP2_FONT");
            if (!string.IsNullOrEmpty(custom) && File.Exists(custom)) return custom;

            var windir = Environment.GetEnvironmentVariable("WINDIR");
            foreach (var f in Files)
            {
                if (File.Exists(f)) return f;
                if (!string.IsNullOrEmpty(windir))
                {
                    var alt = Path.Combine(windir, "Fonts", Path.GetFileName(f));
                    if (File.Exists(alt)) return alt;
                }
            }
            return null;
        }

        private static TMPro.TMP_FontAsset Make(string path)
        {
            if (path == null) return null;
            try
            {
                var asset = TMPro.TMP_FontAsset.CreateFontAsset(
                    path, 0, SamplingPointSize, AtlasPadding,
                    UnityEngine.TextCore.LowLevel.GlyphRenderMode.SDFAA, AtlasSize, AtlasSize);
                if (asset != null)
                {
                    asset.atlasPopulationMode = TMPro.AtlasPopulationMode.Dynamic;
                    asset.getFontFeatures = false;
                    asset.isMultiAtlasTexturesEnabled = true;
                    UnityEngine.Object.DontDestroyOnLoad(asset);
                }
                return asset;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[SP2Chinese] font creation failed: " + e.Message);
                return null;
            }
        }

        private static int Populate(TMPro.TMP_FontAsset asset, List<int> codes)
        {
            var added = 0;
            for (var i = 0; i < codes.Count; i += BatchSize)
            {
                var n = Math.Min(BatchSize, codes.Count - i);
                var batch = new uint[n];
                for (var j = 0; j < n; j++) batch[j] = (uint)codes[i + j];

                uint[] missing = null;
                try
                {
                    asset.TryAddCharacters(batch, out missing, false);
                    added += n - (missing != null ? missing.Length : 0);
                }
                catch (Exception e)
                {
                    Debug.LogWarning("[SP2Chinese] TryAddCharacters failed: " + e.Message);
                }
            }
            return added;
        }

        private static void Repoint(HashSet<TMPro.TMP_FontAsset> old, TMPro.TMP_FontAsset replacement)
        {
            if (replacement == null) return;
            try
            {
                foreach (var t in Resources.FindObjectsOfTypeAll<TMPro.TMP_Text>())
                {
                    if (t == null || !t.gameObject.scene.IsValid()) continue;
                    if (old.Contains(t.font)) t.font = replacement;
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[SP2Chinese] repoint after atlas rebuild failed: " + e.Message);
            }
        }

        private static void Register(HashSet<TMPro.TMP_FontAsset> old)
        {
            var list = TMPro.TMP_Settings.fallbackFontAssets;
            if (list == null) list = new List<TMPro.TMP_FontAsset>();
            if (old != null && old.Count > 0)
                list.RemoveAll(a => old.Contains(a));

            if (_primary != null)
            {
                _primary.name = "SP2ZhFallback";

                var table = _primary.fontWeightTable;
                if (table != null)
                {
                    for (var w = 0; w < table.Length; w++)
                    {
                        table[w] = new TMPro.TMP_FontWeightPair
                        {
                            regularTypeface = _primary,
                            italicTypeface = _primary
                        };
                    }
                }

                if (!list.Contains(_primary)) list.Add(_primary);
            }

            TMPro.TMP_Settings.fallbackFontAssets = list;
        }
    }
}
