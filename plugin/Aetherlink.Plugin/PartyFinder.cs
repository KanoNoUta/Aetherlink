using System.Text.Json;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace Aetherlink.Plugin;

/// <summary>
///     招募板 (队员招募): 读写招募条件, 按队长 ContentId 打开招募, 以及通用的界面节点查看 / 点击 (摸 UI 用).
///     都在 framework 线程调用.
/// </summary>
internal static unsafe class PartyFinder
{
    public static object State()
    {
        var a = AgentLookingForGroup.Instance();
        if (a == null)
            throw new InvalidOperationException("招募板 agent 不可用");
        ref var r = ref a->StoredRecruitmentInfo;
        ref var l = ref a->LastViewedListing;
        return new
        {
            active = a->AgentInterface.IsAgentActive(),
            ownListingId = a->OwnListingId,
            listingContentId = a->ListingContentId.ToString(),
            recruit = new
            {
                category = (uint)r.SelectedCategory, dutyId = r.SelectedDutyId, objective = (byte)r.Objective, completion = (byte)r.CompletionStatus,
                dutyFlags = (byte)r.DutyFinderSettingFlags, lootRule = (byte)r.LootRule, password = r.Password, languages = (byte)r.LanguageFlags,
                slots = r.NumberOfSlotsInMainParty, limitToWorld = r.LimitRecruitingToWorld, onePerJob = r.OnePlayerPerJob, groups = r.NumberOfGroups,
                comment = r.CommentString
            },
            last = new
            {
                listingId = l.ListingId.ToString(), leaderContentId = l.LeaderContentId.ToString(), leader = l.LeaderString, category = (uint)l.Category,
                dutyId = l.DutyId, world = l.World, homeWorld = l.HomeWorld, currentWorld = l.CurrentWorld, totalSlots = l.TotalSlots,
                slotsFilled = l.SlotsFilled, join = (byte)l.JoinConditionFlags, comment = l.CommentString, timeLeft = l.TimeLeft
            },
            tabs = new { searchArea = a->SearchAreaTab, category = a->CategoryTab, groupType = a->GroupTypeTab }
        };
    }

    /// <summary>改招募条件 (存在 agent 里的那份, 打开招募条件窗口时用它填)</summary>
    public static object Set(JsonElement p)
    {
        var a = AgentLookingForGroup.Instance();
        ref var r = ref a->StoredRecruitmentInfo;
        if (Has(p, "category")) r.SelectedCategory = (AgentLookingForGroup.DutyCategory)(uint)p.Int("category");
        if (Has(p, "dutyId")) r.SelectedDutyId = (ushort)p.Int("dutyId");
        if (Has(p, "objective")) r.Objective = (AgentLookingForGroup.Objective)(byte)p.Int("objective");
        if (Has(p, "completion")) r.CompletionStatus = (AgentLookingForGroup.CompletionStatus)(byte)p.Int("completion");
        if (Has(p, "dutyFlags")) r.DutyFinderSettingFlags = (AgentLookingForGroup.DutyFinderSetting)(byte)p.Int("dutyFlags");
        if (Has(p, "lootRule")) r.LootRule = (AgentLookingForGroup.LootRule)(byte)p.Int("lootRule");
        if (Has(p, "password")) r.Password = (ushort)p.Int("password");
        if (Has(p, "languages")) r.LanguageFlags = (AgentLookingForGroup.Language)(byte)p.Int("languages");
        if (Has(p, "slots")) r.NumberOfSlotsInMainParty = (byte)p.Int("slots");
        if (Has(p, "limitToWorld")) r.LimitRecruitingToWorld = (byte)p.Int("limitToWorld");
        if (Has(p, "onePerJob")) r.OnePlayerPerJob = (byte)p.Int("onePerJob");
        if (Has(p, "comment"))
        {
            r.Comment.Clear(); // 不清的话旧留言比新的长时尾巴会留下
            r.CommentString = p.Str("comment") ?? string.Empty;
        }
        return State();
    }

    public static object Show()
    {
        AgentLookingForGroup.Instance()->AgentInterface.Show();
        return new { ok = true };
    }

    public static object OpenByContentId(ulong cid)
    {
        if (cid == 0)
            throw new ArgumentException("缺 contentId");
        var ok = AgentLookingForGroup.Instance()->OpenListingByContentId(cid);
        return new { ok };
    }

    public static object OpenListing(ulong id) => new { ok = AgentLookingForGroup.Instance()->OpenListing(id) };

    public static object RequestUpdate() => new { ok = AgentLookingForGroup.Instance()->RequestListingsUpdate() };

    /// <summary>招募条件窗口里的留言输入框填上文字 (招募用的是界面里的留言, 只改 agent 那份会被覆盖)</summary>
    internal static bool SetConditionComment(string text)
    {
        var addon = GameUi.Addon("LookingForGroupCondition");
        if (addon == null)
            return false;
        var m = &addon->UldManager;
        for (var i = 0; i < m->NodeListCount; i++)
        {
            var n = m->NodeList[i];
            if (n == null || (int)n->Type < 1000)
                continue;
            var comp = ((AtkComponentNode*)n)->Component;
            if (comp == null || comp->GetComponentType() != ComponentType.TextInput)
                continue;
            ((AtkComponentTextInput*)comp)->SetText(text);
            return true;
        }

        return false;
    }

    internal static void SetStoredComment(string text)
    {
        ref var r = ref AgentLookingForGroup.Instance()->StoredRecruitmentInfo;
        r.Comment.Clear();
        r.CommentString = text;
    }

    /// <summary>界面里第一个文字满足条件的组件节点 (按钮 / 勾选框), 找不到 = 0</summary>
    internal static (uint id, bool? isChecked, bool enabled, string text) Find(string addonName, Func<string, bool> match)
    {
        var addon = GameUi.Addon(addonName);
        if (addon == null)
            return (0, null, false, string.Empty);
        var m = &addon->UldManager;
        for (var i = 0; i < m->NodeListCount; i++)
        {
            var n = m->NodeList[i];
            if (n == null || (int)n->Type < 1000 || !n->IsVisible())
                continue;
            var comp = ((AtkComponentNode*)n)->Component;
            if (comp == null)
                continue;
            var ct = comp->GetComponentType();
            if (ct is not (ComponentType.Button or ComponentType.CheckBox or ComponentType.RadioButton or ComponentType.HoldButton))
                continue;
            var text = string.Empty;
            for (var j = 0; j < comp->UldManager.NodeListCount; j++)
            {
                var c = comp->UldManager.NodeList[j];
                if (c != null && c->Type == NodeType.Text)
                {
                    text = GameUi.Text((AtkTextNode*)c);
                    if (text.Length > 0)
                        break;
                }
            }

            if (text.Length == 0 || !match(text))
                continue;
            var b = (AtkComponentButton*)comp;
            return (n->NodeId, ct is ComponentType.CheckBox or ComponentType.RadioButton ? b->IsChecked : null, b->IsEnabled, text);
        }

        return (0, null, false, string.Empty);
    }

    /// <summary>有 SelectYesno 就点「是 / 确定」</summary>
    internal static bool ClickYes(List<string> steps)
    {
        var y = GameUi.ReadyAddon("SelectYesno");
        if (y == null)
            return false;
        var text = string.Join(" ", GameUi.StringValues(y).Where(x => !x.StartsWith('#')).Take(2));
        GameUi.FireCallback(y, true, 0);
        steps.Add($"确认: {text}");
        return true;
    }

    /// <summary>界面顶层文字节点里有没有满足条件的</summary>
    internal static bool HasText(string name, Func<string, bool> match)
    {
        var addon = GameUi.Addon(name);
        if (addon == null)
            return false;
        for (var i = 0; i < addon->UldManager.NodeListCount; i++)
        {
            var n = addon->UldManager.NodeList[i];
            if (n != null && n->Type == NodeType.Text && n->IsVisible() && match(GameUi.Text((AtkTextNode*)n)))
                return true;
        }

        return false;
    }

    internal static List<string> Values(string name) => GameUi.StringValues(GameUi.Addon(name));

    internal static bool OpenCid(ulong cid) => AgentLookingForGroup.Instance()->OpenListingByContentId(cid);

    private static bool Has(JsonElement p, string name) => p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null;

    // ---------- 通用: 界面节点 ----------

    /// <summary>列出界面的节点: id / 类型 / 是否可见 / 文字 / 组件类型 / 勾选状态</summary>
    public static object Nodes(string name, bool all)
    {
        var addon = GameUi.Addon(name);
        if (addon == null)
            throw new InvalidOperationException($"界面 {name} 没打开");
        var list = new List<object>();
        var m = &addon->UldManager;
        for (var i = 0; i < m->NodeListCount; i++)
        {
            var n = m->NodeList[i];
            if (n == null)
                continue;
            var vis = n->IsVisible();
            if (!vis && !all)
                continue;
            var type = (int)n->Type;
            if (type == (int)NodeType.Text)
            {
                var t = GameUi.Text((AtkTextNode*)n);
                if (t.Length > 0)
                    list.Add(new { id = n->NodeId, kind = "text", vis, text = t });
                continue;
            }

            if (type < 1000)
                continue;
            var comp = ((AtkComponentNode*)n)->Component;
            if (comp == null)
                continue;
            var ct = comp->GetComponentType();
            var texts = new List<string>();
            for (var j = 0; j < comp->UldManager.NodeListCount && texts.Count < 4; j++)
            {
                var c = comp->UldManager.NodeList[j];
                if (c != null && c->Type == NodeType.Text)
                {
                    var t = GameUi.Text((AtkTextNode*)c);
                    if (t.Length > 0)
                        texts.Add(t);
                }
            }

            bool? isChecked = ct is ComponentType.CheckBox or ComponentType.RadioButton ? ((AtkComponentButton*)comp)->IsChecked : null;
            bool? enabled = ct is ComponentType.Button or ComponentType.CheckBox or ComponentType.RadioButton or ComponentType.HoldButton
                                ? ((AtkComponentButton*)comp)->IsEnabled
                                : null;
            int? value = ct == ComponentType.NumericInput ? ((AtkComponentNumericInput*)comp)->Value : null;
            list.Add(new { id = n->NodeId, kind = ct.ToString(), vis, text = string.Join(" / ", texts), isChecked, enabled, value });
        }

        return new { name, values = GameUi.StringValues(addon).Take(80), nodes = list };
    }

    /// <summary>点界面上的一个组件 (按钮 / 勾选框 / 单选), 用它自己注册的事件</summary>
    public static object Click(string name, uint nodeId, int eventType)
    {
        var addon = GameUi.ReadyAddon(name);
        if (addon == null)
            throw new InvalidOperationException($"界面 {name} 没打开");
        var node = addon->GetNodeById(nodeId);
        if (node == null || (int)node->Type < 1000)
            throw new InvalidOperationException($"{name} 没有组件节点 {nodeId}");
        var comp = ((AtkComponentNode*)node)->Component;
        var ct = comp->GetComponentType();
        if (ct is ComponentType.CheckBox or ComponentType.RadioButton)
        {
            var b = (AtkComponentButton*)comp;
            if (ct == ComponentType.CheckBox)
                b->SetChecked(!b->IsChecked);
            else
                ((AtkComponentRadioButton*)comp)->SetActive();
        }

        var evt = node->AtkEventManager.Event;
        if (evt == null)
            throw new InvalidOperationException($"{name} 节点 {nodeId} 没有事件");
        var et = eventType > 0 ? (AtkEventType)eventType : evt->State.EventType;
        addon->ReceiveEvent(et, (int)evt->Param, evt);
        return new { ok = true, kind = ct.ToString(), eventType = (int)et, param = evt->Param };
    }

    /// <summary>直接发界面回调 (参数: 整数 / 布尔 / "u:数字")</summary>
    public static object Callback(string name, JsonElement args, bool close)
    {
        var addon = GameUi.ReadyAddon(name);
        if (addon == null)
            throw new InvalidOperationException($"界面 {name} 没打开");
        var list = new List<object>();
        if (args.ValueKind == JsonValueKind.Array)
            foreach (var x in args.EnumerateArray())
                list.Add(x.ValueKind switch
                {
                    JsonValueKind.True   => true,
                    JsonValueKind.False  => false,
                    JsonValueKind.Number => x.GetInt32(),
                    JsonValueKind.String when x.GetString()!.StartsWith("u:") => (object)uint.Parse(x.GetString()![2..]),
                    _                    => throw new ArgumentException($"不支持的参数 {x}")
                });
        GameUi.FireCallback(addon, close, list.ToArray());
        return new { ok = true, count = list.Count };
    }

    /// <summary>现在显示着的界面名 (去掉常驻 HUD)</summary>
    public static object Visible()
    {
        var list = new List<string>();
        var mgr = FFXIVClientStructs.FFXIV.Client.UI.RaptureAtkUnitManager.Instance();
        ref var units = ref mgr->AtkUnitManager.AllLoadedUnitsList;
        for (var i = 0; i < units.Count; i++)
        {
            var u = units.Entries[i].Value;
            if (u == null || !u->IsVisible)
                continue;
            var n = u->NameString;
            if (n.StartsWith('_') || n is "ChatLog" or "ChatLogPanel_0" or "ChatLogPanel_1" or "ChatLogPanel_2" or "ChatLogPanel_3" or "NamePlate")
                continue;
            list.Add(n);
        }

        return list;
    }

    public static object Close(string name)
    {
        var addon = GameUi.Addon(name);
        if (addon == null)
            return new { ok = false };
        addon->Close(true);
        return new { ok = true };
    }
}

/// <summary>招募板一键流程 (async, 每步切到 framework 线程)</summary>
internal static class PartyFlow
{
    // ---------- 一键: 队长开跨服招募 / 队员按队长加入 ----------

    private static Task<T> F<T>(Func<T> f) => Plugin.Framework.RunOnFrameworkThread(f);

    private static async Task<bool> WaitAddon(string name, int ms)
    {
        for (var t = 0; t < ms; t += 200)
        {
            if (await F(() => GameUi.ReadyAddonExists(name)))
                return true;
            await Task.Delay(200);
        }

        return false;
    }

    /// <summary>队长: 打开招募板 → 开始招募队员 → 确保没勾「在服务器内招募队员」(= 跨服) → 开始招募</summary>
    public static async Task<object?> RecruitAsync(JsonElement p)
    {
        var steps = new List<string>();
        if (!await F(() => GameUi.ReadyAddonExists("LookingForGroup")))
        {
            await F(() => PartyFinder.Show());
            if (!await WaitAddon("LookingForGroup", 5000))
                return new { ok = false, error = "招募板没打开", steps };
        }

        await Task.Delay(500);
        var start = await F(() => PartyFinder.Find("LookingForGroup", t => t.Contains("开始招募") || t.Contains("确认招募内容")));
        if (start.id == 0)
            return new { ok = false, error = "招募板上找不到「开始招募队员」", steps };
        var already = start.text.Contains("确认招募内容");
        if (already)
        {
            if (p.Bool("close", true))
                await F(() => PartyFinder.Close("LookingForGroup"));
            return new { ok = true, error = (string?)null, steps = new List<string> { "已经在招募" }, already };
        }

        steps.Add("开始招募队员");
        if (!start.enabled)
            return new { ok = false, error = $"「{start.text}」按钮不可用", steps };
        var comment = p.Str("comment");
        if (comment != null)
            await F(() => { PartyFinder.SetStoredComment(comment); return true; });
        await F(() => PartyFinder.Click("LookingForGroup", start.id, 0));
        if (!await WaitAddon("LookingForGroupCondition", 5000))
            return new { ok = false, error = "招募条件窗口没打开", steps };
        await Task.Delay(500);
        var world = await F(() => PartyFinder.Find("LookingForGroupCondition", t => t.Contains("在服务器内招募")));
        if (world.id != 0 && world.isChecked == true)
        {
            await F(() => PartyFinder.Click("LookingForGroupCondition", world.id, 0));
            steps.Add("取消「在服务器内招募队员」");
            await Task.Delay(300);
        }

        steps.Add(world.id == 0 ? "没找到「在服务器内招募」选项" : "跨服招募");
        if (comment != null)
        {
            var set = await F(() => PartyFinder.SetConditionComment(comment));
            steps.Add(set ? $"留言「{comment}」" : "没找到留言输入框");
            await Task.Delay(300);
        }
        var go = await F(() => PartyFinder.Find("LookingForGroupCondition", t => t.Contains("开始招募") || t.Contains("更新招募") || t.Contains("确认")));
        if (go.id == 0 || !go.enabled)
            return new { ok = false, error = "招募条件窗口找不到可点的「开始招募队员」", steps };
        await F(() => PartyFinder.Click("LookingForGroupCondition", go.id, 0));
        steps.Add($"点「{go.text}」");
        for (var t = 0; t < 3000; t += 250)
        {
            await Task.Delay(250);
            await F(() => PartyFinder.ClickYes(steps));
            if (!await F(() => GameUi.ReadyAddonExists("LookingForGroupCondition")))
                break;
        }

        await Task.Delay(1500);
        var check = await F(() => PartyFinder.Find("LookingForGroup", t => t.Contains("确认招募内容")));
        var ok = check.id != 0;
        if (p.Bool("close", true))
            await F(() => PartyFinder.Close("LookingForGroup"));
        return new { ok, error = ok ? null : "点了开始招募, 但招募板上没变成「确认招募内容」", steps, already };
    }

    /// <summary>队员: 按队长 ContentId 打开他的招募 → 加入队伍 → 确认</summary>
    public static async Task<object?> JoinAsync(JsonElement p)
    {
        var cid = p.ULong("contentId");
        var steps = new List<string>();
        await F(() => PartyFinder.Close("LookingForGroupDetail"));
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var opened = await F(() => PartyFinder.OpenCid(cid));
            steps.Add($"打开队长招募 {(opened ? "ok" : "失败")}");
            if (await WaitAddon("LookingForGroupDetail", 4000))
                break;
            await Task.Delay(1500);
        }

        if (!await F(() => GameUi.ReadyAddonExists("LookingForGroupDetail")))
            return new { ok = false, error = "队长的招募打不开 (还没开招募 / 不在同一个大区?)", steps };
        await Task.Delay(500);
        var values = await F(() => PartyFinder.Values("LookingForGroupDetail").Where(x => x.Length > 0 && !x.StartsWith('#')).Take(12).ToList());
        var join = await F(() => PartyFinder.Find("LookingForGroupDetail", t => t.Contains("加入") || t.Contains("参加")));
        if (join.id == 0)
            return new { ok = false, error = "招募详情里找不到「加入队伍」", steps, values };
        if (!join.enabled)
            return new { ok = false, error = $"「{join.text}」不可用 (满员 / 条件不符 / 已在队伍里?)", steps, values };
        await F(() => PartyFinder.Click("LookingForGroupDetail", join.id, 0));
        steps.Add($"点「{join.text}」");
        for (var t = 0; t < 4000; t += 250)
        {
            await Task.Delay(250);
            if (await F(() => PartyFinder.ClickYes(steps)))
                break;
        }

        return new { ok = true, steps, values };
    }

}
