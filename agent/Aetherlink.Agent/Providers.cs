using System.Text.Json;
using Serilog;
using XIVLauncher.Common;
using XIVLauncher.Dalamud;

namespace Aetherlink.Agent;

internal sealed class GameVersionProvider : IDalamudGameVersionProvider
{
    public string GetVersion(DirectoryInfo gamePath, bool isBck = false) =>
        Repository.Ffxiv.GetVer(gamePath, isBck);
}

internal sealed class TroubleshootingProvider : IDalamudTroubleshootingProvider
{
    public string GetTroubleshootingJson(DirectoryInfo? gamePath) =>
        JsonSerializer.Serialize(new
        {
            Launcher = "Aetherlink.Agent " + AgentHost.Version,
            GamePath = gamePath?.FullName,
            GameVersion = gamePath == null ? null : SafeVer(gamePath)
        });

    private static string? SafeVer(DirectoryInfo gamePath)
    {
        try
        {
            return Repository.Ffxiv.GetVer(gamePath);
        }
        catch
        {
            return null;
        }
    }
}

internal sealed class LogProgressSink : IDalamudProgressSink
{
    private DateTime lastReport = DateTime.MinValue;

    public void ShowLoading() => Log.Information("[Dalamud] 准备中…");

    public void HideLoading() { }

    public void SetLoadingMessage(string message) => Log.Information("[Dalamud] {Message}", message);

    public void ReportLoadingProgress(long? size, long downloaded, double? progress)
    {
        if (DateTime.UtcNow - lastReport < TimeSpan.FromSeconds(3))
            return;
        lastReport = DateTime.UtcNow;
        Log.Information("[Dalamud] 下载 {Downloaded}/{Size} ({Progress:P0})", downloaded, size, progress ?? 0);
    }
}
