using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Serilog;
using XIVLauncher.Common;
using XIVLauncher.Common.Constant;
using XIVLauncher.Common.Game;
using XIVLauncher.Common.Util;
using XIVLauncher.Dalamud;
using XIVLauncher.DCTravel;
using XIVLauncher.Login.Channels;
using XIVLauncher.Login.Models;

namespace Aetherlink.Agent;

public sealed class GameInstance
{
    public required long    AccountId    { get; init; }
    public required string  Label        { get; init; }
    public required Process Process      { get; init; }
    public int              Pid          => Process.Id;
    public bool             Dalamud      { get; init; }
    public int              DcTravelPort { get; init; }
    public string           AreaName     { get; set; } = string.Empty;
    public DateTimeOffset   StartedAt    { get; } = DateTimeOffset.Now;
}

public sealed partial class AgentHost
{
    private readonly SemaphoreSlim launchLock = new(1, 1);

    private object[] GamesSnapshot() =>
        games.Values.Select(g => (object)new
        {
            accountId = g.AccountId, label = g.Label, pid = g.Pid, dalamud = g.Dalamud, dcTravelPort = g.DcTravelPort,
            areaName = g.AreaName, startedAt = g.StartedAt.ToUnixTimeSeconds()
        }).ToArray();

    /// <summary>
    ///     account.launch: 已经「仅登录」过的账号直接上号 (用保存的 TGT 现换 session ticket)
    /// </summary>
    private async Task<object?> LaunchExistingAsync(JsonElement p)
    {
        var aid = p.Long("accountId");
        if (!sessions.TryGetValue(aid, out var s) || !s.HasTicket)
            throw new InvalidOperationException("这个账号还没在这台训练机登录");
        // 网页上改过大区的话以网页为准
        if (!string.IsNullOrEmpty(p.Str("areaId")) || !string.IsNullOrEmpty(p.Str("areaName")))
        {
            s.AreaId   = p.Str("areaId") ?? string.Empty;
            s.AreaName = p.Str("areaName") ?? string.Empty;
        }
        if (p.Str("charaId") is { } cid)
        {
            s.CharaId   = cid;
            s.CharaName = p.Str("charaName") ?? string.Empty;
        }
        var g = await LaunchAsync(s, CancellationToken.None).ConfigureAwait(false);
        return new { pid = g.Pid };
    }

    private async Task<GameInstance> LaunchAsync(AccountSession s, CancellationToken ct)
    {
        await launchLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var running = games.Values.Count(g => !g.Process.HasExited);
            if (running >= Math.Max(1, settings.MaxClients))
                throw new InvalidOperationException($"这台训练机已经开了 {running} 个游戏 (上限 {settings.MaxClients})");

            var gamePath = ResolveGamePath(s.LoginType == LoginType.WeGame);
            await RefreshAreasAsync().ConfigureAwait(false);
            var area = ResolveArea(s);
            s.AreaId   = area.AreaID;
            s.AreaName = area.AreaName;

            // session ticket 单次有效, 每次启动都用 TGT 现换; 走账号绑定的机器码 + 代理
            var ctx       = new LoginChannelContext(s.Device, s.Proxy);
            var sessionId = await ctx.GetSessionIdAsync(s.Tgt, s.Guid).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            DalamudSession? dalamudSession = null;
            var dalamudOk = false;
            if (settings.EnableDalamud && s.EnableDalamud)
            {
                try
                {
                    var svc = EnsureDalamudService();
                    svc.EnsureCompatibility();
                    dalamudSession = svc.CreateLauncher
                    (
                        gamePath,
                        new DalamudLaunchOptions(ParseLoadMethod(settings.DalamudLoadMethod), settings.DalamudInjectionDelayMs, false, false, false)
                    );
                    svc.RunUpdater();
                    var state = await Task.Run(() => dalamudSession.EnsureReady(gamePath), ct).ConfigureAwait(false);
                    dalamudOk = state == DalamudSession.DalamudInstallState.Ok;
                }
                catch (Exception ex)
                {
                    await LogAsync("warn", $"{s.Label}: Dalamud 准备失败, 不带插件启动 ({ex.Message})").ConfigureAwait(false);
                }
            }

            // 插件: 确保 Aetherlink 在卫月的开发插件列表里 (不然游戏里根本不加载)
            if (dalamudOk)
                DevPlugin.Ensure(Paths.RoamingPath, settings.PluginPath);

            var dcPort = 0;
            if (dalamudOk)
                dcPort = await EnsureDcListenerAsync(s).ConfigureAwait(false);

            var pluginEnv = new Dictionary<string, string>
            {
                ["AETHERLINK_URL"]     = s.ServerUrl,
                ["AETHERLINK_TOKEN"]   = s.ClientToken,
                ["AETHERLINK_ACCOUNT"] = s.AccountId.ToString(),
                ["AETHERLINK_LABEL"]   = s.Label,
                // 进入游戏: 插件在标题画面自动开始 → 选角色 → 登录
                ["AETHERLINK_AUTOLOGIN"]  = settings.AutoEnterGame ? "1" : "0",
                ["AETHERLINK_CHARA_ID"]   = s.CharaId,
                ["AETHERLINK_CHARA_NAME"] = s.CharaName
            };
            var runtime = dalamudOk ? EnsureDalamudService().Updater.Runtime : null;

            Process? StartGame(GameStartRequest request)
            {
                foreach (var (k, v) in pluginEnv)
                    request.Environment[k] = v;

                if (dalamudOk && dalamudSession != null && runtime != null)
                {
                    request.Environment["__COMPAT_LAYER"] = "RunAsInvoker " + (request.DpiAwareness == DPIAwareness.Unaware ? "DPIUnaware" : "HighDPIAware");
                    if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DALAMUD_RUNTIME")))
                        request.Environment["DALAMUD_RUNTIME"] = runtime.FullName;
                    if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DOTNET_ROOT")))
                        request.Environment["DOTNET_ROOT"] = runtime.FullName;
                    if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DOTNET_MULTILEVEL_LOOKUP")))
                        request.Environment["DOTNET_MULTILEVEL_LOOKUP"] = "0";
                    return dalamudSession.LaunchGame(new FileInfo(request.ExePath), request.Arguments, request.Environment);
                }

                return NativeAclFix.LaunchGame
                (
                    request.WorkingDirectory,
                    request.ExePath,
                    request.Arguments,
                    request.Environment,
                    request.DpiAwareness,
                    process => new GameArgumentInterop.Fixer(process).Fix()
                );
            }

            // 多开: 先把已经开着的游戏的多开互斥体关掉, 不然第三个号起不来
            if (settings.UnlockMultiInstance)
            {
                var n = MultiInstance.UnlockAll();
                if (n > 0)
                    Log.Information("[Game] 开 {Label} 前解除了 {Count} 个多开互斥体", s.Label, n);
            }

            var areasInfo = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(areas)));
            var launched = new Launcher().LaunchGame
            (
                StartGame,
                sessionId,
                s.SndaId,
                dcPort,
                area.AreaID,
                area.AreaLobby,
                area.AreaGM,
                area.AreaConfigUpload,
                areasInfo,
                settings.AdditionalLaunchArgs ?? string.Empty,
                gamePath,
                settings.EncryptArguments,
                DPIAwareness.Aware
            ) ?? throw new InvalidOperationException("游戏进程为空");

            var game = new GameInstance
            {
                AccountId = s.AccountId, Label = s.Label, Process = launched.UnderlyingProcess, Dalamud = dalamudOk,
                DcTravelPort = dcPort, AreaName = area.AreaName
            };
            games[game.Pid] = game;
            _ = MonitorAsync(game, s);
            if (settings.UnlockMultiInstance)
                MultiInstance.UnlockLater(game.Pid);

            await link.EventAsync("game.started", new
            {
                accountId = s.AccountId, pid = game.Pid, label = s.Label, dalamud = dalamudOk, dcTravelPort = dcPort,
                areaName = area.AreaName, startedAt = game.StartedAt.ToUnixTimeSeconds()
            }).ConfigureAwait(false);
            Log.Information("[Game] {Label} 已启动 PID {Pid} 大区 {Area} Dalamud={Dalamud}", s.Label, game.Pid, area.AreaName, dalamudOk);
            return game;
        }
        finally
        {
            launchLock.Release();
        }
    }

    private async Task MonitorAsync(GameInstance game, AccountSession s)
    {
        int? code = null;
        try
        {
            await game.Process.WaitForExitAsync().ConfigureAwait(false);
            code = game.Process.ExitCode;
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "[Game] 等待退出失败");
        }

        games.TryRemove(game.Pid, out _);
        if (!games.Values.Any(g => g.AccountId == s.AccountId))
            s.StopListener();
        await link.EventAsync("game.exited", new { accountId = game.AccountId, pid = game.Pid, exitCode = code }).ConfigureAwait(false);
        Log.Information("[Game] {Label} PID {Pid} 退出 code={Code}", game.Label, game.Pid, code);
    }

    private object KillGames(long accountId, int pid, IEnumerable<int>? extraPids = null)
    {
        var killed = new List<int>();
        var notFound = new List<int>();
        foreach (var g in games.Values.Where(g => (pid != 0 && g.Pid == pid) || (pid == 0 && g.AccountId == accountId)))
        {
            try
            {
                g.Process.Kill(true);
                killed.Add(g.Pid);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[Game] 结束 PID {Pid} 失败", g.Pid);
            }
        }

        // 训练机重启过 / 不是这台训练机拉起的游戏不在 games 里: 按插件上报的 PID 关 (只关 ffxiv 进程)
        var more = (extraPids ?? Enumerable.Empty<int>()).ToList();
        if (pid != 0)
            more.Add(pid);
        foreach (var x in more.Where(x => x > 0 && !killed.Contains(x)).Distinct())
        {
            try
            {
                using var proc = Process.GetProcessById(x);
                if (!proc.ProcessName.StartsWith("ffxiv", StringComparison.OrdinalIgnoreCase))
                {
                    notFound.Add(x);
                    continue;
                }

                proc.Kill(true);
                killed.Add(x);
                games.TryRemove(x, out _);
            }
            catch (ArgumentException)
            {
                notFound.Add(x); // 进程已经没了
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[Game] 结束 PID {Pid} 失败", x);
            }
        }

        return new { killed, notFound };
    }

    private DirectoryInfo ResolveGamePath(bool weGame)
    {
        if (!string.IsNullOrWhiteSpace(settings.GamePath))
        {
            var dir = new DirectoryInfo(Environment.ExpandEnvironmentVariables(settings.GamePath));
            if (!File.Exists(Path.Combine(dir.FullName, "game", "ffxiv_dx11.exe")))
                throw new InvalidOperationException($"游戏目录无效: {dir.FullName} (要选包含 game\\ffxiv_dx11.exe 的那一层)");
            return dir;
        }

        // 读登录器自己的设置 launcherConfigV3.json
        var cfgPath = Paths.GetConfigPath();
        if (File.Exists(cfgPath))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(cfgPath));
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (!string.Equals(prop.Name, weGame ? "WeGamePath" : "GamePath", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (prop.Value.ValueKind == JsonValueKind.String && prop.Value.GetString() is { Length: > 0 } path)
                {
                    var dir = new DirectoryInfo(path);
                    if (File.Exists(Path.Combine(dir.FullName, "game", "ffxiv_dx11.exe")))
                        return dir;
                }
            }
        }

        throw new InvalidOperationException("找不到游戏目录: 在网页「训练机」设置里填游戏目录, 或先用 XIVLauncherCN 设置一次");
    }

    private LoginArea ResolveArea(AccountSession s)
    {
        if (areas.Length == 0)
            throw new InvalidOperationException("读取不到大区列表 (ff.dorado.sdo.com)");
        var area = areas.FirstOrDefault(a => a.AreaID == s.AreaId && !string.IsNullOrEmpty(s.AreaId))
                   ?? areas.FirstOrDefault(a => a.AreaName == s.AreaName && !string.IsNullOrEmpty(s.AreaName));
        return area ?? throw new InvalidOperationException(string.IsNullOrEmpty(s.AreaName + s.AreaId)
                   ? "账号还没设大区: 在网页账号「编辑」里选大区, 再点「直接启动」"
                   : $"大区不存在: {s.AreaName}{s.AreaId}");
    }

    private static DalamudLoadMethod ParseLoadMethod(string? s) =>
        Enum.TryParse<DalamudLoadMethod>(s, true, out var m) ? m : DalamudLoadMethod.EntryPoint;

    /// <summary>
    ///     游戏内超域旅行 (XL.DcTraveler 端口): 每个账号一个监听, 走账号自己的代理.
    /// </summary>
    private async Task<int> EnsureDcListenerAsync(AccountSession s)
    {
        if (s.Listener != null && s.ListenerPort != 0)
            return s.ListenerPort;
        try
        {
            var client = await GetDcClientAsync(s, init: false).ConfigureAwait(false);
            var port   = APIHelper.GetAvailablePort();
            var listener = new DCTravelListener(client, port, false);
            _ = listener.StartAsync();
            s.Listener     = listener;
            s.ListenerPort = port;
            _ = Task.Run(async () =>
            {
                try
                {
                    await GetDcClientAsync(s, init: true).ConfigureAwait(false);
                    _ = client.KeepCookieAlive();
                }
                catch (Exception ex)
                {
                    Log.Warning("[DCTravel] {Label} 初始化失败 (游戏内跨区会报错): {Message}", s.Label, ex.Message);
                }
            });
            return port;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[DCTravel] {Label} 监听启动失败", s.Label);
            return 0;
        }
    }
}
