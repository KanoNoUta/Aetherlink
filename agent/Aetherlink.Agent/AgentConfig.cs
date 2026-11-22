using System.Text.Json;

namespace Aetherlink.Agent;

/// <summary>
///     本机 agent.json: 只放服务器地址和 token, 其余设置都由网页下发.
/// </summary>
public sealed class AgentConfig
{
    public string ServerUrl   { get; set; } = string.Empty;
    public string Token       { get; set; } = string.Empty;

    /// <summary>
    ///     XIVLauncherCN 的数据目录, 留空 = %APPDATA%\XIVLauncherCN (和登录器共用 Dalamud / 插件 / 配置)
    /// </summary>
    public string? RoamingPath { get; set; }

    public static AgentConfig Load(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"找不到 {path}, 在网页「训练机」里新建一台, 把 agent.json 放到程序目录");

        var cfg = JsonSerializer.Deserialize<AgentConfig>(File.ReadAllText(path), Json.Options)
                  ?? throw new InvalidDataException("agent.json 格式错误");
        if (string.IsNullOrWhiteSpace(cfg.ServerUrl) || string.IsNullOrWhiteSpace(cfg.Token))
            throw new InvalidDataException("agent.json 缺少 serverUrl 或 token");
        cfg.ServerUrl = cfg.ServerUrl.TrimEnd('/');
        return cfg;
    }

    public Uri WebSocketUri(string path)
    {
        var u = new UriBuilder(ServerUrl);
        u.Scheme = u.Scheme == "http" ? "ws" : "wss";
        if (u.Port is 80 or 443 or -1)
            u.Port = -1;
        u.Path = path;
        return u.Uri;
    }
}

/// <summary>
///     网页「训练机」里改的设置 (welcome / settings 消息下发)
/// </summary>
public sealed class AgentSettings
{
    public string GamePath                { get; set; } = string.Empty;
    public bool   EnableDalamud           { get; set; } = true;
    public string DalamudLoadMethod       { get; set; } = "EntryPoint";
    public int    DalamudInjectionDelayMs { get; set; }
    public int    MaxClients              { get; set; } = 8;
    public bool   EncryptArguments        { get; set; } = true;
    public string AdditionalLaunchArgs    { get; set; } = string.Empty;
    public bool   AutoScanRoles           { get; set; } = true;
    public bool   UnlockMultiInstance     { get; set; } = true;
    public bool   AutoEnterGame           { get; set; } = true;
    /// <summary>Aetherlink 插件 dll 路径, 留空 = 训练机目录旁边的 ..\plugin\Aetherlink\Aetherlink.dll</summary>
    public string PluginPath              { get; set; } = string.Empty;

    public static AgentSettings From(JsonElement e)
    {
        if (!e.IsObject())
            return new AgentSettings();
        return e.Deserialize<AgentSettings>(Json.Options) ?? new AgentSettings();
    }
}
