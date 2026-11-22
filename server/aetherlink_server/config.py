import os
import secrets
from dataclasses import dataclass, field
from pathlib import Path


@dataclass
class Config:
    host: str = "127.0.0.1"
    port: int = 38740
    data_dir: Path = Path("./data")
    web_dir: Path = Path(__file__).resolve().parent.parent / "web"
    # 管理员密码: 明文或 pbkdf2_sha256$迭代$盐hex$哈希hex
    admin_password: str = ""
    # 主密钥: 加密数据库里的密码/代理/快速登录密钥, 并给会话签名. 丢了就解不开已存的密码.
    secret_key: bytes = field(default_factory=lambda: b"")
    # 对外地址, 给 agent 配置片段和插件环境变量用
    public_url: str = "https://aether.kanonouta.com"
    session_hours: int = 72
    # 只在请求来自这些前缀时信任 X-Forwarded-For / CF-Connecting-IP
    trusted_proxies: tuple = ("127.0.0.1", "::1")
    rpc_timeout: float = 30.0

    @classmethod
    def from_env(cls) -> "Config":
        cfg = cls()
        cfg.host = os.environ.get("HOST", cfg.host)
        cfg.port = int(os.environ.get("PORT", cfg.port))
        cfg.data_dir = Path(os.environ.get("DATA_DIR", str(cfg.data_dir)))
        if os.environ.get("WEB_DIR"):
            cfg.web_dir = Path(os.environ["WEB_DIR"])
        cfg.admin_password = os.environ.get("ADMIN_PASSWORD", "")
        cfg.public_url = os.environ.get("PUBLIC_URL", cfg.public_url).rstrip("/")
        cfg.session_hours = int(os.environ.get("SESSION_HOURS", cfg.session_hours))
        key = os.environ.get("SECRET_KEY", "")
        cfg.data_dir.mkdir(parents=True, exist_ok=True)
        if key:
            cfg.secret_key = bytes.fromhex(key) if _is_hex(key) else key.encode()
        else:
            # 没配就在数据目录生成一个并持久化 (权限 600)
            path = cfg.data_dir / "secret.key"
            if path.exists():
                cfg.secret_key = bytes.fromhex(path.read_text().strip())
            else:
                k = secrets.token_bytes(32)
                fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
                with os.fdopen(fd, "w") as f:
                    f.write(k.hex())
                cfg.secret_key = k
        if len(cfg.secret_key) < 16:
            raise SystemExit("SECRET_KEY 太短 (至少 16 字节)")
        return cfg


def _is_hex(s: str) -> bool:
    try:
        bytes.fromhex(s)
        return len(s) >= 32
    except ValueError:
        return False
