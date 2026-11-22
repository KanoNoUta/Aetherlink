"""极简 asyncio HTTP/1.1 + WebSocket (RFC 6455) 服务器, 只用标准库.

只需要满足: nginx 反代后面的 JSON API、静态文件、文本 WebSocket.
"""
import asyncio
import base64
import hashlib
import json
import logging
import mimetypes
import os
import re
import struct
import time
import urllib.parse
from http import HTTPStatus
from pathlib import Path

log = logging.getLogger("aetherlink.http")

MAX_HEADER = 32 * 1024
MAX_BODY = 4 * 1024 * 1024
MAX_WS_MESSAGE = 32 * 1024 * 1024
WS_GUID = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"


class HttpError(Exception):
    def __init__(self, status: int, message: str = ""):
        super().__init__(message or HTTPStatus(status).phrase)
        self.status = status
        self.message = message or HTTPStatus(status).phrase


class Request:
    def __init__(self, method, path, query, headers, body, peer):
        self.method = method
        self.path = path
        self.query = query
        self.headers = headers
        self.body = body
        self.peer = peer
        self.params: dict = {}
        self.user: dict | None = None

    def json(self):
        if not self.body:
            return {}
        try:
            data = json.loads(self.body)
        except (ValueError, UnicodeDecodeError):
            raise HttpError(400, "请求体不是合法 JSON")
        if not isinstance(data, dict):
            raise HttpError(400, "请求体必须是 JSON 对象")
        return data

    def cookie(self, name: str) -> str | None:
        raw = self.headers.get("cookie", "")
        for part in raw.split(";"):
            k, _, v = part.strip().partition("=")
            if k == name:
                return urllib.parse.unquote(v)
        return None

    def q(self, name: str, default=None):
        v = self.query.get(name)
        return v[0] if v else default


class Response:
    def __init__(self, body=b"", status=200, content_type="application/json; charset=utf-8", headers=None):
        if isinstance(body, (dict, list)):
            body = json.dumps(body, ensure_ascii=False, default=str).encode()
        elif isinstance(body, str):
            body = body.encode()
        self.body = body
        self.status = status
        self.headers = {"Content-Type": content_type}
        self.headers.update(headers or {})
        self.cookies: list[str] = []

    def set_cookie(self, name, value, max_age=None, http_only=True, secure=True, same_site="Lax", path="/"):
        parts = [f"{name}={urllib.parse.quote(value)}", f"Path={path}", f"SameSite={same_site}"]
        if max_age is not None:
            parts.append(f"Max-Age={int(max_age)}")
        if http_only:
            parts.append("HttpOnly")
        if secure:
            parts.append("Secure")
        self.cookies.append("; ".join(parts))


def json_response(data, status=200):
    return Response(data, status=status)


class WebSocket:
    def __init__(self, reader: asyncio.StreamReader, writer: asyncio.StreamWriter, request: Request):
        self.reader = reader
        self.writer = writer
        self.request = request
        self.closed = False
        self._send_lock = asyncio.Lock()
        self.last_recv = time.monotonic()

    async def send_text(self, text: str):
        await self._send_frame(0x1, text.encode("utf-8"))

    async def send_json(self, obj):
        await self.send_text(json.dumps(obj, ensure_ascii=False, default=str))

    async def _send_frame(self, opcode: int, payload: bytes):
        if self.closed:
            raise ConnectionError("websocket closed")
        header = bytearray([0x80 | opcode])
        n = len(payload)
        if n < 126:
            header.append(n)
        elif n < 65536:
            header.append(126)
            header += struct.pack(">H", n)
        else:
            header.append(127)
            header += struct.pack(">Q", n)
        async with self._send_lock:
            try:
                self.writer.write(bytes(header) + payload)
                await self.writer.drain()
            except (ConnectionError, RuntimeError) as e:
                self.closed = True
                raise ConnectionError(str(e))

    async def ping(self):
        await self._send_frame(0x9, b"")

    async def close(self, code=1000, reason=""):
        if self.closed:
            return
        try:
            await self._send_frame(0x8, struct.pack(">H", code) + reason.encode()[:120])
        except ConnectionError:
            pass
        self.closed = True
        try:
            self.writer.close()
        except Exception:
            pass

    async def receive(self) -> str | None:
        """返回下一条文本消息, 连接关闭返回 None."""
        buf = bytearray()
        msg_opcode = None
        while True:
            try:
                b1, b2 = await self.reader.readexactly(2)
            except (asyncio.IncompleteReadError, ConnectionError):
                self.closed = True
                return None
            fin = b1 & 0x80
            opcode = b1 & 0x0F
            masked = b2 & 0x80
            n = b2 & 0x7F
            try:
                if n == 126:
                    (n,) = struct.unpack(">H", await self.reader.readexactly(2))
                elif n == 127:
                    (n,) = struct.unpack(">Q", await self.reader.readexactly(8))
                if n > MAX_WS_MESSAGE or len(buf) + n > MAX_WS_MESSAGE:
                    await self.close(1009, "message too big")
                    return None
                mask = await self.reader.readexactly(4) if masked else b""
                payload = await self.reader.readexactly(n) if n else b""
            except (asyncio.IncompleteReadError, ConnectionError):
                self.closed = True
                return None
            if masked:
                payload = bytes(c ^ mask[i % 4] for i, c in enumerate(payload)) if n < 4096 else _unmask(payload, mask)
            self.last_recv = time.monotonic()
            if opcode == 0x8:
                await self.close()
                return None
            if opcode == 0x9:
                try:
                    await self._send_frame(0xA, payload)
                except ConnectionError:
                    return None
                continue
            if opcode == 0xA:
                continue
            if opcode in (0x1, 0x2):
                msg_opcode = opcode
                buf = bytearray(payload)
            elif opcode == 0x0:
                buf += payload
            else:
                await self.close(1002, "bad opcode")
                return None
            if fin:
                if msg_opcode == 0x2:
                    # 只用文本协议, 二进制按 utf-8 尝试
                    pass
                try:
                    return buf.decode("utf-8")
                except UnicodeDecodeError:
                    await self.close(1007, "invalid utf-8")
                    return None


def _unmask(payload: bytes, mask: bytes) -> bytes:
    n = len(payload)
    m = int.from_bytes((mask * (n // 4 + 1))[:n], "big")
    return (int.from_bytes(payload, "big") ^ m).to_bytes(n, "big")


class Router:
    def __init__(self):
        self.routes: list[tuple[str, re.Pattern, object]] = []
        self.ws_routes: dict[str, object] = {}

    def add(self, method: str, pattern: str, handler):
        regex = "^" + re.sub(r"\{(\w+)\}", r"(?P<\1>[^/]+)", pattern) + "$"
        self.routes.append((method, re.compile(regex), handler))

    def route(self, method: str, pattern: str):
        def deco(fn):
            self.add(method, pattern, fn)
            return fn
        return deco

    def websocket(self, path: str):
        def deco(fn):
            self.ws_routes[path] = fn
            return fn
        return deco

    def match(self, method: str, path: str):
        allowed = False
        for m, rx, h in self.routes:
            mt = rx.match(path)
            if mt:
                if m == method:
                    return h, mt.groupdict()
                allowed = True
        if allowed:
            raise HttpError(405)
        return None, None


class Server:
    def __init__(self, router: Router, static_dir: Path | None = None, middleware=None, trusted_proxies=("127.0.0.1", "::1")):
        self.router = router
        self.static_dir = static_dir
        self.middleware = middleware
        self.trusted_proxies = trusted_proxies
        self._server: asyncio.base_events.Server | None = None

    async def start(self, host: str, port: int):
        self._server = await asyncio.start_server(self._handle, host, port, limit=MAX_HEADER)
        return self._server

    async def _handle(self, reader: asyncio.StreamReader, writer: asyncio.StreamWriter):
        peer = writer.get_extra_info("peername")
        peer_ip = peer[0] if peer else "?"
        try:
            while True:
                req = await self._read_request(reader, peer_ip)
                if req is None:
                    break
                if req.headers.get("upgrade", "").lower() == "websocket" and req.path in self.router.ws_routes:
                    await self._handle_ws(req, reader, writer)
                    return
                resp = await self._dispatch(req)
                keep = req.headers.get("connection", "").lower() != "close"
                await self._write_response(writer, resp, keep, head=req.method == "HEAD")
                if not keep:
                    break
        except HttpError as e:
            try:
                await self._write_response(writer, json_response({"error": e.message}, e.status), False)
            except Exception:
                pass
        except (ConnectionError, asyncio.IncompleteReadError, asyncio.LimitOverrunError, ValueError):
            pass
        except Exception:
            log.exception("连接处理异常")
        finally:
            try:
                writer.close()
            except Exception:
                pass

    async def _read_request(self, reader, peer_ip) -> Request | None:
        try:
            head = await asyncio.wait_for(reader.readuntil(b"\r\n\r\n"), timeout=75)
        except (asyncio.IncompleteReadError, asyncio.TimeoutError):
            return None
        except asyncio.LimitOverrunError:
            raise HttpError(431)
        lines = head.decode("latin-1").split("\r\n")
        try:
            method, target, _ = lines[0].split(" ", 2)
        except ValueError:
            raise HttpError(400)
        headers = {}
        for line in lines[1:]:
            if not line:
                continue
            k, _, v = line.partition(":")
            headers[k.strip().lower()] = v.strip()
        length = int(headers.get("content-length", "0") or 0)
        if length > MAX_BODY:
            raise HttpError(413)
        if headers.get("transfer-encoding", "").lower() == "chunked":
            raise HttpError(411)
        body = await reader.readexactly(length) if length else b""
        parsed = urllib.parse.urlsplit(target)
        path = urllib.parse.unquote(parsed.path)
        query = urllib.parse.parse_qs(parsed.query)
        ip = peer_ip
        if peer_ip in self.trusted_proxies:
            ip = headers.get("x-forwarded-for", "").split(",")[0].strip() or headers.get("x-real-ip") or peer_ip
        return Request(method.upper(), path, query, headers, body, ip)

    async def _dispatch(self, req: Request) -> Response:
        try:
            handler, params = self.router.match(req.method if req.method != "HEAD" else "GET", req.path)
            if handler is None:
                if req.method in ("GET", "HEAD") and self.static_dir is not None and not req.path.startswith("/api/"):
                    return self._static(req.path)
                raise HttpError(404)
            req.params = params
            if self.middleware:
                await self.middleware(req, handler)
            resp = await handler(req)
            if not isinstance(resp, Response):
                resp = json_response(resp if resp is not None else {"ok": True})
            return resp
        except HttpError as e:
            return json_response({"error": e.message}, e.status)
        except Exception as e:
            log.exception("处理 %s %s 出错", req.method, req.path)
            return json_response({"error": f"服务器内部错误: {e}"}, 500)

    def _static(self, path: str) -> Response:
        root = self.static_dir.resolve()
        rel = path.lstrip("/") or "index.html"
        target = (root / rel).resolve()
        if root not in target.parents and target != root:
            raise HttpError(404)
        if not target.is_file():
            target = root / "index.html"  # SPA
        ctype = mimetypes.guess_type(target.name)[0] or "application/octet-stream"
        if ctype.startswith("text/") or ctype in ("application/javascript", "application/json"):
            ctype += "; charset=utf-8"
        return Response(target.read_bytes(), content_type=ctype, headers={"Cache-Control": "no-cache"})

    async def _write_response(self, writer, resp: Response, keep_alive: bool, head=False):
        status = resp.status
        reason = HTTPStatus(status).phrase if status in HTTPStatus._value2member_map_ else "OK"
        lines = [f"HTTP/1.1 {status} {reason}"]
        hdrs = dict(resp.headers)
        hdrs.setdefault("X-Content-Type-Options", "nosniff")
        hdrs["Content-Length"] = str(len(resp.body))
        hdrs["Connection"] = "keep-alive" if keep_alive else "close"
        for k, v in hdrs.items():
            lines.append(f"{k}: {v}")
        for c in resp.cookies:
            lines.append(f"Set-Cookie: {c}")
        data = ("\r\n".join(lines) + "\r\n\r\n").encode("latin-1", "replace")
        writer.write(data if head else data + resp.body)
        await writer.drain()

    async def _handle_ws(self, req: Request, reader, writer):
        key = req.headers.get("sec-websocket-key")
        if not key or req.headers.get("sec-websocket-version") != "13":
            await self._write_response(writer, json_response({"error": "bad websocket handshake"}, 400), False)
            return
        handler = self.router.ws_routes[req.path]
        if self.middleware:
            try:
                await self.middleware(req, handler)
            except HttpError as e:
                await self._write_response(writer, json_response({"error": e.message}, e.status), False)
                return
        accept = base64.b64encode(hashlib.sha1((key + WS_GUID).encode()).digest()).decode()
        writer.write(
            (
                "HTTP/1.1 101 Switching Protocols\r\n"
                "Upgrade: websocket\r\nConnection: Upgrade\r\n"
                f"Sec-WebSocket-Accept: {accept}\r\n\r\n"
            ).encode()
        )
        await writer.drain()
        ws = WebSocket(reader, writer, req)
        try:
            await handler(ws)
        except Exception:
            log.exception("websocket 处理异常 %s", req.path)
        finally:
            await ws.close()
