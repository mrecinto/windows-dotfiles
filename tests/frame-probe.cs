using System;
using Node = System.Collections.Generic.Dictionary<string, object>;
using System.Diagnostics;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using System.Runtime.InteropServices;

internal static class FrameProbe
{
    [STAThread]
    public static void Main(string[] args)
    {
        try
        {
            if (args.Contains("--live")) CycleWindows.CheckLiveOverview();
            else CycleWindows.MeasureFrame();
        }
        catch (Exception e) { Console.WriteLine(e.Message); Environment.ExitCode = 1; }
    }
}

internal static partial class CycleWindows
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    [DllImport("gdi32.dll")]
    private static extern uint GetPixel(IntPtr dc, int x, int y);

    private static void CheckColor(Rectangle area, Color color)
    {
        var dc = GetDC(IntPtr.Zero);
        try
        {
            var pixel = GetPixel(dc, area.X + area.Width / 2, area.Y + area.Height / 2);
            var actual = ColorTranslator.FromWin32((int)pixel);
            if (Math.Abs(actual.R - color.R) + Math.Abs(actual.G - color.G) + Math.Abs(actual.B - color.B) > 25)
                throw new Exception("Expected " + color + ", got " + actual);
        }
        finally { ReleaseDC(IntPtr.Zero, dc); }
    }

    private sealed class TestTile : Form
    {
        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams
        {
            get { var p = base.CreateParams; p.ExStyle |= 0x08000080; return p; }
        }
    }

    private sealed partial class Overview
    {
        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams
        {
            get { var p = base.CreateParams; p.ExStyle |= 0x08000080; return p; }
        }
    }

    public static void CheckLiveOverview()
    {
        SetProcessDpiAwarenessContext(new IntPtr(-4));
        var bounds = Screen.PrimaryScreen.Bounds;
        var area = new Rectangle(bounds.Right - 340, bounds.Bottom - 360, 300, 240);
        using (var tile = new TestTile { FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.Manual,
            Bounds = area, BackColor = Color.SteelBlue, ShowInTaskbar = false })
        {
            tile.Show();
            tile.Update();
            DwmFlush();
            int cloak = 1;
            if (DwmSetWindowAttribute(tile.Handle, 13, ref cloak, sizeof(int)) != 0)
                throw new Exception("Could not cloak source");
            DwmFlush();
            var window = new Node { {"type","window"}, {"processName","Test"}, {"handle",tile.Handle.ToInt64()},
                {"x",0}, {"y",0}, {"width",300}, {"height",240}, {"hasFocus",false},
                {"state",new Node { {"type","tiling"} }} };
            var space = new Node { {"type","workspace"}, {"name","L1"}, {"isDisplayed",false},
                {"x",0}, {"y",0}, {"width",300}, {"height",240}, {"children",new object[] { window }} };
            var monitor = new Node { {"x",area.X}, {"y",area.Y}, {"width",300}, {"height",240},
                {"children",new object[] { space }} };
            using (var view = new Overview(monitor))
            {
                view.Show();
                view.Update();
                foreach (var color in new[] { Color.SteelBlue, Color.Orange, Color.SeaGreen, Color.Orchid })
                {
                    tile.BackColor = color;
                    tile.Refresh();
                    Application.DoEvents();
                    DwmFlush();
                    System.Threading.Thread.Sleep(90);
                    Application.DoEvents();
                    if (Presented(tile.Handle)) throw new Exception("Test source became visible");
                    CheckColor(area, color);
                    Console.WriteLine("Hidden tile preview updated: " + color.Name);
                }
                view.Close();
            }
        }
    }

    public static void MeasureFrame()
    {
        SetProcessDpiAwarenessContext(new IntPtr(-4));
        var bounds = Screen.PrimaryScreen.Bounds;
        var area = new Rectangle(bounds.Right - 150, bounds.Bottom - 180, 64, 64);
        var color = Color.FromArgb(53, 125, 170);
        var samples = new double[7];
        using (var tile = new TestTile { FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.Manual,
            BackColor = color, Bounds = area, ShowInTaskbar = false })
        {
            tile.Show();
            tile.Update();
            DwmFlush();
            CheckColor(area, color);
            for (int i = -1; i < samples.Length; i++)
            {
                var timer = Stopwatch.StartNew();
                using (var frame = new SwitchFrame(bounds, new[] { tile.Handle }))
                {
                    if (i >= 0) samples[i] = timer.Elapsed.TotalMilliseconds;
                    int value = 1;
                    if (DwmSetWindowAttribute(tile.Handle, 13, ref value, sizeof(int)) != 0)
                        throw new Exception("Failed to cloak test tile.");
                    DwmFlush();
                    System.Threading.Thread.Sleep(25);
                    DwmFlush();
                    if (Presented(tile.Handle)) throw new Exception("Test tile was not cloaked.");
                    if (GetForegroundWindow() == frame.Handle || !IsWindowVisible(frame.Handle))
                        throw new Exception("Unexpected frame visibility or activation.");
                    CheckColor(area, color);
                    value = 0;
                    DwmSetWindowAttribute(tile.Handle, 13, ref value, sizeof(int));
                    DwmFlush();
                }
            }
        }
        Console.WriteLine("Test tile remained visible during cloaking. Median setup {0:F2} ms",
            samples.OrderBy(x => x).ElementAt(samples.Length / 2));
    }
}
