using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace SP2Chinese.Setup
{
    /// <summary>
    /// 提权安装器统一的文件系统安全原语：拒绝符号链接/目录联接穿透、拒绝多硬链接目标、
    /// 安全递归删除与随机临时子目录创建。
    /// </summary>
    internal static class PathSafety
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct BY_HANDLE_FILE_INFORMATION
        {
            public uint FileAttributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
            public uint VolumeSerialNumber;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint NumberOfLinks;
            public uint FileIndexHigh;
            public uint FileIndexLow;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(
            SafeFileHandle hFile, out BY_HANDLE_FILE_INFORMATION lpFileInformation);

        internal static bool IsReparsePoint(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            try
            {
                if (!File.Exists(path) && !Directory.Exists(path)) return false;
                return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
            }
            catch
            {
                return true;
            }
        }

        internal static bool HasReparsePoint(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return true;
            try
            {
                string full = Path.GetFullPath(path);
                if (IsReparsePoint(full)) return true;
                DirectoryInfo dir = Directory.Exists(full)
                    ? new DirectoryInfo(full).Parent
                    : new FileInfo(full).Directory;
                while (dir != null)
                {
                    if (dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) != 0)
                        return true;
                    dir = dir.Parent;
                }
                return false;
            }
            catch
            {
                return true;
            }
        }

        internal static void EnsureNoReparsePoint(string path, string what)
        {
            if (HasReparsePoint(path))
                throw new IOException(what + " 路径包含符号链接或目录联接，已拒绝操作：" + path);
        }

        internal static bool HasSingleHardLink(string fullPath)
        {
            try
            {
                if (!File.Exists(fullPath) || IsReparsePoint(fullPath)) return false;
                using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read,
                    FileShare.Read | FileShare.Delete))
                {
                    if (!GetFileInformationByHandle(fs.SafeFileHandle, out BY_HANDLE_FILE_INFORMATION fi))
                        return false;
                    return fi.NumberOfLinks == 1;
                }
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 递归删除目录但不穿越符号链接或目录联接（.NET Framework 4.8 下 Directory.Delete(true)
        /// 可能删除链接目标内部文件）。
        /// </summary>
        internal static void SafeDeleteDirectory(string path)
        {
            if (string.IsNullOrEmpty(path) || !Directory.Exists(path)) return;
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                Directory.Delete(path, false);
                return;
            }

            foreach (string file in Directory.GetFiles(path))
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0)
                {
                    try { File.SetAttributes(file, FileAttributes.Normal); } catch { }
                }
                File.Delete(file);
            }

            foreach (string sub in Directory.GetDirectories(path))
                SafeDeleteDirectory(sub);

            Directory.Delete(path, false);
        }

        internal static string CreateSecureTempFilePath(string prefix, string fileName)
        {
            string tempRoot = Path.GetFullPath(Path.GetTempPath());
            EnsureNoReparsePoint(tempRoot, "临时目录");
            string dir = Path.Combine(tempRoot, prefix + "-" + Guid.NewGuid().ToString("N").Substring(0, 12));
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, fileName);
        }

        internal static void WriteNewFile(string path, byte[] data)
        {
            EnsureNoReparsePoint(Path.GetDirectoryName(path), "目标目录");
            using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                fs.Write(data, 0, data.Length);
        }

        internal static void MoveFileWithRetry(string src, string dst, int attempts = 12)
        {
            Exception last = null;
            for (int i = 0; i < attempts; i++)
            {
                try
                {
                    if (!IsReparsePoint(src))
                    {
                        try { File.SetAttributes(src, FileAttributes.Normal); } catch { }
                    }
                    File.Move(src, dst);
                    return;
                }
                catch (Exception ex)
                {
                    last = ex;
                    Thread.Sleep(200);
                }
            }
            throw last ?? new IOException("无法移动文件：" + src);
        }

        internal static void MoveDirectoryWithRetry(string src, string dst, int attempts = 12)
        {
            Exception last = null;
            for (int i = 0; i < attempts; i++)
            {
                try
                {
                    Directory.Move(src, dst);
                    return;
                }
                catch (Exception ex)
                {
                    last = ex;
                    Thread.Sleep(200);
                }
            }
            throw last ?? new IOException("无法移动目录：" + src);
        }

        internal static void DeleteFileWithRetry(string path, int attempts = 12)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
            for (int i = 0; i < attempts; i++)
            {
                try
                {
                    if (!IsReparsePoint(path))
                    {
                        try { File.SetAttributes(path, FileAttributes.Normal); } catch { }
                    }
                    File.Delete(path);
                    return;
                }
                catch { Thread.Sleep(200); }
            }
        }
    }
}
