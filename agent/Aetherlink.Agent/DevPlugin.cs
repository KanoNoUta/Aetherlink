using System.Text.Json.Nodes;
using Serilog;

namespace Aetherlink.Agent;

/// <summary>
///     把 Aetherlink 插件登记到卫月的「开发插件」位置 (dalamudConfig.json 的 DevPluginLoadLocations),
///     这样训练机开的游戏一进标题画面就会加载插件. 游戏开着时卫月可能会用内存里的配置覆盖, 所以每次开游戏前都检查一遍.
///     dalamudConfig.json 是 Newtonsoft TypeNameHandling.All 写的: 列表是 { "$type": ..., "$values": [...] }.
/// </summary>
internal static class DevPlugin
{
    private const string DLL_NAME   = "Aetherlink.dll";
    private const string ENTRY_TYPE = "Dalamud.Configuration.DevPluginLocationSettings, Dalamud";
    private const string LIST_TYPE  = "System.Collections.Generic.List`1[[Dalamud.Configuration.DevPluginLocationSettings, Dalamud]], System.Private.CoreLib";

    private static readonly object Gate = new();

    public static string? Resolve(string configured)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var p = Path.GetFullPath(Environment.ExpandEnvironmentVariables(configured.Trim().Trim('"')));
            candidates.Add(Directory.Exists(p) ? Path.Combine(p, DLL_NAME) : p);
        }

        var baseDir = AppContext.BaseDirectory;
        candidates.Add(Path.GetFullPath(Path.Combine(baseDir, "..", "plugin", "Aetherlink", DLL_NAME)));
        candidates.Add(Path.GetFullPath(Path.Combine(baseDir, "plugin", "Aetherlink", DLL_NAME)));
        candidates.Add(Path.GetFullPath(Path.Combine(baseDir, "..", "..", "dist", "plugin", "Aetherlink", DLL_NAME)));
        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>返回插件 dll 路径; 找不到插件或改配置失败返回 null (只记日志, 不影响开游戏).</summary>
    public static string? Ensure(string roamingPath, string configured)
    {
        var dll = Resolve(configured);
        if (dll == null)
        {
            Log.Warning("[DevPlugin] 找不到 {Dll} (设置里的插件路径: {Configured}), 游戏里不会加载 Aetherlink", DLL_NAME, configured);
            return null;
        }

        lock (Gate)
        {
            var cfg = Path.Combine(roamingPath, "dalamudConfig.json");
            try
            {
                JsonObject root;
                if (File.Exists(cfg))
                    root = JsonNode.Parse(File.ReadAllText(cfg)) as JsonObject ?? throw new InvalidDataException("dalamudConfig.json 不是 JSON 对象");
                else
                    root = new JsonObject();

                JsonArray list;
                switch (root["DevPluginLoadLocations"])
                {
                    case JsonObject o when o["$values"] is JsonArray v:
                        list = v;
                        break;
                    case JsonArray a:
                        list = a;
                        break;
                    default:
                        list = [];
                        root["DevPluginLoadLocations"] = new JsonObject { ["$type"] = LIST_TYPE, ["$values"] = list };
                        break;
                }

                var dir     = Path.GetDirectoryName(dll)!;
                var changed = false;
                var found   = false;
                foreach (var e in list.OfType<JsonObject>())
                {
                    var path = e["Path"]?.GetValue<string>() ?? string.Empty;
                    var full = SafeFull(path);
                    var mine = Same(full, dll) || Same(full, dir);
                    // 别的位置的旧 Aetherlink.dll 会和这个冲突, 指到这里来
                    if (!mine && full.EndsWith(Path.DirectorySeparatorChar + DLL_NAME, StringComparison.OrdinalIgnoreCase))
                    {
                        e["Path"] = dll;
                        mine      = changed = true;
                    }

                    if (!mine)
                        continue;
                    if (found)
                        continue;
                    found = true;
                    if (e["IsEnabled"]?.GetValue<bool>() != true)
                    {
                        e["IsEnabled"] = true;
                        changed        = true;
                    }
                }

                if (!found)
                {
                    list.Add(new JsonObject { ["$type"] = ENTRY_TYPE, ["Path"] = dll, ["IsEnabled"] = true, ["Nickname"] = "Aetherlink" });
                    changed = true;
                }

                changed |= EnableInProfile(root, dll);

                if (changed)
                {
                    if (File.Exists(cfg) && !File.Exists(cfg + ".aetherlink.bak"))
                        File.Copy(cfg, cfg + ".aetherlink.bak");
                    var tmp = cfg + ".tmp";
                    File.WriteAllText(tmp, root.ToJsonString(new() { WriteIndented = true }));
                    File.Move(tmp, cfg, true);
                    Log.Information("[DevPlugin] 已把 {Dll} 加进卫月开发插件 ({Cfg})", dll, cfg);
                }

                return dll;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[DevPlugin] 修改 {Cfg} 失败, 游戏里可能不会加载 Aetherlink", cfg);
                return null;
            }
        }
    }

    /// <summary>
    ///     卫月只登记开发插件还不够: 第一次见到时会在默认合集 (DefaultProfile) 里记成「关」, 之后每次都不加载
    ///     (日志 "Aetherlink defaultState: false wantedByAnyProfile: false"). 这里把默认合集里的 Aetherlink 打开,
    ///     再把开发插件设置的 StartOnBoot 打开 (卫月规则: 合集开 + StartOnBoot = 启动时加载).
    /// </summary>
    private static bool EnableInProfile(JsonObject root, string dll)
    {
        var changed = false;
        Guid? workingId = null;

        // DevPluginSettings: { "$type": ..., "<dll 路径>": { StartOnBoot, WorkingPluginId, ... } }
        if (root["DevPluginSettings"] is JsonObject devs)
        {
            foreach (var (key, val) in devs.ToList())
            {
                if (key == "$type" || val is not JsonObject d || !Same(SafeFull(key), dll))
                    continue;
                if (d["StartOnBoot"]?.GetValue<bool>() == false)
                {
                    d["StartOnBoot"] = true;
                    changed          = true;
                }
                if (Guid.TryParse(d["WorkingPluginId"]?.ToString(), out var g) && g != Guid.Empty)
                    workingId = g;
            }
        }

        if (root["DefaultProfile"] is not JsonObject profile)
            return changed;
        var plugins = profile["Plugins"] switch
        {
            JsonObject o when o["$values"] is JsonArray v => v,
            JsonArray a => a,
            _ => null
        };
        if (plugins == null)
            return changed;

        var found = false;
        foreach (var e in plugins.OfType<JsonObject>())
        {
            var mine = e["InternalName"]?.ToString() == "Aetherlink" ||
                       (workingId != null && Guid.TryParse(e["WorkingPluginId"]?.ToString(), out var g) && g == workingId);
            if (!mine)
                continue;
            found = true;
            if (e["IsEnabled"]?.GetValue<bool>() != true)
            {
                e["IsEnabled"] = true;
                changed        = true;
                Log.Information("[DevPlugin] 卫月默认合集里 Aetherlink 是关的, 已打开");
            }
        }

        if (!found && workingId != null)
        {
            plugins.Add(new JsonObject
            {
                ["$type"]           = "Dalamud.Plugin.Internal.Profiles.ProfileModelV1+ProfileModelV1Plugin, Dalamud",
                ["InternalName"]    = "Aetherlink",
                ["WorkingPluginId"] = workingId.Value.ToString(),
                ["IsEnabled"]       = true
            });
            changed = true;
        }

        return changed;
    }

    private static string SafeFull(string path)
    {
        try
        {
            return string.IsNullOrWhiteSpace(path) ? string.Empty : Path.GetFullPath(path).TrimEnd('\\', '/');
        }
        catch (Exception)
        {
            return path;
        }
    }

    private static bool Same(string a, string b) =>
        a.Length > 0 && string.Equals(a.TrimEnd('\\', '/'), b.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
}
