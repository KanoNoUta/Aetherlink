using System.Text.Json;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;

namespace Aetherlink.Plugin;

/// <summary>
///     任务搜索器: 按副本名打开并申请 (可选「解除限制」), 以及在「任务确认」弹窗点出发.
/// </summary>
internal static class Duty
{
    private static Task<T> F<T>(Func<T> f) => Plugin.Framework.RunOnFrameworkThread(f);

    /// <summary>副本名 → ContentFinderCondition 行 (完全相同优先, 其次包含)</summary>
    public static (uint id, string name) FindCfc(string name)
    {
        name = name.Trim();
        if (name.Length == 0)
            throw new ArgumentException("缺副本名");
        (uint, string)? partial = null;
        foreach (var row in Plugin.Data.GetExcelSheet<ContentFinderCondition>())
        {
            var n = row.Name.ExtractText();
            if (n.Length == 0)
                continue;
            if (n == name)
                return (row.RowId, n);
            if (partial == null && n.Contains(name))
                partial = (row.RowId, n);
        }

        return partial ?? throw new InvalidOperationException($"找不到副本「{name}」");
    }

    private static unsafe void Open(uint cfc) => AgentContentsFinder.Instance()->OpenRegularDuty(cfc);

    private static unsafe AddonContentsFinder* Cf() => (AddonContentsFinder*)GameUi.ReadyAddon("ContentsFinder");

    private static unsafe bool SelectRow(int arg)
    {
        GameUi.FireCallback(GameUi.Addon("ContentsFinder"), false, 3, arg);
        return true;
    }

    private static unsafe bool ListLoaded()
    {
        var a = Cf();
        return a != null && a->DutyList != null && a->DutyList->Items.LongCount > 0;
    }

    private static unsafe int SelectedCount()
    {
        var a = Cf();
        if (a == null || a->NumberSelectedTextNode == null)
            return -1;
        var t = GameUi.Text(a->NumberSelectedTextNode); // 已选任务 1/5
        var m = System.Text.RegularExpressions.Regex.Match(t, @"(\d+)\s*/");
        return m.Success ? int.Parse(m.Groups[1].Value) : -1;
    }

    private static unsafe List<string> SelectedTexts()
    {
        var list = new List<string>();
        var a = Cf();
        if (a == null)
            return list;
        foreach (var p in a->SelectedDutyTextNode)
            if (p.Value != null)
                list.Add(GameUi.Text(p.Value));
        return list;
    }

    private static bool SelectedIs(string name) => SelectedTexts().Any(x => x.Contains(name) || (x.Length > 2 && name.Contains(x)));

    private static unsafe bool ClearSelection()
    {
        var a = Cf();
        if (a != null && a->ClearSelectionButton != null)
            GameUi.ClickButton((AtkUnitBase*)a, a->ClearSelectionButton);
        return true;
    }

    /// <summary>副本列表里名字匹配的那一行: 可能的回调参数 (行号 / UIntValues), 依次试</summary>
    private static unsafe (List<int> args, List<object> rows) Candidates(string name)
    {
        var args = new List<int>();
        var rows = new List<object>();
        var a = Cf();
        if (a == null || a->DutyList == null)
            return (args, rows);
        var items = a->DutyList->Items;
        for (var i = 0; i < (int)items.LongCount; i++)
        {
            var it = items[i].Value;
            if (it == null)
                continue;
            var strs = new List<string>();
            for (var k = 0; k < (int)it->StringValues.LongCount; k++)
                strs.Add(GameUi.CString(it->StringValues[k].Value));
            if (!strs.Any(x => x.Contains(name)))
                continue;
            var uints = new List<uint>();
            for (var k = 0; k < (int)it->UIntValues.LongCount; k++)
                uints.Add(it->UIntValues[k]);
            rows.Add(new { index = i, strs, uints });
            foreach (var u in uints.Take(4))
                if (u < 100000 && !args.Contains((int)u))
                    args.Add((int)u);
            if (!args.Contains(i))
                args.Add(i);
        }

        return (args, rows);
    }

    private static unsafe bool SetUnrestricted(bool on)
    {
        FFXIVClientStructs.FFXIV.Client.Game.UI.ContentsFinder.Instance()->IsUnrestrictedParty = on;
        return true;
    }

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

    /// <summary>队长: 打开副本 → (解除限制) → 参加</summary>
    public static async Task<object?> QueueAsync(JsonElement p)
    {
        var steps = new List<string>();
        var (cfc, name) = await F(() => FindCfc(p.Str("name") ?? string.Empty));
        var unrestricted = p.Bool("unrestricted");
        steps.Add($"副本 {name} (#{cfc})");
        await F(() => { Open(cfc); return true; });
        if (!await WaitAddon("ContentsFinder", 5000))
            return new { ok = false, error = "任务搜索器没打开", steps };
        await Task.Delay(800);

        // 打开只会定位高亮, 不会勾选: 在副本列表里找到这一行, 用回调 (3, x) 勾上, 用「已选任务」核对
        var selected = false;
        object? tried = null;
        for (var t = 0; t < 6000; t += 400)
        {
            if (await F(() => ListLoaded()))
                break;
            await Task.Delay(400);
        }

        var cands = await F(() => Candidates(name));
        tried = new { cands.args, cands.rows };
        foreach (var arg in cands.args)
        {
            if (await F(() => SelectedCount()) > 0)
            {
                await F(() => ClearSelection());
                await Task.Delay(400);
            }

            await F(() => SelectRow(arg));
            await Task.Delay(500);
            if (await F(() => SelectedCount()) == 1 && await F(() => SelectedIs(name)))
            {
                selected = true;
                steps.Add($"勾选 (3, {arg})");
                break;
            }
        }

        if (!selected)
            return new { ok = false, error = "勾不上这个副本", steps, tried, selectedText = await F(() => SelectedTexts()) };

        if (unrestricted)
        {
            await F(() => SetUnrestricted(true));
            steps.Add("解除限制 = 开");
        }

        var join = await F(() => PartyFinder.Find("ContentsFinder", t => t.Contains("参加")));
        if (join.id == 0 || !join.enabled)
            return new { ok = false, error = join.id == 0 ? "找不到「参加」按钮" : "「参加」按钮不可用 (没选中副本 / 条件不符?)", steps, nodes = await F(() => PartyFinder.Nodes("ContentsFinder", false)) };
        await F(() => PartyFinder.Click("ContentsFinder", join.id, 0));
        steps.Add($"点「{join.text}」");
        // 可能弹确认框 (解除限制提示 / 「招募队员时无法发送任务参加申请, 是否结束招募」)
        var endedRecruit = false;
        for (var t = 0; t < 2500; t += 250)
        {
            await Task.Delay(250);
            var n = steps.Count;
            if (await F(() => PartyFinder.ClickYes(steps)))
            {
                endedRecruit = steps.Skip(n).Any(x => x.Contains("招募"));
                break;
            }
        }

        // 结束招募后游戏不会自动申请, 再点一次「参加」
        if (endedRecruit)
        {
            await Task.Delay(1500);
            var again = await F(() => PartyFinder.Find("ContentsFinder", t => t.Contains("参加")));
            if (again.id != 0 && again.enabled)
            {
                await F(() => PartyFinder.Click("ContentsFinder", again.id, 0));
                steps.Add("已结束招募, 再点「参加」");
                for (var t = 0; t < 2000; t += 250)
                {
                    await Task.Delay(250);
                    if (await F(() => PartyFinder.ClickYes(steps)))
                        break;
                }
            }
        }

        await Task.Delay(1500);
        var queued = await F(() => QueueState());
        return new { ok = true, steps, name, cfc, queue = queued };
    }

    private static unsafe string QueueState() => FFXIVClientStructs.FFXIV.Client.Game.UI.ContentsFinder.Instance()->QueueInfo.QueueState.ToString();

    private static unsafe bool ConfirmOpen() => GameUi.Addon("ContentsFinderConfirm") != null;

    private static bool InDuty() => Plugin.Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.BoundByDuty]
                                    || Plugin.Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.BoundByDuty56];

    /// <summary>退出副本 (和副本菜单里「退出任务」一样); 不在副本里时取消排队</summary>
    public static unsafe object Leave()
    {
        var cf = FFXIVClientStructs.FFXIV.Client.Game.UI.ContentsFinder.Instance();
        if (Plugin.Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.BoundByDuty])
        {
            if (!FFXIVClientStructs.FFXIV.Client.Game.Event.EventFramework.CanLeaveCurrentContent())
                return new { ok = false, error = "现在不能退本 (战斗中 / 过场中?)" };
            FFXIVClientStructs.FFXIV.Client.Game.Event.EventFramework.LeaveCurrentContent();
            return new { ok = true, action = "退本" };
        }

        if (cf->QueueInfo.QueueState != FFXIVClientStructs.FFXIV.Client.Enums.ContentsFinderQueueState.None)
        {
            GameUi.ChatCommand("/dutyfinder");
            return new { ok = false, error = "在排队, 请在任务搜索器里取消", queue = cf->QueueInfo.QueueState.ToString() };
        }

        return new { ok = true, action = "不在副本里" };
    }

    /// <summary>等「任务确认」(ContentsFinderConfirm) 弹出来点出发</summary>
    public static async Task<object?> CommenceAsync(JsonElement p)
    {
        var sec = Math.Clamp(p.Int("timeoutSec", 120), 5, 900);
        var wasIn = await F(() => InDuty());
        for (var t = 0; t < sec * 1000; t += 300)
        {
            // 确认框可能被别的插件/游戏自动处理掉: 人已经进本也算成功
            if (!wasIn && await F(() => InDuty()))
                return new { ok = true, clicked = (string?)null, entered = true };
            if (await F(() => ConfirmOpen()))
            {
                await Task.Delay(500);
                var b = await F(() => PartyFinder.Find("ContentsFinderConfirm", x => x.Contains("出发") || x.Contains("突入") || x.Contains("确认") || x.Contains("参加")));
                if (b.id == 0)
                    return new { ok = false, error = "任务确认里找不到出发按钮", nodes = await F(() => PartyFinder.Nodes("ContentsFinderConfirm", true)) };
                await F(() => PartyFinder.Click("ContentsFinderConfirm", b.id, 0));
                return new { ok = true, clicked = b.text };
            }

            await Task.Delay(300);
        }

        return new { ok = false, error = $"{sec} 秒内没弹出任务确认" };
    }
}
