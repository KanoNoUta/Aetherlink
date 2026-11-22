# Aetherlink 协议

所有 WebSocket 消息都是 JSON 文本帧. 请求/响应:

```jsonc
{"type":"req","id":"r12","method":"gear.repair","params":{...}}   // 服务器 -> agent / 插件
{"type":"res","id":"r12","ok":true,"result":{...}}                // 回复
{"type":"res","id":"r12","ok":false,"error":"原因"}
{"type":"event","event":"login.result","data":{...}}              // 主动上报
```

## /ws/agent (训练机)

连接后 15 秒内发 `hello`:

```jsonc
{"type":"hello","token":"agt_...","machine":"PC1","version":"0.1.0","os":"...","games":[...],"areas":[{"AreaID":"1","AreaName":"陆行鸟"}]}
```

服务器回 `welcome {agentId, name, settings}`; 网页改设置时推 `settings {settings}`.  
`settings`: `gamePath, enableDalamud, dalamudLoadMethod, dalamudInjectionDelayMs, maxClients, encryptArguments, additionalLaunchArgs`.

| method | params | result |
| --- | --- | --- |
| `account.login` | `jobId, launch, preferQuickLogin, clientToken, serverUrl, account{id,label,loginType,username,password,quickSecret,areaId,areaName,enableDalamud}, device{DeviceId,MacAddress,HostName}, proxy{id,name,url}?` | `{accepted, jobId}` (过程走事件) |
| `account.launch` | `accountId` | `{pid}` 已登录账号直接开游戏 |
| `account.logout` | `accountId` | 丢弃会话 |
| `game.kill` | `accountId` 或 `pid` | `{killed:[pid]}` |
| `job.cancel` | `jobId` | |
| `proxy.test` | `url` | `{ok, latencyMs, ip, location, error}` |
| `dalamud.update` | | 强制检查卫月更新 |
| `dctravel.sources` | `accountId` | `[{areaId, areaName, groups:[{groupId, groupName, groupCode, queueTime}]}]` |
| `dctravel.targets` / `roles` | `accountId, areaId, groupId` | 同上 / `[{roleId, roleName}]` |
| `dctravel.order` | `accountId, source{}, target{}, character{roleId, roleName, areaId, groupId}` | `{orderId}` |
| `dctravel.status` | `accountId, orderId` | `{status, statusText, needConfirm, done, checkMessage, migrationMessage}` |
| `dctravel.confirm` | `accountId, orderId, confirmed` | |
| `dctravel.orders` | `accountId, page` | `{orders:[{orderId, roleName, targetAreaName, targetGroupName, targetGroupId, targetGroupCode, canTravelBack}]}` |
| `dctravel.back` | `accountId, orderId, currentGroupId?, currentGroupCode?, currentGroupName?` | `{orderId}` |

事件: `job.update {jobId, state, message}` (state: running / prompt / launching / done / failed),
`login.prompt {promptId, jobId, kind, title, text, imageB64, default, timeoutSec}` (kind: qrcode / verify_code / captcha / text),
`login.prompt.closed {promptId}`, `login.result {jobId, accountId, ok, sndaId, quickSecret, username, error, removeQuickSecret}`,
`game.started {accountId, pid, dalamud, dcTravelPort, areaName}`, `game.exited {accountId, pid, exitCode}`, `games {games}`,
`account.area {accountId, areaName, areaId}` (游戏内超域旅行后), `log {level, message, data}`.

服务器 -> agent: `prompt.answer {promptId, value, action}` (value=null 且无 action 表示取消; action=refresh 换验证码).

## /ws/client (游戏插件)

Agent 启动游戏时注入环境变量 `AETHERLINK_URL / AETHERLINK_TOKEN (签名的 client token) / AETHERLINK_ACCOUNT / AETHERLINK_LABEL`.
也可以直接用训练机 token (手动配置).

```jsonc
{"type":"hello","token":"...","pid":1234,"pluginVersion":"0.1.0","gameVersion":"...","status":{...}}
```

服务器回 `welcome {key, accountId, autoAccept{enabled, from[]}}`; 队伍设置变化时推 `autoAccept {data}`.
插件每 2 秒检查一次状态, 有变化 (或 30 秒) 发 `status {data}`:

`loggedIn, contentId, name, homeWorld(Id), homeDataCenter, currentWorld(Id), dataCenter, visiting, jobId, job, jobName, level, synced, hp, maxHp, mp, maxMp, dead, territoryId, territory, duty, inDuty, inCombat, inQueue, afk, itemLevel, minCondition, gear{itemLevel, minCondition, avgCondition, lowCount, canSelfRepair, bestDarkMatter}, crafters{CRP..CUL: 等级}, darkMatter(最高等级), party[{name, contentId, homeWorldId, jobId, level, leader}], partyLeader, crossRealm, autoAccept`

| method | params | 说明 |
| --- | --- | --- |
| `status.refresh` | | 立即返回状态 |
| `chat.command` | `command` | 和聊天框输入一样 |
| `party.invite` | `members[{contentId, name, homeWorldId}]` | 附近的按实体邀请, 否则按名字+服务器 |
| `party.autoAccept` | `enabled, from[], timeoutSec` | 自动接受这些人的组队邀请 |
| `party.leave` / `game.logout` | | 自动点确认 |
| `job.list` | | 套装列表 |
| `job.levels` | | 所有职业等级 |
| `job.switch` | `gearsetId` 或 `job` (缩写/名字/id) | 同职业多套时选装等最高的 |
| `gear.read` | | 每件装备 (装等/耐久/精炼/修理职业等级/暗物质/能否自修) + 属性 + 生产职业 + 暗物质库存 |
| `gear.equipBest` | `updateGearset=true` | 推荐装备 (一键最强), 然后保存到当前套装 |
| `gear.repair` | `mode=auto/self/npc, threshold=30, force` | 返回 `needHelp=true` 时由服务器安排委托 |
| `repair.request` | `name` | 对队友发起修理委托 (右键菜单) |
| `repair.serve` | `enabled, from[], timeoutSec` | 接受这些人的修理委托 |
| `ui.trace` | `seconds` | 录制界面 (名字 + AtkValues) 到日志 |
| `ui.addon` | `name` | 读一个界面的 AtkValues |
| `target.interact` | `name` | 和附近的对象交互 |

插件事件: `auto.yes {reason, text}`, `ui.trace {type, addon, values}`.

## 修理规则

一件装备能自修: 对应生产职业等级 ≥ 装备等级 − 10 (最低 1), 且背包里有不低于要求等级的暗物质.
服务器 `POST /api/clients/{key}/repair`: 先让角色 `gear.repair`; 返回 needHelp 就读 `gear.read`,
在同一队伍里找插件在线、`crafters` 和 `darkMatter` 够的队友 → 队友 `repair.serve` → 自己 `repair.request`.
