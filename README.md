# Aetherlink

FF14 国服训练机远程控制框架: 网页统一管理账号 / 机器码 / 代理, 训练机上的 Agent 负责登录和开游戏, 游戏里的插件负责上报状态和执行指令 (组队、切职业、一键最强、修理、跨区…).

```
 浏览器 ──https──▶ server (Python, 网页+API+WebSocket)
                     ▲  /ws/agent                ▲ /ws/client
                     │                           │
             Agent (训练机, C#) ──启动游戏+注入卫月──▶ 插件 (Dalamud, C#)
             · 盛趣登录 (全部登录方式)              · 角色 / 大区 / 职业等级 / 装备数值 / 耐久
             · 一号一机器码 + 一号一代理            · 组队邀请 / 自动接受 / 退队 / 登出
             · 换 session 上号 / 超域旅行           · 切职业 / 一键最强 / 自修 / NPC 修 / 委托修理
```

| 目录 | 内容 |
| --- | --- |
| `server/` | 后端 + 网页. 纯 Python 3.10+ 标准库, SQLite. `tests/` 端到端测试 |
| `agent/Aetherlink.Agent` | 训练机程序 (.NET 10, Windows). 复用 `launcher/` 里的登录 / 卫月 / 超域旅行库 |
| `plugin/Aetherlink.Plugin` | 卫月插件 (国服 API15) |
| `launcher/` | 橙月 (AtmoOmen/FFXIVQuickLauncher CN 分支, GPL-3.0, 见 `launcher/LICENSE`) + 粉月的代理池和机器码 + Aetherlink 的每账号代理补丁 |
| `docs/protocol.md` | 三方之间的消息协议 |
| `scripts/` | 本机测试用的编译 / 启动脚本 |

## 本机测试 (不上训练机)

需要: Python 3.10+, .NET 10 SDK, 装好的 XIVLauncherCN (卫月).

1. `scripts\run-server-local.bat`  
   第一次会让你设一个本机网页密码 (只存哈希到 `server\local.env`). 然后打开 http://127.0.0.1:38740
2. `scripts\build.bat`  
   编译 Agent 到 `dist\agent`, 插件到 `dist\plugin\Aetherlink` (插件引用本机卫月 dev 目录, 和游戏版本一致)
3. 网页「训练机」→ 新建 → 把弹出的 agent.json 存到 `dist\agent\agent.json`
4. `scripts\run-agent-local.bat` → 网页右上角绿点 / 训练机列表显示在线
5. 卫月 设置 → 实验性 → 开发插件路径, 加 `dist\plugin\Aetherlink\Aetherlink.dll`, 启用 Aetherlink  
   (由 Agent 启动的游戏会通过环境变量自动连服务器; 手动开的游戏可以在 `/aetherlink` 窗口填地址和 token)
6. 网页「账号」新增账号 → 随机机器码 (默认自动) → 可选绑定代理 → 「上号」

游戏目录默认读 XIVLauncherCN 的设置, 也可以在网页「训练机」里单独填.

## 部署到服务器

见 `server/deploy/` (systemd + nginx, Cloudflare Full SSL). 管理密码只放 `/etc/aetherlink/env` 的 pbkdf2 哈希.

## 已知待实机确认

- 委托修理 (修理委托) 的后半段界面: 插件现在会对队友打开右键菜单选「修理」项, 之后的界面会自动录制 (`ui.trace`) 到网页日志, 跑一次后再把流程定下来
- NPC 修理: 走到修理工旁边后会自动对话→选「修理」→全部修理; 还没有自动寻路去修理工
