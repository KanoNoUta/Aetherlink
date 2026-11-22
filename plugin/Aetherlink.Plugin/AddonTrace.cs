using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace Aetherlink.Plugin;

/// <summary>
///     ui.trace: 一段时间内把打开的界面名和里面的文字上报服务器 (用来录「委托修理」这类还没摸清的流程)
/// </summary>
internal sealed unsafe class AddonTrace : IDisposable
{
    private DateTime until = DateTime.MinValue;
    private bool     registered;

    public bool Active => DateTime.UtcNow < until;

    public void Start(int seconds)
    {
        until = DateTime.UtcNow.AddSeconds(Math.Clamp(seconds, 5, 600));
        if (registered)
            return;
        Plugin.AddonLifecycle.RegisterListener(AddonEvent.PostSetup, OnAddon);
        Plugin.AddonLifecycle.RegisterListener(AddonEvent.PostRefresh, OnAddon);
        registered = true;
    }

    public void Stop()
    {
        until = DateTime.MinValue;
        if (!registered)
            return;
        Plugin.AddonLifecycle.UnregisterListener(AddonEvent.PostSetup, OnAddon);
        Plugin.AddonLifecycle.UnregisterListener(AddonEvent.PostRefresh, OnAddon);
        registered = false;
    }

    public void Dispose() => Stop();

    private void OnAddon(AddonEvent type, AddonArgs args)
    {
        if (!Active)
        {
            Plugin.Framework.RunOnTick(Stop);
            return;
        }

        var name = args.AddonName;
        if (name is "_NaviMap" or "_ParameterWidget" or "_TargetInfo" or "_TargetInfoMainTarget" or "_FocusTargetInfo" or "_ActionBar" or "ChatLog")
            return;
        var addon  = (AtkUnitBase*)args.Addon.Address;
        var values = GameUi.StringValues(addon).Take(60).ToArray();
        Plugin.Log.Information("[Aetherlink] trace {Type} {Name} {Values}", type, name, string.Join(" | ", values));
        _ = Plugin.Instance.Link.EventAsync("ui.trace", new { type = type.ToString(), addon = name, values });
    }
}
