"""低保读取: 进游戏后读背包里的低保 (绝本 / 极神图腾等) 个数 + 截游戏窗口, 每次存一条记录, 网页账号卡片显示最新一条.

- 进游戏 (插件 status.loggedIn 第一次为 true) 后等 LOOT_DELAY 秒自动读一次, 每个客户端会话只自动读一次
- 网页账号卡片「读低保」按钮手动读
- 截图存 data/shots/<账号>_<时间>.png, 记录存 loot_records 表
"""
import asyncio
import base64
import json
import logging
import time

from .httpd import HttpError

LOOT_DELAY = 8
KEEP_SHOTS = 20  # 每个账号留几张截图
STAGE_WAIT = 1.5  # 打开物品栏后等界面画出来
LOOT_AUTO = False  # kano 11-22: 低保不自动读 (插件每次重连都会再读一次截图), 手动点了再读
LOOT_HOVER_MODE = None  # 说明框: None=不弹 (kano 11-21 定); 代码弹框游戏不画, 只有 "cursor" 真鼠标悬停能用

log = logging.getLogger("aetherlink.loot")

# 低保名单 (国服解包核对过, 见 project-files/ff14-loot-list-20261121): (物品ID, 名字, 分组)
LOOT_ITEMS = [
    (21197, "龙神图腾", "绝本"), (23175, "究极图腾", "绝本"), (28633, "机神城图腾", "绝本"),
    (36810, "龙诗图腾", "绝本"), (38951, "欧米茄图腾", "绝本"), (44743, "巫女图腾", "绝本"),
    (43539, "天灾图腾", "极神"), (43540, "奇迹图腾", "极神"), (44718, "永恒女王图腾", "极神"),
    (46720, "守护机关图腾", "极神"), (46982, "死暗图腾", "极神"), (49748, "狂奔列车图腾", "极神"),
    (50892, "虚王图腾", "极神"), (52321, "小丑图腾", "极神"),
    (49125, "科尔沃书籍", "商客奇谭"), (50438, "魔人的神灯", "商客奇谭"), (50847, "科尔沃黄铜币", "商客奇谭"),
    (50434, "科尔沃遗物", "商客奇谭"),
    (49, "亚拉戈记忆神典石", "神典石"), (48, "亚拉戈数理神典石", "神典石"), (47, "亚拉戈天道神典石", "神典石"),
]
LOOT_NAMES = {i: n for i, n, _ in LOOT_ITEMS}


class LootMixin:
    loot_busy: set

    def _loot_items(self) -> list[dict]:
        return [{"id": i, "name": n, "group": g} for i, n, g in LOOT_ITEMS]

    def _shots_dir(self):
        d = self.cfg.data_dir / "shots"
        d.mkdir(parents=True, exist_ok=True)
        return d

    def _loot_latest(self, aid: int) -> dict | None:
        r = self.db.one("SELECT * FROM loot_records WHERE account_id=? ORDER BY id DESC LIMIT 1", (aid,))
        return self._loot_public(r) if r else None

    @staticmethod
    def _loot_public(r: dict) -> dict:
        return {"id": r["id"], "at": r["created_at"], "name": r["char_name"], "world": r["world"], "contentId": r["content_id"],
                "items": json.loads(r["items"] or "[]"), "shot": r["shot"], "error": r["error"]}

    def _maybe_loot(self, peer):
        """进游戏后自动读一次 (LOOT_AUTO=False 时不读, 只在网页手动点「读低保」时读)"""
        if not LOOT_AUTO or not peer.account_id or not peer.status.get("loggedIn") or getattr(peer, "loot_auto", False):
            return
        peer.loot_auto = True

        async def run():
            await asyncio.sleep(LOOT_DELAY)
            if peer.status.get("loggedIn"):
                try:
                    await self.read_loot(peer)
                except Exception as e:  # noqa: BLE001
                    self.event("warn", "loot", f"自动读低保失败: {e}")

        asyncio.get_running_loop().create_task(run())

    async def read_loot(self, peer) -> dict:
        aid = peer.account_id
        if aid in self.loot_busy:
            raise HttpError(409, "正在读")
        self.loot_busy.add(aid)
        try:
            st = peer.status
            errors = []
            items = []
            try:
                inv = await self.hub.call(peer, "inventory.read", {"ids": list(LOOT_NAMES)}, timeout=30)
                got = {int(x["id"]): x for x in (inv or {}).get("items") or []}
                items = [{"id": i, "name": n, "group": g, "count": int((got.get(i) or {}).get("count") or 0)} for i, n, g in LOOT_ITEMS]
            except HttpError as e:
                errors.append(f"读背包失败: {e.message}")

            shot = ""
            staged = False
            try:
                agent = self.hub.agent(peer.agent_id)
                # 截图前: 隐藏插件界面 + 打开物品栏 (显示全部) + 聊天栏打一行名字 / ID / 低保个数
                try:
                    # 悬停说明框: 绝本 > 极神 > 其他, 第一个有的
                    order = {"绝本": 0, "极神": 1}
                    hover = [x["id"] for x in sorted(items, key=lambda x: order.get(x["group"], 2)) if x["count"]] if LOOT_HOVER_MODE else []
                    sr = await self.hub.call(peer, "loot.stage", {"text": self._loot_text(st, peer, items), "hover": hover, "mode": LOOT_HOVER_MODE}, timeout=20)
                    staged = True
                    if hover:
                        tip = (sr or {}).get("tooltip") if isinstance(sr, dict) else None
                        log.info("loot %s tooltip: %s", aid, tip)
                        if not tip or "@" not in str(tip):
                            errors.append(f"说明框没弹出: {tip}")
                    await asyncio.sleep(STAGE_WAIT)
                except HttpError as e:
                    errors.append(f"摆截图画面失败: {e.message}")
                res = await self.hub.call(agent, "game.screenshot", {"pid": peer.pid, "accountId": aid}, timeout=30)
                png = base64.b64decode(res["png"])
                shot = f"{aid}_{int(time.time() * 1000)}.png"
                (self._shots_dir() / shot).write_bytes(png)
                self._prune_shots(aid)
            except Exception as e:  # noqa: BLE001
                errors.append(f"截图失败: {getattr(e, 'message', e)}")
            finally:
                if staged:
                    try:
                        await self.hub.call(peer, "loot.unstage", {}, timeout=15)
                    except Exception:  # noqa: BLE001
                        pass

            rid = self.db.insert("loot_records", {
                "account_id": aid, "content_id": str(st.get("contentId") or peer.content_id or ""),
                "char_name": str(st.get("name") or "")[:40], "world": str(st.get("currentWorld") or "")[:40],
                "items": json.dumps(items, ensure_ascii=False), "shot": shot, "error": "; ".join(errors), "created_at": time.time(),
            })
            if items:
                try:
                    self._orders_check(aid)
                except Exception as e:  # noqa: BLE001
                    log.warning("orders check: %s", e)
            label = (self.db.one("SELECT label FROM accounts WHERE id=?", (aid,)) or {}).get("label", f"#{aid}")
            have = ", ".join(f"{x['name']}×{x['count']}" for x in items if x["count"]) or "没有低保"
            self.event("warn" if errors else "info", "loot", f"{label} {st.get('name', '')} 低保: {have}" + (f" ({'; '.join(errors)})" if errors else ""))
            self.hub.fire("accounts", {"accountId": aid})
            return self._loot_public(self.db.one("SELECT * FROM loot_records WHERE id=?", (rid,)))
        finally:
            self.loot_busy.discard(aid)

    @staticmethod
    def _loot_text(st: dict, peer, items: list[dict]) -> str:
        """聊天栏那行: 绝本图腾全列 (0 也列), 其他只列有的"""
        parts = [f"{x['name']}×{x['count']}" for x in items if x["group"] == "绝本" or x["count"]]
        who = f"{st.get('name', '')}@{st.get('currentWorld', '')} ID {st.get('contentId') or peer.content_id}"
        return f"【低保】{who}  " + ("  ".join(parts) if parts else "没有低保")

    def _prune_shots(self, aid: int):
        old = self.db.q("SELECT id,shot FROM loot_records WHERE account_id=? AND shot!='' ORDER BY id DESC LIMIT -1 OFFSET ?", (aid, KEEP_SHOTS - 1))
        for r in old:
            try:
                (self._shots_dir() / r["shot"]).unlink(missing_ok=True)
            except OSError:
                pass
            self.db.update("loot_records", "id", r["id"], {"shot": ""})

    def shot_bytes(self, name: str) -> bytes:
        if not name or "/" in name or "\\" in name or ".." in name or not name.endswith(".png"):
            raise HttpError(404, "没有这张图")
        p = self._shots_dir() / name
        if not p.is_file():
            raise HttpError(404, "没有这张图")
        return p.read_bytes()
