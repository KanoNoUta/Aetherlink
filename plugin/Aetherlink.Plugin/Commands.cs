using System.Text.Json;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using Lumina.Excel.Sheets;
using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace Aetherlink.Plugin;

/// <summary>
///     服务器下发的指令. 读写游戏内存的部分都切到 framework 线程.
/// </summary>
internal static class Commands
{
    private static readonly SemaphoreSlim ActionLock = new(1, 1);

    public static Task<object?> DispatchAsync(string method, JsonElement p) =>
        method switch
        {
            "status.refresh"   => OnFramework(() => (object?)StatusCollector.Collect()),
            "chat.command"     => OnFramework(() => { GameUi.ChatCommand(p.Str("command") ?? string.Empty); return (object?)new { ok = true }; }),
            "party.invite"     => Exclusive(() => PartyInviteAsync(p)),
            "party.autoAccept" => Sync(() => { Plugin.Instance.AutoYes.SetPartyAutoAccept(p); return new { ok = true, from = Plugin.Instance.AutoYes.PartyFrom }; }),
            "party.leave"      => OnFramework(() => ConfirmedCommand("/leave", "leave", t => t.Contains("离开") || t.Contains("退出") || t.Contains("小队"))),
            "game.logout"      => OnFramework(() => ConfirmedCommand("/logout", "logout", t => t.Contains("登出") || t.Contains("退出"))),
            "job.list"         => OnFramework(() => (object?)Gearsets()),
            "job.levels"       => OnFramework(() => (object?)GearService.JobLevels()),
            "job.switch"       => OnFramework(() => SwitchJob(p)),
            "gear.read"        => OnFramework(() => (object?)GearService.Detail(GearService.Read())),
            "gear.equipBest"   => Exclusive(() => EquipBestAsync(p)),
            "gear.repair"      => Exclusive(() => Repair.RunAsync(p)),
            "repair.request"   => Exclusive(() => Repair.RequestAsync(p)),
            "repair.serve"     => Sync(() =>
            {
                Plugin.Instance.AutoYes.SetRepairServe(p.Bool("enabled", true), p.Strings("from"), p.Int("timeoutSec", 300));
                if (p.Bool("enabled", true))
                    Plugin.Instance.Trace.Start(p.Int("timeoutSec", 300));
                return new { ok = true };
            }),
            "ui.trace"         => OnFramework(() =>
            {
                var sec = p.Int("seconds", 120);
                if (sec <= 0)
                    Plugin.Instance.Trace.Stop();
                else
                    Plugin.Instance.Trace.Start(sec);
                return (object?)new { ok = true, seconds = sec };
            }),
            "ui.addon"         => OnFramework(() => (object?)new { name = p.Str("name"), values = AddonValues(p.Str("name") ?? string.Empty) }),
            "ui.nodes"         => OnFramework(() => PartyFinder.Nodes(p.Str("name") ?? string.Empty, p.Bool("all"))),
            "ui.click"         => OnFramework(() => PartyFinder.Click(p.Str("name") ?? string.Empty, (uint)p.Int("nodeId"), p.Int("eventType"))),
            "ui.callback"      => OnFramework(() => PartyFinder.Callback(p.Str("name") ?? string.Empty, p.Obj("args"), p.Bool("close"))),
            "ui.close"         => OnFramework(() => PartyFinder.Close(p.Str("name") ?? string.Empty)),
            "ui.visible"       => OnFramework(() => PartyFinder.Visible()),
            "lfg.state"        => OnFramework(() => PartyFinder.State()),
            "lfg.set"          => OnFramework(() => PartyFinder.Set(p)),
            "lfg.show"         => OnFramework(() => PartyFinder.Show()),
            "lfg.openCid"      => OnFramework(() => PartyFinder.OpenByContentId(p.ULong("contentId"))),
            "lfg.openListing"  => OnFramework(() => PartyFinder.OpenListing(p.ULong("listingId"))),
            "party.recruit"    => Exclusive(() => PartyFlow.RecruitAsync(p)),
            "party.join"       => Exclusive(() => PartyFlow.JoinAsync(p)),
            "duty.find"        => OnFramework(() => { var (id, n) = Duty.FindCfc(p.Str("name") ?? string.Empty); return (object?)new { cfc = id, name = n }; }),
            "duty.queue"       => Exclusive(() => Duty.QueueAsync(p)),
            "duty.commence"    => Duty.CommenceAsync(p),
            "duty.leave"       => OnFramework(() => Duty.Leave()),
            "lfg.refresh"      => OnFramework(() => PartyFinder.RequestUpdate()),
            "target.interact"  => OnFramework(() => InteractByName(p.Str("name") ?? string.Empty)),
            "world.visit"      => Exclusive(() => WorldVisit.RunAsync(p)),
            "plugins.list"     => OnFramework(() => (object?)StatusCollector.Plugins()),
            "plugin.toggle"    => TogglePluginAsync(p),
            "login.enter"      => LoginEnterAsync(p),
            "inventory.read"   => OnFramework(() => Inventory.Read(p)),
            "loot.stage"       => LootShot.StageAsync(p),
            "loot.unstage"     => OnFramework(() => LootShot.Unstage()),
            "login.stop"       => OnFramework(() =>
            {
                Plugin.Instance.AutoLogin.Dispose();
                return (object?)new { ok = true, state = Plugin.Instance.AutoLogin.State };
            }),
            _                  => throw new InvalidOperationException($"插件不支持 {method}")
        };

    private static unsafe List<string> AddonValues(string name) => GameUi.StringValues(GameUi.Addon(name));

    internal static float Dist(IGameObject o) =>
        Plugin.Objects.LocalPlayer is { } me ? System.Numerics.Vector3.Distance(me.Position, o.Position) : float.MaxValue;

    private static Task<object?> Sync(Func<object> f) => Task.FromResult<object?>(f());

    /// <summary>开关卫月插件: 走卫月自带的 /xlenableplugin /xldisableplugin 命令, 等几秒再回报加载状态.</summary>
    private static async Task<object?> TogglePluginAsync(JsonElement p)
    {
        var id = (p.Str("id") ?? p.Str("name") ?? string.Empty).Trim();
        var on = p.Bool("enabled", true);
        var pl = Plugin.PluginInterface.InstalledPlugins.FirstOrDefault(x => x.InternalName == id || x.Name == id)
                 ?? throw new InvalidOperationException($"没装插件 {id}");
        if (!on && pl.InternalName == Plugin.PluginInterface.InternalName)
            throw new InvalidOperationException("不能在这里关 Aetherlink 自己 (关了就连不上了)");
        if (pl.IsLoaded == on)
            return new { ok = true, name = pl.Name, loaded = pl.IsLoaded, message = on ? "已经是开启的" : "已经是关闭的" };

        var cmd = $"{(on ? "/xlenableplugin" : "/xldisableplugin")} \"{pl.Name}\"";
        await Plugin.Framework.RunOnFrameworkThread(() => Plugin.Commands.ProcessCommand(cmd));
        for (var i = 0; i < 20; i++)
        {
            await Task.Delay(500);
            var now = Plugin.PluginInterface.InstalledPlugins.FirstOrDefault(x => x.InternalName == pl.InternalName);
            if (now != null && now.IsLoaded == on)
                return new { ok = true, name = pl.Name, loaded = now.IsLoaded };
        }

        return new { ok = false, name = pl.Name, message = $"执行了 {cmd}, 10 秒内状态没变" };
    }

    /// <summary>
    ///     login.enter: 标题画面进游戏. 带 dc (大区名) 时先调 DCTravelerX 的 IPC 在标题画面切大区
    ///     (它会换大厅地址、通过训练机的 XL.DcTraveler 端口刷新 SID、再点开始游戏), 之后由 AutoLogin 选角色.
    /// </summary>
    private static async Task<object?> LoginEnterAsync(JsonElement p)
    {
        if (Plugin.ClientState.IsLoggedIn)
            return new { ok = true, message = "已经在游戏里" };
        var dc       = (p.Str("dc") ?? string.Empty).Trim();
        var switched = false;
        if (dc.Length > 0)
        {
            bool valid;
            try
            {
                valid = await Plugin.Framework.RunOnFrameworkThread(() => Plugin.PluginInterface.GetIpcSubscriber<bool>("DCTravelerX.IsValid").InvokeFunc());
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"DCTravelerX 没加载 ({ex.Message})");
            }
            if (!valid)
                throw new InvalidOperationException("DCTravelerX 还没准备好 (大区数据没读到)");

            Task<bool> select = null!;
            await Plugin.Framework.RunOnFrameworkThread(() =>
            {
                Plugin.Instance.AutoLogin.Dispose();
                select = Plugin.PluginInterface.GetIpcSubscriber<string, Task<bool>>("DCTravelerX.SelectDCAndLogin").InvokeFunc(dc);
            });
            if (!await select.WaitAsync(TimeSpan.FromSeconds(60)))
                throw new InvalidOperationException("DCTravelerX 切大区失败 (游戏不在标题画面)");
            Plugin.Log.Information($"[AutoLogin] DCTravelerX 已切到 {dc}");
            switched = true;
        }

        return await OnFramework(() =>
        {
            Plugin.Instance.AutoLogin.Dispose();
            Plugin.Instance.AutoLogin = new AutoLogin(true, p.Str("charaId"), p.Str("charaName"), switched ? 6 : 0);
            return new { ok = true, switched, state = Plugin.Instance.AutoLogin.State };
        });
    }

    private static Task<object?> OnFramework(Func<object?> f) => Plugin.Framework.RunOnFrameworkThread(f);

    /// <summary>
    ///     会动角色 / UI 的多步操作一次只跑一个
    /// </summary>
    private static async Task<object?> Exclusive(Func<Task<object?>> f)
    {
        if (!await ActionLock.WaitAsync(TimeSpan.FromSeconds(30)))
            throw new InvalidOperationException("上一个操作还没结束");
        try
        {
            return await Plugin.Framework.Run(f);
        }
        finally
        {
            ActionLock.Release();
        }
    }

    private static object? ConfirmedCommand(string command, string tag, Func<string, bool> match)
    {
        Plugin.Instance.AutoYes.Expect(tag, match, TimeSpan.FromSeconds(6));
        GameUi.ChatCommand(command);
        return new { ok = true };
    }

    // ---------------- 组队 ----------------

    private static async Task<object?> PartyInviteAsync(JsonElement p)
    {
        var results = new List<object>();
        foreach (var m in p.Arr("members"))
        {
            var name  = m.Str("name") ?? string.Empty;
            var cid   = m.ULong("contentId");
            var world = (ushort)m.Int("homeWorldId");
            bool ok;
            string how;
            try
            {
                (ok, how) = InviteOne(name, cid, world);
            }
            catch (Exception ex)
            {
                (ok, how) = (false, ex.Message);
            }

            results.Add(new { name, contentId = cid.ToString(), ok, how });
            await Plugin.Framework.DelayTicks(60);
        }

        return new { results };
    }

    private static unsafe (bool, string) InviteOne(string name, ulong cid, ushort homeWorld)
    {
        var obj = Plugin.Objects.PlayerObjects.FirstOrDefault(o => o.Name.TextValue == name);
        var proxy = InfoProxyPartyInvite.Instance();
        if (obj != null)
            return (proxy->InviteToPartyInInstanceByEntityId(obj.EntityId), "附近邀请");
        if (cid != 0 && !string.IsNullOrEmpty(name) && homeWorld != 0)
            return (proxy->InviteToParty(cid, name, homeWorld), "按名字+服务器邀请");
        if (cid != 0)
            return (proxy->InviteToPartyContentId(cid, homeWorld), "按 ContentId 邀请");
        return (false, "缺少 contentId / 名字");
    }

    // ---------------- 职业 / 套装 ----------------

    private static unsafe List<object> Gearsets()
    {
        var list   = new List<object>();
        var module = RaptureGearsetModule.Instance();
        var jobs   = Plugin.Data.GetExcelSheet<ClassJob>();
        for (var i = 0; i < 100; i++)
        {
            if (!module->IsValidGearset(i))
                continue;
            var e = module->GetGearset(i);
            list.Add(new
            {
                id = i, number = i + 1, name = e->NameString, classJob = e->ClassJob,
                job = jobs.GetRowOrDefault(e->ClassJob)?.Abbreviation.ExtractText(), itemLevel = e->ItemLevel,
                current = module->CurrentGearsetIndex == i
            });
        }

        return list;
    }

    private static unsafe object? SwitchJob(JsonElement p)
    {
        if (Plugin.Condition[ConditionFlag.InCombat])
            throw new InvalidOperationException("战斗中不能切职业");

        var module = RaptureGearsetModule.Instance();
        var id     = p.Int("gearsetId", -1);
        if (id < 0)
        {
            var want  = (p.Str("job") ?? string.Empty).Trim();
            var jobId = ResolveJob(want) ?? throw new ArgumentException($"不认识的职业 {want}");
            var best  = -1;
            var ilvl  = -1;
            for (var i = 0; i < 100; i++)
            {
                if (!module->IsValidGearset(i))
                    continue;
                var e = module->GetGearset(i);
                if (e->ClassJob == jobId && e->ItemLevel > ilvl)
                {
                    best = i;
                    ilvl = e->ItemLevel;
                }
            }

            id = best >= 0 ? best : throw new InvalidOperationException($"没有 {want} 的套装, 先在游戏里保存一套");
        }

        if (!module->IsValidGearset(id))
            throw new ArgumentException($"套装 {id + 1} 不存在");
        var entry = module->GetGearset(id);
        Plugin.Instance.AutoYes.GearsetUntil = DateTime.UtcNow.AddSeconds(10);
        var r     = module->EquipGearset(id);
        return new { gearsetId = id, number = id + 1, name = entry->NameString, result = r };
    }

    private static uint? ResolveJob(string want)
    {
        if (uint.TryParse(want, out var n))
            return n;
        foreach (var job in Plugin.Data.GetExcelSheet<ClassJob>())
        {
            if (job.RowId == 0)
                continue;
            if (string.Equals(job.Abbreviation.ExtractText(), want, StringComparison.OrdinalIgnoreCase) || job.Name.ExtractText() == want)
                return job.RowId;
        }

        return null;
    }

    // ---------------- 一键最强 (推荐装备) ----------------

    private static async Task<object?> EquipBestAsync(JsonElement p)
    {
        if (Plugin.Condition[ConditionFlag.InCombat])
            throw new InvalidOperationException("战斗中不能换装");
        var before = GearService.Read().ItemLevel;
        var jobId  = (byte)Plugin.PlayerState.ClassJob.RowId;

        RecommendSetup(jobId);
        for (var i = 0; i < 120 && RecommendUpdating(); i++)
            await Plugin.Framework.DelayTicks(1);
        RecommendEquip();

        // 换装是一件件发包的, 等装等稳定下来
        var last   = before;
        var stable = 0;
        for (var i = 0; i < 40 && stable < 6; i++)
        {
            await Plugin.Framework.DelayTicks(10);
            var now = GearService.Read().ItemLevel;
            stable = Math.Abs(now - last) < 0.01 ? stable + 1 : 0;
            last   = now;
        }

        var updated = p.Bool("updateGearset", true) && UpdateCurrentGearset();
        return new { before, after = last, gearsetUpdated = updated };
    }

    private static unsafe void RecommendSetup(byte jobId) => RecommendEquipModule.Instance()->SetupForClassJob(jobId);

    private static unsafe bool RecommendUpdating() => RecommendEquipModule.Instance()->IsUpdating;

    private static unsafe void RecommendEquip() => RecommendEquipModule.Instance()->EquipRecommendedGear();

    private static unsafe bool UpdateCurrentGearset()
    {
        var module = RaptureGearsetModule.Instance();
        var cur    = module->CurrentGearsetIndex;
        if (cur < 0 || !module->IsValidGearset(cur))
            return false;
        module->UpdateGearset(cur);
        return true;
    }

    // ---------------- 交互 ----------------

    private static object? InteractByName(string name)
    {
        var obj = Plugin.Objects
                        .Where(o => o.Name.TextValue == name && o.IsTargetable)
                        .OrderBy(Dist)
                        .FirstOrDefault() ?? throw new InvalidOperationException($"附近找不到 {name}");
        return new { ok = Interact(obj) };
    }

    internal static unsafe bool Interact(IGameObject obj)
    {
        var ts = TargetSystem.Instance();
        var go = (GameObjectStruct*)obj.Address;
        ts->SetHardTarget(go);
        return ts->InteractWithObject(go, true) != 0;
    }

    internal static unsafe void OpenContextMenu(IGameObject obj)
    {
        var go = (GameObjectStruct*)obj.Address;
        TargetSystem.Instance()->SetHardTarget(go);
        AgentHUD.Instance()->OpenContextMenuFromTarget(go);
    }

    internal static unsafe bool UseGeneralAction(uint id) =>
        ActionManager.Instance()->UseAction(ActionType.GeneralAction, id);

    internal static IGameObject? NearestEventNpc(float maxDistance)
    {
        var target = Plugin.Targets.Target;
        if (target is { ObjectKind: ObjectKind.EventNpc } && Dist(target) <= maxDistance)
            return target;
        return Plugin.Objects
                     .Where(o => o.ObjectKind == ObjectKind.EventNpc && o.IsTargetable && Dist(o) <= maxDistance)
                     .OrderBy(Dist)
                     .FirstOrDefault();
    }
}
