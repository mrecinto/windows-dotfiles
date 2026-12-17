using System;

// Shared names for messages and per-monitor signals between the three helpers.
internal static class WorkspaceProtocol
{
    public const string OverviewTitle = "Workspace overview";
    public const int OverviewDragMessage = 0x8058;
    public const string BarTitle = "Zebar - wallpaper-bar / bar";
    public const string BackdropTitle = "GlazeWM Scratchpad Backdrop";
    public const string HotkeysWindowTitle = "GlazeWM Scratchpad Hotkeys";
    public const string SpecialWorkspaces = "WASDQE";
    public const int HotkeyMessage = 0x0312;
    public const int FocusWorkspaceMessage = 0x8057;
    public const int NewWorkspaceMessage = 0x8056;
    public const string SpecialSignal = @"Local\ZebarSpecialWorkspace-";

    public static string AutoHide(IntPtr bar)
    {
        return @"Local\ZebarAutoHide-" + bar.ToInt64();
    }

    public static string Active(IntPtr bar)
    {
        return AutoHide(bar) + "-Active";
    }
}
