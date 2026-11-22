using System.Net;
using System.Text.Json;
using Serilog;
using XIVLauncher.Account.DeviceProfiles;
using XIVLauncher.Common.Http;
using XIVLauncher.Login.Client;
using XIVLauncher.Login.Exceptions;
using XIVLauncher.Login.Models;

namespace Aetherlink.Agent;

public sealed class LoginJob
{
    public required string                  JobId     { get; init; }
    public required long                    AccountId { get; init; }
    public required string                  Label     { get; init; }
    public CancellationTokenSource          Cts       { get; } = new();
    public string?                          VisiblePromptId { get; set; }
}

public sealed partial class AgentHost
{
    private static readonly TimeSpan PROMPT_TIMEOUT = TimeSpan.FromMinutes(5);

    /// <summary>
    ///     account.login: 立刻回 accepted, 登录在后台跑, 过程用 job.update / login.prompt / login.result 事件汇报.
    /// </summary>
    private object StartLogin(JsonElement p)
    {
        var acc   = p.Obj("account");
        var jobId = p.Str("jobId") ?? PromptBroker.NewId();
        var aid   = acc.Long("id");
        if (aid == 0)
            throw new ArgumentException("缺少账号 id");
        if (jobs.Values.Any(j => j.AccountId == aid))
            throw new InvalidOperationException("这个账号已经在登录中");

        var job = new LoginJob { JobId = jobId, AccountId = aid, Label = acc.Str("label") ?? $"#{aid}" };
        jobs[jobId] = job;
        _ = Task.Run(() => RunLoginAsync(job, p));
        return new { accepted = true, jobId };
    }

    private async Task RunLoginAsync(LoginJob job, JsonElement p)
    {
        var acc    = p.Obj("account");
        var launch = p.Bool("launch");
        try
        {
            await JobUpdateAsync(job, "running", "正在登录").ConfigureAwait(false);

            var device = ParseDevice(p.Obj("device"));
            var (proxy, proxyName) = ParseProxy(p.Obj("proxy"));
            var loginType   = ParseLoginType(acc.Str("loginType"));
            var username    = acc.Str("username") ?? string.Empty;
            var password    = acc.Str("password") ?? string.Empty;
            var quickSecret = acc.Str("quickSecret") ?? string.Empty;
            var preferQuick = p.Bool("preferQuickLogin", true) && !string.IsNullOrEmpty(quickSecret);

            if (loginType == LoginType.Static && string.IsNullOrEmpty(password) && !preferQuick)
                throw new InvalidOperationException("账号密码登录但没有保存密码");

            var session = new AccountSession
            {
                AccountId     = job.AccountId,
                Label         = job.Label,
                Device        = device,
                Proxy         = proxy,
                ProxyName     = proxyName,
                LoginType     = loginType,
                AreaId        = acc.Str("areaId") ?? string.Empty,
                AreaName      = acc.Str("areaName") ?? string.Empty,
                CharaId       = acc.Str("charaId") ?? string.Empty,
                CharaName     = acc.Str("charaName") ?? string.Empty,
                EnableDalamud = acc.Bool("enableDalamud", true),
                ClientToken   = p.Str("clientToken") ?? string.Empty,
                ServerUrl     = p.Str("serverUrl") ?? config.ServerUrl
            };

            LoginRequest Factory(LoginType lt) => new()
            {
                Account                      = username,
                Secret                       = lt == LoginType.QuickLogin ? quickSecret : password,
                QuickLoginEnabled            = true,
                DeviceProfile                = device,
                LoginCancellationTokenSource = job.Cts,
                LoginSessionRefreshSink      = session,
                Proxy                        = proxy,
                ShowQRCode                   = png => ShowPrompt(job, "qrcode", "扫码登录", "用叨鱼 / 盛趣 App 扫码", Convert.ToBase64String(png)),
                ShowVerificationCode         = code => ShowPrompt(job, "verify_code", "一键登录 (手机 App 上确认)", code, null, code),
                ShowLoginMessage             = msg => _ = JobUpdateAsync(job, "running", msg),
                PromptTextInput              = (prompt, title, def) => AskText(job, "text", title, prompt, def),
                PromptCaptchaInput           = challenge => AskCaptcha(job, challenge)
            };

            var client = new LoginClient();
            LoginResult result;
            if (preferQuick && loginType != LoginType.QuickLogin)
            {
                await JobUpdateAsync(job, "running", "快速登录中").ConfigureAwait(false);
                result = await client.LoginWithFallback(LoginType.QuickLogin, loginType, Factory, job.Cts.Token).ConfigureAwait(false);
            }
            else
                result = await client.LoginAsync(loginType, Factory(loginType), job.Cts.Token).ConfigureAwait(false);

            ClosePrompt(job);

            if (result.State != LoginState.Ok || result.OAuthLogin == null)
                throw new InvalidOperationException($"登录状态 {result.State}");

            var oauth = result.OAuthLogin;
            session.SndaId   = oauth.SndaID;
            session.Tgt      = oauth.TGT ?? string.Empty;
            session.Guid     = oauth.Guid ?? string.Empty;
            session.Username = string.IsNullOrEmpty(oauth.InputUserID) ? username : oauth.InputUserID;
            session.LoginType = oauth.LoginType;

            if (sessions.TryRemove(job.AccountId, out var old))
                old.Dispose();
            sessions[job.AccountId] = session;

            await link.EventAsync("login.result", new
            {
                jobId = job.JobId, accountId = job.AccountId, ok = true,
                sndaId = session.SndaId, quickSecret = oauth.QuickLoginSecret, username = session.Username,
                message = launch ? "登录成功, 准备启动游戏" : "登录成功"
            }).ConfigureAwait(false);
            Log.Information("[Login] {Label} 登录成功 sndaId={SndaId} 代理={Proxy}", job.Label, session.SndaId, proxyName ?? "直连");

            if (launch)
            {
                await JobUpdateAsync(job, "launching", "启动游戏中").ConfigureAwait(false);
                var game = await LaunchAsync(session, job.Cts.Token).ConfigureAwait(false);
                await JobUpdateAsync(job, "done", $"游戏已启动 PID {game.Pid}").ConfigureAwait(false);
                ScanRolesInBackground(session, TimeSpan.FromSeconds(10));
            }
            else
                ScanRolesInBackground(session, TimeSpan.Zero);
        }
        catch (Exception ex)
        {
            ClosePrompt(job);
            var removeQuick = ex is LoginException { RemoveQuickLoginSecret: true };
            Log.Warning(ex, "[Login] {Label} 失败", job.Label);
            await link.EventAsync("login.result", new
            {
                jobId = job.JobId, accountId = job.AccountId, ok = false, error = Describe(ex), removeQuickSecret = removeQuick
            }).ConfigureAwait(false);
        }
        finally
        {
            jobs.TryRemove(job.JobId, out _);
            job.Cts.Dispose();
        }
    }

    private Task JobUpdateAsync(LoginJob job, string state, string message) =>
        link.EventAsync("job.update", new { jobId = job.JobId, accountId = job.AccountId, state, message });

    /// <summary>
    ///     只展示 (二维码 / 一键登录序号), 网页点取消 = 取消整个登录.
    /// </summary>
    private void ShowPrompt(LoginJob job, string kind, string title, string text, string? imageB64, string? code = null)
    {
        ClosePrompt(job);
        var id = PromptBroker.NewId();
        job.VisiblePromptId = id;
        _ = link.EventAsync("login.prompt", new
        {
            promptId = id, jobId = job.JobId, accountId = job.AccountId, kind, title = $"{job.Label} {title}", text,
            imageB64, @default = code ?? string.Empty, timeoutSec = 300
        });
        _ = prompts.WaitAsync(id, PROMPT_TIMEOUT, job.Cts.Token).ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully && t.Result.IsCancel)
            {
                Log.Information("[Login] {Label} 网页取消", job.Label);
                try
                {
                    job.Cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }, TaskScheduler.Default);
    }

    private void ClosePrompt(LoginJob job)
    {
        var id = job.VisiblePromptId;
        if (id == null)
            return;
        job.VisiblePromptId = null;
        prompts.Answer(id, string.Empty, "closed");
        _ = link.EventAsync("login.prompt.closed", new { promptId = id, jobId = job.JobId });
    }

    /// <summary>
    ///     阻塞等网页输入 (登录库的回调是同步的, 跑在线程池上, 可以阻塞).
    /// </summary>
    private string? AskText(LoginJob job, string kind, string title, string text, string? def)
    {
        ClosePrompt(job);
        var id = PromptBroker.NewId();
        _ = link.EventAsync("login.prompt", new
        {
            promptId = id, jobId = job.JobId, accountId = job.AccountId, kind, title = $"{job.Label} {title}", text,
            @default = def ?? string.Empty, timeoutSec = 300
        });
        try
        {
            var ans = prompts.WaitAsync(id, PROMPT_TIMEOUT, job.Cts.Token).GetAwaiter().GetResult();
            return ans.IsCancel ? null : ans.Value;
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            return null;
        }
        finally
        {
            _ = link.EventAsync("login.prompt.closed", new { promptId = id, jobId = job.JobId });
        }
    }

    private string? AskCaptcha(LoginJob job, LoginCaptchaChallenge challenge)
    {
        ClosePrompt(job);
        var id = PromptBroker.NewId();
        try
        {
            while (true)
            {
                _ = link.EventAsync("login.prompt", new
                {
                    promptId = id, jobId = job.JobId, accountId = job.AccountId, kind = "captcha",
                    title = $"{job.Label} {(string.IsNullOrEmpty(challenge.Title) ? "图形验证码" : challenge.Title)}",
                    text = challenge.Prompt, imageB64 = challenge.ImageBytes is { Length: > 0 } img ? Convert.ToBase64String(img) : null,
                    timeoutSec = 300, canRefresh = challenge.RefreshAsync != null
                });

                var ans = prompts.WaitAsync(id, PROMPT_TIMEOUT, job.Cts.Token).GetAwaiter().GetResult();
                if (ans.IsRefresh && challenge.RefreshAsync != null)
                {
                    challenge = challenge.RefreshAsync(job.Cts.Token).GetAwaiter().GetResult();
                    continue;
                }

                return ans.IsCancel ? null : ans.Value;
            }
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            return null;
        }
        finally
        {
            _ = link.EventAsync("login.prompt.closed", new { promptId = id, jobId = job.JobId });
        }
    }

    private static DeviceProfileSnapshot ParseDevice(JsonElement d)
    {
        var deviceId = d.Str("DeviceId");
        var mac      = d.Str("MacAddress");
        var host     = d.Str("HostName");
        if (string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(mac) || string.IsNullOrWhiteSpace(host))
            throw new InvalidOperationException("账号没有绑定机器码");
        return new DeviceProfileSnapshot { DeviceId = deviceId, MacAddress = mac, HostName = host };
    }

    internal static (IWebProxy? Proxy, string? Name) ParseProxy(JsonElement px)
    {
        if (!px.IsObject())
            return (null, null);
        var url = px.Str("url");
        if (string.IsNullOrWhiteSpace(url))
            return (null, null);
        var entry = new LoginProxyEntry { Name = px.Str("name") ?? string.Empty, Url = url };
        var proxy = entry.CreateWebProxy() ?? throw new InvalidOperationException($"代理地址无效: {entry.GetMaskedUrl()}");
        return (proxy, string.IsNullOrEmpty(entry.Name) ? entry.GetMaskedUrl() : entry.Name);
    }

    private static LoginType ParseLoginType(string? s) =>
        Enum.TryParse<LoginType>(s, true, out var t) ? t : throw new ArgumentException($"未知登录方式 {s}");
}
