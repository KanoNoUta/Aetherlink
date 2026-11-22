using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace Aetherlink.Plugin;

/// <summary>
///     到服务器 /ws/client 的连接. 服务器 -> 插件: welcome / autoAccept / req{id,method,params};
///     插件 -> 服务器: hello / status / res / event.
/// </summary>
internal sealed class Link : IDisposable
{
    private static readonly TimeSpan STATUS_INTERVAL = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan STATUS_FORCE    = TimeSpan.FromSeconds(30);

    private readonly Plugin                  plugin;
    private readonly SemaphoreSlim           sendLock = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource?         connectionCts;
    private ClientWebSocket?                 socket;
    private Task?                            loop;

    private DateTime lastStatusCheck = DateTime.MinValue;
    private DateTime lastStatusSent  = DateTime.MinValue;
    private string   lastStatusJson  = string.Empty;
    private bool     forcePush;

    public bool    Connected       => socket?.State == WebSocketState.Open && ClientKey != null;
    public string? ClientKey       { get; private set; }
    public string  LastError       { get; private set; } = string.Empty;
    public string  ServerUrl       { get; private set; } = string.Empty;
    public bool    FromEnvironment { get; private set; }
    public Dictionary<string, object?>? LastStatus { get; private set; }

    public Link(Plugin plugin)
    {
        this.plugin = plugin;
        Plugin.Framework.Update += OnUpdate;
    }

    public void Start() => loop = Task.Run(() => RunAsync(lifetime.Token));

    public void Reconnect()
    {
        try
        {
            connectionCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void RequestStatusPush(bool force = false)
    {
        forcePush       = forcePush || force;
        lastStatusCheck = DateTime.MinValue;
    }

    public void Dispose()
    {
        Plugin.Framework.Update -= OnUpdate;
        lifetime.Cancel();
        try
        {
            socket?.Abort();
            loop?.Wait(2000);
        }
        catch
        {
            // ignored
        }
    }

    private (string Url, string Token) ResolveTarget()
    {
        var envUrl   = Environment.GetEnvironmentVariable("AETHERLINK_URL");
        var envToken = Environment.GetEnvironmentVariable("AETHERLINK_TOKEN");
        if (!string.IsNullOrWhiteSpace(envUrl) && !string.IsNullOrWhiteSpace(envToken))
        {
            FromEnvironment = true;
            return (envUrl.Trim(), envToken.Trim());
        }

        FromEnvironment = false;
        return (plugin.Config.ServerUrl.Trim(), plugin.Config.Token.Trim());
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var backoff = TimeSpan.FromSeconds(2);
        while (!ct.IsCancellationRequested)
        {
            var (url, token) = ResolveTarget();
            ServerUrl = url;
            if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(token) || (!FromEnvironment && !plugin.Config.AutoConnect))
            {
                LastError = "没有配置服务器地址/token";
                await DelayAsync(TimeSpan.FromSeconds(5), ct);
                continue;
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectionCts = cts;
            try
            {
                using var ws = new ClientWebSocket();
                ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
                var uri = ToWs(url, "/ws/client");
                using (var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(cts.Token))
                {
                    connectTimeout.CancelAfter(TimeSpan.FromSeconds(15));
                    await ws.ConnectAsync(uri, connectTimeout.Token);
                }

                socket = ws;
                var status = await Plugin.Framework.RunOnFrameworkThread(StatusCollector.Collect);
                await SendAsync(new Dictionary<string, object?>
                {
                    ["type"]          = "hello",
                    ["token"]         = token,
                    ["pid"]           = Environment.ProcessId,
                    ["pluginVersion"] = Plugin.Version,
                    ["gameVersion"]   = StatusCollector.GameVersion(),
                    ["status"]        = status
                });
                lastStatusJson = JsonSerializer.Serialize(status, Json.Options);
                lastStatusSent = DateTime.UtcNow;
                LastStatus     = status;
                backoff        = TimeSpan.FromSeconds(2);
                await ReceiveLoopAsync(ws, cts.Token);
                LastError = $"服务器断开 {ws.CloseStatus} {ws.CloseStatusDescription}";
                if (ws.CloseStatus == (WebSocketCloseStatus)4001)
                    backoff = TimeSpan.FromSeconds(60);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                Plugin.Log.Debug(ex, "[Aetherlink] 连接失败");
            }
            finally
            {
                socket        = null;
                ClientKey     = null;
                connectionCts = null;
            }

            await DelayAsync(backoff, ct);
            backoff = TimeSpan.FromSeconds(Math.Min(30, backoff.TotalSeconds * 2));
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();
        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            ms.SetLength(0);
            WebSocketReceiveResult r;
            do
            {
                r = await ws.ReceiveAsync(buffer, ct);
                if (r.MessageType == WebSocketMessageType.Close)
                    return;
                ms.Write(buffer, 0, r.Count);
            }
            while (!r.EndOfMessage);

            JsonElement msg;
            try
            {
                using var doc = JsonDocument.Parse(ms.ToArray());
                msg = doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                continue;
            }

            switch (msg.Str("type"))
            {
                case "welcome":
                    ClientKey = msg.Str("key");
                    LastError = string.Empty;
                    plugin.AutoYes.SetPartyAutoAccept(msg.Obj("autoAccept"));
                    Plugin.Log.Information("[Aetherlink] 已连接 {Key}", ClientKey ?? "?");
                    break;
                case "autoAccept":
                    plugin.AutoYes.SetPartyAutoAccept(msg.Obj("data"));
                    break;
                case "req":
                    _ = Task.Run(() => HandleRequestAsync(msg), CancellationToken.None);
                    break;
                case "error":
                    LastError = msg.Str("error") ?? "服务器拒绝";
                    break;
            }
        }
    }

    private async Task HandleRequestAsync(JsonElement msg)
    {
        var id     = msg.Str("id") ?? string.Empty;
        var method = msg.Str("method") ?? string.Empty;
        try
        {
            var result = await Commands.DispatchAsync(method, msg.Obj("params"));
            await SendAsync(new { type = "res", id, ok = true, result });
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "[Aetherlink] {Method} 失败", method);
            await SendAsync(new { type = "res", id, ok = false, error = ex.Message });
        }
        finally
        {
            RequestStatusPush();
        }
    }

    public Task EventAsync(string name, object data) => SendAsync(new { type = "event", @event = name, data });

    public async Task SendAsync(object message)
    {
        var ws = socket;
        if (ws is not { State: WebSocketState.Open })
            return;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, Json.Options);
        await sendLock.WaitAsync();
        try
        {
            await ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Plugin.Log.Debug(ex, "[Aetherlink] 发送失败");
        }
        finally
        {
            sendLock.Release();
        }
    }

    private void OnUpdate(Dalamud.Plugin.Services.IFramework framework)
    {
        if (!Connected)
            return;
        var now = DateTime.UtcNow;
        if (now - lastStatusCheck < STATUS_INTERVAL)
            return;
        lastStatusCheck = now;

        Dictionary<string, object?> status;
        try
        {
            status = StatusCollector.Collect();
        }
        catch (Exception ex)
        {
            Plugin.Log.Debug(ex, "[Aetherlink] 状态采集失败");
            return;
        }

        var json = JsonSerializer.Serialize(status, Json.Options);
        if (!forcePush && json == lastStatusJson && now - lastStatusSent < STATUS_FORCE)
            return;
        forcePush      = false;
        lastStatusJson = json;
        lastStatusSent = now;
        LastStatus     = status;
        _ = SendAsync(new { type = "status", data = status });
    }

    private static Uri ToWs(string url, string path)
    {
        var u = new UriBuilder(url.TrimEnd('/'));
        u.Scheme = u.Scheme == "http" ? "ws" : "wss";
        if (u.Port is 80 or 443 or -1)
            u.Port = -1;
        u.Path = path;
        return u.Uri;
    }

    private static async Task DelayAsync(TimeSpan t, CancellationToken ct)
    {
        try
        {
            await Task.Delay(t, ct);
        }
        catch (OperationCanceledException)
        {
        }
    }
}
