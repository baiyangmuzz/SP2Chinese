using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;

namespace SP2Chinese.Setup
{
    internal sealed class Payload
    {
        private const string ResourceName = "SP2Chinese.Setup.payload.zip";
        private const int MaxEntryBytes = 64 * 1024 * 1024;

        internal sealed class Entry
        {
            public string ArchiveName;
            public long Length;
        }

        private readonly Dictionary<string, Entry> _entries =
            new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);

        private Payload() { }

        internal static Payload Open()
        {
            return OpenCore(() => OpenResource());
        }

        internal static Payload OpenFromFile(string zipPath)
        {
            return OpenCore(() => File.OpenRead(zipPath));
        }

        private static Payload OpenCore(Func<Stream> opener)
        {
            var p = new Payload();
            using (Stream s = opener())
            using (var zip = new ZipArchive(s, ZipArchiveMode.Read))
            {
                foreach (ZipArchiveEntry e in zip.Entries)
                {
                    string name = e.FullName.Replace('\\', '/');
                    if (name.EndsWith("/")) continue;
                    p._entries.Add(name, new Entry { ArchiveName = e.FullName, Length = e.Length });
                }
            }
            p._opener = opener;
            return p;
        }

        private Func<Stream> _opener;

        internal long Size
        {
            get
            {
                long total = 0;
                foreach (var e in _entries.Values) total += e.Length;
                return total;
            }
        }

        internal void ValidateAllPaths()
        {
            foreach (string name in _entries.Keys)
            {
                if (name.StartsWith("\\") || name.StartsWith("/")
                    || (name.Length >= 2 && name[1] == ':')
                    || Path.IsPathRooted(name))
                    throw new InvalidDataException("安装包内含绝对路径：" + name);

                foreach (string seg in name.Split('/', '\\'))
                {
                    if (seg == "..")
                        throw new InvalidDataException("安装包内含上级目录引用：" + name);
                }
            }
        }

        internal bool Contains(string relativePath)
        {
            return _entries.ContainsKey(Normalize(relativePath));
        }

        internal byte[] Read(string relativePath)
        {
            string key = Normalize(relativePath);
            Func<Stream> opener = _opener ?? (Func<Stream>)OpenResource;
            using (Stream s = opener())
            using (var zip = new ZipArchive(s, ZipArchiveMode.Read))
            {
                ZipArchiveEntry e = _entries.TryGetValue(key, out var entry) ? zip.GetEntry(entry.ArchiveName) : null;
                if (e == null) throw new FileNotFoundException("payload 缺少文件：" + key);
                if (e.Length < 0 || e.Length > MaxEntryBytes)
                    throw new InvalidDataException("payload 条目体积超出允许范围：" + key);
                int initialCapacity = (int)Math.Min(e.Length, 1024 * 1024);
                using (Stream es = e.Open())
                using (var ms = new MemoryStream(initialCapacity))
                {
                    var buf = new byte[64 * 1024];
                    int n;
                    while ((n = es.Read(buf, 0, buf.Length)) > 0)
                    {
                        if (ms.Length + n > MaxEntryBytes)
                            throw new InvalidDataException("payload 解压体积超出允许范围：" + key);
                        ms.Write(buf, 0, n);
                    }
                    return ms.ToArray();
                }
            }
        }

        private static string Normalize(string p)
        {
            return (p ?? "").Replace('\\', '/').TrimStart('/');
        }

        private static Stream OpenResource()
        {
            Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName);
            if (s == null) throw new InvalidOperationException("安装包不完整：缺少内嵌 payload");
            return s;
        }

        // 哈希

        internal static string Sha256OfBytes(byte[] data)
        {
            using (var sha = SHA256.Create())
                return ToHex(sha.ComputeHash(data));
        }

        internal static string Sha256OfFile(string path)
        {
            using (var sha = SHA256.Create())
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete))
                return ToHex(sha.ComputeHash(fs));
        }

        private static string ToHex(byte[] hash)
        {
            var sb = new System.Text.StringBuilder(hash.Length * 2);
            foreach (byte b in hash) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }
    }
}
