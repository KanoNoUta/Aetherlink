using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;

namespace Aetherlink.Plugin;

/// <summary>
///     进入游戏: 训练机开的游戏 (环境变量 AETHERLINK_AUTOLOGIN=1) 在标题画面自动点「开始游戏」→ 角色列表选角色 → 确认登录.
///     角色: AETHERLINK_CHARA_ID (ContentId) / AETHERLINK_CHARA_NAME, 都没给就选列表里默认选中的那个.
///     界面回调: 标题 _TitleMenu 回调 1 = 开始游戏; 角色列表 _CharaSelectListMenu 回调 21,序号 = 选角色登录 (之后弹 SelectYesno 由 AutoYes 点是).
///     这两个回调是按社区插件的写法写的, 没实机验证, 运行时开 ui.trace 方便校准.
/// </summary>
internal sealed unsafe class AutoLogin : IDisposable
{
    private static readonly TimeSpan GIVE_UP = TimeSpan.FromMinutes(5);

    private readonly ulong  wantId;
    private readonly string wantName;
    private readonly DateTime started = DateTime.UtcNow;

    private bool     active;
    private DateTime nextAction = DateTime.MinValue;
    private int      titleClicks;
    private int      selectClicks;
    private DateTime listSeenAt = DateTime.MinValue;
    private DateTime titleSeenAt = DateTime.MinValue;

    public string State { get; private set; } = "关闭";

    public AutoLogin() : this(Environment.GetEnvironmentVariable("AETHERLINK_AUTOLOGIN") == "1",
                              Environment.GetEnvironmentVariable("AETHERLINK_CHARA_ID"),
                              Environment.GetEnvironmentVariable("AETHERLINK_CHARA_NAME")) { }

    /// <summary>login.enter: 网页 / 跨区流程让停在标题画面的游戏进游戏</summary>
    /// <param name="waitSeconds">刚有别人点过「开始游戏」(DCTravelerX 切大区) 时先等几秒, 别再点一次</param>
    public AutoLogin(bool enable, string? charaId, string? charaName, int waitSeconds = 0)
    {
        nextAction = DateTime.UtcNow.AddSeconds(waitSeconds);
        active   = enable;
        wantName = (charaName ?? string.Empty).Trim();
        ulong.TryParse(charaId, out wantId);
        if (!active)
            return;
        if (Plugin.ClientState.IsLoggedIn)
        {
            active = false;
            State  = "已在游戏里";
            return;
        }

        State = "等标题画面";
        Plugin.Instance.Trace.Start(300);
        Plugin.Log.Information($"[AutoLogin] 开启, 角色 {(wantName.Length > 0 ? wantName : wantId != 0 ? wantId.ToString() : "默认")}");
        Plugin.Framework.Update += OnUpdate;
    }

    public void Dispose() => Stop(null);

    private void Stop(string? state)
    {
        if (state != null)
            State = state;
        if (!active)
            return;
        active = false;
        Plugin.Framework.Update -= OnUpdate;
        Plugin.Instance.AutoYes.Clear("autologin");
        Plugin.Instance.Trace.Stop();
    }

    private void OnUpdate(IFramework _)
    {
        if (Plugin.ClientState.IsLoggedIn)
        {
            Stop("已进入游戏");
            Plugin.Log.Information("[AutoLogin] 已进入游戏");
            return;
        }

        if (DateTime.UtcNow - started > GIVE_UP)
        {
            Stop("超时, 已停止 (5 分钟没进游戏)");
            Plugin.Log.Warning("[AutoLogin] 5 分钟没进游戏, 停止自动进入");
            return;
        }

        if (DateTime.UtcNow < nextAction)
            return;
        nextAction = DateTime.UtcNow.AddSeconds(1);

        // 有对话框 (登录确认 / 排队 / 错误) 时不动, 交给 AutoYes 或者等它消失
        if (GameUi.ReadyAddon("SelectYesno") != null || GameUi.ReadyAddon("SelectOk") != null)
            return;

        var list = GameUi.ReadyAddon("_CharaSelectListMenu");
        if (list != null)
        {
            if (listSeenAt == DateTime.MinValue)
            {
                listSeenAt = DateTime.UtcNow;
                nextAction = DateTime.UtcNow.AddSeconds(2); // 列表刚出来, 等角色数据加载
                return;
            }

            var (idx, name) = FindCharacter();
            if (idx < 0)
            {
                if (DateTime.UtcNow - listSeenAt > TimeSpan.FromSeconds(15))
                    Stop($"角色列表里没有 {wantName}{(wantId != 0 ? $" ({wantId})" : "")}, 已停止");
                else
                    State = "角色列表加载中";
                return;
            }

            if (selectClicks >= 5)
            {
                Stop("选角色点了 5 次没进去, 已停止 (看 ui.trace 校准)");
                return;
            }

            selectClicks++;
            State = $"选角色 {name} (第 {selectClicks} 次)";
            Plugin.Log.Information($"[AutoLogin] 选角色 #{idx} {name}");
            Plugin.Instance.AutoYes.Expect("autologin", t => (name.Length > 0 && t.Contains(name)) || t.Contains("登录") || t.Contains("登入"), TimeSpan.FromSeconds(30));
            // 跟 ECommons 的 _CharaSelectListMenu.Character.Login() 一样: 先回调 21 悬停, 再模拟左键点角色条目
            // (ReceiveEvent 类型 9, 参数 5+序号). 只回调 21 只是把光标移过去, 不会登录.
            GameUi.FireCallback(list, true, 21, idx);
            ClickCharacter(list, idx);
            nextAction = DateTime.UtcNow.AddSeconds(6);
            return;
        }

        var title = GameUi.ReadyAddon("_TitleMenu");
        if (title == null)
        {
            titleSeenAt = DateTime.MinValue;
            if (titleClicks > 0)
                State = $"已点开始游戏, 等角色列表 ({(int)(DateTime.UtcNow - started).TotalSeconds}s)";
            return;
        }

        // 菜单刚出来还不能点 (实测出来 0.1 秒就点会把菜单弄没), 先等 2 秒
        if (titleSeenAt == DateTime.MinValue)
        {
            titleSeenAt = DateTime.UtcNow;
            State       = "等标题菜单可以操作";
            nextAction  = DateTime.UtcNow.AddSeconds(2);
            return;
        }

        {
            if (titleClicks >= 5)
            {
                Stop("「开始游戏」点了 5 次没反应, 已停止 (看 ui.trace 校准)");
                return;
            }

            titleClicks++;
            State = $"标题画面: 开始游戏 (第 {titleClicks} 次)";
            Plugin.Log.Information("[AutoLogin] 标题画面 → 开始游戏");
            // 跟 DCTravelerX 一样点「开始游戏」按钮 (按钮 id 4) 的事件; 以前用 FireCallback(close=true) 会把菜单关掉
            if (!GameUi.ClickButton(title, title->GetComponentButtonById(4)))
                Plugin.Log.Warning("[AutoLogin] 「开始游戏」按钮还不能点");
            nextAction = DateTime.UtcNow.AddSeconds(8);
        }
    }

    private static void ClickCharacter(FFXIVClientStructs.FFXIV.Component.GUI.AtkUnitBase* list, int idx)
    {
        var p   = 5 + idx;
        var evt = new FFXIVClientStructs.FFXIV.Component.GUI.AtkEvent
        {
            Listener = (FFXIVClientStructs.FFXIV.Component.GUI.AtkEventListener*)list,
            Target   = &FFXIVClientStructs.FFXIV.Component.GUI.AtkStage.Instance()->AtkEventTarget,
        };
        evt.State.StateFlags = (FFXIVClientStructs.FFXIV.Component.GUI.AtkEventStateFlags)p;
        var data = new FFXIVClientStructs.FFXIV.Component.GUI.AtkEventData(); // 第 6 字节 = 0 左键
        list->ReceiveEvent((FFXIVClientStructs.FFXIV.Component.GUI.AtkEventType)9, p, &evt, &data);
    }

    /// <summary>界面列表的顺序 = CharaSelectCharacterList.CharacterMapping 的顺序; 名字从 AgentLobby 的角色条目里查.</summary>
    /// <summary>序号 = AgentLobby.LobbyData.CharaSelectEntries 的顺序 (ECommons 的 Characters[i] 也是这个顺序)</summary>
    private (int Index, string Name) FindCharacter()
    {
        var agent = AgentLobby.Instance();
        if (agent == null)
            return (-1, string.Empty);

        var list = new List<(ulong Id, string Name)>();
        foreach (var p in agent->LobbyData.CharaSelectEntries)
        {
            var e = p.Value;
            if (e == null || e->ContentId == 0)
                break;
            list.Add((e->ContentId, e->NameString));
        }

        if (list.Count == 0)
            return (-1, string.Empty);

        for (var i = 0; i < list.Count; i++)
            if ((wantId != 0 && list[i].Id == wantId) || (wantName.Length > 0 && list[i].Name == wantName))
                return (i, list[i].Name);

        if (wantId != 0 || wantName.Length > 0)
            return (-1, string.Empty);
        return (0, list[0].Name);
    }
}
