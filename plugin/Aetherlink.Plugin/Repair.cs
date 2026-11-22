using System.Text.Json;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;

namespace Aetherlink.Plugin;

/// <summary>
///     修理: self = 自己用生产职业修 (通用技能「修理」); npc = 找身边的修理工; auto = 能自修就自修, 不行再找 NPC, 都不行返回 needHelp
///     由服务器去安排队友 (repair.request / repair.serve, 委托修理).
/// </summary>
internal static class Repair
{
    private const uint GENERAL_ACTION_REPAIR = 6;

    public static async Task<object?> RunAsync(JsonElement p)
    {
        var mode      = (p.Str("mode") ?? "auto").ToLowerInvariant();
        var threshold = Math.Clamp(p.Int("threshold", 30), 1, 100);
        var force     = p.Bool("force");

        if (Plugin.Condition[ConditionFlag.InCombat])
            throw new InvalidOperationException("战斗中不能修理");

        var gear = GearService.Read();
        var low  = gear.Below(force ? 100 : threshold).ToList();
        if (low.Count == 0)
            return new { ok = true, skipped = true, minCondition = gear.MinCondition, message = force ? "装备耐久都是满的" : $"耐久都高于 {threshold}%" };

        var canSelf = low.All(i => i.CanSelfRepair);
        if (mode == "self" || (mode == "auto" && canSelf))
        {
            if (!canSelf && mode == "self")
            {
                var why = low.Where(i => !i.CanSelfRepair).Select(i => $"{i.SlotName}{i.Name}(要 {i.RepairJob}{i.RepairLevel}级, 暗物质G{i.DarkMatterGrade})");
                return new { ok = false, needHelp = true, reason = "自修条件不够: " + string.Join("; ", why), minCondition = gear.MinCondition };
            }

            return await SelfRepairAsync(gear.MinCondition);
        }

        if (mode is "npc" or "auto")
        {
            var npc = Commands.NearestEventNpc(7);
            if (npc != null)
                return await NpcRepairAsync(npc, gear.MinCondition);
            if (mode == "npc")
                return new { ok = false, reason = "身边 7 米内没有 NPC (先走到修理工旁边)", minCondition = gear.MinCondition };
        }

        return new
        {
            ok = false, needHelp = true, minCondition = gear.MinCondition,
            reason = "生产职业等级或暗物质不够, 身边也没有修理工; 需要委托队友修理",
            items = low.Select(i => new { i.SlotName, i.Name, i.Condition, i.RepairJob, i.RepairLevel, i.DarkMatterGrade })
        };
    }

    private static async Task<object?> SelfRepairAsync(double before)
    {
        if (!AddonReady("Repair"))
        {
            Commands.UseGeneralAction(GENERAL_ACTION_REPAIR);
            if (!await WaitAddonAsync("Repair", 180))
                throw new InvalidOperationException("修理界面没有打开");
        }

        return await RepairAllInWindowAsync(before, isNpc: false);
    }

    private static async Task<object?> NpcRepairAsync(Dalamud.Game.ClientState.Objects.Types.IGameObject npc, double before)
    {
        var name = npc.Name.TextValue;
        Commands.Interact(npc);

        // 修理工一般先弹菜单, 选带「修理」的那项
        for (var i = 0; i < 180; i++)
        {
            await Plugin.Framework.DelayTicks(2);
            if (AddonReady("Repair"))
                break;
            if (TryPickMenu("修理"))
            {
                await Plugin.Framework.DelayTicks(10);
                continue;
            }

            SkipTalk();
        }

        if (!AddonReady("Repair"))
            return new { ok = false, reason = $"和 {name} 对话没有出现修理界面 (不是修理工?)", minCondition = before };

        return await RepairAllInWindowAsync(before, isNpc: true, npcName: name);
    }

    private static unsafe void SkipTalk()
    {
        var talk = GameUi.ReadyAddon("Talk");
        if (talk != null)
            talk->FireCallbackInt(0);
    }

    private static unsafe bool TryPickMenu(string keyword)
    {
        foreach (var (addonName, icon) in new[] { ("SelectIconString", true), ("SelectString", false) })
        {
            var addon = GameUi.ReadyAddon(addonName);
            if (addon == null)
                continue;
            var entries = GameUi.MenuEntries(addon, icon);
            var idx     = entries.FindIndex(e => e.Contains(keyword));
            if (idx < 0)
                continue;
            GameUi.FireCallback(addon, true, idx);
            return true;
        }

        return false;
    }

    private static async Task<object?> RepairAllInWindowAsync(double before, bool isNpc, string? npcName = null)
    {
        Plugin.Instance.AutoYes.Expect("repair", t => t.Contains("修理"), TimeSpan.FromSeconds(8));
        var clicked = ClickRepairAll();
        if (!clicked)
        {
            var nothing = RepairNothingText();
            CloseRepair();
            Plugin.Instance.AutoYes.Clear("repair");
            return new { ok = false, reason = string.IsNullOrEmpty(nothing) ? "「全部修理」按钮不可用 (暗物质不够或没有需要修的)" : nothing, minCondition = before };
        }

        // 等耐久涨上来; 3 秒没变化就直接调修理函数兜底
        double after = before;
        var    fallbackUsed = false;
        for (var i = 0; i < 60; i++)
        {
            await Plugin.Framework.DelayTicks(10);
            after = GearService.Read().MinCondition;
            if (after > before + 0.5)
                break;
            if (i == 18 && !fallbackUsed && !AddonReady("SelectYesno"))
            {
                fallbackUsed = true;
                RepairEquippedDirect(isNpc);
            }
        }

        await Plugin.Framework.DelayTicks(20);
        CloseRepair();
        Plugin.Instance.AutoYes.Clear("repair");
        after = GearService.Read().MinCondition;
        var ok = after > before + 0.5;
        return new
        {
            ok, mode = isNpc ? "npc" : "self", npc = npcName, before, after, fallbackUsed,
            reason = ok ? null : "修理后耐久没有变化"
        };
    }

    private static unsafe bool ClickRepairAll()
    {
        var addon = (AddonRepair*)GameUi.ReadyAddon("Repair");
        return addon != null && GameUi.ClickButton(&addon->AtkUnitBase, addon->RepairAllButton);
    }

    private static unsafe string RepairNothingText()
    {
        var addon = (AddonRepair*)GameUi.ReadyAddon("Repair");
        return addon == null || addon->NothingToRepairText == null || !addon->NothingToRepairText->AtkResNode.IsVisible()
                   ? string.Empty
                   : GameUi.Text(addon->NothingToRepairText);
    }

    private static unsafe void CloseRepair()
    {
        var addon = GameUi.Addon("Repair");
        if (addon != null && addon->IsVisible)
            addon->Close(true);
    }

    private static unsafe void RepairEquippedDirect(bool isNpc) => RepairManager.Instance()->RepairEquipped(isNpc);

    private static unsafe bool AddonReady(string name) => GameUi.ReadyAddon(name) != null;

    private static async Task<bool> WaitAddonAsync(string name, int maxTicks)
    {
        for (var i = 0; i < maxTicks; i++)
        {
            if (AddonReady(name))
                return true;
            await Plugin.Framework.DelayTicks(1);
        }

        return false;
    }

    // ---------------- 委托修理 (修理委托, 需要实机录一次流程再定稿) ----------------

    /// <summary>
    ///     repair.request {name}: 对队友打开右键菜单, 选「修理委托」. 后面的界面先用 ui.trace 录下来.
    /// </summary>
    public static async Task<object?> RequestAsync(JsonElement p)
    {
        var name = p.Str("name") ?? string.Empty;
        var obj  = Plugin.Objects.PlayerObjects.FirstOrDefault(o => o.Name.TextValue == name)
                   ?? throw new InvalidOperationException($"附近看不到 {name}");
        if (Commands.Dist(obj) > 6)
            return new { ok = false, reason = $"{name} 离得太远 ({Commands.Dist(obj):F1} 米), 委托修理要站近" };

        Plugin.Instance.Trace.Start(p.Int("traceSeconds", 180));
        Commands.OpenContextMenu(obj);
        if (!await WaitAddonAsync("ContextMenu", 60))
            return new { ok = false, reason = "右键菜单没有打开" };

        var values = MenuValues();
        var idx    = FindContextEntry(values, "修理");
        if (idx < 0)
        {
            CloseAddon("ContextMenu");
            return new { ok = false, reason = "右键菜单里没有「修理」相关的选项", values };
        }

        PickContext(idx);
        return new { ok = true, picked = idx, values, message = "已发出修理委托, 后续界面已开始录制 (ui.trace)" };
    }

    private static unsafe List<string> MenuValues() => GameUi.StringValues(GameUi.ReadyAddon("ContextMenu"));

    /// <summary>
    ///     ContextMenu 的 AtkValues: 前 7 个是头部, 之后每项一个字符串
    /// </summary>
    private static int FindContextEntry(List<string> values, string keyword)
    {
        for (var i = 7; i < values.Count; i++)
        {
            if (!values[i].StartsWith('#') && values[i].Contains(keyword))
                return i - 7;
        }

        return -1;
    }

    private static unsafe void PickContext(int index)
    {
        var addon = GameUi.ReadyAddon("ContextMenu");
        if (addon != null)
            GameUi.FireCallback(addon, true, 0, index, 0u, 0, 0);
    }

    private static unsafe void CloseAddon(string name)
    {
        var addon = GameUi.Addon(name);
        if (addon != null)
            addon->Close(true);
    }
}
