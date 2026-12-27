using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace SP2Chinese
{
    public partial class Translator
    {
        // 词库与构建号在同一目录提交。构建号最后替换，失败时只撤回已经写入的词库。
        internal void Install(string path, DictionaryUpdater.Download download)
        {
            string buildPath = Path.Combine(Path.GetDirectoryName(path), "dict.build");
            if (download.Build <= 0 || (File.Exists(path) && download.Build <= DictionaryUpdater.ReadLocalBuild(path)))
                throw new InvalidDataException("词库构建号未递增");
            string token = "." + Guid.NewGuid().ToString("N") + ".installing";
            string staged = path + token;
            string stagedBuild = buildPath + token;
            string backup = path + ".bak-auto";
            bool hadDictionary = File.Exists(path);
            try
            {
                File.WriteAllBytes(staged, download.Bytes);
                var actual = DictionaryUpdater.Sha256OfBytes(File.ReadAllBytes(staged));
                if (!string.Equals(actual, download.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("下载词库哈希不匹配");
                var next = DictionarySnapshot.Read(staged);
                File.WriteAllText(stagedBuild, download.Build.ToString(CultureInfo.InvariantCulture) + "\n",
                    new UTF8Encoding(false));

                if (hadDictionary) File.Replace(staged, path, backup);
                else File.Move(staged, path);
                try
                {
                    if (File.Exists(buildPath)) File.Replace(stagedBuild, buildPath, buildPath + ".bak-auto");
                    else File.Move(stagedBuild, buildPath);
                }
                catch (Exception failure)
                {
                    try
                    {
                        if (hadDictionary) File.Replace(backup, path, null);
                        else File.Delete(path);
                    }
                    catch (Exception restore)
                    {
                        throw new IOException("词库回滚失败，请检查 " + backup,
                            new AggregateException(failure, restore));
                    }
                    throw;
                }
                _snapshot = next;
            }
            finally
            {
                TryDelete(staged);
                TryDelete(stagedBuild);
            }
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    File.Delete(path);
            }
            catch { }
        }
    }
}
