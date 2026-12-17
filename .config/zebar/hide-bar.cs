// Build with build-wm.ps1 from the repository root.
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

internal static partial class HideBar
{
    private const uint AddAppBar = 0;
    private const uint RemoveAppBar = 1;
    private const uint QueryAppBarPosition = 2;
    private const uint SetAppBarPosition = 3;
    private const int SlideTime = 220;

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Rect Bounds, WorkArea;
        public int Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AppBarData
    {
        public int Size;
        public IntPtr Window;
        public uint CallbackMessage, Edge;
        public Rect Bounds;
        public IntPtr Parameter;
    }

    private delegate bool WindowCallback(IntPtr window, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr context);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(Point point, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(WindowCallback callback, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr window, StringBuilder text, int capacity);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out Rect bounds);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr window, IntPtr region, bool redraw);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr handle);

    [DllImport("shell32.dll")]
    private static extern UIntPtr SHAppBarMessage(uint message, ref AppBarData data);

    private static void Main(string[] args)
    {
        SetProcessDpiAwarenessContext(new IntPtr(-4));
        Point point;
        int dragHover;
        if (args.Length == 0 && GetCursorPos(out point))
        {
            var bar = FindBar(point);
            if (bar == IntPtr.Zero) return;
            EventWaitHandle toggle;
            if (!EventWaitHandle.TryOpenExisting(WorkspaceProtocol.AutoHide(bar), out toggle)) return;
            using (toggle) toggle.Set();
        }
        else if (args.Length > 1 && args[0] == "--icons")
            ServeIcons(args);
        else if (args.Length == 4 && args[0] == "--watch" &&
            int.TryParse(args[3], out dragHover) && dragHover > 0 &&
            int.TryParse(args[1], out point.X) && int.TryParse(args[2], out point.Y))
        {
            var bar = FindBar(point);
            if (bar != IntPtr.Zero) Watch(bar, dragHover);
        }
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y,
        int width, int height, uint flags);

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    private static extern bool SetWorkArea(uint action, uint parameter, ref Rect area, uint flags);

    // Explorer can acknowledge ABM_SETPOS without updating rcWork after resume.
    // Only replace the top edge of an otherwise unreserved display. Do not persist it.
    private static bool ChangeTop(IntPtr monitor, int expected, int top)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf(typeof(MonitorInfo)) };
        if (!GetMonitorInfo(monitor, ref info) || info.WorkArea.Top != expected ||
            top < info.Bounds.Top || top >= info.WorkArea.Bottom) return false;
        var area = info.WorkArea;
        area.Top = top;
        return SetWorkArea(0x002F, 0, ref area, 2); // SPI_SETWORKAREA, SPIF_SENDCHANGE
    }

    // One watcher process owns one bar. Undo only a fallback it applied itself.
    private static IntPtr fallbackMonitor;
    private static Rect fallbackDock;

    private static void ReleaseFallback()
    {
        if (fallbackMonitor == IntPtr.Zero) return;
        ChangeTop(fallbackMonitor, fallbackDock.Bottom, fallbackDock.Top);
        fallbackMonitor = IntPtr.Zero;
    }

    private static void AlignDockedBar(IntPtr bar, bool register = false)
    {
        // The shell can lose the reservation while the HWND survives sleep.
        // Read fresh physical bounds each time, including on mixed-DPI displays.
        var info = new MonitorInfo { Size = Marshal.SizeOf(typeof(MonitorInfo)) };
        Rect rect;
        var monitor = MonitorFromWindow(bar, 0);
        if (!GetWindowRect(bar, out rect) || !GetMonitorInfo(monitor, ref info)) return;
        int height = rect.Bottom - rect.Top;
        var dock = info.Bounds;
        if (height <= 0 || height >= (dock.Bottom - dock.Top) / 2) return;
        dock.Bottom = dock.Top + height;
        if (fallbackMonitor != IntPtr.Zero && (fallbackMonitor != monitor ||
            fallbackDock.Top != dock.Top || fallbackDock.Bottom != dock.Bottom))
            ReleaseFallback();
        if (register || info.WorkArea.Top != dock.Bottom)
        {
            var data = new AppBarData {
                Size = Marshal.SizeOf(typeof(AppBarData)), Window = bar, Edge = 1, Bounds = dock
            };
            // ABM_NEW can report an existing registration with a stale rectangle.
            // In either case negotiate the position without removing other appbars.
            SHAppBarMessage(AddAppBar, ref data);
            if (SHAppBarMessage(QueryAppBarPosition, ref data) != UIntPtr.Zero)
            {
                data.Bounds.Bottom = data.Bounds.Top + height;
                if (SHAppBarMessage(SetAppBarPosition, ref data) != UIntPtr.Zero)
                    dock = data.Bounds;
            }
            if (dock.Top == info.Bounds.Top && ChangeTop(monitor, dock.Top, dock.Bottom))
            {
                fallbackMonitor = monitor;
                fallbackDock = dock;
            }
        }
        if (rect.Left == dock.Left && rect.Right == dock.Right &&
            rect.Top == dock.Top && rect.Bottom == dock.Bottom) return;
        const uint noZOrder = 4, noActivate = 16;
        SetWindowPos(bar, IntPtr.Zero, dock.Left, dock.Top,
            dock.Right - dock.Left, height, noZOrder | noActivate);
    }

    private static void Watch(IntPtr bar, int dragHover)
    {
        uint processId;
        GetWindowThreadProcessId(bar, out processId);
        bool created;
        using (var toggle = new EventWaitHandle(false, EventResetMode.AutoReset, WorkspaceProtocol.AutoHide(bar), out created))
        {
            if (!created) return;
            var eventThread = new Thread(() => WatchWindowEvents(bar, dragHover)) { IsBackground = true };
            eventThread.Start();
            new Thread(() => Playback.WatchShared(processId, Notify)) { IsBackground = true }.Start();
            new Thread(WatchAppearance) { IsBackground = true }.Start();
            // Wait for docking to settle. AutoHide owns this thread while unpinned.
            while (IsOwnedBy(bar, processId))
            {
                bool toggleRequested = toggle.WaitOne(1000);
                if (!IsOwnedBy(bar, processId)) break;
                if (toggleRequested) AutoHide(bar, processId, toggle);
                else AlignDockedBar(bar);
            }
            ReleaseFallback();
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr wParam,
        IntPtr lParam, uint flags, uint timeout, out IntPtr result);

    [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW")]
    private static extern IntPtr GetClassIcon(IntPtr window, int index);

    private static Icon WindowIcon(IntPtr window)
    {
        uint pid;
        if (GetWindowThreadProcessId(window, out pid) == 0) return null;

        // WM_GETICON and class icons are borrowed. Clone before disposing.
        IntPtr handle;
        if (SendMessageTimeout(window, 0x7F, new IntPtr(1), IntPtr.Zero, 2, 100, out handle)
            == IntPtr.Zero) handle = IntPtr.Zero;
        if (handle == IntPtr.Zero && IntPtr.Size == 8) handle = GetClassIcon(window, -14);
        if (handle == IntPtr.Zero)
            SendMessageTimeout(window, 0x7F, new IntPtr(2), IntPtr.Zero, 2, 100, out handle);
        if (handle != IntPtr.Zero) return (Icon)Icon.FromHandle(handle).Clone();
        using (var process = Process.GetProcessById((int)pid))
            return Icon.ExtractAssociatedIcon(process.MainModule.FileName);
    }

    private static void ServeIcons(string[] args)
    {
        for (int i = 1; i < args.Length; i++)
        {
            long window;
            if (!long.TryParse(args[i], out window)) continue;
            var png = "";
            try
            {
                using (var icon = WindowIcon(new IntPtr(window)))
                {
                    if (icon != null)
                    using (var original = icon.ToBitmap())
                    using (var bitmap = new Bitmap(original, 24, 24))
                    using (var stream = new MemoryStream())
                    {
                        bitmap.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
                        png = Convert.ToBase64String(stream.ToArray());
                    }
                }
            }
            catch (Exception error)
            {
                // A window can disappear or deny access while the request is queued.
                Console.Error.WriteLine("Workspace icon: " + error.Message);
            }
            Notify(window + " " + png);
        }
    }

    private delegate void WinEvent(IntPtr hook, uint kind, IntPtr window,
        int objectId, int childId, uint thread, uint time);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint first, uint last, IntPtr module,
        WinEvent callback, uint process, uint thread, uint flags);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    // Receive taskbar attention requests on the same message loop as drag events.
    private sealed class AttentionListener : System.Windows.Forms.NativeWindow
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int RegisterWindowMessage(string name);

        [DllImport("user32.dll")]
        private static extern bool RegisterShellHookWindow(IntPtr window);

        private readonly int shellMessage = RegisterWindowMessage("SHELLHOOK");

        public AttentionListener()
        {
            CreateHandle(new System.Windows.Forms.CreateParams());
            if (!RegisterShellHookWindow(Handle))
                Console.Error.WriteLine("Could not register Zebar shell listener.");
        }

        protected override void WndProc(ref System.Windows.Forms.Message message)
        {
            const int HSHELL_FLASH = 0x8006;
            if (shellMessage != 0 && message.Msg == shellMessage &&
                message.WParam.ToInt64() == HSHELL_FLASH)
                Notify("flash " + message.LParam.ToInt64());
            base.WndProc(ref message);
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder name, int capacity);

    private static bool HasClass(IntPtr window, string name)
    {
        var buffer = new StringBuilder(64);
        return GetClassName(window, buffer, buffer.Capacity) > 0 && buffer.ToString() == name;
    }

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    // Changing workspace can end the native title-bar move loop. Resume only
    // the interrupted foreground window while the original press is held.
    private static void ResumeMove(IntPtr window)
    {
        // Wait through the transient focus change while GlazeWM retiles.
        var elapsed = Stopwatch.StartNew();
        var timer = new System.Windows.Forms.Timer { Interval = 16 };
        timer.Tick += (sender, args) =>
        {
            bool held = GetAsyncKeyState(1) < 0 && GetAsyncKeyState(27) >= 0;
            if (held && elapsed.ElapsedMilliseconds < 900 &&
                (elapsed.ElapsedMilliseconds < 300 || GetForegroundWindow() != window)) return;
            timer.Dispose();
            Point cursor;
            if (held && GetForegroundWindow() == window && GetCursorPos(out cursor))
            {
                const uint captionDown = 0xA1; // WM_NCLBUTTONDOWN
                const int caption = 2; // HTCAPTION
                PostMessage(window, captionDown, new IntPtr(caption),
                    new IntPtr((cursor.Y << 16) | (cursor.X & 0xffff)));
            }
        };
        timer.Start();
    }

    // Keep idle refreshes in the existing watcher. Only start Matugen on a change.
    private static string AppearanceStamp(out string theme)
    {
        const string user = @"HKEY_CURRENT_USER\";
        theme = Convert.ToInt32(Microsoft.Win32.Registry.GetValue(
            user + @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "AppsUseLightTheme", 1)) == 0 ? "dark" : "light";
        var path = Microsoft.Win32.Registry.GetValue(user + @"Control Panel\Desktop", "WallPaper", "") as string;
        if (!File.Exists(path))
            path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                @"Microsoft\Windows\Themes\TranscodedWallpaper");
        var image = new FileInfo(path);
        return image.Exists ? path + "|" + image.LastWriteTimeUtc.Ticks + "|" + image.Length : "";
    }

    private static void WatchAppearance()
    {
        string previous = null, previousTheme = null;
        while (true)
        {
            try
            {
                string theme;
                var stamp = AppearanceStamp(out theme);
                if (previous != null && stamp != previous) Notify("wallpaper");
                if (previousTheme != null && theme != previousTheme) Notify("theme " + theme);
                previous = stamp;
                previousTheme = theme;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (ArgumentException) { }
            Thread.Sleep(5000);
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string className, string title);

    private static void WatchWindowEvents(IntPtr bar, int dragHover)
    {
        const uint captureStart = 8, captureEnd = 9, moveStart = 10, moveEnd = 11;
        var oleCapture = IntPtr.Zero;
        var moving = IntPtr.Zero;
        var initial = new Rect();
        var hovering = false;
        var overBar = new Stopwatch();
        var moved = false;
        var timer = new System.Windows.Forms.Timer { Interval = 16 };

        Action<bool, bool> report = (drop, cancel) =>
        {
            Point cursor;
            Rect bounds, current;
            // GlazeWM can retile the window before the end event arrives.
            // Remember a translation observed during the drag, excluding resizes.
            if (!moved && GetWindowRect(moving, out current))
                moved = current.Right - current.Left == initial.Right - initial.Left &&
                    current.Bottom - current.Top == initial.Bottom - initial.Top &&
                    (current.Left != initial.Left || current.Top != initial.Top);
            if (!moved || !GetCursorPos(out cursor)) return;
            var grid = oleCapture == IntPtr.Zero ? FindWindow(null, WorkspaceProtocol.OverviewTitle) : IntPtr.Zero;
            if (grid != IntPtr.Zero && MonitorFromWindow(grid, 0) == MonitorFromWindow(bar, 0))
            {
                if (hovering) Notify("leave");
                hovering = false;
                IntPtr result;
                // The overview owns the pointer preview until release, even across gaps.
                int action = !drop ? 0 : cancel || GetAsyncKeyState(27) < 0 ? -1 : 1;
                if (SendMessageTimeout(grid, WorkspaceProtocol.OverviewDragMessage,
                    new IntPtr(action), moving, 2, 100, out result) != IntPtr.Zero &&
                    action == 1 && result != IntPtr.Zero)
                {
                    int card = result.ToInt32();
                    string label = card <= 10 ? card.ToString() : ((char)card).ToString();
                    Notify("gridDrop " + moving.ToInt64() + " " + label);
                }
                return;
            }
            if (!cancel && GetWindowRect(bar, out bounds) &&
                cursor.X >= bounds.Left && cursor.X < bounds.Right &&
                cursor.Y >= bounds.Top && cursor.Y < bounds.Bottom)
            {
                Notify((oleCapture != IntPtr.Zero ? "ole" : "") + (drop ? "drop " : "drag ") + moving.ToInt64() + " " +
                    (cursor.X - bounds.Left) + " " + (cursor.Y - bounds.Top));
                if (!hovering) overBar.Restart();
                hovering = !drop;
            }
            else if (hovering)
            {
                Notify("leave");
                hovering = false;
            }
        };

        timer.Tick += (sender, args) => report(false, false);
        WinEvent callback = (hook, kind, window, obj, child, thread, time) =>
        {
            // AltSnap consumes the mouse press but still emits move/size events.
            // Both paths must pass the translation check above (Alt+right resizes).
            const int leftButton = 1, alt = 0x12;
            // Observe the Windows OLE capture window without taking ownership
            // of the drop. The source app retains its native drag behavior.
            if (kind == captureStart && moving == IntPtr.Zero && GetAsyncKeyState(leftButton) < 0 &&
                HasClass(window, "CLIPBRDWNDCLASS"))
            {
                var source = GetForegroundWindow();
                uint pid;
                GetWindowThreadProcessId(source, out pid);
                if (source == IntPtr.Zero || !IsOwnedBy(window, pid)) return;
                oleCapture = window;
                moving = source;
                moved = true;
                Notify("olestart " + source.ToInt64());
                timer.Start();
            }
            else if (kind == moveStart &&
                (GetAsyncKeyState(leftButton) < 0 || GetAsyncKeyState(alt) < 0) &&
                GetWindowRect(window, out initial))
            {
                oleCapture = IntPtr.Zero;
                moved = false;
                moving = window;
                timer.Start();
            }
            else if (moving != IntPtr.Zero && (oleCapture != IntPtr.Zero
                ? kind == captureEnd && window == oleCapture
                : kind == moveEnd && window == moving))
            {
                timer.Stop();
                if (GetAsyncKeyState(leftButton) < 0 && oleCapture == IntPtr.Zero &&
                    FindWindow(null, WorkspaceProtocol.OverviewTitle) != IntPtr.Zero)
                    report(true, true);
                else if (GetAsyncKeyState(leftButton) >= 0)
                {
                    report(true, false);
                    // A hover transfer can finish away from the bar.
                    if (oleCapture == IntPtr.Zero) Notify("released " + moving.ToInt64());
                }
                else if (hovering && oleCapture == IntPtr.Zero && GetAsyncKeyState(27) >= 0)
                {
                    Notify("interrupted " + moving.ToInt64());
                    if (overBar.ElapsedMilliseconds >= dragHover && GetForegroundWindow() != moving)
                        ResumeMove(moving);
                }
                if (hovering) Notify("leave");
                hovering = false;
                moving = IntPtr.Zero;
                oleCapture = IntPtr.Zero;
            }
        };
        var attention = new AttentionListener();
        SetWinEventHook(captureStart, moveEnd, IntPtr.Zero, callback, 0, 0, 0);
        System.Windows.Forms.Application.Run();
        GC.KeepAlive(attention);
        GC.KeepAlive(callback);
    }

    private static void AutoHide(IntPtr bar, uint processId, EventWaitHandle toggle)
    {
        Rect bounds;
        var monitor = MonitorFromWindow(bar, 0);
        var info = new MonitorInfo { Size = Marshal.SizeOf(typeof(MonitorInfo)) };
        if (!GetWindowRect(bar, out bounds) || !GetMonitorInfo(monitor, ref info)) return;

        var data = new AppBarData
        {
            Size = Marshal.SizeOf(typeof(AppBarData)),
            Window = bar,
            Edge = 1, // Top edge.
            Bounds = bounds
        };
        if (SHAppBarMessage(RemoveAppBar, ref data) == UIntPtr.Zero && fallbackMonitor == IntPtr.Zero) return;
        ReleaseFallback();
        // A previous watcher may have restored this reservation before a restart.
        if (bounds.Top == info.Bounds.Top) ChangeTop(monitor, bounds.Bottom, bounds.Top);

        var workspaceSignal = WorkspaceProtocol.SpecialSignal + monitor.ToInt64();
        var temporarilyRevealed = SpecialWorkspaceDisplayed(workspaceSignal);
        var revealed = temporarilyRevealed;
        var clipped = false;
        var armed = false;
        var clock = Stopwatch.StartNew();
        long changed = 0;
        long pointerSince = -1;
        long nextWorkspaceCheck = 0;

        Action<bool> setRevealed = show =>
        {
            if (revealed == show) return;
            revealed = show;
            changed = clock.ElapsedMilliseconds;
            pointerSince = -1;
            if (show && clipped)
            {
                SetWindowRgn(bar, IntPtr.Zero, true);
                clipped = false;
            }
            Notify(show ? "reveal" : "conceal");
        };

        // The fullscreen watcher leaves visibility to this loop while auto-hide is active.
        var active = new EventWaitHandle(false, EventResetMode.ManualReset,
            WorkspaceProtocol.Active(bar));
        try
        {
            active.Set();
            Notify(revealed ? "reveal" : "conceal");
            while (!toggle.WaitOne(15) && IsOwnedBy(bar, processId))
            {
                if (!GetMonitorInfo(monitor, ref info) || MonitorFromWindow(bar, 0) != monitor)
                    break;

                var now = clock.ElapsedMilliseconds;
                if (now >= nextWorkspaceCheck)
                {
                    nextWorkspaceCheck = now + 50;
                    var displayed = SpecialWorkspaceDisplayed(workspaceSignal);
                    if (displayed != temporarilyRevealed)
                    {
                        temporarilyRevealed = displayed;
                        setRevealed(displayed);
                        armed = false;
                        pointerSince = -1;
                    }
                }
                if (temporarilyRevealed) continue;

                if (!revealed && !clipped && now - changed >= SlideTime)
                {
                    var empty = CreateRectRgn(0, 0, 0, 0);
                    if (empty == IntPtr.Zero) break;
                    if (SetWindowRgn(bar, empty, true) == 0)
                    {
                        DeleteObject(empty);
                        break;
                    }
                    clipped = true;
                }

                Point cursor;
                if (!GetCursorPos(out cursor)) continue;
                var onMonitor = cursor.X >= bounds.Left && cursor.X < bounds.Right &&
                    cursor.Y >= info.Bounds.Top;
                var atEdge = onMonitor && cursor.Y < info.Bounds.Top + 2;
                var overBar = onMonitor && cursor.Y < bounds.Bottom + 4;
                if (!atEdge) armed = true;
                var shouldChange = revealed ? !overBar : armed && atEdge;
                if (!shouldChange)
                {
                    pointerSince = -1;
                    continue;
                }

                if (pointerSince < 0) pointerSince = now;
                if (now - pointerSince < (revealed ? 250 : 90)) continue;
                setRevealed(!revealed);
            }
        }
        finally
        {
            active.Reset();
            active.Dispose();
            if (IsOwnedBy(bar, processId))
            {
                if (clipped) SetWindowRgn(bar, IntPtr.Zero, true);
                AlignDockedBar(bar, true);
                Notify("pin");
            }
        }
    }

    private static bool SpecialWorkspaceDisplayed(string signalName)
    {
        EventWaitHandle signal;
        if (!EventWaitHandle.TryOpenExisting(signalName, out signal)) return false;
        using (signal) return signal.WaitOne(0);
    }

    private static void Notify(string state)
    {
        Console.WriteLine(state);
        Console.Out.Flush();
    }

    private static bool IsOwnedBy(IntPtr window, uint processId)
    {
        uint owner;
        return GetWindowThreadProcessId(window, out owner) != 0 && owner == processId;
    }

    private static IntPtr FindBar(Point point)
    {
        var monitor = MonitorFromPoint(point, 0);
        if (monitor == IntPtr.Zero) return IntPtr.Zero;
        var bar = IntPtr.Zero;
        var title = new StringBuilder(128);
        EnumWindows((window, data) =>
        {
            if (MonitorFromWindow(window, 0) != monitor ||
                GetWindowText(window, title, title.Capacity) == 0 || title.ToString() != WorkspaceProtocol.BarTitle)
                return true;

            uint processId;
            GetWindowThreadProcessId(window, out processId);
            try
            {
                using (var process = Process.GetProcessById((int)processId))
                {
                    if (!string.Equals(process.ProcessName, "zebar", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            catch (ArgumentException)
            {
                return true;
            }
            catch (InvalidOperationException)
            {
                return true;
            }

            bar = window;
            return false;
        }, IntPtr.Zero);
        return bar;
    }
}
