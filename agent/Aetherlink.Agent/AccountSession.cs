using System.Net;
using XIVLauncher.Account.DeviceProfiles;
using XIVLauncher.DCTravel;
using XIVLauncher.Login.Models;
using XIVLauncher.Login.Workflow;

namespace Aetherlink.Agent;

/// <summary>
///     一个账号在这台训练机上的登录会话: TGT / guid + 绑定的机器码和代理.
///     上号 (换 session ticket) 和跨区都从这里取, 保证全程同一个机器码 + 同一个 IP.
/// </summary>
public sealed class AccountSession : ILoginSessionRefreshSink, IDisposable
{
    public required long                  AccountId  { get; init; }
    public required string                Label      { get; set; }
    public required DeviceProfileSnapshot Device     { get; set; }
    public IWebProxy?                     Proxy      { get; set; }
    public string?                        ProxyName  { get; set; }
    public LoginType                      LoginType  { get; set; }
    public string                         Username   { get; set; } = string.Empty;
    public string                         SndaId     { get; set; } = string.Empty;
    public string                         Tgt        { get; set; } = string.Empty;
    public string                         Guid       { get; set; } = string.Empty;
    public string                         AreaId     { get; set; } = string.Empty;
    public string                         AreaName   { get; set; } = string.Empty;
    public string                         CharaId    { get; set; } = string.Empty;
    public string                         CharaName  { get; set; } = string.Empty;
    public bool                           EnableDalamud { get; set; } = true;
    public string                         ClientToken   { get; set; } = string.Empty;
    public string                         ServerUrl     { get; set; } = string.Empty;
    public DateTimeOffset                 LoggedInAt { get; set; } = DateTimeOffset.Now;

    public LoginSessionRefreshContext?    Refresh    { get; private set; }

    public SemaphoreSlim                  DcLock     { get; } = new(1, 1);
    public SemaphoreSlim                  ScanLock   { get; } = new(1, 1);
    public DCTravelClient?                Dc         { get; set; }
    public bool                           DcReady    { get; set; }
    public DCTravelListener?              Listener   { get; set; }
    public int                            ListenerPort { get; set; }

    public bool HasTicket => !string.IsNullOrEmpty(Tgt) && !string.IsNullOrEmpty(Guid);

    public void Bind(LoginSessionRefreshContext context) => Refresh = context;

    public void StopListener()
    {
        try
        {
            Listener?.Dispose();
        }
        catch
        {
            // ignored
        }

        Listener     = null;
        ListenerPort = 0;
    }

    public void Dispose()
    {
        StopListener();
        try
        {
            Dc?.Dispose();
        }
        catch
        {
            // ignored
        }

        Dc      = null;
        DcReady = false;
    }
}
