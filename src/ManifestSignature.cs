using System;
using System.Security.Cryptography;

namespace SP2Chinese
{
    /// <summary>
    /// manifest.json 的 detached 签名校验（RSA-2048 / SHA-256 / PKCS#1 v1.5）。
    /// 签名文件为 manifest.json.sig（base64），覆盖 manifest 的原始字节。
    /// 由插件与安装器共享编译，公钥与 tools/manifest_sig.py、dist/install.ps1 必须一致。
    /// </summary>
    internal static class ManifestSignature
    {
        private const int MaxSignatureBase64Length = 1024;
        private const string ModulusBase64 =
            "reDvLDpv6ojen8LRfYBb1MvVhuzhVwB05r8m8BsZjrIs7dmsfdK2xhWe8fuy+xPvCkjFwPM98AOu" +
            "kYiDrSmjL9Kwbhp/oP9klJCtDGxqL7NtpG7Wnl7gGBYmVEHKRouXLTIKyGEBvcbloP5QE8fV1E2" +
            "WduXleDLm8NyCeGvuP4pvprua3w2nI/pQNofxPQ18jHzmXFm9tg0iF0cWWK9MvZsOfv2vJKf2Poo" +
            "tRzNnI77aQVB6FTRDZSJIWpUI7LYQJ0jrjeoTfIvu+48KgvxkkHDRfksyt4G2BZDs0ePL2qwJxZW" +
            "Z+BOi3IXGzj7NOCmql6ZmWjW8rTgw7h7zs1rpnQ==";

        private const string ExponentBase64 = "AQAB";

        internal static bool Verify(byte[] data, string signatureBase64)
        {
            if (data == null || data.Length == 0 || string.IsNullOrEmpty(signatureBase64)) return false;
            if (signatureBase64.Length > MaxSignatureBase64Length) return false;
            try
            {
                var signature = Convert.FromBase64String(signatureBase64.Trim());
                var parameters = new RSAParameters
                {
                    Modulus = Convert.FromBase64String(ModulusBase64),
                    Exponent = Convert.FromBase64String(ExponentBase64)
                };
                using (var rsa = RSA.Create())
                {
                    rsa.ImportParameters(parameters);
                    return rsa.VerifyData(data, signature, HashAlgorithmName.SHA256,
                                          RSASignaturePadding.Pkcs1);
                }
            }
            catch
            {
                return false;
            }
        }
    }
}
