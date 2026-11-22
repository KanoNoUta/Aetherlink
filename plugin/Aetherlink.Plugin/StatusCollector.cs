using System.Diagnostics;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using Lumina.Excel.Sheets;

namespace Aetherlink.Plugin;

/// <summary>
///     定时上报给服务器的状态 (framework 线程). 只放小字段, 详细装备走 gear.read.
/// </summary>
internal static class StatusCollector
{
    private static string? gameVersion;

    public static string GameVersion()
    {
        if (gameVersion != null)
            return gameVersion;
        try
        {
            var exe = Process.GetCurrentProcess().MainModule?.FileName;
            var ver = exe == null ? null : Path.Combine(Path.GetDirectoryName(exe)!, "ffxivgame.ver");
            gameVersion = ver != null && File.Exists(ver) ? File.ReadAllText(ver).Trim() : string.Empty;
        }
        catch
        {
            gameVersion = string.Empty;
        }

        return gameVersion;
    }

    /// <summary>卫月里装的插件: 名字 / 内部名 / 版本 / 是否已加载 / 是否开发插件 (网页开关插件用)</summary>
    public static object[] Plugins() =>
        Plugin.PluginInterface.InstalledPlugins
              .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
              .Select(x => (object)new { name = x.Name, id = x.InternalName, version = x.Version?.ToString(), loaded = x.IsLoaded, dev = x.IsDev })
              .ToArray();

    public static unsafe Dictionary<string, object?> Collect()
    {
        var d  = new Dictionary<string, object?>();
        var ps = Plugin.PlayerState;
        var lp = Plugin.Objects.LocalPlayer;
        var loggedIn = Plugin.ClientState.IsLoggedIn && lp != null && ps.IsLoaded;
        d["loggedIn"] = loggedIn;
        d["betweenAreas"] = Plugin.Condition[ConditionFlag.BetweenAreas] || Plugin.Condition[ConditionFlag.BetweenAreas51];
        d["plugins"]      = Plugins();
        d["autoLogin"]    = Plugin.Instance.AutoLogin?.State;
        if (!loggedIn)
        {
            d["contentId"] = string.Empty;
            return d;
        }

        d["contentId"]   = ps.ContentId.ToString();
        d["name"]        = ps.CharacterName;
        var home         = ps.HomeWorld.ValueNullable;
        var cur          = ps.CurrentWorld.ValueNullable;
        d["homeWorldId"]    = ps.HomeWorld.RowId;
        d["homeWorld"]      = home?.Name.ExtractText();
        d["homeDataCenter"] = home?.DataCenter.ValueNullable?.Name.ExtractText();
        d["currentWorldId"] = ps.CurrentWorld.RowId;
        d["currentWorld"]   = cur?.Name.ExtractText();
        d["dataCenter"]     = cur?.DataCenter.ValueNullable?.Name.ExtractText();
        d["visiting"]       = ps.HomeWorld.RowId != ps.CurrentWorld.RowId;

        var job = ps.ClassJob.ValueNullable;
        d["jobId"]   = ps.ClassJob.RowId;
        d["job"]     = job?.Abbreviation.ExtractText();
        d["jobName"] = job?.Name.ExtractText();
        d["level"]   = ps.Level;
        d["synced"]  = ps.IsLevelSynced ? (short?)ps.EffectiveLevel : null;
        d["hp"]      = lp!.CurrentHp;
        d["maxHp"]   = lp.MaxHp;
        d["mp"]      = lp.CurrentMp;
        d["maxMp"]   = lp.MaxMp;
        d["dead"]    = lp.IsDead;

        var terr = Plugin.ClientState.TerritoryType;
        d["territoryId"] = terr;
        var terrRow = Plugin.Data.GetExcelSheet<TerritoryType>().GetRowOrDefault(terr);
        d["territory"] = terrRow?.PlaceName.ValueNullable?.Name.ExtractText();
        d["duty"]      = terrRow?.ContentFinderCondition.ValueNullable?.Name.ExtractText() is { Length: > 0 } duty ? duty : null;
        d["inDuty"]    = Plugin.Condition[ConditionFlag.BoundByDuty] || Plugin.Condition[ConditionFlag.BoundByDuty56] || Plugin.Condition[ConditionFlag.BoundByDuty95];
        d["inCombat"]  = Plugin.Condition[ConditionFlag.InCombat];
        d["inQueue"]   = Plugin.Condition[ConditionFlag.InDutyQueue];
        d["afk"]       = ps.IsAwayFromKeyboard;

        try
        {
            var gear = GearService.Read();
            d["itemLevel"]    = gear.ItemLevel;
            d["minCondition"] = gear.MinCondition;
            d["gear"]         = GearService.Summary(gear);
            d["crafters"]     = gear.CrafterLevels;
            d["darkMatter"]   = gear.BestDarkMatterGrade;
        }
        catch (Exception ex)
        {
            Plugin.Log.Debug(ex, "[Aetherlink] 装备读取失败");
        }

        var (party, leader, crossRealm) = Party();
        d["party"]       = party;
        d["partyLeader"] = leader;
        d["crossRealm"]  = crossRealm;
        d["autoAccept"]  = Plugin.Instance.AutoYes.PartyFrom.Count > 0;
        return d;
    }

    public static unsafe (List<object> Members, string? Leader, bool CrossRealm) Party()
    {
        var list = new List<object>();
        string? leader = null;
        if (InfoProxyCrossRealm.IsLocalPlayerInParty())
        {
            var proxy = InfoProxyCrossRealm.Instance();
            var count = InfoProxyCrossRealm.GetGroupMemberCount(proxy->LocalPlayerGroupIndex);
            for (uint i = 0; i < count; i++)
            {
                var m = InfoProxyCrossRealm.GetGroupMember(i, proxy->LocalPlayerGroupIndex);
                if (m == null)
                    continue;
                var name = m->NameString;
                if (m->IsPartyLeader)
                    leader = name;
                list.Add(new
                {
                    name, contentId = m->ContentId.ToString(), homeWorldId = m->HomeWorld, currentWorldId = m->CurrentWorld,
                    jobId = m->ClassJobId, level = m->Level, leader = m->IsPartyLeader
                });
            }

            // 进副本后跨服队伍会变成普通队伍, 这时跨服列表是空的, 要读下面的普通队伍
            if (list.Count > 0)
                return (list, leader, true);
        }

        for (var i = 0; i < Plugin.Party.Length; i++)
        {
            var m = Plugin.Party[i];
            if (m == null)
                continue;
            var name     = m.Name.TextValue;
            var isLeader = i == Plugin.Party.PartyLeaderIndex;
            if (isLeader)
                leader = name;
            list.Add(new
            {
                name, contentId = m.ContentId.ToString(), homeWorldId = m.World.RowId, currentWorldId = (uint?)null,
                jobId = m.ClassJob.RowId, level = m.Level, leader = isLeader
            });
        }

        return (list, leader, false);
    }
}
