"""SQLite 存储. 数据量小, 直接在事件循环里同步访问."""
import json
import sqlite3
import time
from pathlib import Path

SCHEMA = """
PRAGMA journal_mode=WAL;
PRAGMA foreign_keys=ON;

CREATE TABLE IF NOT EXISTS device_profiles (
    id          INTEGER PRIMARY KEY,
    device_id   TEXT NOT NULL,
    mac         TEXT NOT NULL UNIQUE,
    host_name   TEXT NOT NULL,
    source      TEXT NOT NULL DEFAULT 'random',   -- random / manual / real
    note        TEXT NOT NULL DEFAULT '',
    created_at  REAL NOT NULL
);

CREATE TABLE IF NOT EXISTS proxies (
    id              INTEGER PRIMARY KEY,
    name            TEXT NOT NULL,
    url_enc         TEXT NOT NULL,              -- 含认证, 加密存储
    display         TEXT NOT NULL,              -- 打码后的地址
    enabled         INTEGER NOT NULL DEFAULT 1,
    note            TEXT NOT NULL DEFAULT '',
    last_test_at    REAL,
    last_test_ok    INTEGER,
    last_latency_ms INTEGER,
    last_ip         TEXT,
    last_error      TEXT,
    created_at      REAL NOT NULL
);

CREATE TABLE IF NOT EXISTS agents (
    id           INTEGER PRIMARY KEY,
    name         TEXT NOT NULL UNIQUE,
    token_hash   TEXT NOT NULL UNIQUE,
    settings     TEXT NOT NULL DEFAULT '{}',
    last_seen_at REAL,
    last_info    TEXT NOT NULL DEFAULT '{}',
    created_at   REAL NOT NULL
);

CREATE TABLE IF NOT EXISTS accounts (
    id                 INTEGER PRIMARY KEY,
    label              TEXT NOT NULL,
    login_type         TEXT NOT NULL DEFAULT 'Static',   -- Static / Slide / QRCode / QuickLogin / WeGame
    username           TEXT NOT NULL DEFAULT '',
    password_enc       TEXT NOT NULL DEFAULT '',
    quick_secret_enc   TEXT NOT NULL DEFAULT '',
    snda_id            TEXT NOT NULL DEFAULT '',
    area_id            TEXT NOT NULL DEFAULT '',
    area_name          TEXT NOT NULL DEFAULT '',
    device_profile_id  INTEGER UNIQUE REFERENCES device_profiles(id) ON DELETE SET NULL,
    proxy_id           INTEGER UNIQUE REFERENCES proxies(id) ON DELETE SET NULL,
    agent_id           INTEGER REFERENCES agents(id) ON DELETE SET NULL,
    enable_dalamud     INTEGER NOT NULL DEFAULT 1,
    tags               TEXT NOT NULL DEFAULT '',
    note               TEXT NOT NULL DEFAULT '',
    last_login_at      REAL,
    last_login_status  TEXT NOT NULL DEFAULT '',
    created_at         REAL NOT NULL,
    updated_at         REAL NOT NULL
);

CREATE TABLE IF NOT EXISTS characters (
    content_id    TEXT PRIMARY KEY,
    name          TEXT NOT NULL,
    home_world    TEXT NOT NULL DEFAULT '',
    account_id    INTEGER REFERENCES accounts(id) ON DELETE SET NULL,
    last_world    TEXT NOT NULL DEFAULT '',
    last_dc       TEXT NOT NULL DEFAULT '',
    last_seen_at  REAL,
    last_status   TEXT NOT NULL DEFAULT '{}'
);

CREATE TABLE IF NOT EXISTS teams (
    id           INTEGER PRIMARY KEY,
    name         TEXT NOT NULL,
    leader_cid   TEXT NOT NULL DEFAULT '',
    member_cids  TEXT NOT NULL DEFAULT '[]',
    auto_accept  INTEGER NOT NULL DEFAULT 1,
    note         TEXT NOT NULL DEFAULT '',
    created_at   REAL NOT NULL
);

CREATE TABLE IF NOT EXISTS events (
    id      INTEGER PRIMARY KEY,
    ts      REAL NOT NULL,
    level   TEXT NOT NULL,
    source  TEXT NOT NULL,
    message TEXT NOT NULL,
    data    TEXT NOT NULL DEFAULT '{}'
);
CREATE INDEX IF NOT EXISTS events_ts ON events(ts);

CREATE TABLE IF NOT EXISTS loot_records (
    id         INTEGER PRIMARY KEY AUTOINCREMENT,
    account_id INTEGER NOT NULL,
    content_id TEXT NOT NULL DEFAULT '',
    char_name  TEXT NOT NULL DEFAULT '',
    world      TEXT NOT NULL DEFAULT '',
    items      TEXT NOT NULL DEFAULT '[]',
    shot       TEXT NOT NULL DEFAULT '',
    error      TEXT NOT NULL DEFAULT '',
    created_at REAL NOT NULL
);
CREATE INDEX IF NOT EXISTS loot_acc ON loot_records(account_id, id);
CREATE TABLE IF NOT EXISTS boss_orders (
    id         INTEGER PRIMARY KEY AUTOINCREMENT,
    account_id INTEGER NOT NULL,
    item_id    INTEGER NOT NULL,
    qty        INTEGER NOT NULL,
    base_count INTEGER NOT NULL DEFAULT 0,
    note       TEXT NOT NULL DEFAULT '',
    state      TEXT NOT NULL DEFAULT 'active',
    created_at REAL NOT NULL,
    done_at    REAL,
    done_count INTEGER
);

CREATE TABLE IF NOT EXISTS kv (
    k TEXT PRIMARY KEY,
    v TEXT NOT NULL
);
"""

MAX_EVENTS = 20000


class Database:
    def __init__(self, path: Path):
        self.path = path
        self.conn = sqlite3.connect(str(path), isolation_level=None, check_same_thread=False)
        self.conn.row_factory = sqlite3.Row
        self.conn.executescript(SCHEMA)
        self._migrate()
        try:
            path.chmod(0o600)
        except OSError:
            pass

    # 旧库补列 (表, 列, 定义)
    _COLUMNS = [
        ("characters", "home_dc", "TEXT NOT NULL DEFAULT ''"),
        ("characters", "home_area_id", "TEXT NOT NULL DEFAULT ''"),
        ("characters", "home_group_id", "TEXT NOT NULL DEFAULT ''"),
        ("characters", "roles_seen_at", "REAL"),
        ("accounts", "roles_scanned_at", "REAL"),
        ("accounts", "target_world", "TEXT NOT NULL DEFAULT ''"),
        ("accounts", "group_name", "TEXT NOT NULL DEFAULT ''"),
        ("accounts", "login_character", "TEXT NOT NULL DEFAULT ''"),
        ("accounts", "role", "TEXT NOT NULL DEFAULT ''"),  # 老板号 / 小号
    ]

    def _migrate(self):
        for table, col, ddl in self._COLUMNS:
            cols = {r[1] for r in self.conn.execute(f"PRAGMA table_info({table})")}
            if col not in cols:
                self.conn.execute(f"ALTER TABLE {table} ADD COLUMN {col} {ddl}")

    def q(self, sql: str, args=()) -> list[dict]:
        return [dict(r) for r in self.conn.execute(sql, args).fetchall()]

    def one(self, sql: str, args=()) -> dict | None:
        r = self.conn.execute(sql, args).fetchone()
        return dict(r) if r else None

    def exec(self, sql: str, args=()) -> int:
        cur = self.conn.execute(sql, args)
        return cur.lastrowid if cur.lastrowid else cur.rowcount

    def insert(self, table: str, row: dict) -> int:
        cols = ",".join(row)
        marks = ",".join("?" for _ in row)
        return self.conn.execute(f"INSERT INTO {table} ({cols}) VALUES ({marks})", list(row.values())).lastrowid

    def update(self, table: str, key: str, key_value, row: dict) -> int:
        if not row:
            return 0
        sets = ",".join(f"{k}=?" for k in row)
        return self.conn.execute(f"UPDATE {table} SET {sets} WHERE {key}=?", [*row.values(), key_value]).rowcount

    def tx(self):
        return _Tx(self.conn)

    # ---- events ----
    def add_event(self, level: str, source: str, message: str, data: dict | None = None) -> dict:
        ev = {"ts": time.time(), "level": level, "source": source, "message": message, "data": data or {}}
        ev["id"] = self.insert("events", {**ev, "data": json.dumps(ev["data"], ensure_ascii=False, default=str)})
        if ev["id"] % 500 == 0:
            self.exec("DELETE FROM events WHERE id <= ?", (ev["id"] - MAX_EVENTS,))
        return ev

    def kv_get(self, k: str, default=None):
        r = self.one("SELECT v FROM kv WHERE k=?", (k,))
        return json.loads(r["v"]) if r else default

    def kv_set(self, k: str, v):
        self.exec("INSERT INTO kv(k,v) VALUES(?,?) ON CONFLICT(k) DO UPDATE SET v=excluded.v", (k, json.dumps(v, ensure_ascii=False)))


class _Tx:
    def __init__(self, conn):
        self.conn = conn

    def __enter__(self):
        self.conn.execute("BEGIN IMMEDIATE")
        return self

    def __exit__(self, exc_type, *_):
        self.conn.execute("ROLLBACK" if exc_type else "COMMIT")
        return False
