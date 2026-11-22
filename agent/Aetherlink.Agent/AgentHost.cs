using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using Serilog;
using XIVLauncher.Common.Constant;
using XIVLauncher.Dalamud;
using XIVLauncher.DCTravel;
using XIVLauncher.Login.Exceptions;
using XIVLauncher.Login.Models;

namespace Aetherlink.Agent;

public sealed partial class AgentHost
{
    public const string Version = "0.1.0";

    private readonly AgentConfig                                  config;
    private readonly ServerLink                                   link    = new();
    private readonly PromptBroker                                 prompts = new();
    private readonly ConcurrentDictionary<long, AccountSession>   sessions = new();
    private readonly ConcurrentDictionary<string, LoginJob>       jobs    = new();
    private readonly ConcurrentDictionary<int, GameInstance>      games   = new();

    private AgentSettings  settings = new();
    private DalamudService? dalamud;
    private LoginArea[]    areas = [];
    private DateTime       areasAt = DateTime.MinValue;

    public AgentHost(AgentConfig config)
    {
        this.config = config;
        if (!string.IsNullOrWhiteSpace(config.RoamingPath))
            Paths.OverrideRoamingPath(config.RoamingPath);
    }

    public async Task RunAsync(CancellationToken ct)
    {
        _ = Task.Run(() => RefreshAreasAsync(force: true), ct);
        _ = Task.Run(() => StatsLoopAsync(ct), ct);
        var backoff = TimeSpan.FromSeconds(2);

        while (!ct.IsCancellationRequested)
        {
            var uri = config.WebSocketUri("/ws/agent");
            try
            {
                using var ws = new ClientWebSocket();
                ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
                ws.Options.SetRequestHeader("User-Agent", $"Aetherlink.Agent/{Version}");
                Log.Information("[Link] 连接 {Uri}", uri);
                using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    connectCts.CancelAfter(TimeSpan.FromSeconds(20));
                    await ws.ConnectAsync(uri, connectCts.Token).ConfigureAwait(false);
                }

                link.Attach(ws);
                await link.SendAsync(await BuildHelloAsync().ConfigureAwait(false)).ConfigureAwait(false);
                backoff = TimeSpan.FromSeconds(2);
                await ReceiveLoopAsync(ws, ct).ConfigureAwait(false);
                Log.Warning("[Link] 服务器关闭连接 ({Status} {Desc})", ws.CloseStatus, ws.CloseStatusDescription);
                if (ws.CloseStatus == (WebSocketCloseStatus)4001)
                    backoff = TimeSpan.FromSeconds(60);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.Warning("[Link] 连接失败: {Message}", ex.Message);
            }
            finally
            {
                link.Detach();
            }

            try
            {
                await Task.Delay(backoff, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            backoff = TimeSpan.FromSeconds(Math.Min(30, backoff.TotalSeconds * 2));
        }

        prompts.CancelAll();
        foreach (var job in jobs.Values)
            job.Cts.Cancel();
    }

    private async Task<object> BuildHelloAsync()
    {
        await RefreshAreasAsync().ConfigureAwait(false);
        return new Dictionary<string, object?>
        {
            ["type"]    = "hello",
            ["token"]   = config.Token,
            ["machine"] = Environment.MachineName,
            ["version"] = Version,
            ["os"]      = Environment.OSVersion.VersionString,
            ["games"]   = GamesSnapshot(),
            ["areas"]   = areas.Select(a => new Dictionary<string, string> { ["AreaID"] = a.AreaID, ["AreaName"] = a.AreaName }).ToArray()
        };
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            var text = await ServerLink.ReceiveTextAsync(ws, ct).ConfigureAwait(false);
            if (text == null)
                return;

            JsonElement msg;
            try
            {
                using var doc = JsonDocument.Parse(text);
                msg = doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                continue;
            }

            switch (msg.Str("type"))
            {
                case "welcome":
                    settings = AgentSettings.From(msg.Obj("settings"));
                    Log.Information("[Link] 已上线: 训练机 #{Id} {Name}", msg.Str("agentId"), msg.Str("name"));
                    await link.FlushOutboxAsync().ConfigureAwait(false);
                    await link.EventAsync("games", new { games = GamesSnapshot() }).ConfigureAwait(false);
                    break;

                case "settings":
                    settings = AgentSettings.From(msg.Obj("settings"));
                    Log.Information("[Link] 设置已更新");
                    break;

                case "req":
                    _ = Task.Run(() => HandleRequestAsync(msg), CancellationToken.None);
                    break;

                case "prompt.answer":
                    var pid = msg.Str("promptId") ?? string.Empty;
                    string? value = msg.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                    if (!prompts.Answer(pid, value, msg.Str("action")))
                        Log.Debug("[Prompt] {Id} 已失效", pid);
                    break;

                case "error":
                    Log.Error("[Link] 服务器拒绝: {Error}", msg.Str("error"));
                    break;
            }
        }
    }

    private async Task HandleRequestAsync(JsonElement msg)
    {
        var id     = msg.Str("id") ?? string.Empty;
        var method = msg.Str("method") ?? string.Empty;
        var p      = msg.Obj("params");
        try
        {
            var result = await DispatchAsync(method, p).ConfigureAwait(false);
            await link.RespondAsync(id, result).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[RPC] {Method} 失败", method);
            await link.RespondErrorAsync(id, Describe(ex)).ConfigureAwait(false);
        }
    }

    private Task<object?> DispatchAsync(string method, JsonElement p) =>
        method switch
        {
            "agent.info"        => Task.FromResult<object?>(new { machine = Environment.MachineName, version = Version, games = GamesSnapshot(), sessions = SessionsSnapshot(), settings }),
            "account.login"     => Task.FromResult<object?>(StartLogin(p)),
            "account.launch"    => LaunchExistingAsync(p),
            "account.roles"     => ScanRolesAsync(p),
            "account.logout"    => Task.FromResult<object?>(DropSession(p.Long("accountId"))),
            "game.screenshot"   => Task.Run(() => (object?)Screenshot(p)),
            "game.kill"         => Task.FromResult<object?>(KillGames(p.Long("accountId"), p.Int("pid"), p.TryGetProperty("pids", out var ps) && ps.ValueKind == JsonValueKind.Array ? ps.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Number).Select(x => x.GetInt32()).ToList() : null)),
            "job.cancel"        => Task.FromResult<object?>(CancelJob(p.Str("jobId") ?? string.Empty)),
            "proxy.test"        => Box(ProxyTester.TestAsync(p.Str("url") ?? string.Empty)),
            "dalamud.update"    => Task.FromResult<object?>(RunDalamudUpdater()),
            "dctravel.sources"  => DcAsync(p, async (c, _) => await c.QueryGroupListTravelSource().ConfigureAwait(false)),
            "dctravel.targets"  => DcAsync(p, async (c, q) => await c.QueryGroupListTravelTarget(q.Int("areaId"), q.Int("groupId")).ConfigureAwait(false)),
            "dctravel.roles"    => DcAsync(p, async (c, q) => await c.QueryRoleList(q.Int("areaId"), q.Int("groupId")).ConfigureAwait(false)),
            "dctravel.queue"    => DcAsync(p, async (c, q) => new { minutes = await c.QueryTravelQueueTime(q.Int("areaId"), q.Int("groupId")).ConfigureAwait(false) }),
            "dctravel.status"   => DcAsync(p, DcStatusAsync),
            "dctravel.orders"   => DcAsync(p, DcOrdersAsync),
            "dctravel.order"    => DcAsync(p, DcOrderAsync),
            "dctravel.back"     => DcAsync(p, DcBackAsync),
            "dctravel.confirm"  => DcAsync(p, async (c, q) =>
            {
                await c.MigrationConfirmOrder(q.Str("orderId") ?? string.Empty, q.Bool("confirmed", true)).ConfigureAwait(false);
                return new { ok = true };
            }),
            _ => throw new InvalidOperationException($"训练机不支持 {method}")
        };

    private static async Task<object?> Box<T>(Task<T> task) => await task.ConfigureAwait(false);

    private async Task RefreshAreasAsync(bool force = false)
    {
        if (!force && areas.Length > 0 && DateTime.UtcNow - areasAt < TimeSpan.FromMinutes(30))
            return;
        try
        {
            var list = await LoginArea.Get().ConfigureAwait(false);
            if (list.Length > 0)
            {
                areas   = list;
                areasAt = DateTime.UtcNow;
            }
        }
        catch (Exception ex)
        {
            Log.Warning("[Area] 读取大区列表失败: {Message}", ex.Message);
        }
    }

    private object[] SessionsSnapshot() =>
        sessions.Values.Select(s => (object)new
        {
            accountId = s.AccountId, label = s.Label, sndaId = s.SndaId, areaName = s.AreaName,
            proxy = s.ProxyName, loggedInAt = s.LoggedInAt.ToUnixTimeSeconds(), dcTravelPort = s.ListenerPort
        }).ToArray();

    private object DropSession(long accountId)
    {
        if (sessions.TryRemove(accountId, out var s))
            s.Dispose();
        return new { ok = true };
    }

    private object CancelJob(string jobId)
    {
        if (jobs.TryGetValue(jobId, out var job))
        {
            job.Cts.Cancel();
            return new { ok = true };
        }

        return new { ok = false, error = "任务不存在或已结束" };
    }

    private object RunDalamudUpdater()
    {
        EnsureDalamudService().RunUpdater(true);
        return new { ok = true };
    }

    internal DalamudService EnsureDalamudService()
    {
        if (dalamud != null)
            return dalamud;

        var roaming = Paths.RoamingPath;
        dalamud = new DalamudService
        (
            new DalamudHostPaths
            (
                new DirectoryInfo(Path.Combine(roaming, "addon")),
                new DirectoryInfo(Path.Combine(roaming, "runtime")),
                new DirectoryInfo(Path.Combine(roaming, "dalamudAssets")),
                new DirectoryInfo(roaming),
                new DirectoryInfo(roaming),
                new DirectoryInfo(AppContext.BaseDirectory)
            ),
            new LogProgressSink(),
            new GameVersionProvider(),
            new TroubleshootingProvider()
        );
        return dalamud;
    }

    internal Task LogAsync(string level, string message, object? data = null)
    {
        if (level == "error")
            Log.Error("{Message}", message);
        else if (level == "warn")
            Log.Warning("{Message}", message);
        else
            Log.Information("{Message}", message);
        return link.EventAsync("log", new { level, message, data });
    }

    internal static string Describe(Exception ex) =>
        ex switch
        {
            LoginException le          => $"{le.Message} (错误码 {le.ErrorCode})",
            DCTravelAPIException de    => de.IsServiceMaintenance ? $"超域旅行维护中: {de.Message}" : $"{de.Message} (错误码 {de.ErrorCode})",
            AggregateException ae when ae.InnerException != null => Describe(ae.InnerException),
            TaskCanceledException      => "已取消或超时",
            OperationCanceledException => "已取消",
            _                          => ex.Message
        };
}
