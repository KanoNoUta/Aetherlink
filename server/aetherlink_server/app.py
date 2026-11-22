"""Aetherlink HTTP API + WebSocket 路由."""
import asyncio
import json
import logging
import re
import time
import urllib.parse

from . import __version__, devices
from .config import Config
from .crypto import SecretBox, check_password, new_token, token_hash
from .db import Database
from .httpd import HttpError, Request, Response, Router, Server, WebSocket, json_response
from .hub import AgentPeer, ClientPeer, Hub
from .loot import LootMixin
from .duties import duties_public
from .orders import LOOT_DUTY, OrdersMixin
from .travel import TravelMixin

log = logging.getLogger("aetherlink.app")

LOGIN_TYPES = ["Static", "Slide", "QRCode", "QuickLogin", "WeGame"]
LOGIN_TYPE_NAMES = {"Static": "账号密码", "Slide": "一键登录", "QRCode": "扫码登录", "QuickLogin": "快速登录", "WeGame": "WeGame"}
# 服务器列表拿不到时的兜底 (国服大区)
FALLBACK_AREAS = [
    {"AreaID": "1", "AreaName": "陆行鸟"},
    {"AreaID": "6", "AreaName": "莫古力"},
    {"AreaID": "7", "AreaName": "猫小胖"},
    {"AreaID": "8", "AreaName": "豆豆柴"},
]
FALLBACK_WORLDS = {
    "陆行鸟": ["红玉海", "神意之地", "拉诺西亚", "幻影群岛", "萌芽池", "宇宙和音", "沃仙曦染", "晨曦王座"],
    "莫古力": ["白银乡", "白金幻象", "神拳痕", "潮风亭", "旅人栈桥", "拂晓之间", "龙巢神殿", "梦羽宝境"],
    "猫小胖": ["紫水栈桥", "延夏", "静语庄园", "摩杜纳", "海猫茶屋", "柔风海湾", "琥珀原"],
    "豆豆柴": ["水晶塔", "银泪湖", "太阳海岸", "伊修加德", "红茶川"],
}
RANDOM_WORLD = "*"
DEFAULT_AGENT_SETTINGS = {
    "gamePath": "",
    "enableDalamud": True,
    "dalamudLoadMethod": "EntryPoint",
    "dalamudInjectionDelayMs": 0,
    "maxClients": 8,
    "encryptArguments": True,
    "additionalLaunchArgs": "",
    "autoScanRoles": True,
    "unlockMultiInstance": True,
    "autoEnterGame": True,
    "pluginPath": "",
}
SESSION_COOKIE = "al_session"


def mask_proxy(url: str) -> str:
    try:
        u = urllib.parse.urlsplit(url)
    except ValueError:
        return "?"
    if u.username is None:
        return url
    host = u.hostname or ""
    port = f":{u.port}" if u.port else ""
    return f"{u.scheme}://{urllib.parse.unquote(u.username)}:***@{host}{port}"


def validate_proxy(url: str) -> str:
    url = (url or "").strip()
    # 兼容 host:port:user:pass 这种常见格式
    m = re.fullmatch(r"([\w.\-]+):(\d+):([^:]+):(.+)", url)
    if m:
        host, port, user, pwd = m.groups()
        url = f"socks5://{urllib.parse.quote(user, safe='')}:{urllib.parse.quote(pwd, safe='')}@{host}:{port}"
    elif re.fullmatch(r"[\w.\-]+:\d+", url):
        url = "socks5://" + url
    try:
        u = urllib.parse.urlsplit(url)
        port = u.port
    except ValueError:
        raise HttpError(400, f"代理地址无效: {url}")
    if u.scheme not in ("http", "socks5", "socks5h", "socks4", "socks4a") or not u.hostname:
        raise HttpError(400, "代理只支持 http:// 或 socks5:// (可带 用户:密码@)")
    if port is None and u.scheme == "http":
        raise HttpError(400, "代理地址需要端口")
    return url


class App(TravelMixin, LootMixin, OrdersMixin):
    def __init__(self, cfg: Config):
        self.cfg = cfg
        self.db = Database(cfg.data_dir / "aetherlink.db")
        self.box = SecretBox(cfg.secret_key)
        self.hub = Hub(cfg.rpc_timeout)
        self.router = Router()
        self.failed_logins: dict[str, list[float]] = {}
        self.travel: dict[int, dict] = {}  # 跨区进入进度
        self.loot_busy: set[int] = set()  # 正在读低保的账号
        self._register()
        self.server = Server(self.router, cfg.web_dir, self._auth_middleware, cfg.trusted_proxies)

    # ================= 基础 =================
    async def start(self):
        srv = await self.server.start(self.cfg.host, self.cfg.port)
        asyncio.get_running_loop().create_task(self._housekeeping())
        log.info("Aetherlink %s 监听 %s:%s", __version__, self.cfg.host, self.cfg.port)
        return srv

    STALE_SEC = 75

    async def _housekeeping(self):
        while True:
            await asyncio.sleep(20)
            now = time.time()
            for peer in list(self.hub.agents.values()) + list(self.hub.clients.values()):
                try:
                    await peer.ws.ping()
                except Exception:
                    pass
            # 游戏被关掉 / 卡死时连接可能不断: 75 秒没收到任何帧 (含 pong) 就当离线, 卡片随之更新
            mono = time.monotonic()
            for peer in list(self.hub.clients.values()) + list(self.hub.agents.values()):
                if mono - getattr(peer.ws, "last_recv", mono) > self.STALE_SEC:
                    log.info("连接 %s 超过 %ss 没有响应, 断开", getattr(peer, "key", "?"), self.STALE_SEC)
                    try:
                        await peer.ws.close(1001, "stale")
                    except Exception:
                        pass
            for ip, ts in list(self.failed_logins.items()):
                self.failed_logins[ip] = [t for t in ts if now - t < 600]
                if not self.failed_logins[ip]:
                    self.failed_logins.pop(ip, None)

    def event(self, level: str, source: str, message: str, data: dict | None = None):
        ev = self.db.add_event(level, source, message, data)
        self.hub.fire("event", ev)
        (log.warning if level in ("warn", "error") else log.info)("[%s] %s", source, message)
        return ev

    async def _auth_middleware(self, req: Request, handler):
        if getattr(handler, "public", False):
            return
        token = req.cookie(SESSION_COOKIE) or ""
        auth = req.headers.get("authorization", "")
        if auth.lower().startswith("bearer "):
            token = auth[7:].strip()
        payload = self.box.verify(token) if token else None
        if not payload or payload.get("kind") != "admin":
            raise HttpError(401, "未登录")
        req.user = payload

    def _register(self):
        r = self.router

        def public(fn):
            fn.public = True
            return fn

        # ---- auth ----
        @r.route("POST", "/api/login")
        @public
        async def login(req: Request):
            ip = req.peer
            recent = [t for t in self.failed_logins.get(ip, []) if time.time() - t < 600]
            if len(recent) >= 10:
                raise HttpError(429, "密码错误次数过多, 10 分钟后再试")
            body = req.json()
            if not self.cfg.admin_password:
                raise HttpError(503, "服务器没有配置 ADMIN_PASSWORD")
            if not check_password(str(body.get("password", "")), self.cfg.admin_password):
                self.failed_logins.setdefault(ip, []).append(time.time())
                self.event("warn", "auth", f"管理密码错误 ({ip})")
                raise HttpError(403, "密码错误")
            exp = time.time() + self.cfg.session_hours * 3600
            token = self.box.sign({"kind": "admin", "exp": exp, "iat": time.time()})
            resp = json_response({"ok": True, "exp": exp})
            host = req.headers.get("host", "")
            secure = not host.startswith(("127.0.0.1", "localhost", "[::1]"))
            resp.set_cookie(SESSION_COOKIE, token, max_age=self.cfg.session_hours * 3600, secure=secure, same_site="Strict")
            self.event("info", "auth", f"管理员登录 ({ip})")
            return resp

        @r.route("POST", "/api/logout")
        @public
        async def logout(req: Request):
            resp = json_response({"ok": True})
            resp.set_cookie(SESSION_COOKIE, "", max_age=0)
            return resp

        @r.route("GET", "/api/me")
        async def me(req: Request):
            return {"ok": True, "version": __version__, "publicUrl": self.cfg.public_url, "loginTypes": LOGIN_TYPES, "loginTypeNames": LOGIN_TYPE_NAMES}

        @r.route("GET", "/api/health")
        @public
        async def health(req: Request):
            return {"ok": True, "version": __version__, "agents": len(self.hub.agents), "clients": len(self.hub.clients)}

        # ---- 总览 ----
        @r.route("GET", "/api/overview")
        async def overview(req: Request):
            return {
                "agents": self._agents_list(),
                "clients": self._clients_list(),
                "prompts": self.hub.live_prompts(),
                "jobs": sorted(self.hub.jobs.values(), key=lambda j: -j["createdAt"])[:50],
                "counts": {
                    "accounts": self.db.one("SELECT COUNT(*) n FROM accounts")["n"],
                    "devices": self.db.one("SELECT COUNT(*) n FROM device_profiles")["n"],
                    "proxies": self.db.one("SELECT COUNT(*) n FROM proxies")["n"],
                    "agentsOnline": len(self.hub.agents),
                    "clientsOnline": len(self.hub.clients),
                },
                "events": self._events(limit=50),
            }

        @r.route("GET", "/api/events")
        async def events(req: Request):
            return self._events(int(req.q("after", 0) or 0), min(int(req.q("limit", 200) or 200), 1000))

        @r.route("GET", "/api/areas")
        async def areas(req: Request):
            return self._areas()

        @r.route("GET", "/api/dc-areas")
        async def dc_areas(req: Request):
            """大区 -> 小区列表 (选小区用)"""
            return self._dc_worlds()

        # ---- 机器码 ----
        @r.route("GET", "/api/devices")
        async def devices_list(req: Request):
            rows = self.db.q(
                "SELECT d.*, a.id AS account_id, a.label AS account_label FROM device_profiles d "
                "LEFT JOIN accounts a ON a.device_profile_id=d.id ORDER BY d.id DESC"
            )
            for d in rows:
                d["cas_cid"] = devices.cas_cid(d["mac"])
            return rows

        @r.route("POST", "/api/devices/generate")
        async def devices_generate(req: Request):
            n = max(1, min(int(req.json().get("count", 1)), 500))
            ids = [self._new_device()["id"] for _ in range(n)]
            self.event("info", "device", f"生成 {n} 套随机机器码")
            return {"ok": True, "ids": ids}

        @r.route("POST", "/api/devices")
        async def devices_create(req: Request):
            b = req.json()
            mac = devices.normalize_mac(str(b.get("mac", "")))
            host = devices.normalize_host(str(b.get("host_name", "")))
            if not re.fullmatch(r"([0-9A-F]{2}-){5}[0-9A-F]{2}", mac) or not host:
                raise HttpError(400, "MAC 格式应为 AA-BB-CC-DD-EE-FF, 主机名不能为空")
            if self.db.one("SELECT id FROM device_profiles WHERE mac=?", (mac,)):
                raise HttpError(409, "这个 MAC 已经存在")
            did = self.db.insert("device_profiles", {
                "device_id": devices.device_id(mac, host), "mac": mac, "host_name": host,
                "source": b.get("source", "manual") if b.get("source") in ("manual", "real") else "manual",
                "note": str(b.get("note", ""))[:200], "created_at": time.time(),
            })
            return {"ok": True, "id": did}

        @r.route("PATCH", "/api/devices/{id}")
        async def devices_patch(req: Request):
            self.db.update("device_profiles", "id", int(req.params["id"]), {"note": str(req.json().get("note", ""))[:200]})
            return {"ok": True}

        @r.route("DELETE", "/api/devices/{id}")
        async def devices_delete(req: Request):
            did = int(req.params["id"])
            if self.db.one("SELECT id FROM accounts WHERE device_profile_id=?", (did,)) and not req.q("force"):
                raise HttpError(409, "这套机器码绑着账号, 先解绑或换码")
            self.db.exec("DELETE FROM device_profiles WHERE id=?", (did,))
            return {"ok": True}

        # ---- 代理 ----
        @r.route("GET", "/api/proxies")
        async def proxies_list(req: Request):
            rows = self.db.q(
                "SELECT p.id,p.name,p.display,p.enabled,p.note,p.last_test_at,p.last_test_ok,p.last_latency_ms,p.last_ip,p.last_error,p.created_at,"
                "a.id AS account_id, a.label AS account_label FROM proxies p LEFT JOIN accounts a ON a.proxy_id=p.id ORDER BY p.id DESC"
            )
            return rows

        @r.route("POST", "/api/proxies")
        async def proxies_create(req: Request):
            b = req.json()
            pid = self._add_proxy(str(b.get("url", "")), str(b.get("name", "")), str(b.get("note", "")))
            return {"ok": True, "id": pid}

        @r.route("POST", "/api/proxies/import")
        async def proxies_import(req: Request):
            text = str(req.json().get("text", ""))
            added, errors = 0, []
            for i, line in enumerate(text.splitlines(), 1):
                line = line.strip()
                if not line or line.startswith("#"):
                    continue
                name, url = "", line
                if "," in line and not line.lower().startswith(("http", "socks")) or re.match(r"^[^,]+,\s*(http|socks)", line):
                    name, _, url = line.partition(",")
                try:
                    self._add_proxy(url.strip(), name.strip(), "")
                    added += 1
                except HttpError as e:
                    errors.append(f"第 {i} 行: {e.message}")
            self.event("info", "proxy", f"导入代理 {added} 条" + (f", 失败 {len(errors)} 条" if errors else ""))
            return {"ok": True, "added": added, "errors": errors}

        @r.route("PATCH", "/api/proxies/{id}")
        async def proxies_patch(req: Request):
            b = req.json()
            row = {}
            if "url" in b and b["url"]:
                url = validate_proxy(str(b["url"]))
                row["url_enc"] = self.box.encrypt(url)
                row["display"] = mask_proxy(url)
            for k in ("name", "note"):
                if k in b:
                    row[k] = str(b[k])[:200]
            if "enabled" in b:
                row["enabled"] = 1 if b["enabled"] else 0
            self.db.update("proxies", "id", int(req.params["id"]), row)
            return {"ok": True}

        @r.route("DELETE", "/api/proxies/{id}")
        async def proxies_delete(req: Request):
            self.db.exec("DELETE FROM proxies WHERE id=?", (int(req.params["id"]),))
            return {"ok": True}

        @r.route("POST", "/api/proxies/{id}/test")
        async def proxies_test(req: Request):
            pid = int(req.params["id"])
            p = self.db.one("SELECT * FROM proxies WHERE id=?", (pid,))
            if not p:
                raise HttpError(404)
            agent_id = req.json().get("agentId") or self._any_agent_id()
            res = await self.hub.call(self.hub.agent(agent_id), "proxy.test", {"url": self.box.decrypt(p["url_enc"])}, timeout=40)
            res = res or {}
            self.db.update("proxies", "id", pid, {
                "last_test_at": time.time(), "last_test_ok": 1 if res.get("ok") else 0,
                "last_latency_ms": res.get("latencyMs"), "last_ip": res.get("ip"), "last_error": res.get("error"),
            })
            return res

        # ---- 训练机 ----
        @r.route("GET", "/api/agents")
        async def agents_list(req: Request):
            return self._agents_list()

        @r.route("POST", "/api/agents")
        async def agents_create(req: Request):
            return self.create_agent(str(req.json().get("name", "")))

        @r.route("POST", "/api/agents/{id}/token")
        async def agents_token(req: Request):
            aid = int(req.params["id"])
            token = new_token("agt")
            if not self.db.update("agents", "id", aid, {"token_hash": token_hash(token)}):
                raise HttpError(404)
            peer = self.hub.agents.get(aid)
            if peer:
                await peer.ws.close(4001, "token rotated")
            return {"ok": True, "token": token, "config": self._agent_config(token)}

        @r.route("PATCH", "/api/agents/{id}")
        async def agents_patch(req: Request):
            aid = int(req.params["id"])
            b = req.json()
            row = {}
            if b.get("name"):
                row["name"] = str(b["name"]).strip()[:60]
            if isinstance(b.get("settings"), dict):
                cur = self._agent_settings(aid)
                cur.update({k: v for k, v in b["settings"].items() if k in DEFAULT_AGENT_SETTINGS})
                row["settings"] = json.dumps(cur, ensure_ascii=False)
            self.db.update("agents", "id", aid, row)
            peer = self.hub.agents.get(aid)
            if peer and "settings" in row:
                try:
                    await peer.send({"type": "settings", "settings": json.loads(row["settings"])})
                except ConnectionError:
                    pass
            return {"ok": True}

        @r.route("DELETE", "/api/agents/{id}")
        async def agents_delete(req: Request):
            aid = int(req.params["id"])
            peer = self.hub.agents.get(aid)
            if peer:
                await peer.ws.close(4001, "deleted")
            self.db.exec("DELETE FROM agents WHERE id=?", (aid,))
            return {"ok": True}

        @r.route("POST", "/api/agents/{id}/rpc")
        async def agents_rpc(req: Request):
            b = req.json()
            return await self.hub.call(self.hub.agent(int(req.params["id"])), str(b.get("method")), b.get("params") or {}, timeout=float(b.get("timeout", 60)))

        # ---- 账号 ----
        @r.route("GET", "/api/accounts")
        async def accounts_list(req: Request):
            return [self._account_public(a) for a in self.db.q("SELECT * FROM accounts ORDER BY id")]

        @r.route("POST", "/api/accounts")
        async def accounts_create(req: Request):
            aid = self._create_account(req.json())
            return {"ok": True, "id": aid}

        @r.route("POST", "/api/accounts/import")
        async def accounts_import(req: Request):
            b = req.json()
            added, errors = 0, []
            for i, line in enumerate(str(b.get("text", "")).splitlines(), 1):
                line = line.strip()
                if not line or line.startswith("#"):
                    continue
                parts = [p.strip() for p in re.split(r"[,\t]", line)]
                data = {
                    "username": parts[0], "password": parts[1] if len(parts) > 1 else "",
                    "area_name": parts[2] if len(parts) > 2 else b.get("area_name", ""),
                    "label": parts[3] if len(parts) > 3 else parts[0],
                    "login_type": b.get("login_type", "Static"), "agent_id": b.get("agent_id"),
                    "auto_device": b.get("auto_device", True), "auto_proxy": b.get("auto_proxy", True),
                    "role": parts[4] if len(parts) > 4 and parts[4] else b.get("role", ""), "group_name": b.get("group_name", ""),
                }
                try:
                    self._create_account(data)
                    added += 1
                except HttpError as e:
                    errors.append(f"第 {i} 行: {e.message}")
            self.event("info", "account", f"导入账号 {added} 个" + (f", 失败 {len(errors)} 个" if errors else ""))
            return {"ok": True, "added": added, "errors": errors}

        @r.route("PATCH", "/api/accounts/{id}")
        async def accounts_patch(req: Request):
            aid = int(req.params["id"])
            self._get_account(aid)
            b = req.json()
            row = {}
            for k in ("label", "username", "tags", "note", "area_id", "area_name", "target_world", "group_name", "login_character"):
                if k in b:
                    row[k] = str(b[k] or "")[:200]
            if "role" in b:
                row["role"] = self._role(b["role"])
            if "login_type" in b:
                if b["login_type"] not in LOGIN_TYPES:
                    raise HttpError(400, "未知登录方式")
                row["login_type"] = b["login_type"]
            if b.get("password"):
                row["password_enc"] = self.box.encrypt(str(b["password"]))
            if b.get("clear_password"):
                row["password_enc"] = ""
            if b.get("clear_quick_secret"):
                row["quick_secret_enc"] = ""
            if "enable_dalamud" in b:
                row["enable_dalamud"] = 1 if b["enable_dalamud"] else 0
            if "agent_id" in b:
                row["agent_id"] = int(b["agent_id"]) if b["agent_id"] else None
            if row.get("login_character") and "area_name" not in b:
                # 选了进游戏角色: 大区跟着设成这个角色所在的区
                area = self._char_area(row["login_character"])
                if area:
                    row["area_name"] = area
                    row["area_id"] = ""
            if row.get("area_name") and not row.get("area_id"):
                row["area_id"] = self._area_id_by_name(row["area_name"])
            row["updated_at"] = time.time()
            self.db.update("accounts", "id", aid, row)
            return {"ok": True}

        @r.route("DELETE", "/api/accounts/{id}")
        async def accounts_delete(req: Request):
            aid = int(req.params["id"])
            acc = self._get_account(aid)
            self.db.exec("DELETE FROM accounts WHERE id=?", (aid,))
            if req.q("with_device") and acc["device_profile_id"]:
                self.db.exec("DELETE FROM device_profiles WHERE id=?", (acc["device_profile_id"],))
            self.event("info", "account", f"删除账号 {acc['label']}")
            return {"ok": True}

        @r.route("POST", "/api/accounts/{id}/device")
        async def accounts_device(req: Request):
            aid = int(req.params["id"])
            acc = self._get_account(aid)
            b = req.json()
            action = b.get("action", "random")
            old = acc["device_profile_id"]
            if action == "random":
                new_id = self._new_device(note=f"账号 {acc['label']}")["id"]
            elif action == "bind":
                new_id = int(b["device_profile_id"])
                if self.db.one("SELECT id FROM accounts WHERE device_profile_id=? AND id<>?", (new_id, aid)):
                    raise HttpError(409, "这套机器码已经绑了别的账号 (一号一码)")
            elif action == "unbind":
                new_id = None
            else:
                raise HttpError(400, "action 只能是 random / bind / unbind")
            self.db.update("accounts", "id", aid, {"device_profile_id": new_id, "updated_at": time.time()})
            if old and action == "random" and b.get("delete_old", True):
                self.db.exec("DELETE FROM device_profiles WHERE id=?", (old,))
            self.event("info", "device", f"账号 {acc['label']} 机器码: {action}")
            return {"ok": True, "device_profile_id": new_id}

        @r.route("POST", "/api/accounts/{id}/proxy")
        async def accounts_proxy(req: Request):
            aid = int(req.params["id"])
            acc = self._get_account(aid)
            b = req.json()
            pid = b.get("proxy_id")
            if pid == "auto":
                free = self._free_proxy()
                if not free:
                    raise HttpError(409, "没有空闲代理")
                pid = free["id"]
            elif pid:
                pid = int(pid)
                if self.db.one("SELECT id FROM accounts WHERE proxy_id=? AND id<>?", (pid, aid)):
                    raise HttpError(409, "这个代理已经绑了别的账号 (一号一 IP)")
            else:
                pid = None
            self.db.update("accounts", "id", aid, {"proxy_id": pid, "updated_at": time.time()})
            self.event("info", "proxy", f"账号 {acc['label']} 代理 → {pid or '直连'}")
            return {"ok": True, "proxy_id": pid}

        @r.route("POST", "/api/accounts/bind-all")
        async def accounts_bind_all(req: Request):
            b = req.json()
            nd = npx = 0
            for acc in self.db.q("SELECT * FROM accounts ORDER BY id"):
                if b.get("devices", True) and not acc["device_profile_id"]:
                    self.db.update("accounts", "id", acc["id"], {"device_profile_id": self._new_device(note=f"账号 {acc['label']}")["id"]})
                    nd += 1
                if b.get("proxies", True) and not acc["proxy_id"]:
                    free = self._free_proxy()
                    if free:
                        self.db.update("accounts", "id", acc["id"], {"proxy_id": free["id"]})
                        npx += 1
            self.event("info", "account", f"一键绑定: 新机器码 {nd} 套, 代理 {npx} 个")
            return {"ok": True, "devices": nd, "proxies": npx}

        @r.route("POST", "/api/accounts/{id}/login")
        async def accounts_login(req: Request):
            aid = int(req.params["id"])
            b = req.json()
            return await self._start_login(aid, launch=bool(b.get("launch", True)), login_type=b.get("login_type"),
                                           agent_id=b.get("agent_id"), prefer_quick=b.get("prefer_quick", True))

        @r.route("POST", "/api/accounts/{id}/launch")
        async def accounts_launch(req: Request):
            """已经「仅登录」过的账号直接启动游戏 (训练机用保存的 TGT 现换 ticket)"""
            aid = int(req.params["id"])
            acc = self._get_account(aid)
            agent_id = self._resolve_agent(acc, req.json().get("agent_id"))
            res = await self.hub.call(self.hub.agent(agent_id), "account.launch", {"accountId": aid, "areaId": acc["area_id"], "areaName": acc["area_name"], **self._login_character(acc)}, timeout=180)
            self.event("info", "game", f"{acc['label']} 直接启动游戏", res)
            return res

        @r.route("POST", "/api/accounts/{id}/roles")
        async def accounts_roles(req: Request):
            """读取账号在所有大区 / 服务器上的角色 (训练机用登录会话查超域旅行接口)"""
            aid = int(req.params["id"])
            acc = self._get_account(aid)
            agent_id = self._resolve_agent(acc, req.json().get("agent_id"))
            res = await self.hub.call(self.hub.agent(agent_id), "account.roles", {"accountId": aid}, timeout=240)
            return {"ok": True, "count": len(res.get("roles") or []), "failed": res.get("failed") or [], "roles": res.get("roles") or []}

        @r.route("POST", "/api/accounts/{id}/travel")
        async def accounts_travel(req: Request):
            """跨区进入: 超域旅行到指定大区 / 服务器后上号 (后台跑, 进度看账号卡片)"""
            b = req.json()
            return self.start_travel(int(req.params["id"]), str(b.get("area_name") or ""), str(b.get("world") or ""),
                                     str(b.get("content_id") or ""), bool(b.get("launch", True)))

        @r.route("POST", "/api/account-groups/form")
        async def account_group_form(req: Request):
            """账号分组一键组队: 组里在线的角色, 第一个在线的当队长 (可指定 leader 账号 id)"""
            b = req.json()
            group = str(b.get("group") or "")
            if isinstance(b.get("accounts"), list):
                # 账号页勾选的账号拉一个队 (顺序 = 勾选顺序), 可顺手存成固定队伍
                ids = [int(x) for x in b["accounts"] if str(x).isdigit()]
                group = str(b.get("name") or "勾选的账号")[:60]
                if not ids:
                    raise HttpError(400, "先勾选账号")
            else:
                accs = self.db.q("SELECT id,label FROM accounts WHERE group_name=? ORDER BY id", (group,))
                if not accs:
                    raise HttpError(404, f"分组 {group or '(未分组)'} 里没有账号")
                ids = [a["id"] for a in accs]
            size = int(b.get("size") or 8)
            lead_acc = int(b.get("leader") or 0)
            online = sorted([c for c in self.hub.clients.values() if c.account_id in ids and c.content_id and c.content_id != "0" and c.status.get("loggedIn")],
                            key=lambda c: (c.account_id != lead_acc, ids.index(c.account_id)))
            # 一个账号只取一个角色
            seen, uniq = set(), []
            for c in online:
                if c.account_id not in seen:
                    seen.add(c.account_id)
                    uniq.append(c)
            online = uniq
            if len(online) < 2:
                raise HttpError(409, f"{group} 在游戏里的角色不到 2 个 (现在 {len(online)} 个)")
            if len(online) > size:
                raise HttpError(409, f"{group}: 在线 {len(online)} 个号, 超过 {size} 人队")
            if b.get("save") and isinstance(b.get("accounts"), list):
                self.db.insert("teams", {
                    "name": group, "leader_cid": online[0].content_id, "member_cids": json.dumps([c.content_id for c in online][:8]),
                    "auto_accept": 1, "note": f"{size}人队", "created_at": time.time(),
                })
                self.hub.fire("teams", {})
            res = await self._form_party(group if isinstance(b.get("accounts"), list) else f"分组 {group}", online[0].content_id, [c.content_id for c in online[1:]], True, str(b.get("method") or "pf"))
            missing = [i for i in ids if i not in seen]
            if missing:
                res["offline"] = [r["label"] for r in self.db.q(f"SELECT label FROM accounts WHERE id IN ({','.join('?' * len(missing))})", tuple(missing))]
            return res

        @r.route("POST", "/api/duty/enter")
        async def duty_enter(req: Request):
            """进本: 勾选的账号 (或固定队伍 team) 里, 队长在任务搜索器申请 (可选解除限制), 所有人自动点出发"""
            b = req.json() or {}
            name = str(b.get("name") or "").strip()
            if not name:
                raise HttpError(400, "先选副本")
            online = self._duty_clients(b)
            if not online:
                raise HttpError(409, "选中的账号都没进游戏")
            return await self._duty_enter(name, online, bool(b.get("unrestricted")))

        @r.route("POST", "/api/duty/leave")
        async def duty_leave(req: Request):
            """退本: 选中的账号各自退出副本"""
            online = self._duty_clients(req.json() or {})
            if not online:
                raise HttpError(409, "选中的账号都没进游戏")
            res = await asyncio.gather(*[self._safe_call(c, "duty.leave", {}, timeout=20) for c in online])
            out = {c.content_id: {"name": c.status.get("name", ""), **(r.get("result") or {"ok": False, "error": r.get("error")})} for c, r in zip(online, res)}
            ok = all(v.get("ok") for v in out.values())
            self.event("info" if ok else "warn", "duty", "退本: " + ", ".join(f"{v['name']} {v.get('action') or v.get('error')}" for v in out.values()))
            return {"ok": ok, "members": out}

        @r.route("POST", "/api/accounts/{id}/loot")
        async def accounts_loot(req: Request):
            """读低保 + 截图 (账号要有已进游戏的客户端)"""
            aid = int(req.params["id"])
            self._get_account(aid)
            peer = next((c for c in self.hub.clients_of_account(aid) if c.status.get("loggedIn")), None)
            if peer is None:
                raise HttpError(409, "这个账号没有已进游戏的客户端")
            return await self.read_loot(peer)

        @r.route("GET", "/api/accounts/{id}/loot")
        async def accounts_loot_list(req: Request):
            aid = int(req.params["id"])
            rows = self.db.q("SELECT * FROM loot_records WHERE account_id=? ORDER BY id DESC LIMIT 50", (aid,))
            return {"items": self._loot_items(), "records": [self._loot_public(r) for r in rows]}

        @r.route("GET", "/api/shots/{name}")
        async def shots_get(req: Request):
            return Response(self.shot_bytes(req.params["name"]), content_type="image/png", headers={"Cache-Control": "private, max-age=86400"})

        @r.route("POST", "/api/accounts/{id}/kill")
        async def accounts_kill(req: Request):
            aid = int(req.params["id"])
            acc = self._get_account(aid)
            agent_id = self._resolve_agent(acc, None)
            pids = [c.pid for c in self.hub.clients_of_account(aid) if c.pid]
            r = await self.hub.call(self.hub.agent(agent_id), "game.kill", {"accountId": aid, "pids": pids}) or {}
            if not r.get("killed"):
                r["message"] = "这个账号没有在运行的游戏" if not pids else "训练机上没找到这个号的游戏进程"
            return r

        @r.route("GET", "/api/jobs")
        async def jobs_list(req: Request):
            return sorted(self.hub.jobs.values(), key=lambda j: -j["createdAt"])

        @r.route("POST", "/api/jobs/{id}/cancel")
        async def jobs_cancel(req: Request):
            job = self.hub.jobs.get(req.params["id"])
            if not job:
                raise HttpError(404)
            try:
                await self.hub.call(self.hub.agent(job["agentId"]), "job.cancel", {"jobId": job["jobId"]}, timeout=10)
            finally:
                self.hub.drop_prompts(job_id=job["jobId"])
            return {"ok": True}

        @r.route("GET", "/api/prompts")
        async def prompts_list(req: Request):
            return self.hub.live_prompts()

        @r.route("POST", "/api/prompts/{id}")
        async def prompts_answer(req: Request):
            p = self.hub.prompts.get(req.params["id"])
            if not p:
                raise HttpError(404, "这个提示已经过期")
            b = req.json()
            msg = {"type": "prompt.answer", "promptId": p["promptId"], "jobId": p["jobId"],
                   "value": None if b.get("cancel") else str(b.get("value", "")), "action": b.get("action")}
            try:
                await self.hub.agent(p["agentId"]).send(msg)
            except ConnectionError:
                raise HttpError(409, "训练机已断开")
            if b.get("action") != "refresh":
                self.hub.drop_prompts(prompt_id=p["promptId"])
                self.hub.fire("prompt.closed", {"promptId": p["promptId"]})
            return {"ok": True}

        # ---- 跨区 (超域旅行) ----
        for method, path, rpc in [
            ("GET", "/api/accounts/{id}/dctravel/sources", "dctravel.sources"),
            ("GET", "/api/accounts/{id}/dctravel/targets", "dctravel.targets"),
            ("GET", "/api/accounts/{id}/dctravel/roles", "dctravel.roles"),
            ("GET", "/api/accounts/{id}/dctravel/queue", "dctravel.queue"),
            ("GET", "/api/accounts/{id}/dctravel/orders", "dctravel.orders"),
            ("GET", "/api/accounts/{id}/dctravel/status", "dctravel.status"),
            ("POST", "/api/accounts/{id}/dctravel/order", "dctravel.order"),
            ("POST", "/api/accounts/{id}/dctravel/back", "dctravel.back"),
            ("POST", "/api/accounts/{id}/dctravel/confirm", "dctravel.confirm"),
        ]:
            r.add(method, path, self._dctravel_handler(rpc))

        # ---- 游戏客户端 (插件) ----
        @r.route("GET", "/api/duties")
        async def duties_list(req: Request):
            return duties_public()

        @r.route("GET", "/api/clients")
        async def clients_list(req: Request):
            return self._clients_list()

        @r.route("POST", "/api/clients/{key}/command")
        async def clients_command(req: Request):
            cmd = str(req.json().get("command", "")).strip()
            if not cmd.startswith("/"):
                raise HttpError(400, "命令要以 / 开头")
            c = self.hub.client(req.params["key"])
            self.event("info", "client", f"{self._client_name(c)} 执行 {cmd}")
            return await self.hub.call(c, "chat.command", {"command": cmd})

        @r.route("POST", "/api/clients/{key}/action")
        async def clients_action(req: Request):
            b = req.json()
            action = str(b.get("action", ""))
            if not re.fullmatch(r"[a-zA-Z][\w.]{1,40}", action):
                raise HttpError(400, "action 无效")
            c = self.hub.client(req.params["key"])
            return await self.hub.call(c, action, b.get("params") or {}, timeout=float(b.get("timeout", 30)))

        @r.route("POST", "/api/clients/{key}/repair")
        async def clients_repair(req: Request):
            b = req.json()
            return await self._repair_client(self.hub.client(req.params["key"]), int(b.get("threshold", 30)),
                                             str(b.get("mode", "auto")), b.get("helper"), bool(b.get("force")))

        @r.route("POST", "/api/clients/broadcast")
        async def clients_broadcast(req: Request):
            b = req.json()
            cmd = str(b.get("command", "")).strip()
            keys = b.get("keys") or list(self.hub.clients)
            results = await asyncio.gather(*[self._safe_call(self.hub.clients.get(k), "chat.command", {"command": cmd}) for k in keys])
            return dict(zip(keys, results))

        # ---- 角色 ----
        @r.route("GET", "/api/characters")
        async def characters_list(req: Request):
            rows = self.db.q("SELECT c.*, a.label AS account_label FROM characters c LEFT JOIN accounts a ON a.id=c.account_id ORDER BY c.last_seen_at DESC")
            for row in rows:
                row["online"] = self.hub.client_by_cid(row["content_id"]) is not None
                row["last_status"] = json.loads(row["last_status"] or "{}")
            return rows

        @r.route("PATCH", "/api/characters/{cid}")
        async def characters_patch(req: Request):
            b = req.json()
            self.db.update("characters", "content_id", req.params["cid"], {"account_id": int(b["account_id"]) if b.get("account_id") else None})
            return {"ok": True}

        @r.route("DELETE", "/api/characters/{cid}")
        async def characters_delete(req: Request):
            self.db.exec("DELETE FROM characters WHERE content_id=?", (req.params["cid"],))
            return {"ok": True}

        # ---- 组队 ----
        @r.route("GET", "/api/teams")
        async def teams_list(req: Request):
            rows = self.db.q("SELECT * FROM teams ORDER BY id")
            for t in rows:
                t["member_cids"] = json.loads(t["member_cids"] or "[]")
            return rows

        @r.route("POST", "/api/teams")
        async def teams_create(req: Request):
            b = req.json()
            tid = self.db.insert("teams", {
                "name": str(b.get("name") or "新队伍")[:60], "leader_cid": str(b.get("leader_cid", "")),
                "member_cids": json.dumps([str(x) for x in b.get("member_cids", [])][:8]),
                "auto_accept": 1 if b.get("auto_accept", True) else 0, "note": str(b.get("note", ""))[:200], "created_at": time.time(),
            })
            return {"ok": True, "id": tid}

        @r.route("PATCH", "/api/teams/{id}")
        async def teams_patch(req: Request):
            b = req.json()
            row = {}
            if "name" in b:
                row["name"] = str(b["name"])[:60]
            if "leader_cid" in b:
                row["leader_cid"] = str(b["leader_cid"])
            if "member_cids" in b:
                row["member_cids"] = json.dumps([str(x) for x in b["member_cids"]][:8])
            if "auto_accept" in b:
                row["auto_accept"] = 1 if b["auto_accept"] else 0
            if "note" in b:
                row["note"] = str(b["note"])[:200]
            self.db.update("teams", "id", int(req.params["id"]), row)
            return {"ok": True}

        @r.route("GET", "/api/orders")
        async def orders_get(req: Request):
            return {"orders": self.orders_list((req.query.get("state") or [""])[0]), "items": self._loot_items(), "duty": LOOT_DUTY}

        @r.route("POST", "/api/orders")
        async def orders_post(req: Request):
            return await self.order_create(req.json())

        @r.route("PATCH", "/api/orders/{id}")
        async def orders_patch(req: Request):
            return self.order_patch(int(req.params["id"]), req.json())

        @r.route("DELETE", "/api/orders/{id}")
        async def orders_delete(req: Request):
            self.db.exec("DELETE FROM boss_orders WHERE id=?", (int(req.params["id"]),))
            self.hub.fire("orders", {})
            return {"ok": True}

        @r.route("DELETE", "/api/teams/{id}")
        async def teams_delete(req: Request):
            self.db.exec("DELETE FROM teams WHERE id=?", (int(req.params["id"]),))
            return {"ok": True}

        @r.route("POST", "/api/teams/{id}/form")
        async def teams_form(req: Request):
            return await self._form_team(int(req.params["id"]), str((req.json() or {}).get("method") or "pf"))

        @r.route("POST", "/api/teams/{id}/repair")
        async def teams_repair(req: Request):
            b = req.json()
            t = self.db.one("SELECT * FROM teams WHERE id=?", (int(req.params["id"]),))
            if not t:
                raise HttpError(404)
            cids = json.loads(t["member_cids"] or "[]")
            if t["leader_cid"] not in cids:
                cids.insert(0, t["leader_cid"])
            out = {}
            # 一个一个来: 委托修理要队友配合, 并发容易互相抢
            for cid in cids:
                c = self.hub.client_by_cid(cid)
                if not c:
                    out[cid] = {"ok": False, "error": "不在线"}
                    continue
                try:
                    out[cid] = await self._repair_client(c, int(b.get("threshold", 30)), str(b.get("mode", "auto")))
                except HttpError as e:
                    out[cid] = {"ok": False, "error": e.message}
            return out

        @r.route("POST", "/api/teams/{id}/disband")
        async def teams_disband(req: Request):
            return await self._disband_team(int(req.params["id"]))

        # ---- WebSockets ----
        @r.websocket("/ws/ui")
        async def ws_ui(ws: WebSocket):
            await self._ws_ui(ws)

        r.ws_routes["/ws/agent"] = self._ws_agent
        r.ws_routes["/ws/client"] = self._ws_client
        self._ws_agent.__func__.public = True
        self._ws_client.__func__.public = True

    # ================= helpers =================
    def _events(self, after: int = 0, limit: int = 200):
        rows = self.db.q("SELECT * FROM events WHERE id>? ORDER BY id DESC LIMIT ?", (after, limit))
        for r in rows:
            r["data"] = json.loads(r["data"] or "{}")
        return rows

    def _dc_worlds(self) -> list[dict]:
        """[{areaName, worlds:[...]}]: 优先用训练机读到的超域旅行列表, 没有就用兜底表"""
        out = []
        for a in self.db.kv_get("dc_areas") or []:
            worlds = [str(g.get("groupName")) for g in a.get("groups") or [] if g.get("groupName")]
            if a.get("areaName") and worlds:
                out.append({"areaName": str(a["areaName"]), "worlds": worlds})
        known = {x["areaName"] for x in out}
        out += [{"areaName": k, "worlds": v} for k, v in FALLBACK_WORLDS.items() if k not in known]
        return out

    def _worlds_of(self, dc: str) -> list[str]:
        return next((x["worlds"] for x in self._dc_worlds() if x["areaName"] == dc), [])

    def _maybe_world_visit(self, peer: ClientPeer):
        """角色进游戏后按账号设置去指定 / 随机小区 (游戏内跨界传送, 每个客户端会话最多试 2 次)"""
        st = peer.status
        if not peer.account_id or not st.get("loggedIn") or st.get("betweenAreas") or st.get("inDuty") or st.get("inCombat"):
            return
        if getattr(peer, "visit_busy", False) or getattr(peer, "visit_done", False) or getattr(peer, "visit_tries", 0) >= 2:
            return
        acc = self.db.one("SELECT label,target_world FROM accounts WHERE id=?", (peer.account_id,))
        want = (acc or {}).get("target_world") or ""
        if not want:
            return
        cur = str(st.get("currentWorld") or "")
        if want == RANDOM_WORLD:
            if not getattr(peer, "visit_target", ""):
                import random
                pool = [w for w in self._worlds_of(str(st.get("dataCenter") or st.get("homeDataCenter") or "")) if w != cur]
                if not pool:
                    peer.visit_done = True
                    return
                peer.visit_target = random.choice(pool)
            want = peer.visit_target
        if cur == want:
            peer.visit_done = True
            return
        peer.visit_busy = True
        peer.visit_tries = getattr(peer, "visit_tries", 0) + 1
        label = acc["label"]

        async def run():
            try:
                self.event("info", "world", f"{label} {st.get('name', '')} 从 {cur} 跨界传送到 {want} (第 {peer.visit_tries} 次)")
                res = await self.hub.call(peer, "world.visit", {"world": want}, timeout=240)
                ok = bool((res or {}).get("ok"))
                self.event("info" if ok else "warn", "world", f"{label} 跨界传送到 {want}: {'完成' if ok else (res or {}).get('message', '失败')}", res)
                if ok:
                    peer.visit_done = True
            except Exception as e:  # noqa: BLE001
                self.event("warn", "world", f"{label} 跨界传送到 {want} 失败: {e}")
            finally:
                peer.visit_busy = False

        asyncio.get_running_loop().create_task(run())

    def _areas(self):
        return self.db.kv_get("areas") or FALLBACK_AREAS

    def _area_id_by_name(self, name: str) -> str:
        for a in self._areas():
            if a.get("AreaName") == name:
                return str(a.get("AreaID"))
        return ""

    def create_agent(self, name: str, rotate: bool = False) -> dict:
        """新建训练机; rotate=True 时同名已存在就换新 token (命令行 add-agent 用)"""
        name = name.strip()[:60]
        if not name:
            raise HttpError(400, "名字不能为空")
        token = new_token("agt")
        row = self.db.one("SELECT id FROM agents WHERE name=?", (name,))
        if row:
            if not rotate:
                raise HttpError(409, "重名了")
            aid = row["id"]
            self.db.update("agents", "id", aid, {"token_hash": token_hash(token)})
            self.event("info", "agent", f"训练机 {name} 换了新 token")
        else:
            aid = self.db.insert("agents", {
                "name": name, "token_hash": token_hash(token), "settings": json.dumps(DEFAULT_AGENT_SETTINGS, ensure_ascii=False), "created_at": time.time(),
            })
            self.event("info", "agent", f"新建训练机 {name}")
        return {"ok": True, "id": aid, "token": token, "config": self._agent_config(token)}

    def _agent_settings(self, aid: int) -> dict:
        row = self.db.one("SELECT settings FROM agents WHERE id=?", (aid,))
        cur = dict(DEFAULT_AGENT_SETTINGS)
        if row:
            cur.update(json.loads(row["settings"] or "{}"))
        return cur

    def _agent_config(self, token: str) -> dict:
        return {"serverUrl": self.cfg.public_url, "token": token}

    def _agents_list(self):
        out = []
        for a in self.db.q("SELECT id,name,settings,last_seen_at,last_info,created_at FROM agents ORDER BY id"):
            peer = self.hub.agents.get(a["id"])
            item = {"id": a["id"], "name": a["name"], "settings": {**DEFAULT_AGENT_SETTINGS, **json.loads(a["settings"] or "{}")},
                    "lastSeenAt": a["last_seen_at"], "createdAt": a["created_at"], "online": peer is not None,
                    "info": json.loads(a["last_info"] or "{}")}
            if peer:
                item.update(peer.public())
            out.append(item)
        return out

    def _clients_list(self):
        out = []
        for c in self.hub.clients.values():
            item = c.public()
            acc = self.db.one("SELECT label FROM accounts WHERE id=?", (c.account_id,)) if c.account_id else None
            item["accountLabel"] = acc["label"] if acc else ""
            agent = self.hub.agents.get(c.agent_id) if c.agent_id else None
            item["agentName"] = agent.name if agent else ""
            out.append(item)
        return sorted(out, key=lambda x: (x["agentId"] or 0, x["accountLabel"], x["pid"]))

    def _client_name(self, c: ClientPeer) -> str:
        s = c.status
        return f"{s.get('name') or '?'}@{s.get('currentWorld') or s.get('homeWorld') or '?'}"

    def _new_device(self, note: str = "") -> dict:
        for _ in range(5):
            d = devices.generate()
            if not self.db.one("SELECT id FROM device_profiles WHERE mac=?", (d["mac"],)):
                d["id"] = self.db.insert("device_profiles", {**d, "source": "random", "note": note, "created_at": time.time()})
                return d
        raise HttpError(500, "生成机器码冲突")

    def _add_proxy(self, url: str, name: str, note: str) -> int:
        url = validate_proxy(url)
        u = urllib.parse.urlsplit(url)
        return self.db.insert("proxies", {
            "name": name[:60] or f"{u.hostname}:{u.port or ''}", "url_enc": self.box.encrypt(url), "display": mask_proxy(url),
            "enabled": 1, "note": note[:200], "created_at": time.time(),
        })

    def _free_proxy(self):
        return self.db.one(
            "SELECT p.* FROM proxies p LEFT JOIN accounts a ON a.proxy_id=p.id "
            "WHERE a.id IS NULL AND p.enabled=1 AND COALESCE(p.last_test_ok,1)=1 ORDER BY p.id LIMIT 1"
        )

    def _any_agent_id(self) -> int:
        if not self.hub.agents:
            raise HttpError(409, "没有在线的训练机")
        return next(iter(self.hub.agents))

    def _get_account(self, aid: int) -> dict:
        acc = self.db.one("SELECT * FROM accounts WHERE id=?", (aid,))
        if not acc:
            raise HttpError(404, "账号不存在")
        return acc

    def _create_account(self, b: dict) -> int:
        login_type = b.get("login_type") or "Static"
        if login_type not in LOGIN_TYPES:
            raise HttpError(400, "未知登录方式")
        username = str(b.get("username", "")).strip()
        if login_type == "Static" and not username:
            raise HttpError(400, "账号密码登录需要填账号")
        if username and self.db.one("SELECT id FROM accounts WHERE username=? AND login_type<>'WeGame'", (username,)):
            raise HttpError(409, f"账号 {username} 已存在")
        area_name = str(b.get("area_name", "") or "")
        area_id = str(b.get("area_id", "") or "") or (self._area_id_by_name(area_name) if area_name else "")
        now = time.time()
        aid = self.db.insert("accounts", {
            "label": str(b.get("label") or username or "未命名")[:60], "login_type": login_type, "username": username,
            "password_enc": self.box.encrypt(str(b.get("password", ""))) or "", "area_id": area_id, "area_name": area_name,
            "agent_id": int(b["agent_id"]) if b.get("agent_id") else None, "enable_dalamud": 0 if b.get("enable_dalamud") is False else 1,
            "tags": str(b.get("tags", ""))[:200], "note": str(b.get("note", ""))[:200], "created_at": now, "updated_at": now,
            "target_world": str(b.get("target_world", "") or "")[:40],
            "group_name": str(b.get("group_name", "") or "")[:40],
            "role": self._role(b.get("role")),
        })
        if b.get("auto_device", True):
            self.db.update("accounts", "id", aid, {"device_profile_id": self._new_device(note=f"账号 {username or aid}")["id"]})
        if b.get("auto_proxy", False):
            free = self._free_proxy()
            if free:
                self.db.update("accounts", "id", aid, {"proxy_id": free["id"]})
        self.event("info", "account", f"新增账号 {username or aid} ({LOGIN_TYPE_NAMES[login_type]})")
        return aid

    ROLES = ("老板号", "小号")

    @classmethod
    def _role(cls, v) -> str:
        v = str(v or "").strip()
        if v in ("boss", "老板"):
            v = "老板号"
        if v in ("alt", "小"):
            v = "小号"
        if v and v not in cls.ROLES:
            raise HttpError(400, f"标签只能是 {' / '.join(cls.ROLES)}")
        return v

    def _account_public(self, a: dict) -> dict:
        dev = self.db.one("SELECT * FROM device_profiles WHERE id=?", (a["device_profile_id"],)) if a["device_profile_id"] else None
        px = self.db.one("SELECT id,name,display,enabled,last_test_ok,last_ip FROM proxies WHERE id=?", (a["proxy_id"],)) if a["proxy_id"] else None
        agent = self.db.one("SELECT id,name FROM agents WHERE id=?", (a["agent_id"],)) if a["agent_id"] else None
        return {
            "id": a["id"], "label": a["label"], "login_type": a["login_type"], "username": a["username"],
            "has_password": bool(a["password_enc"]), "has_quick_secret": bool(a["quick_secret_enc"]), "snda_id": a["snda_id"],
            "area_id": a["area_id"], "area_name": a["area_name"], "enable_dalamud": bool(a["enable_dalamud"]),
            "tags": a["tags"], "note": a["note"], "last_login_at": a["last_login_at"], "last_login_status": a["last_login_status"],
            "device": dev and {"id": dev["id"], "mac": dev["mac"], "host_name": dev["host_name"], "device_id": dev["device_id"], "cas_cid": devices.cas_cid(dev["mac"])},
            "proxy": px, "agent": agent and {"id": agent["id"], "name": agent["name"], "online": agent["id"] in self.hub.agents},
            "clients": [c.key for c in self.hub.clients_of_account(a["id"])],
            "characters": self.db.q("SELECT content_id,name,home_world,home_dc,last_world,last_dc FROM characters WHERE account_id=? ORDER BY home_dc,home_world,name", (a["id"],)),
            "roles_scanned_at": a.get("roles_scanned_at"), "target_world": a.get("target_world") or "",
            "group_name": a.get("group_name") or "", "login_character": a.get("login_character") or "",
            "role": a.get("role") or "",
            "travel": self.travel.get(a["id"]),
            "loot": self._loot_latest(a["id"]),
        }

    def _resolve_agent(self, acc: dict, agent_id) -> int:
        if agent_id:
            return int(agent_id)
        if acc["agent_id"]:
            return acc["agent_id"]
        if len(self.hub.agents) == 1:
            return next(iter(self.hub.agents))
        raise HttpError(400, "这个账号没指定训练机, 而且在线训练机不止一台")

    def _login_payload(self, acc: dict) -> dict:
        dev = self.db.one("SELECT * FROM device_profiles WHERE id=?", (acc["device_profile_id"],)) if acc["device_profile_id"] else None
        px = self.db.one("SELECT * FROM proxies WHERE id=?", (acc["proxy_id"],)) if acc["proxy_id"] else None
        if dev is None:
            # 一号一码: 没绑就现场生成一套新的绑上 (accounts.device_profile_id 唯一, 不会和别的号共用)
            dev = self._new_device(note=f"账号 {acc['label']}")
            self.db.update("accounts", "id", acc["id"], {"device_profile_id": dev["id"], "updated_at": time.time()})
            self.event("info", "device", f"账号 {acc['label']} 首次登录, 自动绑定新机器码 {dev['mac']}")
        if px is not None and not px["enabled"]:
            raise HttpError(409, f"绑定的代理 {px['name']} 已停用")
        return {
            "account": {
                "id": acc["id"], "label": acc["label"], "loginType": acc["login_type"], "username": acc["username"],
                "password": self.box.decrypt(acc["password_enc"]) or "", "quickSecret": self.box.decrypt(acc["quick_secret_enc"]) or "",
                "sndaId": acc["snda_id"], "areaId": acc["area_id"], "areaName": acc["area_name"], "enableDalamud": bool(acc["enable_dalamud"]),
                **self._login_character(acc),
            },
            "device": devices.snapshot(dev),
            "proxy": {"id": px["id"], "name": px["name"], "url": self.box.decrypt(px["url_enc"])} if px else None,
        }

    def _login_character(self, acc: dict) -> dict:
        """进入游戏选哪个角色: 账号指定的; 没指定就选在这个大区的角色里最近见过的; 都没有 = 游戏默认选中的"""
        cid = str(acc.get("login_character") or "")
        row = self.db.one("SELECT content_id,name FROM characters WHERE content_id=? AND account_id=?", (cid, acc["id"])) if cid else None
        if row is None and acc.get("area_name"):
            row = self.db.one("SELECT content_id,name FROM characters WHERE account_id=? AND (last_dc=? OR (COALESCE(last_dc,'')='' AND home_dc=?)) "
                              "ORDER BY COALESCE(last_seen_at, roles_seen_at, 0) DESC LIMIT 1", (acc["id"], acc["area_name"], acc["area_name"]))
        return {"charaId": row["content_id"], "charaName": row["name"]} if row else {"charaId": "", "charaName": ""}

    def _client_token(self, agent_id: int, account_id: int) -> str:
        return self.box.sign({"kind": "client", "agent": agent_id, "account": account_id, "exp": time.time() + 30 * 86400})

    async def _start_login(self, aid: int, launch: bool, login_type=None, agent_id=None, prefer_quick=True):
        acc = self._get_account(aid)
        agent_id = self._resolve_agent(acc, agent_id)
        peer = self.hub.agent(agent_id)
        for j in self.hub.jobs.values():
            if j["accountId"] == aid and j["state"] in ("queued", "running", "prompt", "launching"):
                raise HttpError(409, "这个账号已经在登录中")
        payload = self._login_payload(acc)
        if login_type:
            if login_type not in LOGIN_TYPES:
                raise HttpError(400, "未知登录方式")
            payload["account"]["loginType"] = login_type
        job = self.hub.new_job(aid, agent_id, launch, acc["label"])
        payload.update({
            "jobId": job["jobId"], "launch": launch, "preferQuickLogin": bool(prefer_quick),
            "clientToken": self._client_token(agent_id, aid), "serverUrl": self.cfg.public_url,
        })
        try:
            await self.hub.call(peer, "account.login", payload, timeout=15)
        except HttpError as e:
            self.hub.update_job(job["jobId"], state="failed", message=e.message)
            self.hub.fire("job", job)
            raise
        self.hub.update_job(job["jobId"], state="running", message="训练机开始登录")
        self.hub.fire("job", job)
        self.event("info", "login", f"{acc['label']} 开始{'登录并启动' if launch else '登录'} (训练机 {peer.name})", {"jobId": job["jobId"]})
        return job

    def _dctravel_handler(self, rpc: str):
        async def handler(req: Request):
            aid = int(req.params["id"])
            acc = self._get_account(aid)
            params = {k: v[0] for k, v in req.query.items()}
            if req.method == "POST":
                params.update(req.json())
            params["accountId"] = aid
            agent_id = self._resolve_agent(acc, params.pop("agentId", None))
            res = await self.hub.call(self.hub.agent(agent_id), rpc, params, timeout=60)
            if rpc in ("dctravel.order", "dctravel.back"):
                self.event("info", "dctravel", f"{acc['label']} {'下跨区订单' if rpc == 'dctravel.order' else '申请返回'}", {"params": params, "result": res})
            return res
        return handler

    async def _safe_call(self, peer, method, params, timeout=30):
        if peer is None:
            return {"ok": False, "error": "不在线"}
        try:
            return {"ok": True, "result": await self.hub.call(peer, method, params, timeout)}
        except HttpError as e:
            return {"ok": False, "error": e.message}

    def _char_info(self, cid: str) -> dict:
        c = self.hub.client_by_cid(cid)
        row = self.db.one("SELECT * FROM characters WHERE content_id=?", (cid,)) or {}
        s = c.status if c else json.loads(row.get("last_status") or "{}")
        return {"contentId": cid, "name": s.get("name") or row.get("name", ""), "homeWorldId": s.get("homeWorldId"),
                "homeWorld": s.get("homeWorld") or row.get("home_world", ""), "currentWorldId": s.get("currentWorldId"), "client": c}

    async def _form_team(self, tid: int, method: str = "pf"):
        t = self.db.one("SELECT * FROM teams WHERE id=?", (tid,))
        if not t:
            raise HttpError(404)
        return await self._form_party(t["name"], t["leader_cid"], json.loads(t["member_cids"] or "[]"), bool(t["auto_accept"]), method)

    PF_JOIN_WAIT = 20.0
    PF_COMMENT = "固定队加练"  # kano 11-22: 跨服招募留言固定这个

    def _party_cids(self, cid: str) -> set:
        c = self.hub.client_by_cid(cid)
        return {str(m.get("contentId")) for m in ((c.status.get("party") if c else None) or []) if m.get("contentId")}

    async def _form_party(self, name: str, leader_cid: str, member_cids: list, auto_accept: bool = True, method: str = "pf"):
        """组队: 默认走招募板 (队长开跨服招募, 队员按队长 ContentId 打开招募并加入); 加不进去的再用邀请补"""
        if method != "pf":
            return await self._form_party_invite(name, leader_cid, member_cids, auto_accept)
        leader = self._char_info(leader_cid)
        if not leader["client"]:
            raise HttpError(409, "队长不在线")
        members = [self._char_info(cid) for cid in member_cids if cid != leader_cid]
        results = {m["contentId"]: {"name": m["name"]} for m in members}
        if auto_accept:
            await asyncio.gather(*[self._safe_call(m["client"], "party.autoAccept", {"enabled": True, "from": [leader["name"]], "timeoutSec": 120}) for m in members])
        pending = [m for m in members if m["contentId"] not in self._party_cids(leader_cid)]
        rec = {"ok": True, "result": {"already": True}} if not pending else await self._safe_call(leader["client"], "party.recruit", {"comment": self.PF_COMMENT}, timeout=40)
        recruit = rec.get("result") if rec.get("ok") else {"ok": False, "error": rec.get("error")}
        self.event("info" if (recruit or {}).get("ok", True) else "warn", "team", f"组队 {name}: 队长 {leader['name']} 招募 {json.dumps(recruit, ensure_ascii=False)[:300]}")
        if pending and not (recruit or {}).get("ok"):
            return {"leader": leader["name"], "method": "pf", "invite": {"ok": False, "error": f"开招募失败: {(recruit or {}).get('error')}"}, "recruit": recruit, "members": results}
        await asyncio.sleep(2)
        for m in pending:  # 一个一个加, 同时加容易撞确认框
            r = await self._safe_call(m["client"], "party.join", {"contentId": leader_cid}, timeout=40)
            results[m["contentId"]]["join"] = r.get("result") if r.get("ok") else {"ok": False, "error": r.get("error")}
            deadline = time.monotonic() + self.PF_JOIN_WAIT
            while time.monotonic() < deadline and m["contentId"] not in self._party_cids(leader_cid):
                await asyncio.sleep(0.5)
        inside = self._party_cids(leader_cid)
        missing = [m for m in members if m["contentId"] not in inside]
        for m in members:
            results[m["contentId"]]["inParty"] = m["contentId"] in inside
        ok = not missing
        msg = f"组队 {name}: {len(members) - len(missing)}/{len(members)} 人进队" + (f", 没进: {', '.join(m['name'] for m in missing)}" if missing else "")
        self.event("info" if ok else "warn", "team", msg, {"members": results})
        return {"leader": leader["name"], "method": "pf", "recruit": recruit, "members": results,
                "invite": {"ok": ok, "error": None if ok else msg, "joined": len(members) - len(missing), "total": len(members)}}

    def _duty_clients(self, b: dict) -> list:
        """进/退本的对象: accounts (账号 id, 顺序即勾选顺序) 或 team (固定队伍 id); leader 账号排第一"""
        if b.get("team"):
            t = self.db.one("SELECT * FROM teams WHERE id=?", (int(b["team"]),))
            if not t:
                raise HttpError(404, "没有这个队伍")
            cids = json.loads(t["member_cids"] or "[]")
            if t["leader_cid"] in cids:
                cids.remove(t["leader_cid"])
            cids.insert(0, t["leader_cid"])
            return [c for c in (self.hub.client_by_cid(x) for x in cids) if c and c.status.get("loggedIn")]
        ids = [int(x) for x in (b.get("accounts") or []) if str(x).isdigit()]
        if not ids:
            raise HttpError(400, "先勾选账号")
        lead = int(b.get("leader") or 0)
        seen, out = set(), []
        for c in sorted([c for c in self.hub.clients.values() if c.account_id in ids and c.content_id and c.content_id != "0" and c.status.get("loggedIn")],
                        key=lambda c: (c.account_id != lead, ids.index(c.account_id))):
            if c.account_id not in seen:
                seen.add(c.account_id)
                out.append(c)
        return out

    DUTY_COMMENCE_SEC = 300

    async def _duty_enter(self, name: str, online: list, unrestricted: bool):
        leader = online[0]
        # 先记下角色名 / ContentId: 进本读条时插件上报的状态是空的
        who = [(c.content_id, c.status.get("name", "") or self._char_info(c.content_id)["name"]) for c in online]
        leader_name = who[0][1]
        query = name.split(" (")[0].strip()  # 带括号注释的名字用前半去游戏里找
        if len(online) > 1:
            cids = {c.content_id for c in online}
            inside = self._party_cids(leader.content_id)
            if not cids <= inside:
                raise HttpError(409, "选中的号还没在同一个队里, 先组队")
        # 先让所有人等确认框, 再由队长申请
        commence = [asyncio.ensure_future(self._safe_call(c, "duty.commence", {"timeoutSec": self.DUTY_COMMENCE_SEC}, timeout=self.DUTY_COMMENCE_SEC + 10)) for c in online]
        await asyncio.sleep(0.3)
        q = await self._safe_call(leader, "duty.queue", {"name": query, "unrestricted": unrestricted}, timeout=60)
        queue = q.get("result") if q.get("ok") else {"ok": False, "error": q.get("error")}
        if not (queue or {}).get("ok"):
            for f in commence:
                f.cancel()
            self.event("warn", "duty", f"进本 {name}: 申请失败 {(queue or {}).get('error')}", {"queue": queue})
            return {"ok": False, "error": f"申请失败: {(queue or {}).get('error')}", "queue": queue}
        res = await asyncio.gather(*commence, return_exceptions=True)
        members = {}
        for (cid, nm), r in zip(who, res):
            r = r if isinstance(r, dict) else {"ok": False, "error": str(r)}
            members[cid] = {"name": nm, **(r.get("result") or {"ok": False, "error": r.get("error")})}
        ok = all(m.get("ok") for m in members.values())
        msg = f"进本 {name}{' (解限)' if unrestricted else ''}: 队长 {leader_name}, " + ", ".join(f"{m['name']} {'进了' if m.get('ok') else m.get('error')}" for m in members.values())
        self.event("info" if ok else "warn", "duty", msg)
        return {"ok": ok, "name": name, "leader": leader_name, "queue": queue, "members": members, "error": None if ok else msg}

    async def _form_party_invite(self, name: str, leader_cid: str, member_cids: list, auto_accept: bool = True):
        leader = self._char_info(leader_cid)
        if not leader["client"]:
            raise HttpError(409, "队长不在线")
        members = [self._char_info(cid) for cid in member_cids if cid != leader_cid]
        results = {}
        # 先让队员开自动接受, 再由队长逐个邀请
        if auto_accept:
            acc_res = await asyncio.gather(*[self._safe_call(m["client"], "party.autoAccept", {"enabled": True, "from": [leader["name"]], "timeoutSec": 90}) for m in members])
            for m, r in zip(members, acc_res):
                results[m["contentId"]] = {"name": m["name"], "autoAccept": r}
        invite = await self._safe_call(leader["client"], "party.invite", {
            "members": [{"contentId": m["contentId"], "name": m["name"], "homeWorldId": m["homeWorldId"], "currentWorldId": m["currentWorldId"]} for m in members],
        }, timeout=60)
        self.event("info", "team", f"组队 {name}: 队长 {leader['name']} 邀请 {len(members)} 人", {"invite": invite})
        return {"leader": leader["name"], "invite": invite, "members": results}

    @staticmethod
    def _can_repair_for(status: dict, items: list[dict]) -> bool:
        """队友能不能修这些装备: 对应生产职业等级 >= 修理等级, 暗物质等级够"""
        crafters = status.get("crafters") or {}
        dm = int(status.get("darkMatter") or 0)
        for it in items:
            job = it.get("repairJob")
            if not job or int(crafters.get(job, 0)) < int(it.get("repairLevel", 1)):
                return False
            if int(it.get("darkMatterGrade") or 0) > dm:
                return False
        return True

    async def _repair_client(self, c: ClientPeer, threshold: int = 30, mode: str = "auto", helper: str | None = None, force: bool = False) -> dict:
        """先让角色自己修 (自修 / 身边 NPC); 修不了就在队伍里找插件在线、生产职业够的队友, 让它接受委托, 再发委托修理."""
        name = c.status.get("name") or "?"
        if force:  # 「现在立刻修」: 不看阈值, 没满耐久的都修
            threshold = 100
        res = await self.hub.call(c, "gear.repair", {"mode": mode, "threshold": threshold, "force": force}, timeout=90)
        if not (isinstance(res, dict) and res.get("needHelp")):
            self.event("info" if (res or {}).get("ok", True) else "warn", "repair", f"{self._client_name(c)} 修理: {json.dumps(res, ensure_ascii=False)[:300]}")
            return {"ok": bool((res or {}).get("ok", True)), "client": name, "result": res}

        gear = await self.hub.call(c, "gear.read", {}, timeout=30)
        low = [i for i in (gear or {}).get("items", []) if float(i.get("condition", 100)) < threshold and i.get("repairJobId")]
        party = {m.get("name") for m in (c.status.get("party") or []) if m.get("name") and m.get("name") != name}
        target = None
        if helper:
            target = next((o for o in self.hub.clients.values() if o.status.get("name") == helper), None)
            helper_name = helper
        else:
            cands = [o for o in self.hub.clients.values() if o is not c and o.status.get("name") in party and self._can_repair_for(o.status, low)]
            target = cands[0] if cands else None
            helper_name = target.status.get("name") if target else None
        if not helper_name:
            msg = "自己修不了, 队伍里也没有插件在线且生产职业够的队友"
            self.event("warn", "repair", f"{self._client_name(c)} {msg}")
            return {"ok": False, "client": name, "result": res, "message": msg,
                    "needs": [{"slot": i.get("slotName"), "job": i.get("repairJob"), "level": i.get("repairLevel"), "darkMatter": i.get("darkMatterGrade")} for i in low]}

        serve = await self._safe_call(target, "repair.serve", {"enabled": True, "from": [name], "timeoutSec": 300}) if target else None
        request = await self._safe_call(c, "repair.request", {"name": helper_name}, timeout=40)
        self.event("info", "repair", f"{self._client_name(c)} 委托 {helper_name} 修理", {"serve": serve, "request": request})
        return {"ok": bool(request.get("ok") and (request.get("result") or {}).get("ok")), "client": name, "helper": helper_name,
                "result": res, "serve": serve, "request": request}

    async def _disband_team(self, tid: int):
        t = self.db.one("SELECT * FROM teams WHERE id=?", (tid,))
        if not t:
            raise HttpError(404)
        cids = [c for c in json.loads(t["member_cids"] or "[]") if c != t["leader_cid"]]
        res = await asyncio.gather(*[self._safe_call(self.hub.client_by_cid(c), "party.leave", {}) for c in cids])
        self.event("info", "team", f"解散队伍 {t['name']}")
        return dict(zip(cids, res))

    # ================= WebSocket 处理 =================
    async def _ws_ui(self, ws: WebSocket):
        self.hub.uis.add(ws)
        try:
            await ws.send_json({"type": "hello", "data": {"version": __version__}})
            while True:
                msg = await ws.receive()
                if msg is None:
                    break
        finally:
            self.hub.uis.discard(ws)

    async def _hello(self, ws: WebSocket) -> dict | None:
        try:
            raw = await asyncio.wait_for(ws.receive(), timeout=15)
            msg = json.loads(raw) if raw else None
        except (asyncio.TimeoutError, ValueError):
            msg = None
        if not isinstance(msg, dict) or msg.get("type") != "hello":
            await ws.close(4000, "hello required")
            return None
        return msg

    async def _ws_agent(self, ws: WebSocket):
        hello = await self._hello(ws)
        if hello is None:
            return
        row = self.db.one("SELECT * FROM agents WHERE token_hash=?", (token_hash(str(hello.get("token", ""))),))
        if not row:
            await ws.send_json({"type": "error", "error": "token 无效"})
            await ws.close(4001, "bad token")
            self.event("warn", "agent", f"训练机 token 无效 ({ws.request.peer})")
            return
        aid = row["id"]
        old = self.hub.agents.get(aid)
        if old:
            self.hub.fail_pending(old, "训练机重连")
            await old.ws.close(4002, "replaced")
        info = {k: hello.get(k) for k in ("machine", "version", "os", "games") if k in hello}
        peer = AgentPeer(ws, aid, row["name"], info)
        self.hub.agents[aid] = peer
        if isinstance(hello.get("areas"), list) and hello["areas"]:
            areas = [{"AreaID": str(a.get("AreaID")), "AreaName": a.get("AreaName")} for a in hello["areas"] if a.get("AreaID")]
            if areas:
                self.db.kv_set("areas", areas)
        self.db.update("agents", "id", aid, {"last_seen_at": time.time(), "last_info": json.dumps({**info, "ip": ws.request.peer}, ensure_ascii=False)})
        await ws.send_json({"type": "welcome", "agentId": aid, "name": row["name"], "settings": self._agent_settings(aid), "serverTime": time.time()})
        self.event("info", "agent", f"训练机 {row['name']} 上线 ({ws.request.peer})")
        self.hub.fire("agent", peer.public())
        try:
            while True:
                raw = await ws.receive()
                if raw is None:
                    break
                peer.last_seen = time.time()
                try:
                    msg = json.loads(raw)
                except ValueError:
                    continue
                await self._on_agent_msg(peer, msg)
        finally:
            if self.hub.agents.get(aid) is peer:
                self.hub.agents.pop(aid, None)
                self.hub.fail_pending(peer, "训练机断开")
                self.hub.drop_prompts(agent_id=aid)
                for j in self.hub.jobs.values():
                    if j["agentId"] == aid and j["state"] in ("queued", "running", "prompt", "launching"):
                        self.hub.update_job(j["jobId"], state="failed", message="训练机断开")
                self.db.update("agents", "id", aid, {"last_seen_at": time.time()})
                self.event("warn", "agent", f"训练机 {row['name']} 离线")
                self.hub.fire("agent", {"agentId": aid, "online": False})

    async def _on_agent_msg(self, peer: AgentPeer, msg: dict):
        t = msg.get("type")
        if t == "res":
            self.hub.resolve(peer, msg)
            return
        if t != "event":
            return
        ev = msg.get("event")
        data = msg.get("data") or {}
        if ev == "job.update":
            job = self.hub.update_job(str(data.get("jobId")), state=data.get("state"), message=data.get("message"))
            if job:
                self.hub.fire("job", job)
        elif ev == "login.prompt":
            p = self.hub.add_prompt(peer.agent_id, data)
            if p["jobId"]:
                self.hub.update_job(p["jobId"], state="prompt", message=p["title"] or "等待网页输入")
                self.hub.fire("job", self.hub.jobs.get(p["jobId"]))
            self.hub.fire("prompt", p)
            self.event("info", "login", f"需要处理: {p['title'] or p['kind']}", {"promptId": p["promptId"], "jobId": p["jobId"]})
        elif ev == "login.prompt.closed":
            self.hub.drop_prompts(prompt_id=str(data.get("promptId")))
            self.hub.fire("prompt.closed", {"promptId": data.get("promptId")})
        elif ev == "login.result":
            await self._on_login_result(peer, data)
        elif ev == "games":
            peer.info["games"] = data.get("games", [])
            self.hub.fire("agent", peer.public())
        elif ev == "game.started":
            peer.info.setdefault("games", []).append(data)
            self.event("info", "game", f"游戏已启动 账号#{data.get('accountId')} PID {data.get('pid')}", data)
            self.hub.fire("agent", peer.public())
        elif ev == "game.exited":
            peer.info["games"] = [g for g in peer.info.get("games", []) if g.get("pid") != data.get("pid")]
            self.event("warn" if data.get("exitCode") not in (0, None) else "info", "game", f"游戏退出 账号#{data.get('accountId')} PID {data.get('pid')} (code {data.get('exitCode')})", data)
            self.hub.fire("agent", peer.public())
        elif ev == "account.area":
            # 游戏内超域旅行后登录器跟着换了大区
            aid = int(data.get("accountId") or 0)
            if aid and data.get("areaName"):
                self.db.update("accounts", "id", aid, {"area_name": str(data["areaName"])[:40],
                                                         "area_id": str(data.get("areaId") or self._area_id_by_name(str(data["areaName"]))),
                                                         "updated_at": time.time()})
                self.event("info", "dctravel", f"账号#{aid} 大区切到 {data['areaName']}")
        elif ev == "account.roles":
            self._save_roles(data)
        elif ev == "stats":
            peer.info["stats"] = data
            await self.hub.broadcast("agent.stats", {"agentId": peer.agent_id, "stats": data})
        elif ev == "log":
            self.event(str(data.get("level", "info")), f"agent:{peer.name}", str(data.get("message", ""))[:2000], data.get("data"))

    async def _on_login_result(self, peer: AgentPeer, data: dict):
        job_id = str(data.get("jobId"))
        job = self.hub.jobs.get(job_id)
        aid = int(data.get("accountId") or (job or {}).get("accountId") or 0)
        self.hub.drop_prompts(job_id=job_id)
        ok = bool(data.get("ok"))
        acc = self.db.one("SELECT * FROM accounts WHERE id=?", (aid,))
        if acc:
            row = {"last_login_at": time.time(), "last_login_status": "成功" if ok else f"失败: {str(data.get('error', ''))[:180]}", "updated_at": time.time()}
            if data.get("sndaId"):
                row["snda_id"] = str(data["sndaId"])
            if data.get("quickSecret"):
                row["quick_secret_enc"] = self.box.encrypt(str(data["quickSecret"]))
            if data.get("removeQuickSecret"):
                row["quick_secret_enc"] = ""
            if data.get("username") and not acc["username"]:
                row["username"] = str(data["username"])
            if data.get("areaName") and not acc["area_name"]:
                row["area_name"] = str(data["areaName"])
                row["area_id"] = str(data.get("areaId") or self._area_id_by_name(row["area_name"]))
            self.db.update("accounts", "id", aid, row)
        if job:
            self.hub.update_job(job_id, state="done" if ok else "failed", message=data.get("message") or ("完成" if ok else str(data.get("error", "失败"))))
            self.hub.fire("job", job)
        label = acc["label"] if acc else f"#{aid}"
        self.event("info" if ok else "error", "login", f"{label} 登录{'成功' if ok else '失败'}" + ("" if ok else f": {data.get('error', '')}"), {"jobId": job_id, "pid": data.get("pid")})

    async def _ws_client(self, ws: WebSocket):
        hello = await self._hello(ws)
        if hello is None:
            return
        token = str(hello.get("token", ""))
        agent_id = account_id = None
        payload = self.box.verify(token) if token.count(".") == 1 else None
        if payload and payload.get("kind") == "client":
            agent_id, account_id = payload.get("agent"), payload.get("account")
        else:
            row = self.db.one("SELECT id FROM agents WHERE token_hash=?", (token_hash(token),)) if token else None
            if not row:
                await ws.send_json({"type": "error", "error": "token 无效"})
                await ws.close(4001, "bad token")
                return
            agent_id = row["id"]
        pid = int(hello.get("pid") or 0)
        key = f"{agent_id}-{pid}" if pid else f"{agent_id}-{int(time.time() * 1000)}"
        old = self.hub.clients.get(key)
        if old:
            self.hub.fail_pending(old, "客户端重连")
            await old.ws.close(4002, "replaced")
        info = {"pluginVersion": hello.get("pluginVersion", ""), "gameVersion": hello.get("gameVersion", "")}
        peer = ClientPeer(ws, key, agent_id, account_id, pid, info)
        self.hub.clients[key] = peer
        if isinstance(hello.get("status"), dict):
            self._apply_status(peer, hello["status"])
        auto = self._auto_accept_settings(peer)
        await ws.send_json({"type": "welcome", "key": key, "accountId": account_id, "autoAccept": auto})
        self.event("info", "client", f"插件上线 {self._client_name(peer)} (PID {pid})")
        self.hub.fire("client", peer.public())
        try:
            while True:
                raw = await ws.receive()
                if raw is None:
                    break
                peer.last_seen = time.time()
                try:
                    msg = json.loads(raw)
                except ValueError:
                    continue
                t = msg.get("type")
                if t == "res":
                    self.hub.resolve(peer, msg)
                elif t == "status" and isinstance(msg.get("data"), dict):
                    changed = self._apply_status(peer, msg["data"])
                    self.hub.fire("client", peer.public())
                    self._maybe_world_visit(peer)
                    self._maybe_loot(peer)
                    if changed:
                        try:
                            await ws.send_json({"type": "autoAccept", "data": self._auto_accept_settings(peer)})
                        except ConnectionError:
                            pass
                elif t == "event":
                    ev = str(msg.get("event", ""))
                    self.event(str((msg.get("data") or {}).get("level", "info")), f"client:{self._client_name(peer)}", f"{ev} {json.dumps(msg.get('data') or {}, ensure_ascii=False)[:500]}")
        finally:
            if self.hub.clients.get(key) is peer:
                self.hub.clients.pop(key, None)
                self.hub.fail_pending(peer, "客户端断开")
                self.event("info", "client", f"插件离线 {self._client_name(peer)}")
                self.hub.fire("client.gone", {"key": key})

    def _save_roles(self, data: dict):
        """account.roles: 训练机读到的角色列表 -> characters 表 (按 roleId = ContentId 合并)"""
        aid = int(data.get("accountId") or 0)
        acc = self.db.one("SELECT id,label FROM accounts WHERE id=?", (aid,)) if aid else None
        if not acc:
            return
        now = time.time()
        roles = [r for r in (data.get("roles") or []) if isinstance(r, dict) and str(r.get("roleId") or "").strip()]
        with self.db.tx():
            for r in roles:
                cid = str(r["roleId"]).strip()
                rec = {"name": str(r.get("roleName") or "")[:40], "home_world": str(r.get("groupName") or "")[:40],
                       "home_dc": str(r.get("areaName") or "")[:40], "home_area_id": str(r.get("areaId") or ""),
                       "home_group_id": str(r.get("groupId") or ""), "roles_seen_at": now, "account_id": aid}
                if r.get("travelling"):  # 超域旅行中: 记下现在所在的大区 / 服务器
                    rec["last_dc"] = str(r.get("currentAreaName") or "")[:40]
                    rec["last_world"] = str(r.get("currentGroupName") or "")[:40]
                elif r.get("areaName"):
                    rec["last_dc"], rec["last_world"] = rec["home_dc"], rec["home_world"]
                if self.db.one("SELECT 1 FROM characters WHERE content_id=?", (cid,)):
                    self.db.update("characters", "content_id", cid, rec)
                else:
                    self.db.insert("characters", {"content_id": cid, **rec})
            self.db.update("accounts", "id", aid, {"roles_scanned_at": now})
            pick = self._auto_pick_character(aid, roles)
        if isinstance(data.get("areas"), list) and data["areas"]:
            self.db.kv_set("dc_areas", data["areas"])
        failed = data.get("failed") or []
        names = ", ".join(f"{r.get('roleName')}@{r.get('groupName')}"
                          + (f" (旅行中: {r.get('currentAreaName')}·{r.get('currentGroupName')})" if r.get("travelling") else "") for r in roles[:20])
        self.event("warn" if failed else "info", "roles",
                   f"{acc['label']} 读到 {len(roles)} 个角色" + (f": {names}" if names else "") + (f" (失败 {len(failed)} 个服务器)" if failed else ""),
                   {"accountId": aid, "failed": failed})
        if pick:
            self.event("info", "roles", f"{acc['label']} {pick}")
        self.hub.fire("accounts", {"accountId": aid})

    def _char_area(self, cid: str) -> str:
        """角色现在在哪个大区: 旅行中 = 旅行去的大区, 否则 = 原大区"""
        c = self.db.one("SELECT last_dc,home_dc FROM characters WHERE content_id=?", (cid,)) or {}
        return c.get("last_dc") or c.get("home_dc") or ""

    def _auto_pick_character(self, aid: int, roles: list) -> str:
        """读到角色后: 只有 1 个角色 = 自动选它进游戏并把大区设成它所在的区;
        已经选了角色 = 跟着把大区改成它现在所在的区 (超域旅行后会变); 多个角色没选 = 等网页上选"""
        acc = self.db.one("SELECT * FROM accounts WHERE id=?", (aid,))
        cids = [c["content_id"] for c in self.db.q("SELECT content_id FROM characters WHERE account_id=?", (aid,))]
        cur = str(acc.get("login_character") or "")
        if cur and cur not in cids:
            cur = ""  # 选的角色已经不在这个号上了
        if not cur and len(cids) == 1:
            cur = cids[0]
        if not cur:
            if acc.get("login_character"):
                self.db.update("accounts", "id", aid, {"login_character": ""})
            return f"有 {len(cids)} 个角色, 请在账号卡片上选进游戏的角色" if len(cids) > 1 else ""
        area = self._char_area(cur)
        row = {}
        if cur != acc.get("login_character"):
            row["login_character"] = cur
        if area and area != acc.get("area_name"):
            row["area_name"] = area
            row["area_id"] = self._area_id_by_name(area) or acc.get("area_id") or ""
        if not row:
            return ""
        self.db.update("accounts", "id", aid, {**row, "updated_at": time.time()})
        name = (self.db.one("SELECT name,home_world FROM characters WHERE content_id=?", (cur,)) or {})
        return f"进游戏角色 {name.get('name')}@{name.get('home_world')}" + (f", 大区 {area}" if row.get("area_name") else "")

    def _apply_status(self, peer: ClientPeer, status: dict) -> bool:
        """更新状态, 角色变化时返回 True."""
        prev = peer.content_id
        peer.status = status
        cid = peer.content_id
        if not cid or cid == "0":
            return prev != cid
        row = self.db.one("SELECT * FROM characters WHERE content_id=?", (cid,))
        rec = {"name": str(status.get("name", ""))[:40], "home_world": str(status.get("homeWorld", ""))[:40],
               "last_world": str(status.get("currentWorld", ""))[:40], "last_dc": str(status.get("dataCenter", ""))[:40],
               "last_seen_at": time.time(), "last_status": json.dumps(status, ensure_ascii=False)[:8000]}
        if row is None:
            self.db.insert("characters", {"content_id": cid, "account_id": peer.account_id, **rec})
        else:
            if peer.account_id and row["account_id"] != peer.account_id:
                rec["account_id"] = peer.account_id
            self.db.update("characters", "content_id", cid, rec)
            if not peer.account_id and row["account_id"]:
                peer.account_id = row["account_id"]
        return prev != cid

    def _auto_accept_settings(self, peer: ClientPeer) -> dict:
        """队伍里设置了自动接受的成员, 永久接受队长邀请."""
        cid = peer.content_id
        names = []
        if cid:
            for t in self.db.q("SELECT * FROM teams WHERE auto_accept=1"):
                if cid in json.loads(t["member_cids"] or "[]") and t["leader_cid"] != cid:
                    leader = self._char_info(t["leader_cid"])
                    if leader["name"]:
                        names.append(leader["name"])
        return {"enabled": bool(names), "from": names}


def build(cfg: Config | None = None) -> App:
    return App(cfg or Config.from_env())
