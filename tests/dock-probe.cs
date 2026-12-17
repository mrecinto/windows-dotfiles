using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

internal static class DockProbe
{
    public static int Main(string[] args)
    {
        if (args.Length == 0) return HideBar.CheckDocks(false);
        if (HideBar.CheckDocks(true) != 0) return 1;
        Thread.Sleep(3200);
        return HideBar.CheckDocks(false);
    }
}

internal static partial class HideBar
{
    public static int CheckDocks(bool simulateLoss)
    {
        SetProcessDpiAwarenessContext(new IntPtr(-4));
        int count = 0, failures = 0;
        int simulated = 0;
        EnumWindows((bar, data) =>
        {
            var title = new StringBuilder(128);
            GetWindowText(bar, title, title.Capacity);
            if (title.ToString() != WorkspaceProtocol.BarTitle) return true;
            count++;
            Rect rect;
            var info = new MonitorInfo { Size = Marshal.SizeOf(typeof(MonitorInfo)) };
            if (!GetWindowRect(bar, out rect) || !GetMonitorInfo(MonitorFromWindow(bar, 0), ref info))
            {
                failures++;
                return true;
            }
            bool hidden = SpecialWorkspaceDisplayed(WorkspaceProtocol.Active(bar));
            Console.WriteLine("Screen ({0},{1}) bar ({2},{3}) to ({4},{5}) work top {6} auto-hide {7}",
                info.Bounds.Left, info.Bounds.Top, rect.Left, rect.Top, rect.Right, rect.Bottom, info.WorkArea.Top, hidden);
            if (!hidden && (rect.Bottom != info.WorkArea.Top || rect.Top != info.Bounds.Top ||
                rect.Left != info.Bounds.Left || rect.Right != info.Bounds.Right)) failures++;
            else if (simulateLoss && !hidden)
            {
                if (ChangeTop(MonitorFromWindow(bar, 0), rect.Bottom, info.Bounds.Top)) simulated++;
                else failures++;
            }
            return true;
        }, IntPtr.Zero);

        return count > 0 && failures == 0 && (!simulateLoss || simulated > 0) ? 0 : 1;
    }
}
