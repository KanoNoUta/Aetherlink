"""在线连接中心: 训练机 agent、游戏内插件 client、网页 UI, 以及请求/响应 RPC."""
import asyncio
import itertools
import json
import logging
import time
import uuid

from .httpd import HttpError, WebSocket

log = logging.getLogger("aetherlink.hub")


class Peer:
    kind = "peer"

    def __init__(self, ws: WebSocket):
        self.ws = ws
        self.pending: dict[str, asyncio.Future] = {}
        self.connected_at = time.time()
        self.last_seen = time.time()

    async def send(self, obj):
        await self.ws.send_json(obj)


class AgentPeer(Peer):
    kind = "agent"

    def __init__(self, ws, agent_id: int, name: str, info: dict):
        super().__init__(ws)
        self.agent_id = agent_id
        self.name = name
        self.info = info

    def public(self):
        return {
            "agentId": self.agent_id,
            "name": self.name,
            "online": True,
            "connectedAt": self.connected_at,
            "lastSeen": self.last_seen,
            "machine": self.info.get("machine", ""),
            "version": self.info.get("version", ""),
            "os": self.info.get("os", ""),
            "games": self.info.get("games", []),
            "ip": self.ws.request.peer,
            "stats": self.info.get("stats"),
        }


class ClientPeer(Peer):
    kind = "client"

    def __init__(self, ws, key: str, agent_id: int | None, account_id: int | None, pid: int, info: dict):
        super().__init__(ws)
        self.key = key
        self.agent_id = agent_id
        self.account_id = account_id
        self.pid = pid
        self.info = info
        self.status: dict = {}

    @property
    def content_id(self) -> str:
        return str(self.status.get("contentId") or "")

    def public(self):
        return {
            "key": self.key,
            "agentId": self.agent_id,
            "accountId": self.account_id,
            "pid": self.pid,
            "pluginVersion": self.info.get("pluginVersion", ""),
            "connectedAt": self.connected_at,
            "lastSeen": self.last_seen,
            "status": self.status,
        }


class Hub:
    def __init__(self, rpc_timeout: float = 30.0):
        self.agents: dict[int, AgentPeer] = {}
        self.clients: dict[str, ClientPeer] = {}
        self.uis: set[WebSocket] = set()
        self.prompts: dict[str, dict] = {}
        self.jobs: dict[str, dict] = {}
        self.rpc_timeout = rpc_timeout
        self._ids = itertools.count(1)

    # ---------- UI 广播 ----------
    async def broadcast(self, type_: str, data):
        if not self.uis:
            return
        msg = json.dumps({"type": type_, "data": data}, ensure_ascii=False, default=str)
        dead = []
        for ws in list(self.uis):
            try:
                await asyncio.wait_for(ws.send_text(msg), timeout=5)
            except Exception:
                dead.append(ws)
        for ws in dead:
            self.uis.discard(ws)

    def fire(self, type_: str, data):
        try:
            loop = asyncio.get_running_loop()
        except RuntimeError:
            return  # 命令行 (没有事件循环) 时没有网页在听
        if self.uis:
            loop.create_task(self.broadcast(type_, data))

    # ---------- RPC ----------
    async def call(self, peer: Peer, method: str, params: dict | None = None, timeout: float | None = None):
        rid = f"r{next(self._ids)}"
        fut = asyncio.get_running_loop().create_future()
        peer.pending[rid] = fut
        try:
            await peer.send({"type": "req", "id": rid, "method": method, "params": params or {}})
        except ConnectionError:
            peer.pending.pop(rid, None)
            raise HttpError(409, f"{peer.kind} 已断开")
        try:
            return await asyncio.wait_for(fut, timeout or self.rpc_timeout)
        except asyncio.TimeoutError:
            raise HttpError(504, f"{peer.kind} 响应超时: {method}")
        finally:
            peer.pending.pop(rid, None)

    def resolve(self, peer: Peer, msg: dict):
        fut = peer.pending.get(str(msg.get("id")))
        if fut is None or fut.done():
            return
        if msg.get("ok", True):
            fut.set_result(msg.get("result"))
        else:
            fut.set_exception(HttpError(502, str(msg.get("error") or "远端执行失败")))

    def fail_pending(self, peer: Peer, reason: str):
        for fut in peer.pending.values():
            if not fut.done():
                fut.set_exception(HttpError(409, reason))
        peer.pending.clear()

    def agent(self, agent_id: int) -> AgentPeer:
        a = self.agents.get(int(agent_id))
        if a is None:
            raise HttpError(409, "训练机不在线")
        return a

    def client(self, key: str) -> ClientPeer:
        c = self.clients.get(key)
        if c is None:
            raise HttpError(409, "游戏客户端不在线")
        return c

    def client_by_cid(self, content_id: str) -> ClientPeer | None:
        for c in self.clients.values():
            if c.content_id and c.content_id == str(content_id):
                return c
        return None

    def clients_of_account(self, account_id: int) -> list[ClientPeer]:
        return [c for c in self.clients.values() if c.account_id == account_id]

    # ---------- 登录任务 / 交互提示 ----------
    def new_job(self, account_id: int, agent_id: int, launch: bool, label: str) -> dict:
        job = {
            "jobId": uuid.uuid4().hex[:12],
            "accountId": account_id,
            "agentId": agent_id,
            "label": label,
            "launch": launch,
            "state": "queued",
            "message": "已提交给训练机",
            "log": [],
            "createdAt": time.time(),
            "updatedAt": time.time(),
        }
        self.jobs[job["jobId"]] = job
        # 只保留最近 200 个
        if len(self.jobs) > 200:
            for k in sorted(self.jobs, key=lambda k: self.jobs[k]["createdAt"])[: len(self.jobs) - 200]:
                self.jobs.pop(k, None)
        return job

    def update_job(self, job_id: str, **fields) -> dict | None:
        job = self.jobs.get(job_id)
        if job is None:
            return None
        job.update({k: v for k, v in fields.items() if v is not None})
        job["updatedAt"] = time.time()
        if fields.get("message"):
            job["log"].append({"ts": job["updatedAt"], "message": fields["message"]})
            job["log"] = job["log"][-50:]
        return job

    def add_prompt(self, agent_id: int, data: dict) -> dict:
        prompt = {
            "promptId": data.get("promptId") or uuid.uuid4().hex[:12],
            "agentId": agent_id,
            "jobId": data.get("jobId"),
            "accountId": data.get("accountId"),
            "kind": data.get("kind", "text"),
            "title": data.get("title", ""),
            "text": data.get("text", ""),
            "imageB64": data.get("imageB64"),
            "default": data.get("default", ""),
            "createdAt": time.time(),
            "expiresAt": time.time() + float(data.get("timeoutSec", 300)),
        }
        self.prompts[prompt["promptId"]] = prompt
        return prompt

    def drop_prompts(self, job_id: str | None = None, agent_id: int | None = None, prompt_id: str | None = None):
        for k, p in list(self.prompts.items()):
            if (prompt_id and k == prompt_id) or (job_id and p["jobId"] == job_id) or (agent_id is not None and p["agentId"] == agent_id):
                self.prompts.pop(k, None)

    def live_prompts(self) -> list[dict]:
        now = time.time()
        for k, p in list(self.prompts.items()):
            if p["expiresAt"] < now:
                self.prompts.pop(k, None)
        return sorted(self.prompts.values(), key=lambda p: p["createdAt"])
