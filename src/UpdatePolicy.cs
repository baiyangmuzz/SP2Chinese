using System;
using System.Globalization;

namespace SP2Chinese
{
    internal static class UpdatePolicy
    {
        internal static bool IsNewer(string remote, string local)
        {
            return TryCompareVersions(remote, local, out int order) && order > 0;
        }

        internal static string DictionaryUnavailableReason(string remoteVersion, string localVersion,
            long remoteBuild, long localBuild, string remoteId, string localId)
        {
            if (!TryCompareVersions(remoteVersion, localVersion, out int order) || order > 0)
                return "请先确认插件版本并更新完整安装包";
            if (remoteBuild <= 0 || string.IsNullOrEmpty(remoteId))
                return "清单缺少有效的词库版本或构建号";
            if (remoteBuild <= localBuild || string.Equals(remoteId, localId, StringComparison.OrdinalIgnoreCase))
                return "词库已是最新（本地 build " + localBuild + "）";
            return null;
        }

        /// <summary>任意段数版本号比较，按 SemVer 规则处理 -prerelease/+build，无法解析时返回 false。</summary>
        internal static bool TryCompareVersions(string a, string b, out int result)
        {
            result = 0;
            if (!TryParseVersion(a, out int[] pa, out string[] preA)) return false;
            if (!TryParseVersion(b, out int[] pb, out string[] preB)) return false;

            int len = Math.Max(pa.Length, pb.Length);
            for (int i = 0; i < len; i++)
            {
                int va = i < pa.Length ? pa[i] : 0;
                int vb = i < pb.Length ? pb[i] : 0;
                if (va != vb) { result = va.CompareTo(vb); return true; }
            }

            if (preA.Length == 0 && preB.Length == 0) return true;
            if (preA.Length == 0) { result = 1; return true; }
            if (preB.Length == 0) { result = -1; return true; }

            int preLen = Math.Min(preA.Length, preB.Length);
            for (int i = 0; i < preLen; i++)
            {
                if (string.Equals(preA[i], preB[i], StringComparison.Ordinal)) continue;
                bool numA = int.TryParse(preA[i], NumberStyles.None, CultureInfo.InvariantCulture, out int na);
                bool numB = int.TryParse(preB[i], NumberStyles.None, CultureInfo.InvariantCulture, out int nb);
                if (numA && numB) { result = na.CompareTo(nb); return true; }
                if (numA != numB) { result = numA ? -1 : 1; return true; }
                result = string.CompareOrdinal(preA[i], preB[i]);
                return true;
            }
            result = preA.Length.CompareTo(preB.Length);
            return true;
        }

        private static bool TryParseVersion(string raw, out int[] parts, out string[] prerelease)
        {
            parts = null;
            prerelease = null;
            if (string.IsNullOrWhiteSpace(raw)) return false;

            string s = raw.Trim();
            if (s.Length > 0 && (s[0] == 'v' || s[0] == 'V')) s = s.Substring(1);
            int plus = s.IndexOf('+');
            if (plus >= 0) s = s.Substring(0, plus);

            string prePart = null;
            int dash = s.IndexOf('-');
            if (dash >= 0)
            {
                prePart = s.Substring(dash + 1);
                if (string.IsNullOrEmpty(prePart)) return false;
                s = s.Substring(0, dash);
            }

            string[] segs = s.Split('.');
            if (segs.Length == 0) return false;
            parts = new int[segs.Length];
            for (int i = 0; i < segs.Length; i++)
            {
                if (segs[i].Length == 0
                    || !int.TryParse(segs[i], NumberStyles.None, CultureInfo.InvariantCulture, out parts[i]))
                    return false;
            }

            if (prePart == null)
            {
                prerelease = new string[0];
                return true;
            }

            string[] preSegs = prePart.Split('.');
            for (int i = 0; i < preSegs.Length; i++)
                if (string.IsNullOrEmpty(preSegs[i])) return false;
            prerelease = preSegs;
            return true;
        }
    }
}
