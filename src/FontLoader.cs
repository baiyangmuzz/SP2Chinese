using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;

namespace SP2Chinese
{
    /// <summary>
    /// Builds TMP font assets that can actually render the translated text.
    ///
    /// A single 2048x2048 atlas only holds roughly a thousand CJK glyphs, which is far fewer
    /// than the ~1600 characters the dictionary needs (and much fewer than the ~3800 needed to
    /// also cover player/chat text). Everything that does not fit comes out as a tofu box, so
    /// the atlas is created large and pre-populated, spilling into extra atlases when needed.
    /// </summary>
    public static class FontLoader
    {
        public static readonly List<TMPro.TMP_FontAsset> Assets = new List<TMPro.TMP_FontAsset>();
        public static int TotalGlyphs;
        public static string MissingPath;

        private const int SamplingPointSize = 45;
        private const int AtlasPadding = 4;
        private const int AtlasSize = 4096;
        private const int BatchSize = 128;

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

        public static void Setup(string usedCharacters)
        {
            // 重建前记下旧资产：Setup() 清空 Assets 后，场景里活着的 TMP_Text 仍指向
            // 旧 asset（CJK 会重新变豆腐块，直到该文本下一次被 set_text）。重建后立即
            // 把指向旧资产的组件切到新主图集 —— Ensure() 里"重建是最后手段"的副作用。
            var old = new HashSet<TMPro.TMP_FontAsset>(Assets);
            Assets.Clear();
            TotalGlyphs = 0;

            var wanted = new SortedSet<int>();
            for (var c = 0x20; c <= 0x7E; c++) wanted.Add(c);
            foreach (var c in CommonChars.Text) wanted.Add(c);
            foreach (var c in usedCharacters ?? string.Empty) wanted.Add(c);
            for (var c = 0x3000; c <= 0x303F; c++) wanted.Add(c);
            for (var c = 0xFF01; c <= 0xFF60; c++) wanted.Add(c);
            foreach (var c in "\u00b7\u00ae\u00b0\u2014\u2018\u2019\u201c\u201d\u2026\u2192\u25b2\u25bc\u00d7\u00f7")
                wanted.Add(c);

            var pending = new List<int>(wanted);
            var total = pending.Count;
            var unresolved = new List<int>();
            var path = PickFont();
            var perAtlas = 0;

            for (var pass = 0; pass < 5 && pending.Count > 0; pass++)
            {
                // First atlas is large enough for the whole translation; any spillover atlas is
                // smaller so a surprise overflow cannot balloon VRAM usage.
                var size = pass == 0 ? AtlasSize : AtlasSize / 2;
                var asset = Make(path, size);
                if (asset == null) break;

                var leftover = Populate(asset, pending);
                var fitted = pending.Count - leftover.Count;
                Debug.Log("[SP2Chinese] atlas " + (pass + 1) + " (" + size + "px): " + fitted +
                          " glyphs, " + leftover.Count + " left");

                if (fitted == 0 || leftover.Count == pending.Count)
                {
                    UnityEngine.Object.Destroy(asset);
                    unresolved = leftover;
                    break;
                }

                Assets.Add(asset);
                TotalGlyphs += fitted;
                if (perAtlas == 0) perAtlas = fitted;

                pending = leftover;
            }

            // 若溢出了多张图集，把前面已装满的图集切回 Static，只保留最后一张为 Dynamic
            // （这样既避免 TMP 在满图集上反复尝试排布，又保留生僻聊天字的动态补字能力）。
            for (var i = 0; i < Assets.Count - 1; i++)
                if (Assets[i] != null) Assets[i].atlasPopulationMode = TMPro.AtlasPopulationMode.Static;

            if (pending.Count > 0 && unresolved.Count == 0) unresolved = pending;
            if (unresolved.Count > 0 && perAtlas > 0)
                Debug.LogWarning("[SP2Chinese] one atlas holds about " + perAtlas +
                                 " glyphs but " + total + " were requested");

            Register();
            if (old.Count > 0 && Assets.Count > 0) Repoint(old, Assets[0]);
            WriteMissingReport(unresolved);
        }

        /// <summary>
        /// Adds characters that a hot-reloaded dictionary introduced into the atlases that
        /// already exist. Rebuilding from scratch is the last resort, because every live
        /// TMP_Text still points at the old assets and a rebuild makes the whole UI swap fonts.
        /// </summary>
        public static void Ensure(string usedCharacters)
        {
            if (Assets.Count == 0)
            {
                Setup(usedCharacters);
                return;
            }

            var seen = new HashSet<int>();
            var pending = new List<int>();
            foreach (var c in usedCharacters ?? string.Empty)
                if (c > 127 && seen.Add(c)) pending.Add(c);
            if (pending.Count == 0) return;

            var missing = new List<int>();
            foreach (var code in pending)
            {
                var have = false;
                for (var i = 0; i < Assets.Count; i++)
                {
                    if (Assets[i] != null && Assets[i].HasCharacter(code))
                    {
                        have = true;
                        break;
                    }
                }
                if (!have) missing.Add(code);
            }
            if (missing.Count == 0) return;

            Debug.Log("[SP2Chinese] dictionary reload: " + missing.Count +
                      " new glyphs, extending atlas");
            for (var i = 0; i < Assets.Count && missing.Count > 0; i++)
            {
                if (Assets[i] == null) continue;
                var prevMode = Assets[i].atlasPopulationMode;
                var left = Populate(Assets[i], missing);
                TotalGlyphs += missing.Count - left.Count;
                if (left.Count > 0 || prevMode == TMPro.AtlasPopulationMode.Static)
                    Assets[i].atlasPopulationMode = TMPro.AtlasPopulationMode.Static;
                missing = left;
            }

            if (missing.Count > 0)
            {
                Debug.LogWarning("[SP2Chinese] atlas full, rebuilding; " +
                                 missing.Count + " glyphs still missing");
                Setup(usedCharacters);
            }
        }

        private static string PickFont()
        {
            // 允许 SP2_FONT 指定字体文件（非 Windows / Wine / 精简系统可用），
            // 其次是环境变量 WINDIR 下的 Fonts 目录，最后才是硬编码的 Windows 路径。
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

        private static TMPro.TMP_FontAsset Make(string path, int size)
        {
            if (path == null) return null;
            try
            {
                return TMPro.TMP_FontAsset.CreateFontAsset(path, 0, SamplingPointSize, AtlasPadding,
                    UnityEngine.TextCore.LowLevel.GlyphRenderMode.SDFAA, size, size);
            }
            catch (Exception e)
            {
                Debug.LogWarning("[SP2Chinese] font creation failed: " + e.Message);
                return null;
            }
        }

        /// <summary>Adds <paramref name="codes"/> to the atlas, returns the ones that did not fit.</summary>
        private static List<int> Populate(TMPro.TMP_FontAsset asset, List<int> codes)
        {
            asset.atlasPopulationMode = TMPro.AtlasPopulationMode.Dynamic;

            var leftover = new List<int>();
            var leftoverSet = new HashSet<int>();
            for (var i = 0; i < codes.Count; i += BatchSize)
            {
                var n = Math.Min(BatchSize, codes.Count - i);
                var batch = new uint[n];
                for (var j = 0; j < n; j++) batch[j] = (uint)codes[i + j];

                uint[] missing = null;
                try
                {
                    asset.TryAddCharacters(batch, out missing, false);
                }
                catch (Exception e)
                {
                    Debug.LogWarning("[SP2Chinese] TryAddCharacters failed: " + e.Message);
                    for (var j = 0; j < n; j++)
                    {
                        var c = codes[i + j];
                        if (leftoverSet.Add(c)) leftover.Add(c);
                    }
                    continue;
                }

                if (missing == null) continue;
                foreach (var m in missing)
                {
                    var c = (int)m;
                    if (leftoverSet.Add(c)) leftover.Add(c);
                }
            }

            // Keep the request order stable for the next atlas.
            leftover.Sort();
            return leftover;
        }

        /// <summary>把仍指向旧图集的活动中文本组件切到重建后的新主图集。</summary>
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

        private static void Register()
        {
            var list = TMPro.TMP_Settings.fallbackFontAssets;
            if (list == null) list = new List<TMPro.TMP_FontAsset>();

            for (var i = 0; i < Assets.Count; i++)
            {
                var asset = Assets[i];
                asset.name = "SP2ZhFallback" + (i == 0 ? "" : i.ToString(CultureInfo.InvariantCulture));

                var table = asset.fontWeightTable;
                if (table != null)
                {
                    for (var w = 0; w < table.Length; w++)
                    {
                        var pair = new TMPro.TMP_FontWeightPair
                        {
                            regularTypeface = asset,
                            italicTypeface = asset
                        };
                        table[w] = pair;
                    }
                }

                if (!list.Contains(asset)) list.Add(asset);
            }

            TMPro.TMP_Settings.fallbackFontAssets = list;
        }

        private static void WriteMissingReport(List<int> unresolved)
        {
            if (MissingPath == null) return;
            if (unresolved.Count > 0)
            {
                var sb = new StringBuilder();
                sb.Append("# ").Append(unresolved.Count).Append(" characters did not fit into the font atlas.")
                    .AppendLine();
                foreach (var c in unresolved) sb.Append(c).Append('\t').AppendLine(((char)c).ToString());
                try { File.WriteAllText(MissingPath, sb.ToString(), new UTF8Encoding(false)); }
                catch { /* ignore */ }
            }
            else if (File.Exists(MissingPath))
            {
                try { File.Delete(MissingPath); }
                catch { /* ignore */ }
            }
        }
    }
}
