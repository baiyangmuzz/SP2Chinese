# -*- coding: utf-8 -*-
"""manifest.json 的 RSA 签名验签（纯标准库，供 check_dist / sign_manifest 共用）。

签名格式：RSA-2048 + SHA-256 + PKCS#1 v1.5，detached 签名文件 manifest.json.sig
（base64 单行）。签名覆盖 manifest.json 的原始字节；任何字节改动（含换行符）都会失效。

公钥同时内嵌在三个消费端，改动密钥时必须同步更新：
  - dist/install.ps1（$script:ManifestPublicKeyXml）
  - dist/setup/src/ManifestSignature.cs（PublicKeyXml）
  - src/ManifestSignature.cs（ModulusBase64 / ExponentBase64）
本文件的 MODULUS_B64 / EXPONENT_B64 是它们的来源；tools/check_dist.py 会做一致性断言。
"""
import base64
import hashlib

# 2048-bit RSA public key (n, e=65537)。私钥只保存在本地 _keys/，不进仓库。
MODULUS_B64 = (
    "reDvLDpv6ojen8LRfYBb1MvVhuzhVwB05r8m8BsZjrIs7dmsfdK2xhWe8fuy+xPvCkjFwPM98AOu"
    "kYiDrSmjL9Kwbhp/oP9klJCtDGxqL7NtpG7Wnl7gGBYmVEHKRouXLTIKyGEBvcbloP5QE8fV1E2"
    "WduXleDLm8NyCeGvuP4pvprua3w2nI/pQNofxPQ18jHzmXFm9tg0iF0cWWK9MvZsOfv2vJKf2Poo"
    "tRzNnI77aQVB6FTRDZSJIWpUI7LYQJ0jrjeoTfIvu+48KgvxkkHDRfksyt4G2BZDs0ePL2qwJxZW"
    "Z+BOi3IXGzj7NOCmql6ZmWjW8rTgw7h7zs1rpnQ=="
)
EXPONENT_B64 = "AQAB"

# DigestInfo DER prefix for SHA-256 (RFC 8017, section 9.2).
_SHA256_DIGEST_INFO = bytes.fromhex("3031300d060960864801650304020105000420")


class SignatureError(Exception):
    pass


def _b64d(text):
    text = "".join(text.split())
    return base64.b64decode(text, validate=True)


def _int(b):
    return int.from_bytes(b, "big")


def public_key_xml():
    return ("<RSAKeyValue><Modulus>%s</Modulus><Exponent>%s</Exponent></RSAKeyValue>"
            % (MODULUS_B64, EXPONENT_B64))


def verify(data, signature_b64):
    """True when signature_b64 is a valid RSASSA-PKCS1-v1_5/SHA-256 signature of data."""
    try:
        sig = _b64d(signature_b64)
    except Exception:
        return False
    n = _b64d(MODULUS_B64)
    e = _int(_b64d(EXPONENT_B64))
    k = len(n)
    if len(sig) != k or k < 64:
        return False
    s = _int(sig)
    if s <= 0 or s >= _int(n):
        return False
    em = pow(s, e, _int(n)).to_bytes(k, "big")
    return em == emsa_pkcs1_v15_sha256(data, k)


def emsa_pkcs1_v15_sha256(data, k):
    t = _SHA256_DIGEST_INFO + hashlib.sha256(data).digest()
    if k < len(t) + 11:
        raise SignatureError("RSA key too short")
    return b"\x00\x01" + b"\xff" * (k - len(t) - 3) + b"\x00" + t


# ---------------------------------------------------------------- private key

def _read_tlv(buf, i):
    if i + 2 > len(buf):
        raise SignatureError("truncated DER")
    tag = buf[i]
    i += 1
    ln = buf[i]
    i += 1
    if ln & 0x80:
        cnt = ln & 0x7F
        if cnt == 0 or i + cnt > len(buf):
            raise SignatureError("bad DER length")
        ln = int.from_bytes(buf[i:i + cnt], "big")
        i += cnt
    if i + ln > len(buf):
        raise SignatureError("truncated DER value")
    return tag, buf[i:i + ln], i + ln


def load_private_key(path):
    """Parse a PKCS#1 PEM ('BEGIN RSA PRIVATE KEY'); returns (n, d, p, q, dp, dq, qinv)."""
    text = open(path, "r", encoding="ascii").read()
    if "BEGIN RSA PRIVATE KEY" not in text:
        raise SignatureError(
            "需要 PKCS#1 私钥（BEGIN RSA PRIVATE KEY）；"
            "可用 openssl genrsa -traditional 生成")
    body = "".join(line for line in text.splitlines() if not line.startswith("-----"))
    der = base64.b64decode("".join(body.split()), validate=True)
    tag, seq, _ = _read_tlv(der, 0)
    if tag != 0x30:
        raise SignatureError("bad DER sequence")
    vals = []
    i = 0
    while i < len(seq):
        tag, value, i = _read_tlv(seq, i)
        if tag != 0x02:
            raise SignatureError("bad DER integer")
        vals.append(_int(value))
    if len(vals) != 9:
        raise SignatureError("unexpected PKCS#1 field count")
    _, n, e, d, p, q, dp, dq, qinv = vals
    return n, e, d, p, q, dp, dq, qinv


def sign(data, private_key_path):
    n, e, d, p, q, dp, dq, qinv = load_private_key(private_key_path)
    if n != _int(_b64d(MODULUS_B64)):
        raise SignatureError("私钥与内嵌公钥不匹配：换密钥时三端公钥必须同步更新")
    k = (n.bit_length() + 7) // 8
    em = emsa_pkcs1_v15_sha256(data, k)
    m = _int(em)
    # CRT 加速（与直接 pow(m, d, n) 结果一致）
    m1 = pow(m % p, dp, p)
    m2 = pow(m % q, dq, q)
    h = (qinv * (m1 - m2)) % p
    s = m2 + h * q
    return s.to_bytes(k, "big")
