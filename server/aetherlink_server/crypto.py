"""标准库加密工具.

secretbox: 派生两把子密钥, 用 HMAC-SHA256 作 PRF 的 CTR 模式加密, 再对 nonce+密文做 HMAC-SHA256 认证 (encrypt-then-MAC).
只用来保护数据库里的账号密码 / 代理认证 / 快速登录密钥, 防止数据库文件单独泄露.
"""
import base64
import hashlib
import hmac
import json
import secrets
import time

_VERSION = b"a1"


class SecretBox:
    def __init__(self, master: bytes):
        self._enc = hmac.new(master, b"aetherlink/enc", hashlib.sha256).digest()
        self._mac = hmac.new(master, b"aetherlink/mac", hashlib.sha256).digest()
        self._sig = hmac.new(master, b"aetherlink/sig", hashlib.sha256).digest()

    def _stream(self, nonce: bytes, n: int) -> bytes:
        out = bytearray()
        counter = 0
        while len(out) < n:
            out += hmac.new(self._enc, nonce + counter.to_bytes(8, "big"), hashlib.sha256).digest()
            counter += 1
        return bytes(out[:n])

    def encrypt(self, plaintext: str | None) -> str | None:
        if plaintext is None or plaintext == "":
            return plaintext
        data = plaintext.encode("utf-8")
        nonce = secrets.token_bytes(16)
        ct = bytes(a ^ b for a, b in zip(data, self._stream(nonce, len(data))))
        tag = hmac.new(self._mac, _VERSION + nonce + ct, hashlib.sha256).digest()
        return (_VERSION + b"." + base64.urlsafe_b64encode(nonce + ct + tag)).decode()

    def decrypt(self, token: str | None) -> str | None:
        if token is None or token == "":
            return token
        if not token.startswith(_VERSION.decode() + "."):
            raise ValueError("未知的密文格式")
        raw = base64.urlsafe_b64decode(token[3:].encode())
        if len(raw) < 48:
            raise ValueError("密文过短")
        nonce, ct, tag = raw[:16], raw[16:-32], raw[-32:]
        want = hmac.new(self._mac, _VERSION + nonce + ct, hashlib.sha256).digest()
        if not hmac.compare_digest(tag, want):
            raise ValueError("密文校验失败 (SECRET_KEY 不一致?)")
        return bytes(a ^ b for a, b in zip(ct, self._stream(nonce, len(ct)))).decode("utf-8")

    # ---- 会话签名 ----
    def sign(self, payload: dict) -> str:
        body = base64.urlsafe_b64encode(json.dumps(payload, separators=(",", ":")).encode()).rstrip(b"=")
        sig = base64.urlsafe_b64encode(hmac.new(self._sig, body, hashlib.sha256).digest()).rstrip(b"=")
        return (body + b"." + sig).decode()

    def verify(self, token: str) -> dict | None:
        try:
            body, sig = token.encode().split(b".", 1)
        except ValueError:
            return None
        want = base64.urlsafe_b64encode(hmac.new(self._sig, body, hashlib.sha256).digest()).rstrip(b"=")
        if not hmac.compare_digest(sig, want):
            return None
        try:
            payload = json.loads(base64.urlsafe_b64decode(body + b"=" * (-len(body) % 4)))
        except (ValueError, json.JSONDecodeError):
            return None
        if payload.get("exp", 0) < time.time():
            return None
        return payload


def new_token(prefix: str) -> str:
    return f"{prefix}_{secrets.token_urlsafe(32)}"


def token_hash(token: str) -> str:
    return hashlib.sha256(token.encode()).hexdigest()


def hash_password(password: str, iterations: int = 310_000) -> str:
    salt = secrets.token_bytes(16)
    dk = hashlib.pbkdf2_hmac("sha256", password.encode(), salt, iterations)
    return f"pbkdf2_sha256${iterations}${salt.hex()}${dk.hex()}"


def check_password(password: str, stored: str) -> bool:
    if not stored:
        return False
    if stored.startswith("pbkdf2_sha256$"):
        try:
            _, it, salt, dk = stored.split("$")
            got = hashlib.pbkdf2_hmac("sha256", password.encode(), bytes.fromhex(salt), int(it))
            return hmac.compare_digest(got.hex(), dk)
        except ValueError:
            return False
    return hmac.compare_digest(password.encode(), stored.encode())
