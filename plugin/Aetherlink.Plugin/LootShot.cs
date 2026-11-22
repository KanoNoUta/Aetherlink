using System.Text.Json;
using Dalamud.Game.Config;
using Dalamud.Game.Text;
using FFXIVClientStructs.FFXIV.Client.Enums;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace Aetherlink.Plugin;

/// <summary>
///     低保截图前后: loot.stage 把画面摆好, 训练机截完图再 loot.unstage 还原.
///     - /xlui hide 隐藏所有卫月插件界面 (不把插件截进去)
///     - 物品栏临时切成「显示全部」(ItemInventryWindowSizeType=2) 打开, 4 页背包的低保数量都在画面里
///     - 往聊天栏 (只有自己看得到的 Echo) 打一行: 角色名@服务器 ContentId + 低保个数, 截图里能对上名字和 ID
/// </summary>
internal static class LootShot
{
    private static uint? savedSize;
    private static bool  openedInventory;
    private static bool  hidDtr;

    /// <summary>摆画面 → 等物品栏画出来 → 在物品栏旁边弹第一个有的低保的说明框 (跟鼠标悬停一样, 显示持有数量)</summary>
    public static async Task<object?> StageAsync(JsonElement p)
    {
        await Plugin.Framework.RunOnFrameworkThread(() => Stage(p));
        var hover = p.TryGetProperty("hover", out var h) && h.ValueKind == JsonValueKind.Array
                        ? h.EnumerateArray().Select(x => x.TryGetUInt32(out var v) ? v : 0).Where(v => v != 0).ToArray()
                        : [];
        var mode = p.Str("mode") ?? "node";
        string? shown = null;
        for (var i = 0; i < 20 && shown == null && hover.Length > 0; i++)
        {
            await Task.Delay(150);
            shown = await Plugin.Framework.RunOnFrameworkThread(() => ShowTooltip(hover, mode));
        }

        string? detail = null;
        if (shown != null && shown.Contains('@'))
        {
            await Task.Delay(300);
            var before = await Plugin.Framework.RunOnFrameworkThread(() => ItemDetailState(false));
            detail = before;
            if (!mode.StartsWith("cursor") && (p.TryGetProperty("force", out var f) ? f.ValueKind != JsonValueKind.False : true))
            {
                detail += " | " + await Plugin.Framework.RunOnFrameworkThread(() => ItemDetailState(true));
                await Task.Delay(200);
                detail += " | " + await Plugin.Framework.RunOnFrameworkThread(() => ItemDetailState(false));
            }
            Plugin.Log.Information($"[LootShot] {detail}");
        }

        return new { ok = true, tooltip = shown, detail };
    }

    private static readonly InventoryType[] BagTypes = [InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4];
    private static ushort tooltipAddon;

    private static short tipX, tipY;

    private static unsafe (int Page, int Slot) DisplaySlot(int page, int slot)
    {
        var sorter = FFXIVClientStructs.FFXIV.Client.UI.Misc.ItemOrderModule.Instance()->InventorySorter;
        if (sorter == null || sorter->ItemsPerPage <= 0)
            return (page, slot);
        var items = sorter->Items;
        for (var i = 0; i < (int)items.LongCount; i++)
        {
            var e = items[i].Value;
            if (e != null && e->Page == page && e->Slot == slot)
                return (i / sorter->ItemsPerPage, i % sorter->ItemsPerPage);
        }
        return (page, slot);
    }

    /// <summary>说明框界面 ItemDetail: 游戏按鼠标位置摆, 鼠标不在游戏里时可能摆到外面/不显示 → 强制显示并挪到格子右边</summary>
    private static unsafe string ItemDetailState(bool force)
    {
        var d = GameUi.Addon("ItemDetail");
        if (d == null)
            return "ItemDetail 不存在";
        var st = $"ItemDetail ready={d->IsReady} visible={d->IsVisible} pos=({d->X},{d->Y})";
        if (force && d->IsReady)
        {
            if (!d->IsVisible)
                d->IsVisible = true;
            d->SetPosition(tipX, tipY);
            st += $" -> 强制 visible pos=({tipX},{tipY})";
        }
        return st;
    }

    // 显示全部模式下 4 页背包各是一个子界面 InventoryGrid0E..3E, 格子 = 容器格子顺序
    private static readonly string[][] GridNames =
    [
        ["InventoryGrid0E", "InventoryGrid0", "InventoryGrid"],
        ["InventoryGrid1E", "InventoryGrid1"],
        ["InventoryGrid2E", "InventoryGrid2"],
        ["InventoryGrid3E", "InventoryGrid3"],
    ];

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint SendMessageW(nint hWnd, uint msg, nint wParam, nint lParam);

    private struct POINT { public int X, Y; }
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool ClientToScreen(nint hWnd, ref POINT p);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hWnd);
    private static POINT? savedCursor;

    private static unsafe string? ShowTooltip(uint[] hover, string mode)
    {
        var inv = InventoryManager.Instance();
        foreach (var id in hover)
        for (var b = 0; b < BagTypes.Length; b++)
        {
            var t = BagTypes[b];
            var c = inv->GetInventoryContainer(t);
            if (c == null || !c->IsLoaded)
                continue;
            for (var s = 0; s < c->Size; s++)
            {
                if (c->Items[s].ItemId != id)
                    continue;

                // 物品栏显示顺序 ≠ 容器格子顺序 (整理过的背包): 用 ItemOrderModule 的排序表换算到第几页第几格
                var (page, dslot) = DisplaySlot(b, s);
                AtkUnitBase* grid = null;
                string? gridName = null;
                foreach (var n in GridNames[page])
                    if ((grid = GameUi.ReadyAddon(n)) != null && grid->IsVisible)
                    {
                        gridName = n;
                        break;
                    }
                    else grid = null;
                if (grid == null)
                    return null; // 物品栏还没画出来, 外面接着等

                var slots = ((AddonInventoryGrid*)grid)->Slots;
                if (dslot >= slots.Length || slots[dslot].Value == null || slots[dslot].Value->OwnerNode == null)
                    return $"{gridName} 第 {dslot} 格节点没找到";
                var node = (AtkResNode*)slots[dslot].Value->OwnerNode;

                // cursor: 真鼠标挪到格子上 (游戏自己悬停弹说明框), unstage 时挪回原处
                if (mode is "cursor" or "cursor-front")
                {
                    var hwnd = System.Diagnostics.Process.GetCurrentProcess().MainWindowHandle;
                    if (savedCursor == null && GetCursorPos(out var old))
                        savedCursor = old;
                    var pt = new POINT { X = (int)(node->ScreenX + node->Width * grid->Scale / 2), Y = (int)(node->ScreenY + node->Height * grid->Scale / 2) };
                    ClientToScreen(hwnd, ref pt);
                    if (mode == "cursor-front")
                        SetForegroundWindow(hwnd);
                    SetCursorPos(pt.X, pt.Y);
                    var m = $"{id} @ {t}#{s} -> {gridName}[{dslot}] cursor({pt.X},{pt.Y}) mode={mode}";
                    Plugin.Log.Information($"[LootShot] tooltip {m}");
                    return m;
                }

                // mouse: 往游戏窗口发一条鼠标移动消息, 让游戏自己当成悬停 (不动真鼠标)
                if (mode == "mouse")
                {
                    var hwnd = System.Diagnostics.Process.GetCurrentProcess().MainWindowHandle;
                    var x = (int)(node->ScreenX + node->Width * grid->Scale / 2);
                    var y = (int)(node->ScreenY + node->Height * grid->Scale / 2);
                    SendMessageW(hwnd, 0x0200, 0, (y << 16) | (x & 0xFFFF));
                }

                var args = new AtkTooltipManager.AtkTooltipArgs();
                args.Ctor();
                args.ItemArgs.Kind          = DetailKind.InventoryItem;
                args.ItemArgs.InventoryType = t;
                args.ItemArgs.Slot          = (short)s;
                args.ItemArgs.BuyQuantity   = -1;
                args.ItemArgs.Flag1         = 0;
                AtkStage.Instance()->TooltipManager.ShowTooltip(AtkTooltipType.Item, grid->Id, node, &args);
                tooltipAddon = grid->Id;
                tipX = (short)(node->ScreenX + node->Width * grid->Scale + 8);
                tipY = (short)node->ScreenY;
                var msg = $"{id} @ {t}#{s} -> {gridName}[{dslot}] node({node->ScreenX:0},{node->ScreenY:0}) mode={mode}";
                Plugin.Log.Information($"[LootShot] tooltip {msg}");
                return msg;
            }
        }

        return "背包里没有要悬停的低保";
    }

    public static unsafe object Stage(JsonElement p)
    {
        if (!Plugin.ClientState.IsLoggedIn)
            throw new InvalidOperationException("还没进游戏");

        Plugin.Commands.ProcessCommand("/xlui hide");
        // 卫月的服务器信息栏 (DTR, 插件往原生 _DTR 栏里加的条目) /xlui hide 藏不掉, 整条先藏起来
        var dtr = GameUi.Addon("_DTR");
        if (dtr != null && dtr->IsVisible)
        {
            dtr->IsVisible = false;
            hidDtr = true;
        }

        // 物品栏: 显示全部
        var agent = AgentModule.Instance()->GetAgentByInternalId(AgentId.Inventory);
        if (Plugin.GameConfig.UiConfig.TryGetUInt(nameof(UiConfigOption.ItemInventryWindowSizeType), out var size) && size != 2)
        {
            savedSize = size;
            if (agent->IsAgentActive())
                agent->Hide();
            Plugin.GameConfig.Set(UiConfigOption.ItemInventryWindowSizeType, 2u);
        }

        if (!agent->IsAgentActive())
        {
            agent->Show();
            openedInventory = true;
        }

        var text = p.Str("text");
        if (!string.IsNullOrWhiteSpace(text))
            Plugin.Chat.Print(new XivChatEntry { Type = XivChatType.Echo, Message = text });
        return new { ok = true };
    }

    public static unsafe object Unstage()
    {
        if (savedCursor is { } sc)
            SetCursorPos(sc.X, sc.Y);
        savedCursor = null;
        if (tooltipAddon != 0)
            AtkStage.Instance()->TooltipManager.HideTooltip(tooltipAddon);
        tooltipAddon = 0;
        var agent = AgentModule.Instance()->GetAgentByInternalId(AgentId.Inventory);
        if (openedInventory && agent->IsAgentActive())
            agent->Hide();
        openedInventory = false;
        if (savedSize is { } s)
            Plugin.GameConfig.Set(UiConfigOption.ItemInventryWindowSizeType, s);
        savedSize = null;
        if (hidDtr)
        {
            var dtr = GameUi.Addon("_DTR");
            if (dtr != null)
                dtr->IsVisible = true;
        }
        hidDtr = false;
        Plugin.Commands.ProcessCommand("/xlui show");
        return new { ok = true };
    }
}
