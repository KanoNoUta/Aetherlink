using Dalamud.Configuration;

namespace Aetherlink.Plugin;

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    /// <summary>
    ///     手动连接用. 由 Aetherlink.Agent 启动的游戏会通过环境变量自动带上地址和 token, 这里留空即可.
    /// </summary>
    public string ServerUrl { get; set; } = string.Empty;

    public string Token { get; set; } = string.Empty;

    public bool AutoConnect { get; set; } = true;

    /// <summary>
    ///     自动接受组队邀请的人 (服务器下发的队长名单之外, 手动加的)
    /// </summary>
    public List<string> ExtraAutoAcceptFrom { get; set; } = [];
}
