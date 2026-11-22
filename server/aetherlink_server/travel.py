"""跨区进入: 账号页勾选账号 → 超域旅行到指定大区 / 服务器 → 上号进游戏.

一个账号一条流程 (后台 task), 进度放在 App.travel[aid] 里给网页显示, 关键步骤记事件.
步骤:
  1. 训练机上没有这个账号的登录会话就先「仅登录」(要扫码 / 验证码的会在网页弹窗)
  2. 游戏开着就先关掉 (超域旅行要求角色不在线)
  3. 选角色: 指定的 > 账号设置的进游戏角色 > 角色列表第一个
  4. 角色在外面旅行: 目标是原大区 → 申请返回; 目标是别的大区 → 先返回再去
     角色在原服: 目标是原大区 → 不用旅行; 否则下单
  5. 轮询订单 (要确认的自动确认), 成功后账号大区切到目标大区, 进游戏角色设成这个角色
  6. 上号 (直接启动, 训练机用已有会话换 ticket; 插件自动进入游戏)
"""
import asyncio
import random
import time

from .httpd import HttpError

RANDOM_WORLD = "*"
ORDER_TIMEOUT = 30 * 60
LOGIN_TIMEOUT = 6 * 60
POLL = 5          # 查订单间隔
KILL_WAIT = 8     # 关游戏后等几秒
LOGIN_POLL = 2


class TravelMixin:
    travel: dict

    # ---------- 状态 ----------
    def _travel_set(self, aid: int, state: str, message: str, level: str = "info", **extra):
        cur = self.travel.get(aid) or {}
        self.travel[aid] = {**cur, "state": state, "message": message, "at": time.time(), **extra}
        label = (self.db.one("SELECT label FROM accounts WHERE id=?", (aid,)) or {}).get("label", f"#{aid}")
        self.event(level, "dctravel", f"{label} 跨区进入: {message}", {"accountId": aid, "state": state})
        self.hub.fire("accounts", {"accountId": aid})

    def start_travel(self, aid: int, target_dc: str, target_world: str = "", content_id: str = "", launch: bool = True) -> dict:
        acc = self._get_account(aid)
        if not target_dc:
            raise HttpError(400, "没选目标大区")
        cur = self.travel.get(aid)
        if cur and cur.get("state") not in ("done", "failed"):
            raise HttpError(409, f"{acc['label']} 正在跨区: {cur.get('message')}")
        self.travel[aid] = {"state": "queued", "message": "排队中", "at": time.time(), "target": f"{target_dc}·{target_world or '随机'}"}
        asyncio.get_running_loop().create_task(self._travel_run(aid, target_dc, target_world, content_id, launch))
        return {"ok": True, "accountId": aid}

    async def _travel_run(self, aid, target_dc, target_world, content_id, launch):
        try:
            await self._travel_flow(aid, target_dc, target_world, content_id, launch)
        except HttpError as e:
            self._travel_set(aid, "failed", f"失败: {e.message}", "error")
        except Exception as e:  # noqa: BLE001
            self._travel_set(aid, "failed", f"失败: {e}", "error")

    # ---------- 流程 ----------
    async def _travel_flow(self, aid, target_dc, target_world, content_id, launch):
        acc = self._get_account(aid)
        agent_id = self._resolve_agent(acc, None)
        peer = self.hub.agent(agent_id)

        # 1. 登录会话
        await self._travel_ensure_session(aid, peer)

        # 1.5 游戏开着就先停掉插件的自动进入游戏 (旅行途中别去点开始游戏连大厅)
        for c in self.hub.clients_of_account(aid):
            try:
                await self.hub.call(c, "login.stop", {}, timeout=10)
            except HttpError:
                pass

        # 2. 超域旅行只要角色不在游戏里: 游戏停在标题画面就不动, 已进游戏就登出回标题 (不关进程)
        for c in self.hub.clients_of_account(aid):
            if c.status.get("loggedIn"):
                self._travel_set(aid, "logout", f"{c.status.get('name', '')} 在游戏里, 登出回标题画面")
                try:
                    await self.hub.call(c, "game.logout", {}, timeout=30)
                except HttpError as e:
                    raise HttpError(409, f"登出失败: {e.message}")
                until = time.time() + 90
                while time.time() < until and c.status.get("loggedIn") and c in self.hub.clients_of_account(aid):
                    await asyncio.sleep(LOGIN_POLL)
                if c.status.get("loggedIn"):
                    raise HttpError(409, "90 秒内没回到标题画面")
                await asyncio.sleep(KILL_WAIT)

        # 3. 角色 (先刷新一次角色列表, 拿到旅行中的状态)
        self._travel_set(aid, "roles", "读取角色")
        roles = await self.hub.call(peer, "account.roles", {"accountId": aid}, timeout=240)
        if roles:
            self._save_roles({**roles, "accountId": aid})
        role_list = (roles or {}).get("roles") or []
        if not role_list:
            raise HttpError(409, "这个账号没有角色")
        want = content_id or acc.get("login_character") or ""
        role = next((r for r in role_list if str(r.get("roleId")) == str(want)), None) or role_list[0]
        name = role.get("roleName") or ""
        home_dc = role.get("areaName") or ""
        cur_dc = role.get("currentAreaName") if role.get("travelling") else home_dc

        groups = self._travel_groups(roles)
        tgt_groups = [g for g in groups if g["areaName"] == target_dc]
        if not tgt_groups:
            raise HttpError(400, f"找不到大区 {target_dc} 的服务器列表")
        if target_world and target_world != RANDOM_WORLD:
            tgt = next((g for g in tgt_groups if g["groupName"] == target_world), None)
            if tgt is None:
                raise HttpError(400, f"{target_dc} 没有服务器 {target_world}")
        else:
            tgt = None  # 原大区不指定 = 原服; 别的大区不指定 = 随机

        # 4. 旅行. visit = 进游戏后同大区内跨界传送去的服务器 ("" = 不传送)
        visit = (tgt["groupName"] if tgt and tgt["groupName"] != role.get("groupName") else "") if target_dc == home_dc else ""
        if role.get("travelling") and cur_dc == target_dc:
            # 已经在目标大区: 不用超域旅行, 指定了别的服务器就进游戏后跨界传送
            self._travel_set(aid, "skip", f"{name} 已经在 {cur_dc}·{role.get('currentGroupName')}")
            if tgt is not None and tgt["groupName"] == role.get("currentGroupName"):
                tgt = None
            visit = tgt["groupName"] if tgt else ""
            tgt = None
            home_dc = target_dc  # 下面按「同大区」处理
        elif role.get("travelling"):
            self._travel_set(aid, "back", f"{name} 在 {cur_dc}·{role.get('currentGroupName')}, 先申请返回 {home_dc}")
            cg = next((g for g in groups if g["areaName"] == cur_dc and g["groupName"] == role.get("currentGroupName")), None)
            self._travel_set(aid, "back", f"返回参数: 订单 {role.get('orderId')}, 当前服 {role.get('currentGroupName')} "
                                          f"id={(cg or {}).get('groupId')} code={(cg or {}).get('groupCode')}")
            res = await self.hub.call(peer, "dctravel.back", {
                "accountId": aid, "orderId": role.get("orderId"),
                "currentGroupId": (cg or {}).get("groupId", 0), "currentGroupCode": (cg or {}).get("groupCode", ""),
                "currentGroupName": role.get("currentGroupName") or "",
            }, timeout=60)
            await self._travel_wait(aid, peer, res.get("orderId"), f"返回 {home_dc}")
            cur_dc = home_dc

        if target_dc != home_dc:
            src = next((g for g in groups if g["areaName"] == home_dc and g["groupName"] == role.get("groupName")), None)
            if src is None:
                raise HttpError(400, f"找不到 {name} 的原服 {home_dc}·{role.get('groupName')}")
            if tgt is None:
                tgt = random.choice(tgt_groups)
            self._travel_set(aid, "order", f"{name}: {home_dc}·{src['groupName']} → {target_dc}·{tgt['groupName']} 下单")
            res = await self.hub.call(peer, "dctravel.order", {
                "accountId": aid,
                "source": src, "target": tgt,
                "character": {"roleId": str(role.get("roleId")), "roleName": name, "areaId": src["areaId"], "groupId": src["groupId"]},
            }, timeout=60)
            await self._travel_wait(aid, peer, res.get("orderId"), f"去 {target_dc}·{tgt['groupName']}")

        # 5. 账号切大区, 记住进游戏角色; 同大区内换服交给进游戏后的跨界传送
        row = {"area_name": target_dc, "area_id": str(self._area_id_by_name(target_dc) or ""), "login_character": str(role.get("roleId")),
               "updated_at": time.time()}
        row["target_world"] = visit
        self.db.update("accounts", "id", aid, row)
        self._save_roles_quiet(aid, peer)

        # 6. 上号
        if not launch:
            self._travel_set(aid, "done", f"{name} 已到 {target_dc}{'·' + tgt['groupName'] if tgt else ''}, 没有自动上号")
            return
        acc = self._get_account(aid)
        lc = self._login_character(acc)
        # 游戏还开着: 同一个大区就直接在标题画面选角色进游戏;
        # 别的大区: 游戏里装了 DCTravelerX 就让它在标题画面切大区 (换大厅地址 + 刷新 SID), 不用重开; 没装才关掉重开
        games = [g for g in (peer.info.get("games") or []) if int(g.get("accountId") or 0) == aid]
        same = [g for g in games if g.get("areaName") == target_dc]
        client = next((c for c in self.hub.clients_of_account(aid) if not c.status.get("loggedIn")), None)
        if same and client is not None:
            self._travel_set(aid, "enter", f"{name} 已到 {target_dc}, 游戏还在标题画面, 直接进入")
            await self.hub.call(client, "login.enter", lc, timeout=30)
            self._travel_set(aid, "done", f"{name} 正在进入游戏 ({target_dc})")
            return
        if games and client is not None and self._has_dctx(client):
            self._travel_set(aid, "enter", f"{name} 已到 {target_dc}, 用 DCTravelerX 在标题画面切大区进入")
            try:
                await self.hub.call(client, "login.enter", {**lc, "dc": target_dc}, timeout=90)
                self._travel_set(aid, "done", f"{name} 已切到 {target_dc}, 正在进入游戏")
                return
            except HttpError as e:
                self._travel_set(aid, "closing", f"DCTravelerX 切大区失败 ({e.message}), 改成重开游戏", "warn")
        if games:
            self._travel_set(aid, "closing", f"{name} 已到 {target_dc}, 当前游戏是 {games[0].get('areaName') or '别的大区'}, 关掉用新大区重开")
            try:
                await self.hub.call(peer, "game.kill", {"accountId": aid}, timeout=30)
            except HttpError:
                pass
            await asyncio.sleep(KILL_WAIT)
        self._travel_set(aid, "launch", f"{name} 已到 {target_dc}, 启动游戏")
        await self.hub.call(peer, "account.launch", {"accountId": aid, "areaId": acc["area_id"], "areaName": acc["area_name"], **lc},
                            timeout=180)
        self._travel_set(aid, "done", f"{name} 已在 {target_dc} 启动游戏 (自动进入游戏)")

    def _save_roles_quiet(self, aid, peer):
        async def run():
            try:
                await self.hub.call(peer, "account.roles", {"accountId": aid}, timeout=240)
            except Exception:  # noqa: BLE001
                pass
        asyncio.get_running_loop().create_task(run())

    @staticmethod
    def _has_dctx(client) -> bool:
        return any(p.get("id") == "DCTravelerX" and p.get("loaded") for p in (client.status.get("plugins") or []))

    @staticmethod
    def _agent_has_game(peer, aid) -> bool:
        return any(int(g.get("accountId") or 0) == aid for g in (peer.info.get("games") or []))

    def _travel_groups(self, roles: dict) -> list[dict]:
        out = []
        for a in (roles or {}).get("areas") or self.db.kv_get("dc_areas") or []:
            for g in a.get("groups") or []:
                out.append({"areaId": a.get("areaId"), "areaName": a.get("areaName"), "groupId": g.get("groupId"),
                            "groupCode": g.get("groupCode"), "groupName": g.get("groupName")})
        return out

    async def _travel_ensure_session(self, aid, peer):
        try:
            await self.hub.call(peer, "dctravel.sources", {"accountId": aid}, timeout=60)
            return
        except HttpError as e:
            if "还没在这台训练机登录" not in e.message:
                raise
        self._travel_set(aid, "login", "训练机上还没登录这个账号, 先登录 (要扫码 / 验证码的看网页弹窗)")
        job = await self._start_login(aid, False)
        until = time.time() + LOGIN_TIMEOUT
        while time.time() < until:
            await asyncio.sleep(LOGIN_POLL)
            j = self.hub.jobs.get(job["jobId"]) or {}
            if j.get("state") == "done":
                return
            if j.get("state") in ("failed", "cancelled"):
                raise HttpError(409, f"登录失败: {j.get('message')}")
        raise HttpError(408, "登录超时")

    async def _travel_wait(self, aid, peer, order_id, what):
        if not order_id:
            raise HttpError(500, "没拿到订单号")
        until = time.time() + ORDER_TIMEOUT
        last = None
        while time.time() < until:
            await asyncio.sleep(POLL)
            try:
                st = await self.hub.call(peer, "dctravel.status", {"accountId": aid, "orderId": order_id}, timeout=60)
            except HttpError as e:
                self._travel_set(aid, "waiting", f"{what}: 查订单失败 ({e.message}), 重试", "warn")
                continue
            text = st.get("statusText") or st.get("statusName")
            if text != last:
                last = text
                msg = st.get("checkMessage") or st.get("migrationMessage") or ""
                self._travel_set(aid, "waiting", f"{what}: {text}" + (f" ({msg})" if msg else ""), orderId=order_id)
            if st.get("needConfirm"):
                await self.hub.call(peer, "dctravel.confirm", {"accountId": aid, "orderId": order_id, "confirmed": True}, timeout=60)
                continue
            if st.get("done"):
                if st.get("statusName") == "Success":
                    return
                raise HttpError(409, f"{what}: {text} {st.get('checkMessage') or st.get('migrationMessage') or ''}".strip())
        raise HttpError(408, f"{what}: 30 分钟没完成")
