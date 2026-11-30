using System;
using System.Security.Cryptography;

namespace SP2Chinese.Setup
{
    /// <summary>
    /// manifest.json 的 detached 签名校验（RSA-2048 / SHA-256 / PKCS#1 v1.5）。
    /// 签名文件为 manifest.json.sig（base64），覆盖 manifest 的原始字节。
    /// 公钥与 tools/manifest_sig.py、src/ManifestSignature.cs、dist/install.ps1 保持一致。
    /// </summary>
    internal static class ManifestSignature
    {
        internal const string PublicKeyXml =
            "<RSAKeyValue><Modulus>reDvLDpv6ojen8LRfYBb1MvVhuzhVwB05r8m8BsZjrIs7dmsfdK2xhWe" +
            "8fuy+xPvCkjFwPM98AOukYiDrSmjL9Kwbhp/oP9klJCtDGxqL7NtpG7Wnl7gGBYmVEHKRouXLTIKyG" +
            "EBvcbloP5QE8fV1E2WduXleDLm8NyCeGvuP4pvprua3w2nI/pQNofxPQ18jHzmXFm9tg0iF0cWWK9M" +
            "vZsOfv2vJKf2PootRzNnI77aQVB6FTRDZSJIWpUI7LYQJ0jrjeoTfIvu+48KgvxkkHDRfksyt4G2BZ" +
            "Ds0ePL2qwJxZWZ+BOi3IXGzj7NOCmql6ZmWjW8rTgw7h7zs1rpnQ==</Modulus><Exponent>AQAB</Exponent>" +
            "</RSAKeyValue>";

        internal static bool Verify(byte[] data, string signatureBase64)
        {
            if (data == null || data.Length == 0 || string.IsNullOrEmpty(signatureBase64)) return false;
            try
            {
                byte[] signature = Convert.FromBase64String(signatureBase64.Trim());
                using (var rsa = new RSACryptoServiceProvider())
                {
                    rsa.PersistKeyInCsp = false;
                    rsa.FromXmlString(PublicKeyXml);
                    return rsa.VerifyData(data, CryptoConfig.MapNameToOID("SHA256"), signature);
                }
            }
            catch
            {
                return false;
            }
        }
    }
}
