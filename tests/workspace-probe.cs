using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;

// Compile alongside the shortcut sources with /main:WorkspaceProbe. Read-only.
internal static class WorkspaceProbe
{
    [STAThread]
    public static void Main() { CycleWindows.Probe(); }
}

internal static partial class CycleWindows
{
    private sealed partial class Overview
    {
        public void CheckCards()
        {
            var hwnd = Handle;
            var images = PrepareBackgrounds(BackColor, ClientSize).GetAwaiter().GetResult();
            var loadTime = Stopwatch.StartNew();
            OnLoad(EventArgs.Empty);
            Console.WriteLine("Overview load {0} x {1}: {2:F2} ms", Width, Height, loadTime.Elapsed.TotalMilliseconds);
            if (images.Count > 0 && (backdrop == null || backdrop != images[ClientSize])) throw new Exception("Missing wallpaper backdrop");
            using (var frame = new System.Drawing.Bitmap(Width, Height))
            {
                DrawToBitmap(frame, ClientRectangle);
                Console.WriteLine("Overview {0} x {1}, accent {2}", Width, Height, accent);
                var preview = Environment.GetEnvironmentVariable("WM_PROBE_PREVIEW");
                if (!string.IsNullOrEmpty(preview))
                    using (var reduced = new System.Drawing.Bitmap(frame, Width / 3, Height / 3))
                        reduced.Save(System.IO.Path.Combine(preview, "overview-" + Width + ".png"),
                            System.Drawing.Imaging.ImageFormat.Png);
            }
            for (int i = 0; i < cards.Length; i++)
                if (!ClientRectangle.Contains(cards[i]) || Hit(cards[i].Location) != i)
                    throw new Exception("Invalid overview grid");
            foreach (var space in spaces)
            {
                var window = OverviewWindow(space);
                var handles = WorkspaceHandles(space);
                if (window == null ? handles.Length != 0 :
                    !handles.Contains(new IntPtr(Convert.ToInt64(window["handle"]))))
                    throw new Exception("Invalid overview focus target");
            }
            Console.WriteLine("{0} workspace cards, {1} DWM thumbnails", cards.Length, previews.Count);
            if (cards.Length > 0)
            {
                int choices = 0;
                Chosen += id => { if (id == (string)spaces[0]["id"]) choices++; };
                Choose(0);
                Choose(0);
                if (choices != 1) throw new Exception("Duplicate or missing selection");
            }
            Close();
        }
    }

    public static void Probe()
    {
        if (IsLocal("L0") || IsSlot("0") || ShortcutSlot(9) != -1 || ShortcutSlot(0xC0) != 0 || ShortcutSlot('0') != 10 ||
            ShortcutSlot('A') != null || ShortcutSlot(0x60) != null ||
            Enumerable.Range(1, 9).Any(n => ShortcutSlot('0' + n) != n))
            throw new Exception("Incorrect workspace key mapping");
        SetProcessDpiAwarenessContext(new IntPtr(-4));
        WithScratchpadConnection((socket, token) =>
        {
            foreach (var monitor in ScratchpadMonitors(socket, token))
                for (int pass = 0; pass < 3; pass++)
                    using (var overview = new Overview(monitor)) overview.CheckCards();
        });
        using (var session = new CommandSession())
        {
            Action<System.Net.WebSockets.ClientWebSocket, CancellationToken> query = (socket, token) =>
            {
                var monitors = ScratchpadMonitors(socket, token);
                if (monitors.Length == 0 || monitors.Select(Prefix).Distinct().Count() != monitors.Length)
                    throw new Exception("Ambiguous workspace prefixes");
                foreach (var monitor in monitors)
                    foreach (var child in ScratchpadChildren(monitor))
                    {
                        var name = (string)child["name"];
                        if (IsLocal(name) && !name.StartsWith(Prefix(monitor)))
                            throw new Exception("Mismatched binding for " + name);
                    }
            };
            session.Run(CancellationToken.None, query);
            WithScratchpadConnection(query);
            const int samples = 25;
            var fresh = new double[samples];
            var reused = new double[samples];
            for (int i = 0; i < samples; i++)
            {
                var timer = Stopwatch.StartNew();
                WithScratchpadConnection(query);
                fresh[i] = timer.Elapsed.TotalMilliseconds;
                timer.Restart();
                session.Run(CancellationToken.None, query);
                reused[i] = timer.Elapsed.TotalMilliseconds;
            }
            Array.Sort(fresh);
            Array.Sort(reused);
            Console.WriteLine("Median query monitors ({0} samples each): fresh {1:F2} ms, reused {2:F2} ms",
                samples, fresh[samples / 2], reused[samples / 2]);
        }
    }
}
