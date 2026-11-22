import argparse
import asyncio
import getpass
import json
import logging
import os
import sys
from pathlib import Path

from .crypto import hash_password


def load_env_file(path: Path):
    """KEY=VALUE 一行一个, # 开头是注释; 已经在环境变量里的不覆盖"""
    for line in path.read_text(encoding="utf-8").splitlines():
        line = line.strip()
        if not line or line.startswith("#") or "=" not in line:
            continue
        k, v = line.split("=", 1)
        os.environ.setdefault(k.strip(), v.strip())


def setup_logging():
    """日志写 DATA_DIR/server.log (轮转 5MB x 5); 有控制台时同时输出到控制台 (pythonw 后台运行时 stderr 是 None)"""
    from logging.handlers import RotatingFileHandler
    fmt = logging.Formatter("%(asctime)s %(levelname)s %(name)s: %(message)s")
    root = logging.getLogger()
    root.setLevel(logging.INFO)
    data_dir = Path(os.environ.get("DATA_DIR", "./data"))
    data_dir.mkdir(parents=True, exist_ok=True)
    fh = RotatingFileHandler(data_dir / "server.log", maxBytes=5 * 1024 * 1024, backupCount=5, encoding="utf-8")
    fh.setFormatter(fmt)
    root.addHandler(fh)
    if sys.stderr is not None:
        sh = logging.StreamHandler()
        sh.setFormatter(fmt)
        root.addHandler(sh)


def ask_password() -> str:
    pw = getpass.getpass("管理密码: ")
    if not pw:
        sys.exit("密码不能为空")
    if pw != getpass.getpass("再输一次: "):
        sys.exit("两次不一致")
    return pw


def main():
    ap = argparse.ArgumentParser(prog="aetherlink_server")
    ap.add_argument("command", nargs="?", default="serve", choices=["serve", "hash-password", "init-local", "add-agent"])
    ap.add_argument("name", nargs="?", help="add-agent: 训练机名字")
    ap.add_argument("--env", help="先读取这个 KEY=VALUE 文件 (本机测试用 local.env)")
    ap.add_argument("--password-hash", help="init-local: 直接用这个 pbkdf2 哈希, 不再询问密码")
    ap.add_argument("--out", help="add-agent: agent.json 写到这里 (默认打印)")
    args = ap.parse_args()

    if args.command == "hash-password":
        print(hash_password(ask_password()))
        return

    if args.command == "init-local":
        # 本机测试: 生成 local.env (只监听 127.0.0.1, 数据放 ./data, 密码存哈希)
        target = Path(args.env or "local.env")
        if target.exists():
            sys.exit(f"{target} 已存在, 要重设就先删掉它")
        if args.password_hash:
            if not args.password_hash.startswith("pbkdf2_sha256$"):
                sys.exit("--password-hash 要是 hash-password 生成的 pbkdf2_sha256$... 格式")
            pw_hash = args.password_hash
        else:
            print("设置本机网页 (http://127.0.0.1:38740) 的管理密码")
            pw_hash = hash_password(ask_password())
        target.write_text(
            "# Aetherlink 本机测试配置, 不要提交\n"
            "HOST=127.0.0.1\nPORT=38740\nDATA_DIR=./data\n"
            "PUBLIC_URL=http://127.0.0.1:38740\n"
            f"ADMIN_PASSWORD={pw_hash}\n",
            encoding="utf-8",
        )
        print(f"已写入 {target.resolve()}")
        return

    if args.env:
        load_env_file(Path(args.env))

    if args.command == "add-agent":
        # 不用开网页: 直接在数据库里新建 (已存在就换新 token), 输出 agent.json
        if not args.name:
            sys.exit("用法: add-agent 名字 [--out agent.json]")
        from .app import build
        app = build()
        conf = app.create_agent(args.name, rotate=True)["config"]
        conf.setdefault("roamingPath", "")
        text = json.dumps(conf, ensure_ascii=False, indent=2)
        if args.out:
            Path(args.out).write_text(text + "\n", encoding="utf-8")
            print(f"已写入 {Path(args.out).resolve()}")
        else:
            print(text)
        return

    setup_logging()
    from .app import build

    async def run():
        app = build()
        srv = await app.start()
        logging.getLogger("aetherlink").info("网页: http://%s:%s  对外地址: %s", app.cfg.host, app.cfg.port, app.cfg.public_url)
        async with srv:
            await srv.serve_forever()

    try:
        asyncio.run(run())
    except KeyboardInterrupt:
        pass
    except Exception:
        logging.getLogger("aetherlink").exception("服务端退出")
        raise


if __name__ == "__main__":
    main()
