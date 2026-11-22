using System.Text.Json;
using Serilog;
using XIVLauncher.DCTravel;

namespace Aetherlink.Agent;

/// <summary>
///     网页「跨区」页 -> dctravel.* : 用账号在这台训练机上的登录会话调超域旅行接口.
///     返回结构跟网页约定: sources/targets = [{areaId, areaName, groups:[{groupId, groupName, groupCode, queueTime}]}]
/// </summary>
public sealed partial class AgentHost
{
    private async Task<DCTravelClient> GetDcClientAsync(AccountSession s, bool init)
    {
        await s.DcLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (s.Dc == null)
            {
                if (s.Refresh == null)
                    throw new InvalidOperationException("登录会话里没有刷新入口, 请重新登录这个账号");
                var c = new DCTravelClient(string.Empty, s.Proxy)
                {
                    SetSdoAreaFunc = name =>
                    {
                        s.AreaName = name;
                        s.AreaId   = areas.FirstOrDefault(a => a.AreaName == name)?.AreaID ?? s.AreaId;
                        _ = link.EventAsync("account.area", new { accountId = s.AccountId, areaName = s.AreaName, areaId = s.AreaId });
                        // 游戏内 DCTravelerX 切了大区: 这个号开着的游戏也算到新大区
                        foreach (var g in games.Values.Where(g => g.AccountId == s.AccountId))
                            g.AreaName = name;
                        _ = link.EventAsync("games", new { games = GamesSnapshot() });
                    }
                };
                c.BindLoginSessionRefresh(s.Refresh);
                s.Dc = c;
            }

            if (init && !s.DcReady)
            {
                s.Dc.BeginSession();
                await s.Dc.GetValidCookie().ConfigureAwait(false);
                s.DcReady = true;
            }

            return s.Dc;
        }
        finally
        {
            s.DcLock.Release();
        }
    }

    private async Task<object?> DcAsync(JsonElement p, Func<DCTravelClient, JsonElement, Task<object>> action)
    {
        var aid = p.Long("accountId");
        if (!sessions.TryGetValue(aid, out var s) || !s.HasTicket)
            throw new InvalidOperationException("这个账号还没在这台训练机登录, 先点「仅登录」");

        var client = await GetDcClientAsync(s, init: true).ConfigureAwait(false);
        try
        {
            return await action(client, p).ConfigureAwait(false);
        }
        catch (DCTravelAPIException ex) when (!ex.IsServiceMaintenance)
        {
            // cookie 过期: 重新拿一次 ticket 再试
            Log.Information("[DCTravel] {Label} 接口失败 ({Message}), 刷新会话重试", s.Label, ex.Message);
            s.DcReady = false;
            client    = await GetDcClientAsync(s, init: true).ConfigureAwait(false);
            return await action(client, p).ConfigureAwait(false);
        }
    }

    private static async Task<object> DcStatusAsync(DCTravelClient c, JsonElement q)
    {
        var orderId = q.Str("orderId");
        if (string.IsNullOrWhiteSpace(orderId))
            throw new ArgumentException("缺少 orderId");
        var st = await c.QueryOrderStatus(orderId).ConfigureAwait(false);
        return new
        {
            orderId, status = (int)st.Status, statusName = st.Status.ToString(), statusText = StatusText(st.Status),
            checkMessage = st.CheckMessage, migrationMessage = st.MigrationMessage,
            needConfirm = st.Status == DCTravelStatusType.NeedConfirmation,
            done = st.Status is DCTravelStatusType.Success or DCTravelStatusType.TravelFailed or DCTravelStatusType.PreCheckFailed
        };
    }

    private static async Task<object> DcOrdersAsync(DCTravelClient c, JsonElement q)
    {
        var page    = Math.Max(1, q.Int("page", 1));
        var result  = await c.QueryMigrationOrders(page).ConfigureAwait(false);
        var sources = await SafeSourcesAsync(c).ConfigureAwait(false);
        return new
        {
            total = result.TotalCount, pages = result.TotalPageNum,
            orders = result.Orders.Select(o =>
            {
                var cur = FindGroup(sources, o.TargetAreaName, o.TargetGroupName);
                return new
                {
                    orderId = o.OrderID, roleId = o.ContentID, roleName = o.RoleName, createTime = o.CreateTime,
                    groupId = o.GroupID, groupCode = o.GroupCode, groupName = o.GroupName,
                    sourceAreaName = o.SourceAreaName, sourceGroupName = o.SourceGroupName,
                    targetAreaName = o.TargetAreaName, targetGroupName = o.TargetGroupName,
                    targetGroupId = cur?.GroupID, targetGroupCode = cur?.GroupCode,
                    status = o.TravelStatus, statusText = "可返回", canTravelBack = true
                };
            }).ToArray()
        };
    }

    private async Task<object> DcOrderAsync(DCTravelClient c, JsonElement q)
    {
        var src = q.Obj("source");
        var tgt = q.Obj("target");
        var chr = q.Obj("character");
        if (!src.IsObject() || !tgt.IsObject() || !chr.IsObject())
            throw new ArgumentException("缺少 source / target / character");

        var source = Group(src);
        var target = Group(tgt);
        var character = new DCTravelCharacter
        {
            ContentID = chr.Str("roleId") ?? throw new ArgumentException("缺少 roleId"),
            Name      = chr.Str("roleName") ?? string.Empty,
            AreaID    = chr.Int("areaId", source.AreaID),
            GroupID   = chr.Int("groupId", source.GroupID)
        };

        var orderId = await c.TravelOrder(target, source, character).ConfigureAwait(false);
        await LogAsync("info", $"跨区下单 {character.Name}: {source.AreaName}·{source.GroupName} -> {target.AreaName}·{target.GroupName} 订单 {orderId}").ConfigureAwait(false);
        return new { orderId };
    }

    private async Task<object> DcBackAsync(DCTravelClient c, JsonElement q)
    {
        var orderId = q.Str("orderId") ?? throw new ArgumentException("缺少 orderId");
        var gid     = q.Int("currentGroupId");
        var code    = q.Str("currentGroupCode");
        var name    = q.Str("currentGroupName");

        if (gid == 0 || string.IsNullOrEmpty(code))
        {
            // 网页没给当前所在服务器: 按订单的目标大区/服务器在可旅行列表里找
            var orders  = await c.QueryMigrationOrders().ConfigureAwait(false);
            var order   = orders.Orders.FirstOrDefault(o => o.OrderID == orderId) ?? throw new InvalidOperationException("订单不在可返回列表里");
            var sources = await c.QueryGroupListTravelSource().ConfigureAwait(false);
            var cur     = FindGroup(sources, order.TargetAreaName, name ?? order.TargetGroupName)
                          ?? throw new InvalidOperationException($"找不到角色当前所在服务器 {order.TargetAreaName}·{order.TargetGroupName}");
            gid  = cur.GroupID;
            code = cur.GroupCode;
            name = cur.GroupName;
        }

        var newOrder = await c.TravelBack(orderId, gid, code!, name ?? string.Empty).ConfigureAwait(false);
        await LogAsync("info", $"跨区返回 订单 {orderId} -> {newOrder}").ConfigureAwait(false);
        return new { orderId = newOrder };
    }

    private static DCTravelGroup Group(JsonElement e) =>
        new()
        {
            AreaID    = e.Int("areaId"),
            AreaName  = e.Str("areaName") ?? string.Empty,
            GroupID   = e.Int("groupId"),
            GroupCode = e.Str("groupCode") ?? string.Empty,
            GroupName = e.Str("groupName") ?? string.Empty
        };

    private static async Task<List<DCTravelArea>> SafeSourcesAsync(DCTravelClient c)
    {
        try
        {
            return await c.QueryGroupListTravelSource().ConfigureAwait(false);
        }
        catch
        {
            return [];
        }
    }

    private static DCTravelGroup? FindGroup(List<DCTravelArea> areas, string areaName, string groupName) =>
        areas.Where(a => string.IsNullOrEmpty(areaName) || a.AreaName == areaName)
             .SelectMany(a => a.GroupList)
             .FirstOrDefault(g => g.GroupName == groupName);

    private static string StatusText(DCTravelStatusType s) =>
        s switch
        {
            DCTravelStatusType.Checking or DCTravelStatusType.CheckingAlt     => "检查目标大区角色信息中",
            DCTravelStatusType.NeedConfirmation                               => "等待确认传送",
            DCTravelStatusType.Processing or DCTravelStatusType.ProcessingAlt => "超域传送排队中",
            DCTravelStatusType.Success                                        => "超域传送完成",
            DCTravelStatusType.TravelFailed                                   => "传送失败",
            DCTravelStatusType.PreCheckFailed                                 => "预检查失败",
            _                                                                 => "未知状态"
        };
}
