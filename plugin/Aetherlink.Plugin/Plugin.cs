using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace Aetherlink.Plugin;

public sealed class Plugin : IDalamudPlugin
{
    public const string Version = "0.1.0";
    private const string COMMAND = "/aetherlink";

    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static IFramework             Framework       { get; private set; } = null!;
    [PluginService] internal static IClientState           ClientState     { get; private set; } = null!;
    [PluginService] internal static IObjectTable           Objects         { get; private set; } = null!;
    [PluginService] internal static IPlayerState           PlayerState     { get; private set; } = null!;
    [PluginService] internal static IDataManager           Data            { get; private set; } = null!;
    [PluginService] internal static IGameInventory         Inventory       { get; private set; } = null!;
    [PluginService] internal static IAddonLifecycle        AddonLifecycle  { get; private set; } = null!;
    [PluginService] internal static ICommandManager        Commands        { get; private set; } = null!;
    [PluginService] internal static IChatGui               Chat            { get; private set; } = null!;
    [PluginService] internal static IPluginLog             Log             { get; private set; } = null!;
    [PluginService] internal static IPartyList             Party           { get; private set; } = null!;
    [PluginService] internal static ICondition             Condition       { get; private set; } = null!;
    [PluginService] internal static IGameGui               GameGui         { get; private set; } = null!;
    [PluginService] internal static ITargetManager         Targets         { get; private set; } = null!;
    [PluginService] internal static IGameConfig            GameConfig      { get; private set; } = null!;

    internal static Plugin Instance { get; private set; } = null!;

    internal Configuration Config  { get; }
    internal Link          Link    { get; }
    internal AutoYes       AutoYes { get; }
    internal AddonTrace    Trace   { get; }
    internal AutoLogin     AutoLogin { get; set; }

    private readonly WindowSystem windows = new("Aetherlink");
    private readonly MainWindow   mainWindow;

    public Plugin()
    {
        Instance = this;
        Config   = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        AutoYes  = new AutoYes();
        Trace    = new AddonTrace();
        Link     = new Link(this);
        AutoLogin = new AutoLogin();

        mainWindow = new MainWindow(this);
        windows.AddWindow(mainWindow);
        PluginInterface.UiBuilder.Draw         += windows.Draw;
        PluginInterface.UiBuilder.OpenMainUi   += mainWindow.Toggle;
        PluginInterface.UiBuilder.OpenConfigUi += mainWindow.Toggle;

        Commands.AddHandler(COMMAND, new CommandInfo(OnCommand)
        {
            HelpMessage = "打开 Aetherlink 窗口; /aetherlink reconnect 重连; /aetherlink status 打印状态"
        });

        Link.Start();
    }

    public void Dispose()
    {
        Commands.RemoveHandler(COMMAND);
        PluginInterface.UiBuilder.Draw         -= windows.Draw;
        PluginInterface.UiBuilder.OpenMainUi   -= mainWindow.Toggle;
        PluginInterface.UiBuilder.OpenConfigUi -= mainWindow.Toggle;
        windows.RemoveAllWindows();
        AutoLogin.Dispose();
        Link.Dispose();
        AutoYes.Dispose();
        Trace.Dispose();
    }

    internal void SaveConfig() => PluginInterface.SavePluginConfig(Config);

    private void OnCommand(string command, string args)
    {
        switch (args.Trim())
        {
            case "reconnect":
                Link.Reconnect();
                Chat.Print("[Aetherlink] 重连中");
                break;
            case "status":
                var st = StatusCollector.Collect();
                Chat.Print($"[Aetherlink] {(Link.Connected ? "已连接" : "未连接")} {st.GetValueOrDefault("name")} " +
                           $"{st.GetValueOrDefault("job")}{st.GetValueOrDefault("level")} 装等 {st.GetValueOrDefault("itemLevel")} 耐久 {st.GetValueOrDefault("minCondition")}%");
                break;
            default:
                mainWindow.Toggle();
                break;
        }
    }
}
