using System.Text.Json;
using Dalamud.Game.Inventory;
using Lumina.Excel.Sheets;

namespace Aetherlink.Plugin;

/// <summary>
///     inventory.read: 读背包 (4 页背包 + 货币 + 水晶 + 兵装库 + 陆行鸟鞍囊) 里的物品, 按物品 ID 合计数量.
///     参数 ids = 只要这些物品 (低保名单); 不给就返回全部.
/// </summary>
internal static class Inventory
{
    private static readonly GameInventoryType[] Bags =
    [
        GameInventoryType.Inventory1, GameInventoryType.Inventory2, GameInventoryType.Inventory3, GameInventoryType.Inventory4,
        GameInventoryType.Currency, GameInventoryType.Crystals, GameInventoryType.KeyItems,
        GameInventoryType.ArmoryMainHand, GameInventoryType.ArmoryOffHand, GameInventoryType.ArmoryHead, GameInventoryType.ArmoryBody,
        GameInventoryType.ArmoryHands, GameInventoryType.ArmoryLegs, GameInventoryType.ArmoryFeets, GameInventoryType.ArmoryEar,
        GameInventoryType.ArmoryNeck, GameInventoryType.ArmoryWrist, GameInventoryType.ArmoryRings, GameInventoryType.ArmorySoulCrystal,
        GameInventoryType.SaddleBag1, GameInventoryType.SaddleBag2, GameInventoryType.PremiumSaddleBag1, GameInventoryType.PremiumSaddleBag2,
    ];

    public static object Read(JsonElement p)
    {
        if (!Plugin.ClientState.IsLoggedIn)
            throw new InvalidOperationException("还没进游戏");

        HashSet<uint>? want = null;
        if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("ids", out var ids) && ids.ValueKind == JsonValueKind.Array)
            want = ids.EnumerateArray().Select(x => x.TryGetUInt32(out var v) ? v : 0).Where(v => v != 0).ToHashSet();

        var sheet  = Plugin.Data.GetExcelSheet<Item>();
        var counts = new Dictionary<uint, (int Count, int Hq, HashSet<string> Where)>();
        var empty  = new List<string>();
        foreach (var bag in Bags)
        {
            var items = Plugin.Inventory.GetInventoryItems(bag);
            if (items.Length == 0)
            {
                empty.Add(bag.ToString());
                continue;
            }

            foreach (var it in items)
            {
                if (it.IsEmpty || it.ItemId == 0)
                    continue;
                var id = it.BaseItemId;
                if (want != null && !want.Contains(id))
                    continue;
                var c = counts.TryGetValue(id, out var old) ? old : (Count: 0, Hq: 0, Where: new HashSet<string>());
                c.Count += it.Quantity;
                if (it.IsHq)
                    c.Hq += it.Quantity;
                c.Where.Add(bag.ToString());
                counts[id] = c;
            }
        }

        return new
        {
            name  = Plugin.Objects.LocalPlayer?.Name.TextValue,
            items = counts.OrderBy(x => x.Key).Select(x => new
            {
                id = x.Key, name = sheet.TryGetRow(x.Key, out var row) ? row.Name.ExtractText() : string.Empty,
                count = x.Value.Count, hq = x.Value.Hq, where = x.Value.Where.ToArray()
            }).ToArray(),
            notLoaded = empty, at = DateTimeOffset.Now.ToUnixTimeSeconds()
        };
    }
}
