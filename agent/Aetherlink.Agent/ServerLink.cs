using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Serilog;

namespace Aetherlink.Agent;

/// <summary>
///     到服务器 /ws/agent 的长连接. 协议:
///     服务器 -> 训练机: welcome / settings / req{id,method,params} / prompt.answer / error
///     训练机 -> 服务器: hello / res{id,ok,result|error} / event{event,data}
///     断线时 event 进队列 (最多 500 条), 重连后补发.
/// </summary>
public sealed class ServerLink
{
    private const int MAX_OUTBOX = 500;

    private readonly SemaphoreSlim               sendLock = new(1, 1);
    private readonly ConcurrentQueue<byte[]>     outbox   = new();
    private ClientWebSocket?                     socket;

    public bool IsOpen => socket?.State == WebSocketState.Open;

    public void Attach(ClientWebSocket ws) => socket = ws;

    public void Detach() => socket = null;

    public Task EventAsync(string name, object data, bool queue = true) =>
        SendAsync(new { type = "event", @event = name, data }, queueIfOffline: queue);

    public Task RespondAsync(string id, object? result) =>
        SendAsync(new { type = "res", id, ok = true, result });

    public Task RespondErrorAsync(string id, string error) =>
        SendAsync(new { type = "res", id, ok = false, error });

    public async Task SendAsync(object message, bool queueIfOffline = false)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, Json.Options);
        var ws    = socket;
        if (ws is not { State: WebSocketState.Open })
        {
            if (queueIfOffline)
                Enqueue(bytes);
            return;
        }

        await sendLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "[Link] 发送失败");
            if (queueIfOffline)
                Enqueue(bytes);
        }
        finally
        {
            sendLock.Release();
        }
    }

    public async Task FlushOutboxAsync()
    {
        var ws = socket;
        if (ws is not { State: WebSocketState.Open })
            return;

        await sendLock.WaitAsync().ConfigureAwait(false);
        try
        {
            while (outbox.TryPeek(out var bytes))
            {
                await ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None).ConfigureAwait(false);
                outbox.TryDequeue(out _);
            }
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "[Link] 补发失败");
        }
        finally
        {
            sendLock.Release();
        }
    }

    public static async Task<string?> ReceiveTextAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            var r = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
            if (r.MessageType == WebSocketMessageType.Close)
                return null;
            ms.Write(buffer, 0, r.Count);
            if (ms.Length > 16 * 1024 * 1024)
                throw new InvalidDataException("消息过大");
            if (r.EndOfMessage)
                break;
        }

        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private void Enqueue(byte[] bytes)
    {
        outbox.Enqueue(bytes);
        while (outbox.Count > MAX_OUTBOX && outbox.TryDequeue(out _)) { }
    }
}
