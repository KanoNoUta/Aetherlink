using System.Net;

namespace XIVLauncher.Common.Http;

/// <summary>
///     登陆代理条目配置
/// </summary>
public sealed class LoginProxyEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string Name { get; set; } = string.Empty;

    /// <summary>
    ///     完整代理地址, 形如 http://用户名:密码@主机:端口
    /// </summary>
    public string Url { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;

    /// <summary>
    ///     解析代理地址为连接所需的主机端口与认证信息
    /// </summary>
    public bool TryGetProxyParts(out Uri proxyUri, out ICredentials? credentials)
    {
        proxyUri    = null!;
        credentials = null;

        if (!Uri.TryCreate(Url, UriKind.Absolute, out var uri) ||
            !IsSupportedScheme(uri.Scheme)                     ||
            string.IsNullOrWhiteSpace(uri.Host))
            return false;

        var defaultPort = uri.Scheme == Uri.UriSchemeHttp ? 80 : 1080;
        proxyUri = new UriBuilder(uri.Scheme, uri.Host, uri.IsDefaultPort || uri.Port <= 0 ? defaultPort : uri.Port).Uri;

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            var parts = uri.UserInfo.Split(':', 2);
            credentials = new NetworkCredential
            (
                Uri.UnescapeDataString(parts[0]),
                parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : string.Empty
            );
        }

        return true;
    }

    /// <summary>
    ///     支持 http:// 与 socks5:// (Aetherlink 每号独立代理常用 socks5)
    /// </summary>
    public static bool IsSupportedScheme(string scheme) =>
        scheme is "http" or "socks5" or "socks5h" or "socks4" or "socks4a";

    /// <summary>
    ///     生成独立的 <see cref="WebProxy"/>, 供单个账号的登录/跨区 HttpClient 使用
    /// </summary>
    public IWebProxy? CreateWebProxy()
    {
        if (!TryGetProxyParts(out var proxyUri, out var credentials))
            return null;

        return new WebProxy(proxyUri)
        {
            BypassProxyOnLocal = false,
            Credentials        = credentials
        };
    }

    /// <summary>
    ///     列表展示用地址, 认证密码段打码
    /// </summary>
    public string GetMaskedUrl()
    {
        if (!Uri.TryCreate(Url, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.UserInfo))
            return Url;

        var user = uri.UserInfo.Split(':', 2)[0];
        return Url.Replace($"{uri.UserInfo}@", $"{user}:***@");
    }
}
