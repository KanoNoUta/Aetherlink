"""机器码生成: 与橙月/粉月 XIVLauncher.Account.DeviceProfiles.FakeMachineInfo 完全一致的格式.

DeviceId = MD5(mac) : MD5("CPU|v2|<profile>|<mac>|<host>") : MD5("DISK|v2|<profile>|<mac>|<host>")  (大写 hex)
CASCID   = "CID" + MD5(mac)
mac      = 02-XX-XX-XX-XX-XX (本地管理单播地址)
host     = DESKTOP-xxxxxxx (60%) / LAPTOP-xxxxxxx (35%) / WIN-xxxxxxxxxxx (5%)
"""
import hashlib
import re
import secrets

_ALPHABET = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789"
_NIC_FAMILIES = [(0x10, 0xA7), (0x24, 0xC2), (0x38, 0xD1), (0x4C, 0x9E), (0x60, 0xB4), (0x74, 0xE8)]
_PATTERNS = [("desktop", "DESKTOP-", 7, 60), ("laptop", "LAPTOP-", 7, 35), ("mini-pc", "WIN-", 11, 5)]
_M64 = (1 << 64) - 1


class _SplitMix:
    """FakeMachineInfo.DeterministicSequence 的移植 (splitmix64)."""

    def __init__(self, seed: bytes):
        first = int.from_bytes(seed[:8], "little")
        second = int.from_bytes(seed[8:16], "little")
        state = (first ^ ((second * 0x9E3779B97F4A7C15) & _M64)) & _M64
        self.state = state if state != 0 else 0xA5A5A5A5A5A5A5A5

    def next_u64(self) -> int:
        self.state = (self.state + 0x9E3779B97F4A7C15) & _M64
        v = self.state
        v = ((v ^ (v >> 30)) * 0xBF58476D1CE4E5B9) & _M64
        v = ((v ^ (v >> 27)) * 0x94D049BB133111EB) & _M64
        return v ^ (v >> 31)

    def next_int(self, exclusive_max: int) -> int:
        return self.next_u64() % exclusive_max

    def next_byte(self) -> int:
        return self.next_u64() & 0xFF


def md5_upper(text: str) -> str:
    return hashlib.md5(text.encode("ascii")).hexdigest().upper()


def mac_hash(mac: str) -> str:
    return md5_upper(mac)


def cas_cid(mac: str) -> str:
    return "CID" + mac_hash(mac)


def normalize_mac(mac: str) -> str:
    raw = mac.strip().replace(":", "-")
    parts = [p.strip() for p in raw.split("-") if p.strip()]
    if len(parts) != 6 or not all(re.fullmatch(r"[0-9A-Fa-f]{2}", p) for p in parts):
        return raw.upper()
    return "-".join(p.upper() for p in parts)


def normalize_host(host: str) -> str:
    return host.strip().upper()


def profile_key(host: str) -> str:
    for key, prefix, _, _ in _PATTERNS:
        if host.startswith(prefix):
            return key
    return "custom"


def device_id(mac: str, host: str) -> str:
    mac = normalize_mac(mac)
    host = normalize_host(host)
    return _device_id_core(mac, host, profile_key(host))


def _device_id_core(mac: str, host: str, key: str) -> str:
    payload = f"v2|{key}|{mac}|{host}"
    return ":".join([mac_hash(mac), md5_upper(f"CPU|{payload}"), md5_upper(f"DISK|{payload}")])


def generate(seed: bytes | None = None) -> dict:
    """生成一套随机机器码, 字段与 DeviceProfileSnapshot 一致."""
    seed = seed or secrets.token_bytes(16)
    g = _SplitMix(seed)
    roll, acc = g.next_int(100), 0
    pattern = _PATTERNS[-1]
    for p in _PATTERNS:
        acc += p[3]
        if roll < acc:
            pattern = p
            break
    key, prefix, n, _ = pattern
    host = prefix + "".join(_ALPHABET[g.next_int(len(_ALPHABET))] for _ in range(n))
    fam = _NIC_FAMILIES[g.next_int(len(_NIC_FAMILIES))]
    mac_bytes = [0x02, fam[0], fam[1], g.next_byte(), g.next_byte(), g.next_byte()]
    mac = "-".join(f"{b:02X}" for b in mac_bytes)
    return {"device_id": _device_id_core(mac, host, key), "mac": mac, "host_name": host}


def snapshot(row: dict) -> dict:
    """给 agent 的 DeviceProfileSnapshot JSON."""
    return {"DeviceId": row["device_id"], "MacAddress": row["mac"], "HostName": row["host_name"]}
