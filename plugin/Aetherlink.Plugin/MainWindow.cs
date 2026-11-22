using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace Aetherlink.Plugin;

internal sealed class MainWindow : Window
{
    private readonly Plugin plugin;
    private string url;
    private string token;

    public MainWindow(Plugin plugin) : base("Aetherlink##main")
    {
        this.plugin   = plugin;
        url           = plugin.Config.ServerUrl;
        token         = plugin.Config.Token;
        Size          = new Vector2(460, 300);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public override void Draw()
    {
        var link = plugin.Link;
        ImGui.TextColored(link.Connected ? new Vector4(0.3f, 0.85f, 0.5f, 1) : new Vector4(0.95f, 0.35f, 0.35f, 1),
                          link.Connected ? $"已连接 {link.ServerUrl}" : $"未连接 {link.LastError}");
        ImGui.Text($"来源: {(link.FromEnvironment ? "Aetherlink.Agent 启动 (环境变量)" : "手动配置")}  会话: {link.ClientKey}");
        ImGui.Text($"自动接受组队: {(plugin.AutoYes.PartyFrom.Count == 0 ? "关" : string.Join(", ", plugin.AutoYes.PartyFrom))}");
        ImGui.Separator();

        if (!link.FromEnvironment)
        {
            ImGui.InputText("服务器地址", ref url, 256);
            ImGui.InputText("Token", ref token, 512, ImGuiInputTextFlags.Password);
            if (ImGui.Button("保存并连接"))
            {
                plugin.Config.ServerUrl = url.Trim();
                plugin.Config.Token     = token.Trim();
                plugin.SaveConfig();
                link.Reconnect();
            }

            ImGui.SameLine();
        }

        if (ImGui.Button("重连"))
            link.Reconnect();
        ImGui.SameLine();
        if (ImGui.Button("立即上报状态"))
            link.RequestStatusPush(true);

        ImGui.Separator();
        var st = plugin.Link.LastStatus;
        if (st != null)
        {
            ImGui.TextWrapped($"{st.GetValueOrDefault("name")} @ {st.GetValueOrDefault("currentWorld")} ({st.GetValueOrDefault("dataCenter")})  " +
                              $"{st.GetValueOrDefault("jobName")} Lv{st.GetValueOrDefault("level")}  装等 {st.GetValueOrDefault("itemLevel")}  " +
                              $"最低耐久 {st.GetValueOrDefault("minCondition")}%");
        }
    }
}
