"""端到端: 起服务器 → 管理员登录 → 建训练机/账号/代理 → 假 agent 处理登录任务 (含网页输入) → 假插件上线 → 组队."""
import asyncio
import json
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
sys.path.insert(0, str(Path(__file__).resolve().parent))

from aetherlink_server import devices  # noqa: E402
from aetherlink_server.app import App  # noqa: E402
from aetherlink_server.config import Config  # noqa: E402
from aetherlink_server.crypto import SecretBox, hash_password  # noqa: E402
from wsclient import WSClient  # noqa: E402

HOST = "127.0.0.1"


async def http(port, method, path, body=None, cookie=None):
    reader, writer = await asyncio.open_connection(HOST, port)
    data = json.dumps(body).encode() if body is not None else b""
    hdr = f"{method} {path} HTTP/1.1\r\nHost: {HOST}:{port}\r\nConnection: close\r\nContent-Length: {len(data)}\r\n"
    if cookie:
        hdr += f"Cookie: {cookie}\r\n"
    writer.write(hdr.encode() + b"\r\n" + data)
    await writer.drain()
    raw = await reader.read()
    writer.close()
    head, _, payload = raw.partition(b"\r\n\r\n")
    status = int(head.split(b" ")[1])
    cookies = [line.split(b":", 1)[1].strip().decode() for line in head.split(b"\r\n") if line.lower().startswith(b"set-cookie:")]
    ctype = next((line for line in head.split(b"\r\n") if line.lower().startswith(b"content-type:")), b"")
    out = json.loads(payload) if b"json" in ctype and payload else payload
    return status, out, cookies


class E2E(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        cfg = Config(host=HOST, port=0, data_dir=Path(self.tmp.name), admin_password=hash_password("pw", 1000), secret_key=b"k" * 32)
        self.app = App(cfg)
        self.srv = await self.app.start()
        self.port = self.srv.sockets[0].getsockname()[1]
        st, _, cookies = await http(self.port, "POST", "/api/login", {"password": "pw"})
        self.assertEqual(st, 200)
        self.cookie = cookies[0].split(";")[0]

    async def asyncTearDown(self):
        self.srv.close()
        self.tmp.cleanup()

    async def api(self, method, path, body=None, expect=200):
        st, out, _ = await http(self.port, method, path, body, self.cookie)
        self.assertEqual(st, expect, out)
        return out

    async def test_auth_required(self):
        st, out, _ = await http(self.port, "GET", "/api/accounts")
        self.assertEqual(st, 401)
        st, _, _ = await http(self.port, "POST", "/api/login", {"password": "nope"})
        self.assertEqual(st, 403)
        st, body, _ = await http(self.port, "GET", "/")
        self.assertEqual(st, 200)
        self.assertIn(b"Aetherlink", body)

    async def test_device_and_proxy_binding(self):
        a1 = (await self.api("POST", "/api/accounts", {"username": "u1", "password": "p1", "area_name": "陆行鸟"}))["id"]
        a2 = (await self.api("POST", "/api/accounts", {"username": "u2", "password": "p2"}))["id"]
        await self.api("POST", "/api/accounts", {"username": "u1"}, expect=409)
        accs = await self.api("GET", "/api/accounts")
        self.assertEqual(accs[0]["area_id"], "1")
        d1, d2 = accs[0]["device"], accs[1]["device"]
        self.assertNotEqual(d1["mac"], d2["mac"])
        self.assertEqual(d1["device_id"], devices.device_id(d1["mac"], d1["host_name"]))
        self.assertFalse("password" in json.dumps(accs) and "p1" in json.dumps(accs))
        # 一号一码: 不能把 a1 的码绑给 a2
        await self.api("POST", f"/api/accounts/{a2}/device", {"action": "bind", "device_profile_id": d1["id"]}, expect=409)
        r = await self.api("POST", f"/api/accounts/{a1}/device", {"action": "random"})
        self.assertNotEqual(r["device_profile_id"], d1["id"])
        devs = await self.api("GET", "/api/devices")
        self.assertNotIn(d1["id"], [d["id"] for d in devs])  # 旧码删掉
        # 代理: 导入 3 种格式, 一号一 IP
        imp = await self.api("POST", "/api/proxies/import", {"text": "socks5://a:b@1.2.3.4:1080\nhk,http://u:p@5.6.7.8:3128\n9.9.9.9:1000:user:pass\nbad"})
        self.assertEqual(imp["added"], 3)
        self.assertEqual(len(imp["errors"]), 1)
        pxs = await self.api("GET", "/api/proxies")
        self.assertTrue(all("***" in p["display"] for p in pxs))
        await self.api("POST", f"/api/accounts/{a1}/proxy", {"proxy_id": pxs[0]["id"]})
        await self.api("POST", f"/api/accounts/{a2}/proxy", {"proxy_id": pxs[0]["id"]}, expect=409)
        r = await self.api("POST", "/api/accounts/bind-all", {})
        self.assertEqual(r["proxies"], 1)
        # 数据库里密码是密文
        raw = self.app.db.one("SELECT password_enc FROM accounts WHERE id=?", (a1,))["password_enc"]
        self.assertNotEqual(raw, "p1")  # 密文是随机 base64, 不能用 assertNotIn (偶尔会碰巧含 "p1")
        self.assertEqual(self.app.box.decrypt(raw), "p1")

    async def test_login_flow_with_prompt_and_plugin(self):
        ag = await self.api("POST", "/api/agents", {"name": "train-01"})
        aid = (await self.api("POST", "/api/accounts", {"username": "u1", "password": "p1", "agent_id": ag["id"], "area_name": "莫古力"}))["id"]
        pid_ = (await self.api("POST", "/api/proxies", {"url": "socks5://x:y@10.0.0.1:1080"}))["id"]
        await self.api("POST", f"/api/accounts/{aid}/proxy", {"proxy_id": pid_})

        # 网页 UI websocket
        ui = await WSClient.connect(HOST, self.port, "/ws/ui", {"Cookie": self.cookie})
        self.assertEqual((await ui.recv())["type"], "hello")

        agent = await WSClient.connect(HOST, self.port, "/ws/agent")
        await agent.send({"type": "hello", "token": ag["token"], "machine": "PC1", "version": "0.1", "areas": [{"AreaID": "6", "AreaName": "莫古力"}]})
        welcome = await agent.recv()
        self.assertEqual(welcome["type"], "welcome")
        self.assertEqual(welcome["agentId"], ag["id"])

        async def agent_loop():
            while True:
                msg = await agent.recv(10)
                if msg is None:
                    return
                if msg["type"] == "req" and msg["method"] == "account.login":
                    p = msg["params"]
                    assert p["account"]["password"] == "p1"
                    assert p["proxy"]["url"] == "socks5://x:y@10.0.0.1:1080"
                    assert p["device"]["DeviceId"].count(":") == 2
                    self.job_params = p
                    await agent.send({"type": "res", "id": msg["id"], "ok": True, "result": {"accepted": True}})
                    await agent.send({"type": "event", "event": "login.prompt", "data": {"jobId": p["jobId"], "accountId": p["account"]["id"], "promptId": "pp1", "kind": "captcha", "title": "登录验证码", "imageB64": "AAAA"}})
                elif msg["type"] == "prompt.answer":
                    assert msg["value"] == "abcd"
                    await agent.send({"type": "event", "event": "login.result", "data": {"jobId": msg["jobId"], "ok": True, "sndaId": "S123", "quickSecret": "QK", "pid": 4242}})
                elif msg["type"] == "req" and msg["method"] == "proxy.test":
                    await agent.send({"type": "res", "id": msg["id"], "ok": True, "result": {"ok": True, "ip": "10.0.0.1", "latencyMs": 50}})

        task = asyncio.create_task(agent_loop())
        job = await self.api("POST", f"/api/accounts/{aid}/login", {"launch": True})
        await self.api("POST", f"/api/accounts/{aid}/login", {}, expect=409)  # 重复登录
        for _ in range(50):
            if self.app.hub.prompts:
                break
            await asyncio.sleep(0.05)
        prompts = await self.api("GET", "/api/prompts")
        self.assertEqual(prompts[0]["kind"], "captcha")
        await self.api("POST", "/api/prompts/pp1", {"value": "abcd"})
        for _ in range(50):
            if self.app.hub.jobs[job["jobId"]]["state"] == "done":
                break
            await asyncio.sleep(0.05)
        self.assertEqual(self.app.hub.jobs[job["jobId"]]["state"], "done")
        acc = (await self.api("GET", "/api/accounts"))[0]
        self.assertTrue(acc["has_quick_secret"])
        self.assertEqual(acc["snda_id"], "S123")

        test = await self.api("POST", f"/api/proxies/{pid_}/test", {})
        self.assertEqual(test["ip"], "10.0.0.1")

        # 插件用登录任务里发的 client token 上线
        clients = []
        for i, (cid, name) in enumerate([("1001", "队长甲"), ("1002", "队员乙")]):
            c = await WSClient.connect(HOST, self.port, "/ws/client")
            await c.send({"type": "hello", "token": self.job_params["clientToken"], "pid": 4242 + i, "pluginVersion": "0.1",
                          "status": {"contentId": cid, "name": name, "homeWorld": "拉诺西亚", "homeWorldId": 1167, "currentWorld": "拉诺西亚", "currentWorldId": 1167}})
            w = await c.recv()
            self.assertEqual(w["type"], "welcome")
            self.assertEqual(w["accountId"], aid)
            clients.append((c, w["key"]))
        leader, member = clients
        tid = (await self.api("POST", "/api/teams", {"name": "T1", "leader_cid": "1001", "member_cids": ["1001", "1002"]}))["id"]

        async def plugin_loop(c, log):
            while True:
                msg = await c.recv(10)
                if msg is None:
                    return
                if msg["type"] == "req":
                    log.append(msg)
                    res = {"done": msg["method"]}
                    if msg["method"] == "party.recruit":
                        res = {"ok": True, "steps": ["开始招募队员"]}
                    elif msg["method"] == "party.join":
                        self.assertEqual(msg["params"]["contentId"], "1001")
                        res = {"ok": True}
                        # 加入成功 → 队长的状态里出现队员
                        await leader[0].send({"type": "status", "data": {"contentId": "1001", "name": "队长甲", "loggedIn": True,
                                                                          "party": [{"name": "队长甲", "contentId": "1001"}, {"name": "队员乙", "contentId": "1002"}]}})
                    elif msg["method"] in ("duty.queue", "duty.commence"):
                        res = {"ok": True, "queue": "Queued"}
                    elif msg["method"] == "duty.leave":
                        res = {"ok": True, "action": "退本"}
                    await c.send({"type": "res", "id": msg["id"], "ok": True, "result": res})

        lead_log, mem_log = [], []
        t1 = asyncio.create_task(plugin_loop(leader[0], lead_log))
        t2 = asyncio.create_task(plugin_loop(member[0], mem_log))
        # 默认走招募板: 队长开跨服招募, 队员按队长 ContentId 加入
        self.app.PF_JOIN_WAIT = 3
        res = await self.api("POST", f"/api/teams/{tid}/form", {})
        self.assertTrue(res["invite"]["ok"], res)
        self.assertEqual(res["method"], "pf")
        self.assertEqual(lead_log[0]["method"], "party.recruit")
        self.assertEqual(lead_log[0]["params"]["comment"], "固定队加练")
        self.assertEqual([m["method"] for m in mem_log], ["party.autoAccept", "party.join"])
        self.assertTrue(res["members"]["1002"]["inParty"])
        # 已经在队里: 不再开招募
        lead_log.clear(); mem_log.clear()
        res = await self.api("POST", f"/api/teams/{tid}/form", {})
        self.assertTrue(res["invite"]["ok"])
        self.assertEqual(lead_log, [])
        # 老方式: 邀请
        await leader[0].send({"type": "status", "data": {"contentId": "1001", "name": "队长甲", "party": []}})
        await asyncio.sleep(0.1)
        lead_log.clear(); mem_log.clear()
        res = await self.api("POST", f"/api/teams/{tid}/form", {"method": "invite"})
        self.assertTrue(res["invite"]["ok"])
        self.assertEqual(mem_log[0]["method"], "party.autoAccept")
        self.assertEqual(mem_log[0]["params"]["from"], ["队长甲"])
        self.assertEqual(lead_log[0]["method"], "party.invite")
        self.assertEqual(lead_log[0]["params"]["members"][0]["contentId"], "1002")
        # 进本: 没在同一队 → 409; 组好队后队长申请 (解限), 两人都等确认框
        party = [{"name": "队长甲", "contentId": "1001"}, {"name": "队员乙", "contentId": "1002"}]
        for cl, cid, nm in ((leader, "1001", "队长甲"), (member, "1002", "队员乙")):
            await cl[0].send({"type": "status", "data": {"contentId": cid, "name": nm, "loggedIn": True, "party": []}})
        await asyncio.sleep(0.1)
        await self.api("POST", "/api/duty/enter", {"team": tid, "name": "光暗未来绝境战"}, expect=409)
        await leader[0].send({"type": "status", "data": {"contentId": "1001", "name": "队长甲", "loggedIn": True, "party": party}})
        await asyncio.sleep(0.1)
        lead_log.clear(); mem_log.clear()
        res = await self.api("POST", "/api/duty/enter", {"accounts": [aid], "name": "多变迷宫 商客奇谭 (测试)", "unrestricted": True})
        self.assertTrue(res["ok"], res)
        self.assertEqual(res["leader"], "队长甲")
        self.assertEqual(res["members"]["1001"]["name"], "队长甲")
        q = [m for m in lead_log if m["method"] == "duty.queue"][0]
        self.assertEqual(q["params"], {"name": "多变迷宫 商客奇谭", "unrestricted": True})
        res = await self.api("POST", "/api/duty/enter", {"team": tid, "name": "光暗未来绝境战"})
        self.assertEqual(set(res["members"]), {"1001", "1002"})
        self.assertIn("duty.commence", [m["method"] for m in mem_log])
        res = await self.api("POST", "/api/duty/leave", {"team": tid})
        self.assertTrue(res["ok"])
        self.assertEqual(res["members"]["1002"]["action"], "退本")
        await self.api("GET", "/api/duties")
        cmd = await self.api("POST", f"/api/clients/{leader[1]}/command", {"command": "/echo hi"})
        self.assertEqual(cmd["done"], "chat.command")
        chars = await self.api("GET", "/api/characters")
        self.assertEqual({c["account_id"] for c in chars}, {aid})
        ov = await self.api("GET", "/api/overview")
        self.assertEqual(ov["counts"]["clientsOnline"], 2)
        # UI 收到了事件推送
        seen = set()
        for _ in range(40):
            try:
                m = await ui.recv(0.5)
            except asyncio.TimeoutError:
                break
            if m:
                seen.add(m["type"])
        self.assertTrue({"event", "job", "prompt", "client"} <= seen, seen)
        for t in (task, t1, t2):
            t.cancel()
        for c in (agent, ui, leader[0], member[0]):
            c.close()

    async def test_repair_delegation(self):
        """自己修不了 → 找队伍里生产职业够的队友 → 队友 repair.serve + 自己 repair.request"""
        ag = await self.api("POST", "/api/agents", {"name": "train-02"})
        logs = {}

        async def plugin(name, cid, pid, status_extra, handler):
            c = await WSClient.connect(HOST, self.port, "/ws/client")
            party = [{"name": "甲"}, {"name": "乙"}]
            await c.send({"type": "hello", "token": ag["token"], "pid": pid,
                          "status": {"contentId": cid, "name": name, "party": party, **status_extra}})
            w = await c.recv()
            logs[name] = []

            async def loop():
                while True:
                    msg = await c.recv(10)
                    if msg is None:
                        return
                    if msg["type"] == "req":
                        logs[name].append(msg)
                        await c.send({"type": "res", "id": msg["id"], "ok": True, "result": handler(msg)})
            return c, w["key"], asyncio.create_task(loop())

        need = {"items": [{"slotName": "身体", "condition": 5, "repairJobId": 10, "repairJob": "ARM", "repairLevel": 80, "darkMatterGrade": 8}]}

        def a_handler(msg):
            if msg["method"] == "gear.repair":
                return {"ok": False, "needHelp": True, "reason": "等级不够"}
            if msg["method"] == "gear.read":
                return need
            return {"ok": True}

        ca, key_a, ta = await plugin("甲", "2001", 501, {"crafters": {"ARM": 10}, "darkMatter": 0}, a_handler)
        cb, key_b, tb = await plugin("乙", "2002", 502, {"crafters": {"ARM": 90}, "darkMatter": 8}, lambda m: {"ok": True})
        r = await self.api("POST", f"/api/clients/{key_a}/repair", {"threshold": 30})
        self.assertEqual(r["helper"], "乙")
        self.assertTrue(r["ok"], r)
        self.assertEqual([m["method"] for m in logs["甲"]], ["gear.repair", "gear.read", "repair.request"])
        self.assertEqual(logs["甲"][-1]["params"]["name"], "乙")
        self.assertEqual(logs["乙"][0]["method"], "repair.serve")
        self.assertEqual(logs["乙"][0]["params"]["from"], ["甲"])
        # 队友等级也不够时给出提示
        self.assertFalse(App._can_repair_for({"crafters": {"ARM": 70}, "darkMatter": 8}, need["items"]))
        self.assertFalse(App._can_repair_for({"crafters": {"ARM": 90}, "darkMatter": 7}, need["items"]))
        for t in (ta, tb):
            t.cancel()
        for c in (ca, cb):
            c.close()

    async def test_role_scan(self):
        ag = await self.api("POST", "/api/agents", {"name": "train-r"})
        aid = (await self.api("POST", "/api/accounts", {"username": "r1", "login_type": "QRCode", "agent_id": ag["id"]}))["id"]
        agent = await WSClient.connect(HOST, self.port, "/ws/agent")
        await agent.send({"type": "hello", "token": ag["token"], "machine": "PC1", "version": "0.1"})
        self.assertEqual((await agent.recv())["type"], "welcome")
        roles = [
            {"roleId": "1001", "roleName": "甲", "areaId": 1, "areaName": "陆行鸟", "groupId": 1167, "groupName": "红玉海", "groupCode": "HongYuHai"},
            {"roleId": "1002", "roleName": "乙", "areaId": 6, "areaName": "莫古力", "groupId": 1076, "groupName": "白金幻象", "groupCode": "BaiJinHuanXiang"},
        ]
        areas = [{"areaId": 1, "areaName": "陆行鸟", "groups": [{"groupId": 1167, "groupName": "红玉海", "groupCode": "HongYuHai"}]}]

        async def loop():
            while True:
                msg = await agent.recv(10)
                if msg is None:
                    return
                if msg["type"] == "req" and msg["method"] == "account.roles":
                    data = {"accountId": msg["params"]["accountId"], "areas": areas, "roles": roles, "failed": ["豆豆柴·水晶塔"]}
                    await agent.send({"type": "event", "event": "account.roles", "data": data})
                    await agent.send({"type": "res", "id": msg["id"], "ok": True, "result": data})

        t = asyncio.create_task(loop())
        res = await self.api("POST", f"/api/accounts/{aid}/roles", {})
        self.assertEqual(res["count"], 2)
        self.assertEqual(res["failed"], ["豆豆柴·水晶塔"])
        for _ in range(50):
            acc = [a for a in await self.api("GET", "/api/accounts") if a["id"] == aid][0]
            if len(acc["characters"]) == 2:
                break
            await asyncio.sleep(0.05)
        chars = {c["content_id"]: c for c in acc["characters"]}
        self.assertEqual(chars["1001"]["home_world"], "红玉海")
        self.assertEqual(chars["1002"]["home_dc"], "莫古力")
        self.assertTrue(acc["roles_scanned_at"])
        self.assertEqual(self.app.db.kv_get("dc_areas")[0]["areaName"], "陆行鸟")
        self.assertEqual(acc["login_character"], "")  # 2 个角色: 等网页上选
        # 插件上线后同一个 ContentId 合并, 不会多出一条
        self.app.db.update("characters", "content_id", "1001", {"last_world": "神意之地"})
        self.assertEqual(len(self.app.db.q("SELECT * FROM characters WHERE account_id=?", (aid,))), 2)
        # 超域旅行中的角色: 记下现在所在位置; 进游戏角色自动选在该大区的
        self.app._save_roles({"accountId": aid, "roles": [{"roleId": "1002", "roleName": "乙", "areaName": "莫古力", "groupName": "白金幻象",
                                                          "travelling": True, "currentAreaName": "陆行鸟", "currentGroupName": "晨曦王座"}]})
        row = self.app.db.one("SELECT * FROM characters WHERE content_id='1002'")
        self.assertEqual((row["last_dc"], row["last_world"], row["home_dc"]), ("陆行鸟", "晨曦王座", "莫古力"))
        await self.api("PATCH", f"/api/accounts/{aid}", {"area_name": "陆行鸟", "group_name": "车队A"})
        accrow = self.app.db.one("SELECT * FROM accounts WHERE id=?", (aid,))
        self.assertEqual(accrow["group_name"], "车队A")
        self.assertEqual(self.app._login_character(accrow)["charaName"], "乙")
        await self.api("PATCH", f"/api/accounts/{aid}", {"login_character": "1001"})
        self.assertEqual(self.app._login_character(self.app.db.one("SELECT * FROM accounts WHERE id=?", (aid,)))["charaId"], "1001")
        # 选了角色 = 大区跟着设成它所在的区; 再读角色时跟着它的旅行位置走
        await self.api("PATCH", f"/api/accounts/{aid}", {"login_character": "1002"})
        self.assertEqual(self.app.db.one("SELECT area_name FROM accounts WHERE id=?", (aid,))["area_name"], "陆行鸟")
        self.app._save_roles({"accountId": aid, "roles": [{"roleId": "1002", "roleName": "乙", "areaName": "莫古力", "groupName": "白金幻象"}]})
        self.assertEqual(self.app.db.one("SELECT area_name FROM accounts WHERE id=?", (aid,))["area_name"], "莫古力")
        # 只有 1 个角色的号: 自动选它 + 设大区
        aid2 = (await self.api("POST", "/api/accounts", {"username": "r2", "login_type": "QRCode", "agent_id": ag["id"]}))["id"]
        self.app._save_roles({"accountId": aid2, "roles": [{"roleId": "2001", "roleName": "丙", "areaName": "莫古力", "groupName": "白银乡"}]})
        a2 = self.app.db.one("SELECT * FROM accounts WHERE id=?", (aid2,))
        self.assertEqual((a2["login_character"], a2["area_name"]), ("2001", "莫古力"))
        await self.api("POST", "/api/account-groups/form", {"group": "车队A"}, expect=409)  # 没人在线
        t.cancel()
        agent.close()

    async def test_travel_enter(self):
        from aetherlink_server import travel
        travel.POLL = travel.KILL_WAIT = travel.LOGIN_POLL = 0.02
        ag = await self.api("POST", "/api/agents", {"name": "train-t"})
        aid = (await self.api("POST", "/api/accounts", {"username": "t1", "login_type": "QRCode", "agent_id": ag["id"], "area_name": "莫古力"}))["id"]
        agent = await WSClient.connect(HOST, self.port, "/ws/agent")
        await agent.send({"type": "hello", "token": ag["token"], "machine": "PC1", "version": "0.1"})
        self.assertEqual((await agent.recv())["type"], "welcome")
        areas = [{"areaId": 6, "areaName": "莫古力", "groups": [{"groupId": 3, "groupName": "白银乡", "groupCode": "BYX"}]},
                 {"areaId": 1, "areaName": "陆行鸟", "groups": [{"groupId": 30, "groupName": "晨曦王座", "groupCode": "CXWZ"}]}]
        roles = [{"roleId": "777", "roleName": "桃", "areaId": 6, "areaName": "莫古力", "groupId": 3, "groupName": "白银乡", "groupCode": "BYX"}]
        calls = []

        async def loop():
            while True:
                msg = await agent.recv(10)
                if msg is None:
                    return
                if msg["type"] != "req":
                    continue
                m, p = msg["method"], msg["params"]
                calls.append(m)
                res = {"ok": True}
                if m == "account.roles":
                    res = {"accountId": aid, "areas": areas, "roles": roles, "failed": []}
                elif m == "dctravel.sources":
                    res = areas
                elif m == "dctravel.order":
                    self.assertEqual(p["target"]["groupName"], "晨曦王座")
                    self.assertEqual(p["source"]["groupId"], 3)
                    res = {"orderId": "GM1"}
                elif m == "dctravel.status":
                    res = {"orderId": "GM1", "statusName": "Success", "statusText": "超域传送完成", "done": True}
                elif m == "account.launch":
                    self.assertEqual(p["areaName"], "陆行鸟")
                    self.assertEqual(p["charaId"], "777")
                    res = {"pid": 1}
                await agent.send({"type": "res", "id": msg["id"], "ok": True, "result": res})

        t = asyncio.create_task(loop())
        await self.api("POST", f"/api/accounts/{aid}/travel", {"area_name": "陆行鸟", "world": "晨曦王座"})
        for _ in range(200):
            acc = [a for a in await self.api("GET", "/api/accounts") if a["id"] == aid][0]
            if acc["travel"]["state"] in ("done", "failed"):
                break
            await asyncio.sleep(0.05)
        self.assertEqual(acc["travel"]["state"], "done", acc["travel"])
        self.assertEqual(acc["area_name"], "陆行鸟")
        self.assertEqual(acc["login_character"], "777")
        self.assertIn("dctravel.order", calls)
        self.assertIn("account.launch", calls)
        t.cancel()
        agent.close()

    async def test_world_visit_and_auto_device(self):
        ag = await self.api("POST", "/api/agents", {"name": "train-w"})
        aid = (await self.api("POST", "/api/accounts", {"username": "w1", "login_type": "QRCode", "agent_id": ag["id"], "area_name": "莫古力", "auto_device": False}))["id"]
        acc = [a for a in await self.api("GET", "/api/accounts") if a["id"] == aid][0]
        self.assertIsNone(acc["device"])
        # 首次登录自动绑一套新机器码
        payload = self.app._login_payload(self.app._get_account(aid))
        self.assertTrue(payload["device"]["DeviceId"])
        acc = [a for a in await self.api("GET", "/api/accounts") if a["id"] == aid][0]
        self.assertIsNotNone(acc["device"])
        worlds = await self.api("GET", "/api/dc-areas")
        self.assertIn("白银乡", next(x for x in worlds if x["areaName"] == "莫古力")["worlds"])
        await self.api("PATCH", f"/api/accounts/{aid}", {"target_world": "*"})
        token = self.app._client_token(ag["id"], aid)
        c = await WSClient.connect(HOST, self.port, "/ws/client")
        await c.send({"type": "hello", "token": token, "pid": 7001, "status": {}})
        self.assertEqual((await c.recv())["type"], "welcome")
        await c.send({"type": "status", "data": {"loggedIn": True, "contentId": "9001", "name": "甲", "currentWorld": "白金幻象", "homeWorld": "白金幻象", "dataCenter": "莫古力"}})
        got = None
        for _ in range(20):
            try:
                msg = await c.recv(2)
            except asyncio.TimeoutError:
                break
            if msg and msg.get("type") == "req" and msg["method"] == "world.visit":
                got = msg
                break
        self.assertIsNotNone(got)
        target = got["params"]["world"]
        self.assertIn(target, next(x for x in worlds if x["areaName"] == "莫古力")["worlds"])
        self.assertNotEqual(target, "白金幻象")
        await c.send({"type": "res", "id": got["id"], "ok": True, "result": {"ok": True}})
        await c.send({"type": "status", "data": {"loggedIn": True, "contentId": "9001", "name": "甲", "currentWorld": target, "homeWorld": "白金幻象", "dataCenter": "莫古力"}})
        with self.assertRaises(asyncio.TimeoutError):  # 到了就不再发
            await c.recv(0.5)
        c.close()

    async def test_loot(self):
        from aetherlink_server import loot
        loot.LOOT_DELAY = 0.05
        loot.LOOT_AUTO = True  # 线上默认关 (手动读), 这里测自动读流程
        loot.STAGE_WAIT = 0.01
        ag = await self.api("POST", "/api/agents", {"name": "train-l"})
        aid = (await self.api("POST", "/api/accounts", {"username": "l1", "login_type": "QRCode", "agent_id": ag["id"], "area_name": "莫古力"}))["id"]
        agent = await WSClient.connect(HOST, self.port, "/ws/agent")
        await agent.send({"type": "hello", "token": ag["token"], "machine": "PC1", "version": "0.1"})
        self.assertEqual((await agent.recv())["type"], "welcome")
        png = "iVBORw0KGgo="

        async def agent_loop():
            while True:
                msg = await agent.recv(10)
                if msg is None:
                    return
                if msg["type"] == "req" and msg["method"] == "game.screenshot":
                    self.assertEqual(msg["params"]["pid"], 7101)
                    await agent.send({"type": "res", "id": msg["id"], "ok": True, "result": {"png": png, "width": 1, "height": 1}})

        at = asyncio.create_task(agent_loop())
        c = await WSClient.connect(HOST, self.port, "/ws/client")
        await c.send({"type": "hello", "token": self.app._client_token(ag["id"], aid), "pid": 7101, "status": {}})
        self.assertEqual((await c.recv())["type"], "welcome")
        await c.send({"type": "status", "data": {"loggedIn": True, "contentId": "9101", "name": "乙", "currentWorld": "白银乡", "homeWorld": "白银乡", "dataCenter": "莫古力"}})
        got = None
        for _ in range(20):
            msg = await c.recv(3)
            if msg and msg.get("type") == "req" and msg["method"] == "inventory.read":
                got = msg
                break
        self.assertIsNotNone(got)
        self.assertIn(44743, got["params"]["ids"])
        await c.send({"type": "res", "id": got["id"], "ok": True, "result": {"items": [{"id": 44743, "count": 2}, {"id": 49, "count": 30}]}})
        staged = []

        async def client_loop():
            while True:
                m = await c.recv(10)
                if m is None:
                    return
                if m.get("type") == "req" and m["method"] in ("loot.stage", "loot.unstage"):
                    staged.append((m["method"], m["params"].get("text", "")))
                    await c.send({"type": "res", "id": m["id"], "ok": True, "result": {"ok": True}})

        ct = asyncio.create_task(client_loop())
        for _ in range(50):
            acc = [a for a in await self.api("GET", "/api/accounts") if a["id"] == aid][0]
            if acc["loot"]:
                break
            await asyncio.sleep(0.05)
        lt = acc["loot"]
        self.assertEqual(lt["name"], "乙")
        self.assertEqual({x["id"]: x["count"] for x in lt["items"] if x["count"]}, {44743: 2, 49: 30})
        self.assertTrue(lt["shot"])
        st, _, body = await http(self.port, "GET", f"/api/shots/{lt['shot']}", cookie=self.cookie)
        self.assertEqual(st, 200)
        await self.api("GET", "/api/shots/..%2Fsecret.key", expect=404)
        self.assertEqual([m for m, _ in staged], ["loot.stage", "loot.unstage"])
        self.assertIn("巫女图腾×2", staged[0][1])
        self.assertIn("龙神图腾×0", staged[0][1])
        self.assertIn("ID 9101", staged[0][1])
        ct.cancel()
        hist = await self.api("GET", f"/api/accounts/{aid}/loot")
        self.assertEqual(len(hist["records"]), 1)
        c.close()
        agent.close()
        at.cancel()
        loot.LOOT_DELAY = 8
        # 老板号订单: 起点 = 最近读到的个数, 再读到够数自动完成
        for _ in range(50):
            if not [a for a in await self.api("GET", "/api/accounts") if a["id"] == aid][0]["clients"]:
                break
            await asyncio.sleep(0.05)
        await self.api("PATCH", f"/api/accounts/{aid}", {"role": "老板号"})
        await self.api("PATCH", f"/api/accounts/{aid}", {"role": "坏标签"}, expect=400)
        self.assertEqual([a for a in await self.api("GET", "/api/accounts") if a["id"] == aid][0]["role"], "老板号")
        o = await self.api("POST", "/api/orders", {"account_id": aid, "item_id": 44743, "qty": 3})
        self.assertEqual((o["base_count"], o["got"], o["remaining"]), (2, 0, 3))
        import json as _j, time as _t
        self.app.db.insert("loot_records", {"account_id": aid, "items": _j.dumps([{"id": 44743, "count": 4}]), "created_at": _t.time()})
        lst = (await self.api("GET", "/api/orders"))["orders"]
        self.assertEqual((lst[0]["current"], lst[0]["got"], lst[0]["remaining"]), (4, 2, 1))
        self.app.db.insert("loot_records", {"account_id": aid, "items": _j.dumps([{"id": 44743, "count": 5}]), "created_at": _t.time()})
        self.app._orders_check(aid)
        lst = (await self.api("GET", "/api/orders"))["orders"]
        self.assertEqual((lst[0]["state"], lst[0]["remaining"]), ("done", 0))
        await self.api("POST", "/api/account-groups/form", {"accounts": [aid], "name": "绝伊甸", "size": 8}, expect=409)

    async def test_bad_agent_token(self):
        agent = await WSClient.connect(HOST, self.port, "/ws/agent")
        await agent.send({"type": "hello", "token": "agt_bogus"})
        msg = await agent.recv()
        self.assertEqual(msg["type"], "error")


class Units(unittest.TestCase):
    def test_secretbox(self):
        box = SecretBox(b"x" * 32)
        ct = box.encrypt("密码123")
        self.assertEqual(box.decrypt(ct), "密码123")
        with self.assertRaises(ValueError):
            SecretBox(b"y" * 32).decrypt(ct)
        tok = box.sign({"kind": "admin", "exp": 9e12})
        self.assertEqual(box.verify(tok)["kind"], "admin")
        self.assertIsNone(box.verify(tok[:-2] + "aa"))
        self.assertIsNone(box.verify(box.sign({"exp": 1})))

    def test_device_format(self):
        d = devices.generate(bytes(range(16)))
        self.assertRegex(d["mac"], r"^02-([0-9A-F]{2}-){4}[0-9A-F]{2}$")
        self.assertRegex(d["host_name"], r"^(DESKTOP-|LAPTOP-|WIN-)[A-Z0-9]+$")
        parts = d["device_id"].split(":")
        self.assertEqual(len(parts), 3)
        self.assertEqual(parts[0], devices.mac_hash(d["mac"]))
        self.assertEqual(devices.generate(bytes(range(16))), d)  # 同种子同结果
        self.assertEqual(devices.normalize_mac("02:aa:bb:cc:dd:ee"), "02-AA-BB-CC-DD-EE")


if __name__ == "__main__":
    unittest.main()
