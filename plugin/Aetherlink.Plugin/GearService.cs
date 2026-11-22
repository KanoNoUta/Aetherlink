using Dalamud.Game.Inventory;
using Dalamud.Game.Player;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;

namespace Aetherlink.Plugin;

internal sealed record GearItem
(
    int    Slot,
    string SlotName,
    uint   ItemId,
    string Name,
    uint   ItemLevel,
    int    EquipLevel,
    bool   Hq,
    double Condition,
    double Spiritbond,
    uint   RepairJobId,
    string RepairJob,
    int    RepairLevel,
    uint   DarkMatterItemId,
    int    DarkMatterGrade,
    bool   CanSelfRepair
);

internal sealed record GearSnapshot
(
    List<GearItem>          Items,
    double                  ItemLevel,
    double                  MinCondition,
    double                  AvgCondition,
    Dictionary<string, int> CrafterLevels,
    Dictionary<int, int>    DarkMatter,
    int                     BestDarkMatterGrade
)
{
    public IEnumerable<GearItem> Below(double threshold) => Items.Where(i => i.Condition < threshold);

    public bool CanSelfRepairAll(double threshold) => Below(threshold).All(i => i.CanSelfRepair);
}

/// <summary>
///     装备 / 耐久 / 修理条件. 都要在 framework 线程调用.
///     修理规则: 对应生产职业等级 >= 装备等级 - 10 (最低 1), 且背包有等级够的暗物质.
/// </summary>
internal static class GearService
{
    // 暗物质 G1..G8 (高等级能修低等级)
    internal static readonly uint[] DarkMatterIds = [5594, 5595, 5596, 5597, 5598, 10386, 17837, 33916];

    internal static readonly (uint JobId, string Abbr)[] Crafters =
        [(8, "CRP"), (9, "BSM"), (10, "ARM"), (11, "GSM"), (12, "LTW"), (13, "WVR"), (14, "ALC"), (15, "CUL")];

    private static readonly string[] SlotNames =
        ["主手", "副手", "头部", "身体", "手部", "腰部", "腿部", "脚部", "耳部", "颈部", "腕部", "右指", "左指", "灵魂水晶"];

    public static unsafe GearSnapshot Read()
    {
        var items     = new List<GearItem>();
        var itemSheet = Plugin.Data.GetExcelSheet<Item>();
        var jobSheet  = Plugin.Data.GetExcelSheet<ClassJob>();

        var crafterLevels = new Dictionary<string, int>();
        var crafterById   = new Dictionary<uint, int>();
        foreach (var (id, abbr) in Crafters)
        {
            var lv = jobSheet.TryGetRow(id, out var row) ? Plugin.PlayerState.GetClassJobLevel(row) : (short)0;
            crafterLevels[abbr] = lv;
            crafterById[id]     = lv;
        }

        var darkMatter = new Dictionary<int, int>();
        var inv        = InventoryManager.Instance();
        var bestGrade  = 0;
        for (var g = 0; g < DarkMatterIds.Length; g++)
        {
            var count = inv == null ? 0 : inv->GetInventoryItemCount(DarkMatterIds[g], false, false, false);
            if (count <= 0)
                continue;
            darkMatter[g + 1] = count;
            bestGrade         = g + 1;
        }

        uint   mainLevel     = 0;
        var    mainBlocksOff = false;
        var    offEmpty      = true;
        double ilvlSum       = 0;

        foreach (var it in Plugin.Inventory.GetInventoryItems(GameInventoryType.EquippedItems))
        {
            if (it.IsEmpty || it.ItemId == 0)
                continue;
            var slot = (int)it.InventorySlot;
            if (!itemSheet.TryGetRow(it.BaseItemId, out var row))
                continue;

            var ilvl        = row.LevelItem.RowId;
            var repairJobId = row.ClassJobRepair.RowId;
            var repairLevel = Math.Max(1, row.LevelEquip - 10);
            var dmItem      = row.ItemRepair.ValueNullable?.Item.RowId ?? 0;
            var dmGrade     = Array.IndexOf(DarkMatterIds, dmItem) + 1;
            var canSelf     = repairJobId != 0
                              && crafterById.TryGetValue(repairJobId, out var have) && have >= repairLevel
                              && (dmGrade <= 0 || bestGrade >= dmGrade);

            items.Add(new GearItem
            (
                slot, slot < SlotNames.Length ? SlotNames[slot] : slot.ToString(), it.BaseItemId, row.Name.ExtractText(), ilvl,
                row.LevelEquip, it.IsHq, Math.Round(it.Condition / 300.0, 1), Math.Round(it.SpiritbondOrCollectability / 100.0, 1),
                repairJobId, repairJobId != 0 && jobSheet.TryGetRow(repairJobId, out var rj) ? rj.Abbreviation.ExtractText() : string.Empty,
                repairLevel, dmItem, dmGrade, canSelf
            ));

            if (slot is 5 or 13)
                continue;
            ilvlSum += ilvl;
            if (slot == 0)
            {
                mainLevel     = ilvl;
                mainBlocksOff = row.EquipSlotCategory.ValueNullable?.OffHand == -1;
            }
            else if (slot == 1)
                offEmpty = false;
        }

        if (offEmpty && mainBlocksOff)
            ilvlSum += mainLevel;

        var repairable = items.Where(i => i.Slot != 13 && i.RepairJobId != 0).ToList();
        return new GearSnapshot
        (
            items,
            Math.Round(ilvlSum / 12.0, 1),
            repairable.Count == 0 ? 100 : repairable.Min(i => i.Condition),
            repairable.Count == 0 ? 100 : Math.Round(repairable.Average(i => i.Condition), 1),
            crafterLevels,
            darkMatter,
            bestGrade
        );
    }

    public static Dictionary<string, int> Stats() =>
        new()
        {
            ["力量"]     = Plugin.PlayerState.GetAttribute(PlayerAttribute.Strength),
            ["灵巧"]     = Plugin.PlayerState.GetAttribute(PlayerAttribute.Dexterity),
            ["耐力"]     = Plugin.PlayerState.GetAttribute(PlayerAttribute.Vitality),
            ["智力"]     = Plugin.PlayerState.GetAttribute(PlayerAttribute.Intelligence),
            ["精神"]     = Plugin.PlayerState.GetAttribute(PlayerAttribute.Mind),
            ["信仰"]     = Plugin.PlayerState.GetAttribute(PlayerAttribute.Piety),
            ["HP"]       = Plugin.PlayerState.GetAttribute(PlayerAttribute.HealthPoints),
            ["MP"]       = Plugin.PlayerState.GetAttribute(PlayerAttribute.MagicPoints),
            ["暴击"]     = Plugin.PlayerState.GetAttribute(PlayerAttribute.CriticalHit),
            ["直击"]     = Plugin.PlayerState.GetAttribute(PlayerAttribute.DirectHitRate),
            ["信念"]     = Plugin.PlayerState.GetAttribute(PlayerAttribute.Determination),
            ["坚韧"]     = Plugin.PlayerState.GetAttribute(PlayerAttribute.Tenacity),
            ["技能速度"] = Plugin.PlayerState.GetAttribute(PlayerAttribute.SkillSpeed),
            ["咏唱速度"] = Plugin.PlayerState.GetAttribute(PlayerAttribute.SpellSpeed),
            ["物理基本性能"] = Plugin.PlayerState.GetAttribute(PlayerAttribute.PhysicalDamage),
            ["魔法基本性能"] = Plugin.PlayerState.GetAttribute(PlayerAttribute.MagicDamage),
            ["攻击力"]   = Plugin.PlayerState.GetAttribute(PlayerAttribute.AttackPower),
            ["攻击魔力"] = Plugin.PlayerState.GetAttribute(PlayerAttribute.AttackMagicPotency),
            ["治疗魔力"] = Plugin.PlayerState.GetAttribute(PlayerAttribute.HealingMagicPotency),
            ["物理防御"] = Plugin.PlayerState.GetAttribute(PlayerAttribute.Defense),
            ["魔法防御"] = Plugin.PlayerState.GetAttribute(PlayerAttribute.MagicDefense),
            ["作业精度"] = Plugin.PlayerState.GetAttribute(PlayerAttribute.Craftsmanship),
            ["加工精度"] = Plugin.PlayerState.GetAttribute(PlayerAttribute.Control),
            ["CP"]       = Plugin.PlayerState.GetAttribute(PlayerAttribute.CraftingPoints),
            ["获得力"]   = Plugin.PlayerState.GetAttribute(PlayerAttribute.Gathering),
            ["鉴别力"]   = Plugin.PlayerState.GetAttribute(PlayerAttribute.Perception),
            ["GP"]       = Plugin.PlayerState.GetAttribute(PlayerAttribute.GatheringPoints)
        };

    public static List<object> JobLevels()
    {
        var list = new List<object>();
        foreach (var job in Plugin.Data.GetExcelSheet<ClassJob>())
        {
            if (job.RowId == 0 || job.ExpArrayIndex < 0 || job.JobIndex == 0 && job.DohDolJobIndex < 0)
                continue;
            var lv = Plugin.PlayerState.GetClassJobLevel(job);
            if (lv <= 0)
                continue;
            list.Add(new { id = job.RowId, abbr = job.Abbreviation.ExtractText(), name = job.Name.ExtractText(), level = lv });
        }

        return list;
    }

    public static object Summary(GearSnapshot g, double threshold = 30) =>
        new
        {
            itemLevel = g.ItemLevel, minCondition = g.MinCondition, avgCondition = g.AvgCondition,
            lowCount = g.Below(threshold).Count(), canSelfRepair = g.CanSelfRepairAll(threshold),
            bestDarkMatter = g.BestDarkMatterGrade
        };

    public static object Detail(GearSnapshot g) =>
        new
        {
            itemLevel = g.ItemLevel, minCondition = g.MinCondition, avgCondition = g.AvgCondition,
            crafterLevels = g.CrafterLevels, darkMatter = g.DarkMatter, bestDarkMatter = g.BestDarkMatterGrade,
            items = g.Items.Select(i => new
            {
                slot = i.Slot, slotName = i.SlotName, itemId = i.ItemId, name = i.Name, itemLevel = i.ItemLevel, equipLevel = i.EquipLevel,
                hq = i.Hq, condition = i.Condition, spiritbond = i.Spiritbond, repairJobId = i.RepairJobId, repairJob = i.RepairJob,
                repairLevel = i.RepairLevel, darkMatterGrade = i.DarkMatterGrade, canSelfRepair = i.CanSelfRepair
            }).ToArray(),
            stats = Stats()
        };
}
