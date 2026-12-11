using System;
using System.Collections.Generic;
using TMPro;

namespace SP2Chinese
{
    internal static class FontLoader
    {
        private static readonly string[] Families =
        {
            "Microsoft YaHei", "Microsoft YaHei UI", "SimHei",
            "DengXian", "SimSun", "Noto Sans CJK SC"
        };

        private static readonly string[] Styles = { "Regular", "Normal", "" };

        public static TMP_FontAsset Setup()
        {
            TMP_FontAsset font = null;
            foreach (var fam in Families)
            {
                foreach (var sty in Styles)
                {
                    try
                    {
                        font = TMP_FontAsset.CreateFontAsset(fam, sty, 90);
                    }
                    catch
                    {
                        font = null;
                    }
                    if (font != null) break;
                }
                if (font != null) break;
            }

            if (font == null) return null;

            font.atlasPopulationMode = AtlasPopulationMode.Dynamic;
            font.fallbackFontAssetTable = new List<TMP_FontAsset>();

            foreach (var f in TMP_Settings.fallbackFontAssets)
                font.fallbackFontAssetTable.Add(f);

            var list = TMP_Settings.defaultFontAsset.fallbackFontAssetTable;
            if (list == null)
            {
                list = new List<TMP_FontAsset>();
                TMP_Settings.defaultFontAsset.fallbackFontAssetTable = list;
            }
            list.Add(font);
            return font;
        }
    }
}
