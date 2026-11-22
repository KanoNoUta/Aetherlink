using System.Text.Json;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Plugin.Ipc.Exceptions;
using Lumina.Excel.Sheets;

namespace Aetherlink.Plugin;

/// <summary>
///     world.visit {world}: 同大区内跨界传送到指定小区.
///     1) 装了 Lifestream 就交给它 (自己会传送到以太之晶再跨界);
///     2) 否则要求站在主城以太之晶旁边: 交互 → 「跨界传送」 → WorldTravelSelect 选服 → 确认.
///     第 2 种界面回调是按经验写的, 没实机验证过, 运行时会开 ui.trace 记录界面方便校准.
/// </summary>
internal static class WorldVisit
{
    private const float AETHERYTE_RANGE = 9f;

    public static async Task<object?> RunAsync(JsonElement p)
    {
        var name = (p.Str("world") ?? string.Empty).Trim();
        if (name.Length == 0)
            throw new ArgumentException("缺少 world");

        var (target, current) = await Plugin.Framework.RunOnFrameworkThread(() => (FindWorld(name), Plugin.PlayerState.CurrentWorld.RowId));
        if (target == null)
            throw new InvalidOperationException($"找不到小区 {name}");
        if (target.Value.RowId == current)
            return new { ok = true, skipped = true, message = $"已经在 {name}" };

        var sameDc = await Plugin.Framework.RunOnFrameworkThread(() =>
            Plugin.PlayerState.CurrentWorld.ValueNullable?.DataCenter.RowId == target.Value.DataCenter.RowId);
        if (!sameDc)
            throw new InvalidOperationException($"{name} 不在当前大区, 跨界传送只能在同一大区内 (跨大区要用超域旅行)");

        if (Plugin.Condition[ConditionFlag.InCombat] || Plugin.Condition[ConditionFlag.BoundByDuty])
            throw new InvalidOperationException("战斗中 / 副本里不能跨界传送");

        if (TryLifestream(name, out var how))
            return await WaitArrivedAsync(target.Value.RowId, name, 240, how);

        return await ManualAsync(target.Value.RowId, name);
    }

    private static World? FindWorld(string name) =>
        Plugin.Data.GetExcelSheet<World>().FirstOrDefault(w => w.IsPublic && w.Name.ExtractText() == name) is { RowId: > 0 } w ? w : null;

    // ---------------- Lifestream ----------------

    private static bool TryLifestream(string world, out string how)
    {
        how = string.Empty;
        try
        {
            Plugin.PluginInterface.GetIpcSubscriber<string, object>("Lifestream.ExecuteCommand").InvokeAction(world);
            how = "Lifestream";
            Plugin.Log.Information($"[WorldVisit] 交给 Lifestream: {world}");
            return true;
        }
        catch (IpcNotReadyError)
        {
            return false;
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "[WorldVisit] Lifestream IPC 调用失败, 改用手动跨界传送");
            return false;
        }
    }

    // ---------------- 手动: 以太之晶 → 跨界传送 ----------------

    private static async Task<object?> ManualAsync(uint targetId, string name)
    {
        var aetheryte = await Plugin.Framework.RunOnFrameworkThread(() =>
            Plugin.Objects.Where(o => o.ObjectKind == ObjectKind.Aetheryte && o.IsTargetable && Commands.Dist(o) <= AETHERYTE_RANGE)
                  .OrderBy(Commands.Dist).FirstOrDefault());
        if (aetheryte == null)
            return new { ok = false, message = "附近没有以太之晶: 要站在主城以太之晶旁边, 或者装 Lifestream 插件" };

        Plugin.Instance.Trace.Start(120);
        await Plugin.Framework.RunOnFrameworkThread(() => Commands.Interact(aetheryte));

        // 以太之晶菜单 → 「跨界传送」
        var opened = false;
        for (var i = 0; i < 300 && !opened; i++)
        {
            await Plugin.Framework.DelayTicks(2);
            opened = await Plugin.Framework.RunOnFrameworkThread(() => GameUi.ReadyAddonExists("WorldTravelSelect"));
            if (opened)
                break;
            await Plugin.Framework.RunOnFrameworkThread(() => PickMenu("跨界传送"));
        }

        if (!opened)
            return new { ok = false, message = "没打开跨界传送界面 (这个以太之晶不能跨界? 要用主城的大水晶)" };

        await Plugin.Framework.DelayTicks(15);
        var pick = await Plugin.Framework.RunOnFrameworkThread(() => PickWorld(name));
        if (pick < 0)
            return new { ok = false, message = $"跨界传送列表里没有 {name} (可能拥挤 / 维护)" };

        // 确认框 「要传送到 xxx 吗」
        Plugin.Instance.AutoYes.Expect("worldvisit", t => t.Contains(name) || t.Contains("跨界") || t.Contains("传送"), TimeSpan.FromSeconds(30));
        return await WaitArrivedAsync(targetId, name, 240, "以太之晶");
    }

    private static unsafe void PickMenu(string keyword)
    {
        foreach (var (addonName, icon) in new[] { ("SelectString", false), ("SelectIconString", true) })
        {
            var addon = GameUi.ReadyAddon(addonName);
            if (addon == null)
                continue;
            var idx = GameUi.MenuEntries(addon, icon).FindIndex(e => e.Contains(keyword));
            if (idx >= 0)
                GameUi.FireCallback(addon, true, idx);
            return;
        }
    }

    /// <summary>
    ///     WorldTravelSelect: AtkValues 里按顺序放着可去的小区名, 找到目标在列表里的序号 n, 回调 n + 2 (参考 Lifestream 的写法).
    /// </summary>
    private static unsafe int PickWorld(string name)
    {
        var addon = GameUi.ReadyAddon("WorldTravelSelect");
        if (addon == null)
            return -1;
        var values = GameUi.StringValues(addon);
        var worlds = Plugin.Data.GetExcelSheet<World>().Where(w => w.IsPublic).Select(w => w.Name.ExtractText()).ToHashSet();
        var list   = values.Where(v => worlds.Contains(v)).ToList();
        Plugin.Log.Information($"[WorldVisit] WorldTravelSelect 值: {string.Join(" | ", values)}");
        var idx = list.IndexOf(name);
        if (idx < 0)
            return -1;
        GameUi.FireCallback(addon, true, idx + 2);
        return idx;
    }

    private static async Task<object?> WaitArrivedAsync(uint targetId, string name, int seconds, string how)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
        {
            await Task.Delay(1000);
            var (cur, between) = await Plugin.Framework.RunOnFrameworkThread(() =>
                (Plugin.PlayerState.CurrentWorld.RowId, Plugin.Condition[ConditionFlag.BetweenAreas] || Plugin.Condition[ConditionFlag.BetweenAreas51]));
            if (cur == targetId && !between)
            {
                Plugin.Instance.Trace.Stop();
                return new { ok = true, world = name, via = how };
            }
        }

        return new { ok = false, message = $"{seconds} 秒内没到 {name} (方式: {how})" };
    }
}
