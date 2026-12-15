// Build with build-wm.ps1 from the repository root.
using System;
using System.Collections.Generic;
using System.IO;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using System.Linq;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

internal static partial class CycleWindows
{
    private static readonly Uri GlazeEndpoint = new Uri("ws://127.0.0.1:6123");
    private const string RecentOnMonitor = "--recent-on-monitor";
    private const string MoveToOtherMonitor = "--move-to-other-monitor";
    private const string FocusPrefix = "--focus-";
    private const int SlotCount = 10;

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder className, int length);

    [DllImport("user32.dll")]
    private static extern bool GetPhysicalCursorPos(out Point point);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out Rect rect);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 0 && SignalScratchpadCycle()) return 0;

        if (args.Length == 1 || (args.Length == 2 && args[0] == "--new-workspace"))
        {
            if (args[0] == "--new-workspace")
            {
                // Route Zebar's + through the resident Alt+C handler, including its pause guard.
                var host = FindWindow(null, WorkspaceProtocol.HotkeysWindowTitle);
                return host != IntPtr.Zero && PostMessage(host, WorkspaceProtocol.NewWorkspaceMessage,
                    new IntPtr('C'), new IntPtr(args.Length == 1 ? 0 : args[1] == "R" ? 2 : 1)) ? 0 : 1;
            }
            if (args[0] == "--close-workspace") return CloseWorkspace();
            if (args[0] == "--scratchpad-listen") return RunScratchpadHotkeys();
            if (args[0] == "--scratchpad-stop") return StopScratchpadHotkeys();
            if (args[0] == "--scratchpad") return RunScratchpad();
            if (args[0] == "--stash") return StashSpecialWorkspace(ScratchpadWorkspace);
            if (args[0] == RecentOnMonitor) return SwitchRecentWorkspace();
        }
        if (args.Length == 2 && args[0] == "--close-workspace")
        {
            Guid target;
            return Guid.TryParse(args[1], out target) ? CloseWorkspace(target.ToString()) : 2;
        }
        if (args.Length == 2 && IsSpecialWorkspace(args[1]))
        {
            if (args[0] == "--special") return OpenRecentSpecialWorkspace(args[1]);
            if (args[0] == "--stash") return StashSpecialWorkspace(args[1]);
        }

        int from = 0, to = 0;
        Guid source = Guid.Empty;
        var reorder = args.Length == 4 && args[0] == "--reorder" &&
            int.TryParse(args[1], out from) && from >= 1 && from <= SlotCount &&
            int.TryParse(args[2], out to) && to >= 1 && to <= SlotCount && from != to &&
            Guid.TryParse(args[3], out source);
        Guid transferId = Guid.Empty;
        var transfer = args.Length == 2 && args[0] == "--transfer" && Guid.TryParse(args[1], out transferId);
        var send = args.Length == 2 && args[0] == "--send" && IsSlot(args[1]);
        var bringWorkspace = args.Length == 2 && args[0] == "--bring" &&
            IsWorkspaceName(args[1]);
        var workspaceMoveDirection = args.Length == 2 && args[0] == MoveToOtherMonitor &&
            new[] { "left", "right" }.Contains(args[1]) ? args[1] : null;
        var focusDirection = args.Length == 1 && args[0].StartsWith(FocusPrefix, StringComparison.Ordinal)
            ? args[0].Substring(FocusPrefix.Length) : null;
        if ((args.Length > 1 && !transfer && !send && !reorder && !bringWorkspace && workspaceMoveDirection == null) || (args.Length == 1 &&
            args[0] != MoveToOtherMonitor &&
            !(focusDirection != null && new[] { "left", "down", "up", "right" }.Contains(focusDirection)) &&
            !IsWorkspaceName(args[0])))
            return 2;

        if (transfer) SetProcessDpiAwarenessContext(new IntPtr(-4));
        var destination = args.Length == 1 ? args[0] : null;
        try
        {
            using (var socket = new ClientWebSocket())
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                var token = timeout.Token;
                socket.ConnectAsync(GlazeEndpoint, token).GetAwaiter().GetResult();
                if (reorder)
                    WithWorkspaceLock(() => ReorderWorkspace(socket, token, from, to, source));
                else if (transfer)
                    WithWorkspaceLock(() => MoveWorkspaceToOtherMonitor(socket, token, null, transferId));
                else if (send || (bringWorkspace && IsSlot(args[1])) || IsSlot(destination))
                {
                    var monitor = ScratchpadMonitors(socket, token).Single(m => Equals(m["hasFocus"], true));
                    var name = Prefix(monitor) + (destination ?? args[1]);
                    if (send)
                    {
                        var sourceWorkspace = ScratchpadChildren(monitor).First(w => Equals(w["isDisplayed"], true));
                        var focused = ScratchpadQuery(socket, token, "focused", "focused");
                        if (Equals(focused["type"], "window"))
                            SendToWorkspace(socket, token, sourceWorkspace, focused, name);
                    }
                    else if (bringWorkspace)
                        Request(socket, token, "command focus --workspace " + name);
                    else
                        WithWorkspaceLock(() => HandleWorkspaceWindows(socket, token, name));
                }
                else if (bringWorkspace)
                    BringWorkspace(socket, token, args[1]);
                else if (focusDirection != null)
                    FocusDirection(socket, token, focusDirection);
                else if (destination == MoveToOtherMonitor || workspaceMoveDirection != null)
                    WithWorkspaceLock(() => MoveWorkspaceToOtherMonitor(socket, token, workspaceMoveDirection));
                else
                    HandleWorkspaceWindows(socket, token, destination);
                socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", token).GetAwaiter().GetResult();
            }

            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    private static void FocusDirection(ClientWebSocket socket, CancellationToken token, string direction)
    {
        var previous = GetForegroundWindow();
        Request(socket, token, "command focus --direction " + direction);

        // GlazeWM changes focus asynchronously after accepting the IPC command.
        var deadline = DateTime.UtcNow.AddMilliseconds(250);
        IntPtr focused = IntPtr.Zero;
        while (DateTime.UtcNow < deadline)
        {
            Thread.Sleep(10);
            focused = GetForegroundWindow();
            if (focused != IntPtr.Zero && focused != previous) break;
        }

        Rect bounds;
        if (focused != IntPtr.Zero && focused != previous && GetWindowRect(focused, out bounds))
            SetCursorPos(bounds.Left + (bounds.Right - bounds.Left) / 2,
                bounds.Top + (bounds.Bottom - bounds.Top) / 2);
    }

    private static bool IsSlot(string name)
    {
        int number;
        return int.TryParse(name, out number) && number >= 0 && number <= SlotCount && name == number.ToString();
    }

    private static bool IsLocal(string name)
    {
        return !string.IsNullOrEmpty(name) && (name[0] == 'L' || name[0] == 'R') && IsSlot(name.Substring(1));
    }

    // Slot 0 is addressable by shortcut but never allocated or renumbered.
    private static readonly IEnumerable<int> AutomaticSlots = Enumerable.Range(1, SlotCount);

    private static bool IsAutomaticWorkspace(string name)
    {
        return IsLocal(name) && name.Substring(1) != "0";
    }

    private static string Prefix(Dictionary<string, object> monitor)
    {
        // Use GlazeWM's bound workspaces, including when a letter is displayed.
        foreach (var child in ScratchpadChildren(monitor))
        {
            var name = (string)child["name"];
            if (IsLocal(name)) return name.Substring(0, 1);
        }
        return Convert.ToInt32(monitor["x"]) > 0 ? "R" : "L";
    }

    // Use the destination widget's physical bounds, including its current DPI.
    private static bool OverWorkspaceBar(Point cursor, IntPtr display)
    {
        var found = false;
        var title = new StringBuilder(128);
        EnumWindows((window, state) =>
        {
            Rect bounds;
            if (!IsWindowVisible(window) || MonitorFromWindow(window, 0) != display ||
                !GetWindowRect(window, out bounds) ||
                cursor.X < bounds.Left || cursor.X >= bounds.Right ||
                cursor.Y < bounds.Top || cursor.Y >= bounds.Bottom) return true;
            found = GetWindowText(window, title, title.Capacity) > 0 &&
                title.ToString() == WorkspaceProtocol.BarTitle;
            return !found;
        }, IntPtr.Zero);
        return found;
    }

    private static void MoveWorkspaceToOtherMonitor(ClientWebSocket socket, CancellationToken token,
        string requestedDirection, Guid? dragged = null)
    {
        var monitors = ScratchpadMonitors(socket, token);
        if (monitors.Length != 2) return;
        var source = monitors.FirstOrDefault(m => dragged.HasValue
            ? ScratchpadChildren(m).Any(w => Equals(w["id"], dragged.Value.ToString()))
            : Equals(m["hasFocus"], true));
        if (source == null) return;
        var workspace = ScratchpadChildren(source).FirstOrDefault(w => dragged.HasValue
            ? Equals(w["id"], dragged.Value.ToString()) : Equals(w["isDisplayed"], true));
        if (workspace == null || !IsLocal((string)workspace["name"])) return;
        var target = monitors.Single(m => m != source);
        var direction = DirectionToMonitor(monitors, source, target);
        if (direction == null || (requestedDirection != null && direction != requestedDirection)) return;
        if (dragged.HasValue)
        {
            Point cursor;
            if (!GetPhysicalCursorPos(out cursor)) return;
            var display = new IntPtr(Convert.ToInt64(target["handle"]));
            if (MonitorFromPoint(cursor, 0) != display || !OverWorkspaceBar(cursor, display)) return;
        }
        var prefix = Prefix(target);
        var free = AutomaticSlots.Select(n => prefix + n)
            .FirstOrDefault(n => !monitors.Any(m => WorkspaceOnMonitor(m, n) != null));
        if (free == null) return;
        var command = "command --id " + Guid.Parse((string)workspace["id"]);
        var update = command + " update-workspace-config --name ";
        Request(socket, token, update + free + " --bind-to-monitor " + (prefix == "L" ? 0 : 1));
        try { Request(socket, token, command + " move-workspace --direction " + direction); }
        catch
        {
            Request(socket, token, update + workspace["name"] + " --bind-to-monitor " + (prefix == "L" ? 1 : 0));
            throw;
        }
        Request(socket, token, "command focus --workspace " + free);
    }

    private static void BringWorkspace(ClientWebSocket socket, CancellationToken token, string name,
        Dictionary<string, object>[] monitors = null)
    {
        var useFocusedDisplay = monitors != null;
        monitors = monitors ?? ScratchpadMonitors(socket, token);
        var focused = Array.Find(monitors, monitor => Equals(monitor["hasFocus"], true));
        var target = useFocusedDisplay ? focused : EmptyDesktopMonitor(monitors) ?? focused;
        if (target == null) return;

        var current = ScratchpadChildren(target)
            .First(workspace => Equals(workspace["isDisplayed"], true));
        var currentName = (string)current["name"];
        if (target != focused)
            Request(socket, token, "command focus --workspace " + currentName);
        var toggleOnRefocus = !IsLocal(name) && name != ScratchpadWorkspace;
        var stateDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GlazeWM-shortcuts");
        var statePath = Path.Combine(stateDirectory, Path.GetFileName((string)target["deviceName"]) + "-numbered.txt");

        if (currentName == name)
        {
            if (!toggleOnRefocus) return;

            var savedId = File.Exists(statePath) ? File.ReadAllText(statePath) : null;
            var saved = ScratchpadChildren(target).FirstOrDefault(w => Equals(w["id"], savedId));
            var origin = saved == null ? null : (string)saved["name"];
            if (origin == name || !IsLocal(origin) || monitors.Any(monitor => monitor != target &&
                ScratchpadChildren(monitor)
                    .Any(workspace => Equals(workspace["name"], origin))))
            {
                var workspaceNames = ScratchpadChildren(target)
                    .ToDictionary(workspace => (string)workspace["id"], workspace => (string)workspace["name"]);
                origin = ((object[])target["childFocusOrder"]).Cast<string>()
                    .Where(workspaceNames.ContainsKey).Select(id => workspaceNames[id])
                    .FirstOrDefault(workspace => workspace != name && IsLocal(workspace));
            }
            if (origin != null)
                Request(socket, token, "command focus --workspace " + origin);
            return;
        }

        foreach (var source in monitors)
        {
            var workspace = ScratchpadChildren(source)
                .FirstOrDefault(child => Equals(child["name"], name));
            if (workspace == null) continue;
            if (source == target) break;

            var direction = DirectionToMonitor(monitors, source, target);
            if (direction == null) return;
            Request(socket, token, "command --id " + Guid.Parse((string)workspace["id"]) +
                " move-workspace --direction " + direction);
            break;
        }

        Request(socket, token, "command focus --workspace " + name);
        if (toggleOnRefocus && IsLocal(currentName))
        {
            Directory.CreateDirectory(stateDirectory);
            File.WriteAllText(statePath, (string)current["id"]);
        }
    }

    private static Dictionary<string, object> EmptyDesktopMonitor(Dictionary<string, object>[] monitors)
    {
        var foreground = GetForegroundWindow();
        if (foreground != IntPtr.Zero)
        {
            var className = new StringBuilder(256);
            GetClassName(foreground, className, className.Capacity);
            var name = className.ToString();
            if (name != "Progman" && name != "WorkerW") return null;
        }

        Point cursor;
        if (!GetPhysicalCursorPos(out cursor)) return null;
        foreach (var monitor in monitors)
        {
            var x = Convert.ToInt32(monitor["x"]);
            var y = Convert.ToInt32(monitor["y"]);
            if (cursor.X < x || cursor.X >= x + Convert.ToInt32(monitor["width"]) ||
                cursor.Y < y || cursor.Y >= y + Convert.ToInt32(monitor["height"])) continue;

            var displayed = ScratchpadChildren(monitor)
                .FirstOrDefault(workspace => Equals(workspace["isDisplayed"], true));
            if (displayed != null && ((object[])displayed["children"]).Length == 0) return monitor;
            break;
        }
        return null;
    }

    private static bool IsWorkspaceName(string name)
    {
        return IsSlot(name) || IsLocal(name) || (name != ScratchpadWorkspace && IsSpecialWorkspace(name));
    }

    private static string DirectionToMonitor(Dictionary<string, object>[] monitors,
        Dictionary<string, object> source, Dictionary<string, object> target)
    {
        // Match GlazeWM's directional selection so we never move to another adjacent monitor.
        foreach (var direction in new[] { "left", "right", "up", "down" })
        {
            var horizontal = direction == "left" || direction == "right";
            var axis = horizontal ? "x" : "y";
            var crossAxis = horizontal ? "y" : "x";
            var crossSize = horizontal ? "height" : "width";
            var sign = direction == "right" || direction == "down" ? 1 : -1;
            var originAxis = Convert.ToInt32(source[axis]);
            var originCross = Convert.ToInt32(source[crossAxis]);
            var originEnd = originCross + Convert.ToInt32(source[crossSize]);

            var adjacent = monitors
                .Where(monitor => sign * (Convert.ToInt32(monitor[axis]) - originAxis) > 0 &&
                    Convert.ToInt32(monitor[crossAxis]) < originEnd &&
                    Convert.ToInt32(monitor[crossAxis]) + Convert.ToInt32(monitor[crossSize]) > originCross)
                .OrderBy(monitor => sign * Convert.ToInt32(monitor[axis]))
                .FirstOrDefault();
            if (adjacent == target) return direction;
        }
        return null;
    }

    private static Dictionary<string, object> BarPalette()
    {
        try
        {
            var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WallpaperZebar", "active.json");
            var cache = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(file));
            return (Dictionary<string, object>)cache["palette"];
        }
        catch (IOException) { }
        catch (ArgumentException) { }
        return new Dictionary<string, object>();
    }

    private static System.Drawing.Drawing2D.GraphicsPath RoundedOutline(Control control, int radius)
    {
        var path = new System.Drawing.Drawing2D.GraphicsPath();
        int d = radius * 2, right = control.Width - d - 1, bottom = control.Height - d - 1;
        path.AddArc(0, 0, d, d, 180, 90);
        path.AddArc(right, 0, d, d, 270, 90);
        path.AddArc(right, bottom, d, d, 0, 90);
        path.AddArc(0, bottom, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private const string CloseWorkspaceMutex = @"Local\GlazeWM-CloseWorkspace";

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr wParam,
        IntPtr lParam, uint flags, uint timeout, out IntPtr result);

    [DllImport("user32.dll")]
    private static extern bool SystemParametersInfo(uint action, uint param, out int value, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW")]
    private static extern IntPtr GetClassIcon(IntPtr window, int index);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    private static Bitmap WorkspaceIcon(Dictionary<string, object> app)
    {
        // Request a borrowed window icon with a timeout so a hung app cannot block closing.
        IntPtr icon;
        var window = new IntPtr(Convert.ToInt64(app["handle"]));
        if (SendMessageTimeout(window, 0x7F, new IntPtr(1), IntPtr.Zero, 2, 40, out icon)
            == IntPtr.Zero) icon = IntPtr.Zero;
        if (icon == IntPtr.Zero && IntPtr.Size == 8) icon = GetClassIcon(window, -14);
        if (icon == IntPtr.Zero)
            SendMessageTimeout(window, 0x7F, new IntPtr(2), IntPtr.Zero, 2, 40, out icon);
        try
        {
            if (icon != IntPtr.Zero) return Icon.FromHandle(icon).ToBitmap();
            uint pid;
            if (GetWindowThreadProcessId(window, out pid) == 0) return null;
            using (var process = System.Diagnostics.Process.GetProcessById((int)pid))
            using (var fileIcon = Icon.ExtractAssociatedIcon(process.MainModule.FileName))
                return fileIcon == null ? null : fileIcon.ToBitmap();
        }
        catch (ArgumentException) { return null; }
        catch (System.ComponentModel.Win32Exception) { return null; }
        catch (InvalidOperationException) { return null; }
        catch (IOException) { return null; }
    }

    // Freeze just the dialog area. Downsampling removes legible detail before
    // we tint the background, and the original pixels are discarded immediately.
    private static Bitmap FrostedSurface(Rectangle bounds, Color background, Color accent)
    {
        var surface = new Bitmap(bounds.Width, bounds.Height);
        using (var canvas = Graphics.FromImage(surface))
        {
            canvas.Clear(background);
            if (SystemInformation.HighContrast) return surface;
            try
            {
                using (var sample = new Bitmap(bounds.Width, bounds.Height))
                using (var reduced = new Bitmap(24, 11))
                {
                    using (var capture = Graphics.FromImage(sample))
                        capture.CopyFromScreen(bounds.Location, System.Drawing.Point.Empty, bounds.Size);
                    using (var blur = Graphics.FromImage(reduced))
                    {
                        blur.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        blur.DrawImage(sample, 0, 0, reduced.Width, reduced.Height);
                    }
                    canvas.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    canvas.DrawImage(reduced, -20, -20, bounds.Width + 40, bounds.Height + 40);
                }
            }
            catch (System.ComponentModel.Win32Exception) { canvas.Clear(background); }

            var area = new Rectangle(System.Drawing.Point.Empty, bounds.Size);
            using (var tint = new LinearGradientBrush(area, Color.FromArgb(166, background),
                Color.FromArgb(209, background), 90f))
            using (var sheen = new LinearGradientBrush(area, Color.FromArgb(50, accent),
                Color.FromArgb(3, accent), 38f))
            {
                canvas.FillRectangle(tint, area);
                canvas.FillRectangle(sheen, area);
            }
        }
        return surface;
    }

    private sealed class GlassButton : Button
    {
        public bool Primary;
        public Color Accent;
        private bool pressed;

        public GlassButton()
        {
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            SetStyle(ControlStyles.Opaque, true);
            DoubleBuffered = true;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            pressed = e.Button == MouseButtons.Left;
            base.OnMouseDown(e);
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            pressed = false;
            base.OnMouseCaptureChanged(e);
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var hover = ClientRectangle.Contains(PointToClient(Cursor.Position));
            var fill = Primary ? Accent : Color.FromArgb(hover ? 49 : 26, Color.White);
            var g = e.Graphics;
            // Repaint the entire rectangular buffer, including the pill corners.
            // A transparent Button can otherwise reuse pixels from another control.
            g.Clear(Parent.BackColor);
            if (Parent.BackgroundImage != null)
                g.DrawImageUnscaled(Parent.BackgroundImage, -Left, -Top);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var shape = RoundedOutline(this, Height / 2 - 1))
            using (var body = new SolidBrush(fill))
            using (var shine = new LinearGradientBrush(ClientRectangle,
                Color.FromArgb(pressed ? 0 : hover ? 67 : 35, Color.White),
                Color.FromArgb(pressed ? 55 : 4, Color.Black), 90f))
            using (var edge = new Pen(!Primary && (Focused || hover) ? Accent : Color.FromArgb(85, Color.White)))
            {
                g.FillPath(body, shape);
                g.FillPath(shine, shape);
                g.DrawPath(edge, shape);
            }
            TextRenderer.DrawText(g, Text, Font, ClientRectangle, ForeColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
    }

    private static bool ConfirmWorkspaceClose(string name, List<Dictionary<string, object>> windows,
        Rectangle monitor, double scale)
    {
        Application.EnableVisualStyles();
        var palette = BarPalette();
        Func<string, string, Color> color = (key, fallback) =>
            ColorTranslator.FromHtml(palette.ContainsKey(key) ? (string)palette[key] : fallback);
        var background = color("background", "#11140f");
        var text = color("on_background", "#e1e4da");
        var accent = color("primary", "#a4d396");
        var onAccent = color("on_primary", "#10380c");

        Func<int, int> px = value => (int)Math.Round(value * scale);
        var apps = windows.GroupBy(w => (string)w["processName"], StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First()).ToArray();
        var heading = windows.Count == 1 ? "Close this window?" : "Close " + windows.Count + " windows?";
        int animations;
        var animate = SystemParametersInfo(0x1042, 0, out animations, 0) && animations != 0;
        using (var font = new Font("JetBrainsMono NFM", px(14), GraphicsUnit.Pixel))
        using (var bold = new Font(font, FontStyle.Bold))
        using (var headingFont = new Font(font.FontFamily, px(19), FontStyle.Bold, GraphicsUnit.Pixel))
        using (var fade = new System.Windows.Forms.Timer { Interval = 15 })
        using (var dialog = new Form {
            Text = "Close workspace " + name + "?",
            FormBorderStyle = FormBorderStyle.None, ShowInTaskbar = false,
            TopMost = true, KeyPreview = true, BackColor = background, ForeColor = text,
            StartPosition = FormStartPosition.Manual, AutoScaleMode = AutoScaleMode.None,
            ClientSize = new Size(px(388), px(176)), Font = font
        })
        {
            var yes = new GlassButton { Primary = true, Accent = accent, Text = "Close (y)", DialogResult = DialogResult.Yes,
                ForeColor = onAccent, Font = bold,
                Bounds = new Rectangle(px(256), px(118), px(110), px(36)) };
            var no = new GlassButton { Accent = accent, ForeColor = text, Text = "Cancel (n)", DialogResult = DialogResult.No,
                Bounds = new Rectangle(px(132), px(118), px(116), px(36)) };
            dialog.Paint += (sender, e) =>
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (var shape = RoundedOutline(dialog, px(20)))
                using (var rim = new LinearGradientBrush(dialog.ClientRectangle,
                    Color.FromArgb(155, Color.White), Color.FromArgb(48, accent), 78f))
                using (var pen = new Pen(rim, px(2))) e.Graphics.DrawPath(pen, shape);
            };

            // Mirror the tab's number and distinct apps, with room for a readable summary.
            var icons = apps.Take(5).Select(WorkspaceIcon).Where(icon => icon != null).ToArray();
            dialog.Disposed += (sender, e) => { foreach (var icon in icons) icon.Dispose(); };
            var tab = new Panel { BackColor = accent, ForeColor = onAccent,
                Bounds = new Rectangle(px(22), px(58), px(30 + (name.Length - 1) * 10 + icons.Length * 20), px(28)) };
            using (var shape = RoundedOutline(tab, px(7))) tab.Region = new Region(shape);
            tab.Paint += (sender, e) =>
            {
                var labelWidth = tab.Width - px(20 * icons.Length);
                TextRenderer.DrawText(e.Graphics, name, bold, new Rectangle(0, 0, labelWidth, tab.Height),
                    onAccent, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                for (int i = 0; i < icons.Length; i++)
                    e.Graphics.DrawImage(icons[i], labelWidth + px(20 * i), px(6), px(16), px(16));
            };
            var summary = string.Join(", ", apps.Select(app => (string)app["processName"]));
            int extra = Math.Min(px(120), Math.Max(0,
                TextRenderer.MeasureText(summary, font).Width + tab.Right + px(36) - dialog.ClientSize.Width));
            dialog.ClientSize = new Size(dialog.ClientSize.Width + extra, dialog.ClientSize.Height);
            yes.Left += extra;
            no.Left += extra;
            using (var shape = RoundedOutline(dialog, px(20))) dialog.Region = new Region(shape);
            dialog.Controls.AddRange(new Control[] { yes, no, tab, new Label {
                BackColor = Color.Transparent, Bounds = new Rectangle(px(19), px(17), px(350), px(32)), Font = headingFont,
                TextAlign = ContentAlignment.MiddleLeft, Text = heading
            }, new Label {
                BackColor = Color.Transparent, Bounds = new Rectangle(tab.Right + px(8), tab.Top, px(358) + extra - tab.Right, tab.Height),
                TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true, UseMnemonic = false,
                Text = summary
            } });
            if (animate)
            {
                dialog.Opacity = 0;
                var clock = new System.Diagnostics.Stopwatch();
                dialog.Shown += (sender, e) => { clock.Start(); fade.Start(); };
                fade.Tick += (sender, e) =>
                {
                    var progress = Math.Min(1, clock.Elapsed.TotalMilliseconds / 300);
                    dialog.Opacity = 1 - Math.Pow(1 - progress, 3);
                    if (progress >= 1) fade.Stop();
                };
            }
            dialog.AcceptButton = yes;
            dialog.CancelButton = no;
            dialog.KeyDown += (sender, e) =>
            {
                bool yesKey = e.KeyCode == Keys.Enter || e.KeyCode == Keys.Y;
                if (!yesKey && e.KeyCode != Keys.Escape && e.KeyCode != Keys.N) return;
                e.SuppressKeyPress = true;
                dialog.DialogResult = yesKey ? DialogResult.Yes : DialogResult.No;
            };
            dialog.Location = new System.Drawing.Point(monitor.X + (monitor.Width - dialog.Width) / 2,
                monitor.Y + (monitor.Height - dialog.Height) / 2);
            var glass = FrostedSurface(dialog.Bounds, background, accent);
            dialog.BackgroundImageLayout = ImageLayout.None;
            dialog.BackgroundImage = glass;
            dialog.Disposed += (sender, e) => glass.Dispose();
            // An ignored GlazeWM window needs native keyboard focus as well as TopMost.
            using (var retry = new System.Windows.Forms.Timer { Interval = 50 })
            {
                int attempts = 0;
                dialog.Shown += (sender, e) =>
                {
                    ActivateWindow(dialog.Handle);
                    yes.Focus();
                    retry.Start();
                };
                retry.Tick += (sender, e) =>
                {
                    if (++attempts >= 8 || GetForegroundWindow() == dialog.Handle)
                    {
                        retry.Stop();
                        return;
                    }
                    // Retry only during startup, after the shortcut has been released.
                    if (GetAsyncKeyState(0x12) >= 0 && !ScratchpadHotkeys.MouseButtonHeld())
                    {
                        ActivateWindow(dialog.Handle);
                        yes.Focus();
                    }
                };
                return dialog.ShowDialog() == DialogResult.Yes;
            }
        }
    }

    private static int CloseWorkspace(string targetId = null)
    {
        SetProcessDpiAwarenessContext(new IntPtr(-4));
        bool first;
        using (var guard = new Mutex(true, CloseWorkspaceMutex, out first))
        {
            if (!first) return 0;
            try
            {
                var bounds = Rectangle.Empty;
                double scale = 1;
                string id = null, name = null, monitorId = null;
                var windows = new List<Dictionary<string, object>>();
                WithScratchpadConnection((socket, token) =>
                {
                    // Alt+Q follows focus. Middle-click targets the exact tab even in the background.
                    var monitors = ScratchpadMonitors(socket, token);
                    var active = monitors.SelectMany(ScratchpadChildren).FirstOrDefault(w =>
                        targetId == null ? Equals(w["hasFocus"], true) : Equals(w["id"], targetId));
                    if (active == null) return;
                    name = (string)active["name"];
                    if (!IsLocal(name) && !(targetId != null && IsSpecialWorkspace(name))) return;
                    monitorId = (string)active["parentId"];
                    var monitor = monitors.Single(m => Equals(m["id"], monitorId));
                    id = (string)active["id"];
                    scale = Convert.ToDouble(monitor["scaleFactor"]);
                    bounds = new Rectangle(Convert.ToInt32(monitor["x"]), Convert.ToInt32(monitor["y"]),
                        Convert.ToInt32(monitor["width"]), Convert.ToInt32(monitor["height"]));
                    CollectWindows(active, windows, true);
                });
                if (id == null || (windows.Count > 0 && !ConfirmWorkspaceClose(IsLocal(name) ? name.Substring(1) : name, windows, bounds, scale)))
                    return 0;

                // Recheck the exact set after confirmation. Never close a newly arrived window.
                WithScratchpadConnection((socket, token) =>
                {
                    var requested = new HashSet<string>(windows.Select(w => (string)w["id"]));
                    for (int attempt = 0; attempt < 18; attempt++)
                    {
                        var monitors = ScratchpadMonitors(socket, token);
                        var monitor = monitors.FirstOrDefault(m => Equals(m["id"], monitorId));
                        if (monitor == null) return;
                        var active = ScratchpadChildren(monitor).FirstOrDefault(w =>
                            Equals(w["id"], id) && Equals(w["name"], name) &&
                            (targetId != null || Equals(w["hasFocus"], true)));
                        if (active == null) return;
                        var remaining = new List<Dictionary<string, object>>();
                        CollectWindows(active, remaining, true);
                        if (remaining.Count == 0)
                        {
                            if (!Equals(active["isDisplayed"], true)) return;
                            if (IsSpecialWorkspace(name) && IsOverlayMonitor(monitor) && RequestBackdropClose())
                                return;

                            // Retire a displayed tab without stealing focus from the other monitor.
                            var previous = monitors.SelectMany(ScratchpadChildren)
                                .FirstOrDefault(w => Equals(w["hasFocus"], true) && !Equals(w["id"], id));
                            var local = ScratchpadChildren(monitor).Where(w => !Equals(w["id"], id))
                                .ToDictionary(w => (string)w["id"], w => (string)w["name"]);
                            var next = ((object[])monitor["childFocusOrder"]).Cast<string>()
                                .Where(local.ContainsKey).Select(key => local[key])
                                .FirstOrDefault(IsAutomaticWorkspace);
                            if (next == null)
                            {
                                var used = monitors.SelectMany(ScratchpadChildren).Select(w => (string)w["name"]);
                                next = AutomaticSlots.Select(n => Prefix(monitor) + n).Except(used).FirstOrDefault();
                            }
                            if (next != null)
                            {
                                Request(socket, token, "command focus --workspace " + next);
                                if (previous != null)
                                    Request(socket, token, "command focus --container-id " + Guid.Parse((string)previous["id"]));
                            }
                            return;
                        }
                        if (attempt == 0)
                        {
                            if (!requested.SetEquals(remaining.Select(w => (string)w["id"]))) return;
                            foreach (var window in requested)
                                Request(socket, token, "command --id " + Guid.Parse(window) + " close");
                        }
                        // Leave slow apps and save prompts alone.
                        Thread.Sleep(100);
                    }
                });
                return 0;
            }
            catch (Exception error) { return LogScratchpadError(error); }
        }
    }

    // All multi-step changes share this lock across the host and shortcut processes.
    private static void WithWorkspaceLock(Action action)
    {
        using (var guard = new Mutex(false, @"Local\ZebarWorkspaceReorder"))
        {
            try
            {
                if (!guard.WaitOne(1500)) throw new InvalidOperationException("Workspace update timed out.");
            }
            catch (AbandonedMutexException) { } // Ownership passed to this thread.
            try { action(); }
            finally { guard.ReleaseMutex(); }
        }
    }

    private static IEnumerable<Dictionary<string, object>> NumberedWorkspaces(
        Dictionary<string, object> monitor)
    {
        var prefix = Prefix(monitor);
        return ScratchpadChildren(monitor)
            .Where(w => IsAutomaticWorkspace((string)w["name"]) && ((string)w["name"]).StartsWith(prefix))
            .OrderBy(w => int.Parse(((string)w["name"]).Substring(1)));
    }

    private static void CompactWorkspaces(ClientWebSocket socket, CancellationToken token,
        Dictionary<string, object>[] monitors)
    {
        // Most events need no commands. Only re-query if we observed a gap,
        // since a drag or monitor transfer may have been mid-rename.
        if (!monitors.Any(m => NumberedWorkspaces(m)
            .Where((w, i) => !Equals(w["name"], Prefix(m) + (i + 1))).Any())) return;

        WithWorkspaceLock(() =>
        {
            var latest = ScratchpadMonitors(socket, token);
            foreach (var monitor in latest)
            {
                var slot = 1;
                foreach (var workspace in NumberedWorkspaces(monitor))
                {
                    // Ascending order guarantees each destination was vacated first.
                    var next = Prefix(monitor) + slot++;
                    if (Equals(workspace["name"], next)) continue;
                    Request(socket, token, "command --id " + Guid.Parse((string)workspace["id"]) +
                        " update-workspace-config --name " + next);
                }
            }
        });
    }

    // Rotate names only. Moving windows individually would flatten nested splits.
    private static void ReorderWorkspace(ClientWebSocket socket, CancellationToken token,
        int from, int to, Guid source)
    {
        var data = (Dictionary<string, object>)Request(socket, token, "query workspaces")["data"];
        var ids = ((object[])data["workspaces"]).Cast<Dictionary<string, object>>()
            .ToDictionary(w => (string)w["name"], w => Guid.Parse((string)w["id"]));
        var original = ids.FirstOrDefault(pair => pair.Value == source).Key;
        if (!IsLocal(original) || original.Substring(1) != from.ToString())
            throw new InvalidOperationException("Dragged workspace changed.");

        var prefix = original.Substring(0, 1);
        Guid current;
        var undo = new Stack<string>();
        Action<Guid, string, string> rename = (id, previous, next) =>
        {
            var command = "command --id " + id + " update-workspace-config --name ";
            Request(socket, token, command + next);
            undo.Push(command + previous);
        };
        var temporary = "reorder-" + source.ToString("N");
        try
        {
            rename(source, original, temporary);
            var step = Math.Sign(to - from);
            for (int slot = from; slot != to; slot += step)
            {
                var neighbor = prefix + (slot + step);
                // Unopened numbers are empty slots, with no workspace to rename.
                if (ids.TryGetValue(neighbor, out current))
                    rename(current, neighbor, prefix + slot);
            }
            rename(source, temporary, prefix + to);
        }
        catch
        {
            while (undo.Count > 0) Request(socket, token, undo.Pop());
            throw;
        }
    }

    private static void HandleWorkspaceWindows(ClientWebSocket socket, CancellationToken token, string destination)
    {
        var data = (Dictionary<string, object>)Request(socket, token, "query workspaces")["data"];
        foreach (Dictionary<string, object> workspace in (object[])data["workspaces"])
        {
            if (!Equals(workspace["hasFocus"], true)) continue;

            var windows = new List<Dictionary<string, object>>();
            CollectWindows(workspace, windows, destination != null);
            if (destination != null)
                MoveWindows(socket, token, workspace, windows, destination);
            else if (windows.Count > 1)
            {
                var focused = windows.FindIndex(window => Equals(window["hasFocus"], true));
                var next = windows[(focused + 1) % windows.Count];
                Request(socket, token, "command focus --container-id " + Guid.Parse((string)next["id"]));
            }
            break;
        }
    }

    private static int SwitchRecentWorkspace()
    {
        try
        {
            if (CloseBackdropOnForegroundMonitor()) return 0;
            string special = null;
            WithScratchpadConnection((socket, token) => special = FocusRecentOnMonitor(socket, token, true));
            return special == null ? 0 : OpenRecentSpecialWorkspace(special);
        }
        catch (Exception error) { return LogScratchpadError(error); }
    }

    private static string FocusRecentOnMonitor(ClientWebSocket socket, CancellationToken token,
        bool useSpecialOverlay = false)
    {
        foreach (var monitor in ScratchpadMonitors(socket, token))
        {
            if (!Equals(monitor["hasFocus"], true)) continue;
            var showOverlay = useSpecialOverlay && IsOverlayMonitor(monitor);
            if (showOverlay && RequestBackdropClose()) return null;

            var workspaces = ScratchpadChildren(monitor)
                .ToDictionary(workspace => (string)workspace["id"]);
            foreach (string id in (object[])monitor["childFocusOrder"])
            {
                Dictionary<string, object> workspace;
                if (!workspaces.TryGetValue(id, out workspace) ||
                    Equals(workspace["isDisplayed"], true)) continue;

                var name = (string)workspace["name"];
                if (!useSpecialOverlay && IsSpecialWorkspace(name)) continue;
                if (showOverlay && IsSpecialWorkspace(name)) return name;
                // Workspace focus redraws both workspaces, updating their native visibility.
                Request(socket, token, "command focus --workspace " + name);
                break;
            }
            return null;
        }
        return null;
    }

    private static void SendToWorkspace(ClientWebSocket socket, CancellationToken token,
        Dictionary<string, object> source, Dictionary<string, object> window, string destination)
    {
        ScratchpadWindowCommand(socket, token, window, "move --workspace " + destination);
        if (IsSpecialWorkspace((string)source["name"]) && IsLocal(destination) &&
            Equals(((Dictionary<string, object>)window["state"])["type"], "floating"))
            ScratchpadWindowCommand(socket, token, window, "set-tiling");
    }

    private static void MoveWindows(ClientWebSocket socket, CancellationToken token,
        Dictionary<string, object> workspace, List<Dictionary<string, object>> windows, string destination)
    {
        if (windows.Count == 0 || Equals(workspace["name"], destination)) return;

        // Move the focused window last so focus stays in the source during the transfer.
        var focused = windows.FindIndex(window => Equals(window["hasFocus"], true));
        if (focused >= 0)
        {
            var window = windows[focused];
            windows.RemoveAt(focused);
            windows.Add(window);
        }

        foreach (var window in windows)
            SendToWorkspace(socket, token, workspace, window, destination);
        Request(socket, token, "command focus --workspace " + destination);
    }

    private static void CollectWindows(Dictionary<string, object> container, List<Dictionary<string, object>> windows,
        bool includeMinimized)
    {
        if (Equals(container["type"], "window"))
        {
            var state = (Dictionary<string, object>)container["state"];
            if (includeMinimized || !Equals(state["type"], "minimized")) windows.Add(container);
            return;
        }

        object children;
        if (!container.TryGetValue("children", out children)) return;
        foreach (Dictionary<string, object> child in (object[])children)
            CollectWindows(child, windows, includeMinimized);
    }

    private static Dictionary<string, object> Request(ClientWebSocket socket, CancellationToken token, string command)
    {
        var request = new ArraySegment<byte>(Encoding.UTF8.GetBytes(command));
        socket.SendAsync(request, WebSocketMessageType.Text, true, token).GetAwaiter().GetResult();

        var result = ReadGlazeMessage(socket, token).GetAwaiter().GetResult();
        if (result == null) throw new IOException("GlazeWM closed the connection.");
        if (!Equals(result["success"], true)) throw new InvalidOperationException((string)result["error"]);
        return result;
    }

    private const int MaxMessageBytes = 16 * 1024 * 1024;

    private static async Task<Dictionary<string, object>> ReadGlazeMessage(ClientWebSocket socket,
        CancellationToken token)
    {
        var buffer = new ArraySegment<byte>(new byte[8192]);
        using (var message = new MemoryStream())
        {
            WebSocketReceiveResult response;
            do
            {
                response = await socket.ReceiveAsync(buffer, token).ConfigureAwait(false);
                if (response.MessageType != WebSocketMessageType.Text) return null;
                if (message.Length + response.Count > MaxMessageBytes)
                    throw new IOException("GlazeWM response too large.");
                message.Write(buffer.Array, buffer.Offset, response.Count);
            }
            while (!response.EndOfMessage);

            var json = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            return new JavaScriptSerializer { MaxJsonLength = MaxMessageBytes }.DeserializeObject(json) as Dictionary<string, object>;
        }
    }
}
