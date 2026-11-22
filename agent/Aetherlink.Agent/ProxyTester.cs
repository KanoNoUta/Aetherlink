using System.Diagnostics;
using System.Net;
using System.Text.RegularExpressions;
using XIVLauncher.Common.Constant;
using XIVLauncher.Common.Http;

namespace Aetherlink.Agent;

/// <summary>
///     proxy.test: 通过代理访问盛趣大区列表测延迟, 再查出口 IP.
/// </summary>
internal static partial class ProxyTester
{
    private static readonly string[] IpEndpoints =
    [
        "https://myip.ipip.net",
        "https://4.ipw.cn",
        "https://api.ipify.org"
    ];

    public static async Task<object> TestAsync(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return new { ok = false, error = "代理地址为空" };

        var entry = new LoginProxyEntry { Url = url };
        var proxy = entry.CreateWebProxy();
        if (proxy == null)
            return new { ok = false, error = "代理地址无效 (支持 http / socks5 / socks4)" };

        using var handler = new HttpClientHandler { Proxy = proxy, UseProxy = true, AutomaticDecompression = DecompressionMethods.All };
        using var http    = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");

        long latency;
        try
        {
            var sw = Stopwatch.StartNew();
            using var resp = await http.GetAsync(Links.SDO_LOGIN_AREA_URL).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            latency = sw.ElapsedMilliseconds;
        }
        catch (Exception ex)
        {
            return new { ok = false, error = $"连不上盛趣: {Unwrap(ex)}" };
        }

        string? ip = null, location = null;
        foreach (var ep in IpEndpoints)
        {
            try
            {
                var text = (await http.GetStringAsync(ep).ConfigureAwait(false)).Trim();
                var m    = IpRegex().Match(text);
                if (!m.Success)
                    continue;
                ip = m.Value;
                var loc = LocationRegex().Match(text);
                if (loc.Success)
                    location = loc.Groups[1].Value.Trim();
                break;
            }
            catch
            {
                // 换下一个
            }
        }

        return new { ok = true, latencyMs = latency, ip, location };
    }

    private static string Unwrap(Exception ex)
    {
        while (ex.InnerException != null)
            ex = ex.InnerException;
        return ex.Message;
    }

    [GeneratedRegex(@"\b(?:\d{1,3}\.){3}\d{1,3}\b")]
    private static partial Regex IpRegex();

    [GeneratedRegex(@"来自于[：:]\s*(.+)$")]
    private static partial Regex LocationRegex();
}
