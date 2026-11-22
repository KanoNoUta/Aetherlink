using System.Text.Json;
using Serilog;
using XIVLauncher.DCTravel;

namespace Aetherlink.Agent;

/// <summary>
///     读取账号在所有大区 / 服务器上的角色 (超域旅行接口, 跟登录器「超域旅行」页一样逐个服务器查).
///     登录成功后自动跑一次, 网页也能手动点「读取角色」. 结果用 account.roles 事件回传.
/// </summary>
public sealed partial class AgentHost
{
    private const int ROLE_QUERY_GAP_MS = 300;

    private async Task<object?> ScanRolesAsync(JsonElement p)
    {
        var aid = p.Long("accountId");
        if (!sessions.TryGetValue(aid, out var s) || !s.HasTicket)
            throw new InvalidOperationException("这个账号还没在这台训练机登录, 先点「仅登录」或「上号」");
        return await ScanRolesAsync(s, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>登录 / 上号成功后在后台跑, 失败只记日志.</summary>
    private void ScanRolesInBackground(AccountSession s, TimeSpan delay)
    {
        if (!settings.AutoScanRoles)
            return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay).ConfigureAwait(false);
                if (sessions.TryGetValue(s.AccountId, out var cur) && ReferenceEquals(cur, s))
                    await ScanRolesAsync(s, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[Roles] {Label} 自动读取角色失败", s.Label);
                await LogAsync("warn", $"{s.Label}: 自动读取角色失败 ({Describe(ex)})").ConfigureAwait(false);
            }
        });
    }

    private async Task<object> ScanRolesAsync(AccountSession s, CancellationToken ct)
    {
        // 登录后自动读角色还没完时 (例如超域流程刚登录就要角色), 等它读完再读, 不直接报错
        if (!await s.ScanLock.WaitAsync(TimeSpan.FromSeconds(120), ct).ConfigureAwait(false))
            throw new InvalidOperationException("正在读取角色, 稍等");
        try
        {
            var client = await GetDcClientAsync(s, init: true).ConfigureAwait(false);
            List<DCTravelArea> sources;
            try
            {
                sources = await client.QueryGroupListTravelSource().ConfigureAwait(false);
            }
            catch (DCTravelAPIException ex) when (!ex.IsServiceMaintenance)
            {
                Log.Information("[Roles] {Label} 接口失败 ({Message}), 刷新会话重试", s.Label, ex.Message);
                s.DcReady = false;
                client    = await GetDcClientAsync(s, init: true).ConfigureAwait(false);
                sources   = await client.QueryGroupListTravelSource().ConfigureAwait(false);
            }

            var roles  = new Dictionary<string, object>(); // roleId(ContentId) -> 角色
            var failed = new List<string>();
            foreach (var area in sources)
            foreach (var g in area.GroupList)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(ROLE_QUERY_GAP_MS, ct).ConfigureAwait(false);
                try
                {
                    var chars = await client.QueryRoleList(area.AreaID, g.GroupID).ConfigureAwait(false);
                    foreach (var c in chars)
                        roles[c.ContentID.ToString()] = new
                        {
                            roleId = c.ContentID, roleName = c.Name,
                            areaId = area.AreaID, areaName = area.AreaName,
                            groupId = g.GroupID, groupName = g.GroupName, groupCode = g.GroupCode
                        };
                }
                catch (DCTravelAPIException ex) when (ex.IsServiceMaintenance)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    failed.Add($"{area.AreaName}·{g.GroupName}");
                    Log.Warning(ex, "[Roles] {Label} 读取 {Area}·{Group} 失败", s.Label, area.AreaName, g.GroupName);
                }
            }

            // 超域旅行中的角色不在原服列表里, 要从「可返回」的旅行订单里补
            var travelling = 0;
            try
            {
                await client.InitOrderPage().ConfigureAwait(false);
                var orders = await client.QueryMigrationOrders().ConfigureAwait(false);
                // 同一个角色可能有好几张还没结的旧订单: 只认最新的那张 (按创建时间)
                var seen = new HashSet<string>();
                foreach (var o in orders.Orders.OrderByDescending(x => x.CreateTime, StringComparer.Ordinal))
                {
                    if (string.IsNullOrWhiteSpace(o.ContentID) || !seen.Add(o.ContentID))
                        continue;
                    // 原服角色列表里已经有它 = 已经回来了, 订单是没结掉的旧单 (实测返回后订单还挂着 travelStatus=1)
                    if (roles.ContainsKey(o.ContentID))
                        continue;
                    var home = sources.FirstOrDefault(a => a.AreaName == o.SourceAreaName);
                    var hg   = home?.GroupList.FirstOrDefault(g => g.GroupName == o.SourceGroupName);
                    roles[o.ContentID] = new
                    {
                        roleId = o.ContentID, roleName = o.RoleName,
                        areaId = home?.AreaID ?? 0, areaName = o.SourceAreaName,
                        groupId = hg?.GroupID ?? 0, groupName = o.SourceGroupName, groupCode = hg?.GroupCode ?? string.Empty,
                        travelling = true, orderId = o.OrderID,
                        currentAreaName = o.TargetAreaName, currentGroupName = o.TargetGroupName
                    };
                    travelling++;
                }
            }
            catch (DCTravelAPIException ex) when (ex.IsServiceMaintenance)
            {
                throw;
            }
            catch (Exception ex)
            {
                failed.Add("旅行订单");
                Log.Warning(ex, "[Roles] {Label} 读取超域旅行订单失败", s.Label);
            }

            var result = new
            {
                accountId = s.AccountId,
                areas = sources.Select(a => new
                {
                    areaId = a.AreaID, areaName = a.AreaName,
                    groups = a.GroupList.Select(g => new { groupId = g.GroupID, groupName = g.GroupName, groupCode = g.GroupCode }).ToArray()
                }).ToArray(),
                roles = roles.Values.ToArray(), failed, scannedAt = DateTimeOffset.Now.ToUnixTimeSeconds()
            };
            Log.Information("[Roles] {Label} 读到 {Count} 个角色 (旅行中 {Travel}, 失败 {Failed})", s.Label, roles.Count, travelling, failed.Count);
            await link.EventAsync("account.roles", result).ConfigureAwait(false);
            return result;
        }
        finally
        {
            s.ScanLock.Release();
        }
    }
}
