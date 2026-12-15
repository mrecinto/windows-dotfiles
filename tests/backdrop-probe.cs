using System;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

// Measure the actual constructor and painting code without displaying the form.
// No image data leaves the process. Only elapsed times are printed.
internal static class BackdropProbe
{
    [STAThread]
    public static void Main() { CycleWindows.MeasureBackdrop(); }
}

internal static partial class CycleWindows
{
    public static void MeasureBackdrop()
    {
        SetProcessDpiAwarenessContext(new IntPtr(-4));
        var bounds = Screen.PrimaryScreen.Bounds;
        var display = MonitorFromPoint(new Point { X = bounds.Left, Y = bounds.Top }, 0);
        var prepare = new double[15];
        var paint = new double[prepare.Length];
        var flush = new double[prepare.Length];
        using (var target = new Bitmap(bounds.Width, bounds.Height))
        for (int i = -1; i < prepare.Length; i++)
        {
            var time = Stopwatch.StartNew();
            using (var form = new ScratchpadBackdrop(bounds, false, display, new Rectangle[0]))
            {
                if (i >= 0) prepare[i] = time.Elapsed.TotalMilliseconds;
                time.Restart();
                form.DrawToBitmap(target, form.ClientRectangle);
                if (i >= 0) paint[i] = time.Elapsed.TotalMilliseconds;
                time.Restart();
                DwmFlush();
                if (i >= 0) flush[i] = time.Elapsed.TotalMilliseconds;
            }
        }
        Console.WriteLine("{0}x{1}, median of {2} (ms): prepare {3:F2}, offscreen paint {4:F2}, DwmFlush {5:F2}",
            bounds.Width, bounds.Height, prepare.Length, prepare.OrderBy(x => x).ElementAt(prepare.Length / 2),
            paint.OrderBy(x => x).ElementAt(paint.Length / 2), flush.OrderBy(x => x).ElementAt(flush.Length / 2));
    }
}
