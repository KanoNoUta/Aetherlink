"""老板号订单: 老板号下单要 N 个低保 (例如 5 个小丑图腾), 记下下单时背包里有几个 (起点),
之后每次读低保自动算 已打 / 还差, 打够了自动标完成.
"""

import time

from .httpd import HttpError
from .loot import LOOT_NAMES

from .duties import LOOT_DUTY  # noqa: E402  低保 → 副本名 (组队时的队伍名预设)

ORDER_STATES = ("active", "done", "cancel")


class OrdersMixin:
    def _loot_count(self, aid: int, item_id: int) -> tuple[int | None, float | None]:
        """这个账号最近一次读到的某个低保个数 (没读过 = None)"""
        row = self.db.one("SELECT * FROM loot_records WHERE account_id=? AND items != '[]' ORDER BY id DESC LIMIT 1", (aid,))
        if not row:
            return None, None
        r = self._loot_public(row)
        for x in r["items"]:
            if int(x["id"]) == item_id:
                return int(x.get("count") or 0), r["at"]
        return 0, r["at"]

    def _order_public(self, o: dict) -> dict:
        cur, at = self._loot_count(o["account_id"], o["item_id"])
        got = max(0, (cur if cur is not None else o["base_count"]) - o["base_count"])
        if o["state"] != "active":
            got = o["done_count"] if o["state"] == "done" and o["done_count"] is not None else got
        remaining = max(0, o["qty"] - got)
        acc = self.db.one("SELECT label,role FROM accounts WHERE id=?", (o["account_id"],)) or {}
        return {
            "id": o["id"], "account_id": o["account_id"], "account_label": acc.get("label") or f"#{o['account_id']}", "role": acc.get("role") or "",
            "item_id": o["item_id"], "item_name": LOOT_NAMES.get(o["item_id"], str(o["item_id"])), "duty": LOOT_DUTY.get(o["item_id"], ""),
            "qty": o["qty"], "base_count": o["base_count"], "current": cur, "got": got, "remaining": remaining, "loot_at": at,
            "note": o["note"], "state": o["state"], "created_at": o["created_at"], "done_at": o["done_at"],
        }

    def _orders_check(self, aid: int):
        """读完低保后调用: 打够了的订单自动完成"""
        for o in self.db.q("SELECT * FROM boss_orders WHERE account_id=? AND state='active'", (aid,)):
            p = self._order_public(o)
            if p["remaining"] == 0:
                self.db.update("boss_orders", "id", o["id"], {"state": "done", "done_at": time.time(), "done_count": p["got"]})
                self.event("info", "order", f"订单完成: {p['account_label']} {p['item_name']} ×{o['qty']}")
                self.hub.fire("orders", {"id": o["id"]})

    def orders_list(self, state: str = "") -> list[dict]:
        rows = self.db.q("SELECT * FROM boss_orders" + (" WHERE state=?" if state else "") + " ORDER BY state='active' DESC, id DESC", (state,) if state else ())
        return [self._order_public(o) for o in rows]

    async def order_create(self, b: dict) -> dict:
        aid = int(b.get("account_id") or 0)
        self._get_account(aid)
        item = int(b.get("item_id") or 0)
        if item not in LOOT_NAMES:
            raise HttpError(400, "未知低保物品")
        qty = int(b.get("qty") or 0)
        if qty <= 0 or qty > 999:
            raise HttpError(400, "数量 1~999")
        # 账号在游戏里就先读一次现在的个数当起点
        note = ""
        peer = next((c for c in self.hub.clients_of_account(aid) if c.status.get("loggedIn")), None)
        if peer is not None and aid not in self.loot_busy:
            try:
                await self.read_loot(peer)
            except Exception as e:  # noqa: BLE001
                note = f"读低保失败, 用上次的记录: {e}"
        if "base_count" in b and b["base_count"] not in (None, ""):
            base = int(b["base_count"])
        else:
            cur, _ = self._loot_count(aid, item)
            base = cur or 0
            if cur is None:
                note = note or "还没读过低保, 起点按 0 算 (进游戏后会自动读)"
        oid = self.db.insert("boss_orders", {
            "account_id": aid, "item_id": item, "qty": qty, "base_count": base, "note": str(b.get("note") or "")[:200],
            "state": "active", "created_at": time.time(),
        })
        o = self._order_public(self.db.one("SELECT * FROM boss_orders WHERE id=?", (oid,)))
        self.event("info", "order", f"新订单: {o['account_label']} 要 {o['item_name']} ×{qty} (起点 {base})")
        self.hub.fire("orders", {"id": oid})
        return {**o, "warning": note}

    def order_patch(self, oid: int, b: dict) -> dict:
        o = self.db.one("SELECT * FROM boss_orders WHERE id=?", (oid,))
        if not o:
            raise HttpError(404)
        row = {}
        if "qty" in b:
            row["qty"] = max(1, int(b["qty"]))
        if "base_count" in b:
            row["base_count"] = max(0, int(b["base_count"]))
        if "note" in b:
            row["note"] = str(b["note"] or "")[:200]
        if "state" in b:
            if b["state"] not in ORDER_STATES:
                raise HttpError(400, "未知状态")
            row["state"] = b["state"]
            if b["state"] == "done":
                row["done_at"] = time.time()
                row["done_count"] = self._order_public(o)["got"]
            elif b["state"] == "active":
                row["done_at"] = None
                row["done_count"] = None
        if row:
            self.db.update("boss_orders", "id", oid, row)
            self.hub.fire("orders", {"id": oid})
        return self._order_public(self.db.one("SELECT * FROM boss_orders WHERE id=?", (oid,)))
