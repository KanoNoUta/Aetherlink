using System.Collections.Concurrent;

namespace Aetherlink.Agent;

public sealed record PromptAnswer(string? Value, string? Action)
{
    public bool IsCancel  => Value == null && Action == null;
    public bool IsRefresh => Action == "refresh";
}

/// <summary>
///     登录过程中要人处理的东西 (二维码 / 一键登录序号 / 图形验证码 / 短信) 发到网页, 等网页回 prompt.answer.
/// </summary>
public sealed class PromptBroker
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource<PromptAnswer>> waiting = new();

    public static string NewId() => Guid.NewGuid().ToString("N")[..12];

    public Task<PromptAnswer> WaitAsync(string promptId, TimeSpan timeout, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<PromptAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        waiting[promptId] = tcs;

        var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        var reg = timeoutCts.Token.Register(() =>
        {
            if (ct.IsCancellationRequested)
                tcs.TrySetCanceled(ct);
            else
                tcs.TrySetException(new TimeoutException("网页长时间没有处理"));
        });

        _ = tcs.Task.ContinueWith(_ =>
        {
            reg.Dispose();
            timeoutCts.Dispose();
            waiting.TryRemove(new KeyValuePair<string, TaskCompletionSource<PromptAnswer>>(promptId, tcs));
        }, TaskScheduler.Default);

        return tcs.Task;
    }

    public bool Answer(string promptId, string? value, string? action) =>
        waiting.TryGetValue(promptId, out var tcs) && tcs.TrySetResult(new PromptAnswer(value, action));

    public void CancelAll()
    {
        foreach (var tcs in waiting.Values)
            tcs.TrySetCanceled();
    }
}
