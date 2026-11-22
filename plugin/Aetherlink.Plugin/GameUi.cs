using Dalamud.Memory;
using FFXIVClientStructs.FFXIV.Client.System.String;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace Aetherlink.Plugin;

/// <summary>
///     游戏 UI 小工具 (framework 线程).
/// </summary>
internal static unsafe class GameUi
{
    public static AtkUnitBase* Addon(string name)
    {
        var ptr = Plugin.GameGui.GetAddonByName(name);
        return ptr.Address == nint.Zero ? null : (AtkUnitBase*)ptr.Address;
    }

    public static bool IsReady(AtkUnitBase* addon) => addon != null && addon->IsVisible && addon->IsReady;

    public static AtkUnitBase* ReadyAddon(string name)
    {
        var a = Addon(name);
        return IsReady(a) ? a : null;
    }

    /// <summary>
    ///     模拟点击按钮: 用按钮节点自己注册的事件调 addon->ReceiveEvent
    /// </summary>
    public static bool ReadyAddonExists(string name) => ReadyAddon(name) != null;

    public static bool ClickButton(AtkUnitBase* addon, AtkComponentButton* button)
    {
        if (addon == null || button == null || !button->IsEnabled)
            return false;
        var node = button->OwnerNode;
        if (node == null)
            return false;
        var evt = node->AtkResNode.AtkEventManager.Event;
        if (evt == null)
            return false;
        addon->ReceiveEvent(evt->State.EventType, (int)evt->Param, evt);
        return true;
    }

    public static string Text(AtkTextNode* node) =>
        node == null ? string.Empty : MemoryHelper.ReadSeStringNullTerminated((nint)node->NodeText.StringPtr.Value).TextValue;

    public static string CString(byte* ptr) =>
        ptr == null ? string.Empty : MemoryHelper.ReadSeStringNullTerminated((nint)ptr).TextValue;

    /// <summary>
    ///     SelectString / SelectIconString 菜单项
    /// </summary>
    public static List<string> MenuEntries(AtkUnitBase* addon, bool icon)
    {
        var list = new List<string>();
        if (addon == null)
            return list;
        var menu = icon ? &((AddonSelectIconString*)addon)->PopupMenu.PopupMenu : &((AddonSelectString*)addon)->PopupMenu.PopupMenu;
        for (var i = 0; i < menu->EntryCount; i++)
            list.Add(CString(menu->EntryNames[i].Value));
        return list;
    }

    public static List<string> StringValues(AtkUnitBase* addon)
    {
        var list = new List<string>();
        if (addon == null || addon->AtkValues == null)
            return list;
        for (var i = 0; i < addon->AtkValuesCount; i++)
        {
            var v = addon->AtkValues[i];
            var t = (AtkValueType)((int)v.Type & 0xF);
            list.Add(t is AtkValueType.String or AtkValueType.ConstString or AtkValueType.WideString
                         ? CString(v.String.Value)
                         : t switch
                         {
                             AtkValueType.Int  => $"#{v.Int}",
                             AtkValueType.UInt => $"#u{v.UInt}",
                             AtkValueType.Bool => $"#b{v.Byte}",
                             _                 => "#?"
                         });
        }

        return list;
    }

    public static void FireCallback(AtkUnitBase* addon, bool close, params object[] args)
    {
        var values = stackalloc AtkValue[args.Length];
        for (var i = 0; i < args.Length; i++)
        {
            values[i] = new AtkValue();
            switch (args[i])
            {
                case int n:
                    values[i].Type = AtkValueType.Int;
                    values[i].Int  = n;
                    break;
                case uint u:
                    values[i].Type = AtkValueType.UInt;
                    values[i].UInt = u;
                    break;
                case bool b:
                    values[i].Type = AtkValueType.Bool;
                    values[i].Byte = (byte)(b ? 1 : 0);
                    break;
                default:
                    throw new ArgumentException($"不支持的回调参数 {args[i]?.GetType().Name}");
            }
        }

        addon->FireCallback((uint)args.Length, values, close);
    }

    /// <summary>
    ///     执行文本指令 (和在聊天框输入一样)
    /// </summary>
    public static void ChatCommand(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || !text.StartsWith('/'))
            throw new ArgumentException("指令要以 / 开头");
        if (text.Length > 500)
            throw new ArgumentException("指令太长");
        var str = Utf8String.FromString(text);
        try
        {
            UIModule.Instance()->ProcessChatBoxEntry(str);
        }
        finally
        {
            str->Dtor(true);
        }
    }
}
