using System.Text.Json;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace Aetherlink.Plugin;

/// <summary>
///     自动点「是」: 1) 服务器下发的队长发来的组队邀请; 2) 自己发起动作后预期会弹的确认框 (修理 / 离队 / 登出…)
/// </summary>
internal sealed unsafe class AutoYes : IDisposable
{
    private sealed record Expectation(string Tag, Func<string, bool> Match, DateTime Until);

    private readonly List<Expectation> expectations = [];
    private readonly object            gate         = new();
    private DateTime                   partyUntil   = DateTime.MaxValue;

    public List<string> PartyFrom { get; private set; } = [];

    /// <summary>
    ///     接受谁的修理委托 (repair.serve)
    /// </summary>
    public List<string> RepairFrom  { get; private set; } = [];
    public DateTime     RepairUntil { get; private set; } = DateTime.MinValue;

    public string LastPrompt { get; private set; } = string.Empty;

    /// <summary>切职业后这段时间内「套装里的 xx 没找到, 要用同职业的 yy 替换吗」都点替换 (可能连着弹好几个)</summary>
    public DateTime GearsetUntil { get; set; } = DateTime.MinValue;

    public AutoYes()
    {
        Plugin.AddonLifecycle.RegisterListener(AddonEvent.PostSetup, "SelectYesno", OnYesno);
    }

    public void Dispose() => Plugin.AddonLifecycle.UnregisterListener(AddonEvent.PostSetup, "SelectYesno", OnYesno);

    public void SetPartyAutoAccept(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object)
            return;
        var enabled = data.Bool("enabled");
        var from    = data.Strings("from");
        from.AddRange(Plugin.Instance.Config.ExtraAutoAcceptFrom);
        PartyFrom  = enabled ? from.Distinct().ToList() : [];
        var sec    = data.Int("timeoutSec");
        partyUntil = sec > 0 ? DateTime.UtcNow.AddSeconds(sec) : DateTime.MaxValue;
    }

    public void SetRepairServe(bool enabled, List<string> from, int seconds)
    {
        RepairFrom  = enabled ? from : [];
        RepairUntil = enabled ? DateTime.UtcNow.AddSeconds(Math.Clamp(seconds, 10, 1800)) : DateTime.MinValue;
    }

    public void Expect(string tag, Func<string, bool> match, TimeSpan ttl)
    {
        lock (gate)
        {
            expectations.RemoveAll(e => e.Until < DateTime.UtcNow || e.Tag == tag);
            expectations.Add(new Expectation(tag, match, DateTime.UtcNow + ttl));
        }
    }

    public void Clear(string tag)
    {
        lock (gate)
            expectations.RemoveAll(e => e.Tag == tag);
    }

    private void OnYesno(AddonEvent type, AddonArgs args)
    {
        var addon = (AddonSelectYesno*)args.Addon.Address;
        if (addon == null)
            return;
        var text = GameUi.Text(addon->PromptText);
        LastPrompt = text;

        string? reason = null;

        if (PartyFrom.Count > 0 && DateTime.UtcNow < partyUntil && LooksLikePartyInvite(text))
        {
            var inviter = InfoProxyPartyInvite.Instance()->InviterName.ToString();
            if (PartyFrom.Contains("*") || PartyFrom.Any(n => n.Length > 0 && (inviter.StartsWith(n) || text.Contains(n))))
                reason = $"组队邀请 {inviter}";
        }

        if (reason == null && RepairFrom.Count > 0 && DateTime.UtcNow < RepairUntil && text.Contains("修理"))
        {
            if (RepairFrom.Contains("*") || RepairFrom.Any(n => text.Contains(n)))
                reason = "修理委托";
        }

        if (reason == null && DateTime.UtcNow < GearsetUntil && text.Contains("套装") && text.Contains("替换"))
            reason = "切职业替换装备";

        if (reason == null)
        {
            lock (gate)
            {
                expectations.RemoveAll(e => e.Until < DateTime.UtcNow);
                var hit = expectations.FirstOrDefault(e => e.Match(text));
                if (hit != null)
                {
                    expectations.Remove(hit);
                    reason = hit.Tag;
                }
            }
        }

        if (reason == null)
            return;

        Plugin.Log.Information("[Aetherlink] 自动确认 ({Reason}): {Text}", reason, text);
        _ = Plugin.Instance.Link.EventAsync("auto.yes", new { reason, text });
        ClickYesLater(5);
    }

    private static bool LooksLikePartyInvite(string text) =>
        (text.Contains("邀请") && (text.Contains("小队") || text.Contains("队伍"))) || text.Contains("party", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    ///     有的确认框刚出来时「是」是灰的, 隔几帧再点, 最多重试 10 次
    /// </summary>
    private static void ClickYesLater(int ticks, int attempt = 0)
    {
        Plugin.Framework.RunOnTick(() =>
        {
            var a = GameUi.ReadyAddon("SelectYesno");
            if (a == null)
                return;
            var yes = ((AddonSelectYesno*)a)->YesButton;
            if (yes != null && yes->IsEnabled && GameUi.ClickButton(a, yes))
                return;
            if (attempt < 10)
                ClickYesLater(10, attempt + 1);
            else
                a->FireCallbackInt(0);
        }, delayTicks: ticks);
    }
}
