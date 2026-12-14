using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static partial class CycleWindows
{
    private const string ScratchpadWorkspace = "A";
    private const string SpecialWorkspaces = "WASDIO";
    private const string OverlayMonitorHardwareId = "MSI6CD7";
    private const string ScratchpadSignal = @"Local\GlazeWM-Scratchpad-Close";
    private const string ScratchpadCycleSignal = @"Local\GlazeWM-Scratchpad-Cycle";
    private const string HotkeyStopSignal = @"Local\GlazeWM-Scratchpad-Stop";
    private const string BackdropTitle = "GlazeWM Scratchpad Backdrop";
    private const string HotkeysWindowTitle = "GlazeWM Scratchpad Hotkeys";
    private const int HotkeyMessage = 0x0312;
    private const int RecentWorkspaceMessage = 0x8052;
    private const int SwitchSpecialWorkspaceMessage = 0x8051;
    private const int CloseSpecialWorkspaceMessage = 0x8053;
    private const int GamingClickMessage = 0x8054;
    private const int NewWorkspaceMessage = 0x8056;
    private const int GamingRefocusMessage = 0x8055;

    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr context);

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y,
        int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr window, uint command);

    [StructLayout(LayoutKind.Sequential)]
    private struct LayeredBitmapInfo
    {
        public uint HeaderSize;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint ImageSize;
        public int XPixelsPerMeter;
        public int YPixelsPerMeter;
        public uint ColorsUsed;
        public uint ColorsImportant;
        public uint ColorTableEntry;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct LayeredWindowBlend
    {
        public byte Operation;
        public byte Flags;
        public byte Opacity;
        public byte AlphaFormat;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UpdateLayeredWindow(IntPtr window, IntPtr screen, ref Point position,
        ref Point size, IntPtr source, ref Point sourcePosition, uint colorKey,
        ref LayeredWindowBlend blend, uint flags);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateCompatibleDC(IntPtr source);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateDIBSection(IntPtr dc, ref LayeredBitmapInfo info, uint usage,
        out IntPtr pixels, IntPtr section, uint offset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr dc, IntPtr item);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr item);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr dc);

    [DllImport("kernel32.dll", EntryPoint = "RtlMoveMemory")]
    private static extern void CopyBitmapPixels(IntPtr destination, IntPtr source, UIntPtr bytes);

    private static void PresentLayeredBitmap(IntPtr window, Rectangle bounds, Bitmap bitmap)
    {
        var dc = CreateCompatibleDC(IntPtr.Zero);
        if (dc == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());

        var dib = IntPtr.Zero;
        var previous = IntPtr.Zero;
        try
        {
            var info = new LayeredBitmapInfo { HeaderSize = 40, Width = bitmap.Width, Height = -bitmap.Height,
                Planes = 1, BitCount = 32 };
            IntPtr pixels;
            dib = CreateDIBSection(dc, ref info, 0, out pixels, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());

            var data = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height),
                ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try
            {
                var rowBytes = bitmap.Width * 4;
                for (var y = 0; y < bitmap.Height; y++)
                    CopyBitmapPixels(IntPtr.Add(pixels, y * rowBytes), IntPtr.Add(data.Scan0, y * data.Stride),
                        new UIntPtr((uint)rowBytes));
            }
            finally { bitmap.UnlockBits(data); }

            previous = SelectObject(dc, dib);
            if (previous == IntPtr.Zero || previous == new IntPtr(-1))
                throw new InvalidOperationException("Could not select the layered backdrop bitmap.");

            var position = new Point { X = bounds.X, Y = bounds.Y };
            var size = new Point { X = bitmap.Width, Y = bitmap.Height };
            var sourcePosition = new Point();
            var blend = new LayeredWindowBlend { Opacity = 255, AlphaFormat = 1 };
            if (!UpdateLayeredWindow(window, IntPtr.Zero, ref position, ref size, dc, ref sourcePosition,
                0, ref blend, 2)) // ULW_ALPHA
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }
        finally
        {
            if (previous != IntPtr.Zero && previous != new IntPtr(-1)) SelectObject(dc, previous);
            if (dib != IntPtr.Zero) DeleteObject(dib);
            DeleteDC(dc);
        }
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowStyle(IntPtr window, int index);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string className, string title);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(Point point, uint flags);

    private delegate IntPtr InputHook(int code, IntPtr message, IntPtr input);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int type, InputHook callback, IntPtr module, uint threadId);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr key);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string name);

    private static bool IsSpecialWorkspace(string name)
    {
        return name != null && name.Length == 1 && SpecialWorkspaces.Contains(name);
    }

    private static bool IsOverlayMonitor(Dictionary<string, object> monitor)
    {
        return Equals(monitor["hardwareId"], OverlayMonitorHardwareId);
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr window, int id);

    private static int RunScratchpadHotkeys()
    {
        SetProcessDpiAwarenessContext(new IntPtr(-4));
        bool created;
        using (var stop = new EventWaitHandle(false, EventResetMode.AutoReset, HotkeyStopSignal, out created))
        {
            if (!created) return 0;
            try
            {
                using (var lifetime = new CancellationTokenSource())
                using (var window = new ScratchpadHotkeys())
                {
                    var wait = ThreadPool.RegisterWaitForSingleObject(stop,
                        (state, timedOut) => window.BeginInvoke(new Action(Application.ExitThread)),
                        null, Timeout.Infinite, true);
                    var workspaceState = Task.Run(() => window.WatchWorkspaceState(lifetime.Token));
                    var hoverFocus = Task.Run(() => window.WatchHoverFocus(lifetime.Token));
                    try { Application.Run(); }
                    finally
                    {
                        wait.Unregister(null);
                        lifetime.Cancel();
                        Task.WhenAll(workspaceState, hoverFocus).GetAwaiter().GetResult();
                    }
                }
                return 0;
            }
            catch (Exception error) { return LogScratchpadError(error); }
        }
    }

    private static int StopScratchpadHotkeys()
    {
        EventWaitHandle stop;
        if (EventWaitHandle.TryOpenExisting(HotkeyStopSignal, out stop))
            using (stop) stop.Set();
        EventWaitHandle close;
        if (EventWaitHandle.TryOpenExisting(ScratchpadSignal, out close))
            using (close) close.Set();
        return 0;
    }

    private static bool SignalScratchpadCycle()
    {
        return SignalScratchpadEvent(ScratchpadCycleSignal);
    }

    private static bool RequestBackdropClose()
    {
        var backdrop = FindWindow(null, BackdropTitle);
        return backdrop != IntPtr.Zero && PostMessage(backdrop, CloseSpecialWorkspaceMessage,
            IntPtr.Zero, IntPtr.Zero);
    }

    private static bool CloseBackdropOnForegroundMonitor()
    {
        var backdrop = FindWindow(null, BackdropTitle);
        if (backdrop == IntPtr.Zero) return false;
        var foregroundMonitor = MonitorFromWindow(GetForegroundWindow(), 0);
        return foregroundMonitor != IntPtr.Zero && foregroundMonitor == MonitorFromWindow(backdrop, 0) &&
            PostMessage(backdrop, CloseSpecialWorkspaceMessage, IntPtr.Zero, IntPtr.Zero);
    }

    private static bool SignalScratchpadEvent(string name)
    {
        EventWaitHandle signal;
        if (!EventWaitHandle.TryOpenExisting(name, out signal)) return false;
        using (signal) return signal.Set();
    }

    private static int OpenRecentSpecialWorkspace(string name)
    {
        var host = FindWindow(null, HotkeysWindowTitle);
        if (host != IntPtr.Zero && PostMessage(host, HotkeyMessage, new IntPtr(name[0]), IntPtr.Zero))
            return 0;
        return RunScratchpad(name);
    }

    private static bool NotifyOpenBackdrop(string name)
    {
        var backdrop = FindWindow(null, BackdropTitle);
        return backdrop != IntPtr.Zero && PostMessage(backdrop, SwitchSpecialWorkspaceMessage,
            new IntPtr(name[0]), IntPtr.Zero);
    }

    private static bool RequestGamingRefocus()
    {
        var host = FindWindow(null, HotkeysWindowTitle);
        return host != IntPtr.Zero && PostMessage(host, GamingRefocusMessage, IntPtr.Zero, IntPtr.Zero);
    }

    private sealed class ScratchpadHotkeys : Form
    {
        // Keep these letters available for the matching Alt bindings in config.yaml.
        private const string GlazeWmAltLetters = "EFHJKLQV";
        private readonly List<int> registered = new List<int>();
        private readonly Dictionary<long, EventWaitHandle> specialWorkspaceBars =
            new Dictionary<long, EventWaitHandle>();
        private readonly object recentWorkspaceLock = new object();
        private readonly InputHook recentWorkspaceHook;
        private readonly InputHook gamingClickHook;
        private readonly IntPtr hook;
        private readonly IntPtr mouseHook;
        private volatile bool workspaceInputEnabled;
        private bool capturedTab;

        public ScratchpadHotkeys()
        {
            Text = HotkeysWindowTitle;
            const uint alt = 1, noRepeat = 0x4000;
            var unavailable = new List<char>();
            for (var key = 'A'; key <= 'Z'; key++)
            {
                if (GlazeWmAltLetters.Contains(key)) continue;
                if (RegisterHotKey(Handle, key, noRepeat | alt, key))
                    registered.Add(key);
                else
                    unavailable.Add(key);
            }
            if (unavailable.Count > 0)
                LogScratchpadError(new InvalidOperationException(
                    "Could not reserve these Alt shortcuts: " + new string(unavailable.ToArray())));

            recentWorkspaceHook = OnKeyboardInput;
            hook = SetWindowsHookEx(13, recentWorkspaceHook, GetModuleHandle(null), 0);
            if (hook == IntPtr.Zero)
                LogScratchpadError(new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
            gamingClickHook = OnMouseInput;
            mouseHook = SetWindowsHookEx(14, gamingClickHook, GetModuleHandle(null), 0);
            if (mouseHook == IntPtr.Zero)
                LogScratchpadError(new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
        }

        private IntPtr OnKeyboardInput(int code, IntPtr message, IntPtr key)
        {
            const int tab = 9;
            const int altDown = 0x20, keyUp = 0x80;
            if (code >= 0 && Marshal.ReadInt32(key) == tab)
            {
                var flags = Marshal.ReadInt32(key, 8);
                if (capturedTab)
                {
                    if ((flags & keyUp) != 0) capturedTab = false;
                    return new IntPtr(1);
                }
                if (workspaceInputEnabled && (flags & (altDown | keyUp)) == altDown &&
                    GetAsyncKeyState(0x10) >= 0 && GetAsyncKeyState(0x11) >= 0 &&
                    GetAsyncKeyState(0x5B) >= 0 && GetAsyncKeyState(0x5C) >= 0 &&
                    PostMessage(Handle, RecentWorkspaceMessage, IntPtr.Zero, IntPtr.Zero))
                {
                    capturedTab = true;
                    return new IntPtr(1);
                }
            }
            return CallNextHookEx(IntPtr.Zero, code, message, key);
        }

        private IntPtr OnMouseInput(int code, IntPtr message, IntPtr input)
        {
            const int leftButtonDown = 0x0201;
            if (code >= 0 && workspaceInputEnabled && message.ToInt32() == leftButtonDown)
            {
                var position = new Point { X = Marshal.ReadInt32(input), Y = Marshal.ReadInt32(input, 4) };
                var window = GetAncestor(WindowFromPoint(position), 2); // GA_ROOT
                if (window != IntPtr.Zero)
                    PostMessage(Handle, GamingClickMessage, window, IntPtr.Zero);
            }
            return CallNextHookEx(IntPtr.Zero, code, message, input);
        }

        public async Task WatchHoverFocus(CancellationToken token)
        {
            Point previousPosition;
            GetPhysicalCursorPos(out previousPosition);
            var previousForeground = IntPtr.Zero;
            var previousTarget = IntPtr.Zero;
            var previousMonitor = IntPtr.Zero;
            try
            {
                while (true)
                {
                    await Task.Delay(35, token).ConfigureAwait(false);
                    Point position;
                    if (!GetPhysicalCursorPos(out position)) continue;
                    var moved = position.X != previousPosition.X || position.Y != previousPosition.Y;
                    previousPosition = position;
                    if (!workspaceInputEnabled || MouseButtonHeld())
                    {
                        previousForeground = previousTarget = previousMonitor = IntPtr.Zero;
                        continue;
                    }
                    if (!moved) continue;

                    var foreground = GetForegroundWindow();
                    var target = GetAncestor(WindowFromPoint(position), 2); // GA_ROOT
                    var monitor = MonitorFromPoint(position, 0);
                    if (foreground == previousForeground && target == previousTarget &&
                        monitor == previousMonitor) continue;
                    previousForeground = foreground;
                    previousTarget = target;
                    previousMonitor = monitor;
                    if (target == foreground || monitor == IntPtr.Zero) continue;

                    // Don't switch tiles as the pointer travels toward the close prompt.
                    Mutex closing;
                    if (Mutex.TryOpenExisting(CloseWorkspaceMutex, out closing))
                    {
                        closing.Dispose();
                        continue;
                    }

                    try
                    {
                        WithScratchpadConnection((socket, timeout) =>
                            FocusHoveredWindow(socket, timeout, foreground, target, monitor), token);
                    }
                    catch (Exception error)
                    {
                        if (!(error is WebSocketException || error is IOException ||
                            error is InvalidOperationException || error is OperationCanceledException)) throw;
                        previousForeground = previousTarget = previousMonitor = IntPtr.Zero;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                if (!token.IsCancellationRequested) throw;
            }
        }

        internal static bool MouseButtonHeld()
        {
            return GetAsyncKeyState(0x01) < 0 || GetAsyncKeyState(0x02) < 0 ||
                GetAsyncKeyState(0x04) < 0 || GetAsyncKeyState(0x05) < 0 || GetAsyncKeyState(0x06) < 0;
        }

        private void FocusHoveredWindow(ClientWebSocket socket, CancellationToken token,
            IntPtr foreground, IntPtr target, IntPtr monitor)
        {
            var monitors = ScratchpadMonitors(socket, token);
            var hoveredMonitor = Array.Find(monitors, item => Convert.ToInt64(item["handle"]) == monitor.ToInt64());
            if (hoveredMonitor == null) return;
            var workspace = ScratchpadChildren(hoveredMonitor)
                .FirstOrDefault(item => Equals(item["isDisplayed"], true));
            if (workspace == null) return;

            var windows = new List<Dictionary<string, object>>();
            CollectWindows(workspace, windows, false);
            var hovered = windows.Find(item => Convert.ToInt64(item["handle"]) == target.ToInt64());
            var active = windows.Find(item => Convert.ToInt64(item["handle"]) == foreground.ToInt64());
            if (hovered == null && Equals(hoveredMonitor["hasFocus"], true)) return;
            if (active != null && hovered != null && HasWindowState(active, "floating") &&
                HasWindowState(hovered, "tiling")) return;

            // A click, keyboard focus change, or further pointer motion can supersede the query.
            Point cursor;
            if (token.IsCancellationRequested || !workspaceInputEnabled || MouseButtonHeld() ||
                GetForegroundWindow() != foreground || !GetPhysicalCursorPos(out cursor) ||
                GetAncestor(WindowFromPoint(cursor), 2) != target || MonitorFromPoint(cursor, 0) != monitor)
                return;

            var destination = hovered ?? workspace;
            Request(socket, token, "command focus --container-id " + Guid.Parse((string)destination["id"]));
        }

        private static bool HasWindowState(Dictionary<string, object> window, string type)
        {
            return Equals(((Dictionary<string, object>)window["state"])["type"], type);
        }

        private void UpdateSpecialWorkspaceBars(Dictionary<string, object>[] monitors)
        {
            var displayed = new HashSet<long>(monitors.Where(monitor =>
                ScratchpadChildren(monitor).Any(workspace => Equals(workspace["isDisplayed"], true) &&
                    IsSpecialWorkspace((string)workspace["name"])))
                .Select(monitor => Convert.ToInt64(monitor["handle"])));
            foreach (var monitor in specialWorkspaceBars.Keys.Where(monitor => !displayed.Contains(monitor)).ToArray())
            {
                specialWorkspaceBars[monitor].Dispose();
                specialWorkspaceBars.Remove(monitor);
            }
            foreach (var monitor in displayed)
            {
                if (!specialWorkspaceBars.ContainsKey(monitor))
                    specialWorkspaceBars.Add(monitor, new EventWaitHandle(true, EventResetMode.ManualReset,
                        @"Local\ZebarSpecialWorkspace-" + monitor));
            }
        }

        public async Task WatchWorkspaceState(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using (var events = new ClientWebSocket())
                    using (var queries = new ClientWebSocket())
                    {
                        var endpoint = new Uri("ws://127.0.0.1:6123");
                        bool paused;
                        bool gamingFocused;
                        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
                        {
                            timeout.CancelAfter(TimeSpan.FromSeconds(3));
                            await events.ConnectAsync(endpoint, timeout.Token).ConfigureAwait(false);
                            Request(events, timeout.Token,
                                "sub -e pause_changed application_exiting focus_changed workspace_activated workspace_updated workspace_deactivated monitor_removed");
                            await queries.ConnectAsync(endpoint, timeout.Token).ConfigureAwait(false);
                            paused = Equals(Request(queries, timeout.Token, "query paused")["data"], true);
                            workspaceInputEnabled = !paused;
                            var monitors = ScratchpadMonitors(queries, timeout.Token);
                            UpdateSpecialWorkspaceBars(monitors);
                            if (!paused) CompactWorkspaces(queries, timeout.Token, monitors);
                            gamingFocused = !paused && FocusedGamingMonitor(monitors) != null;
                        }

                        while (!token.IsCancellationRequested)
                        {
                            var message = await ReadGlazeMessage(events, token).ConfigureAwait(false);
                            if (message == null) break;
                            var data = message["data"] as Dictionary<string, object>;
                            if (data == null || Equals(data["eventType"], "application_exiting")) break;
                            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
                            {
                                timeout.CancelAfter(TimeSpan.FromSeconds(3));
                                if (Equals(data["eventType"], "pause_changed"))
                                {
                                    paused = Equals(Request(queries, timeout.Token, "query paused")["data"], true);
                                    workspaceInputEnabled = !paused;
                                    var monitors = ScratchpadMonitors(queries, timeout.Token);
                                    if (!paused) CompactWorkspaces(queries, timeout.Token, monitors);
                                    gamingFocused = !paused && FocusedGamingMonitor(monitors) != null;
                                }
                                else
                                {
                                    var monitors = ScratchpadMonitors(queries, timeout.Token);
                                    UpdateSpecialWorkspaceBars(monitors);
                                    if (!paused && !Equals(data["eventType"], "focus_changed"))
                                        CompactWorkspaces(queries, timeout.Token, monitors);
                                    if (!paused && Equals(data["eventType"], "focus_changed"))
                                    {
                                        var gamingMonitor = FocusedGamingMonitor(monitors);
                                        if (!gamingFocused && gamingMonitor != null)
                                            FocusGameOnMonitor(gamingMonitor, queries, timeout.Token);
                                        gamingFocused = gamingMonitor != null;
                                    }
                                }
                            }
                        }
                    }
                }
                catch (WebSocketException) { }
                catch (InvalidOperationException) { }
                catch (OperationCanceledException) { }
                catch (IOException) { }
                finally
                {
                    workspaceInputEnabled = false;
                    foreach (var signal in specialWorkspaceBars.Values) signal.Dispose();
                    specialWorkspaceBars.Clear();
                }

                try { await Task.Delay(500, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == HotkeyMessage || message.Msg == NewWorkspaceMessage)
            {
                var name = ((char)message.WParam.ToInt32()).ToString();
                if (name == "C" && workspaceInputEnabled)
                {
                    var side = message.Msg == NewWorkspaceMessage ? message.LParam.ToInt32() : 0;
                    ThreadPool.QueueUserWorkItem(state =>
                    {
                        lock (recentWorkspaceLock)
                        {
                            if (workspaceInputEnabled) OpenWorkspaceStartMenu(side);
                        }
                    });
                    return;
                }
                if (IsSpecialWorkspace(name) && !NotifyOpenBackdrop(name))
                {
                    var worker = new Thread(() => RunScratchpad(name)) { IsBackground = true };
                    worker.SetApartmentState(ApartmentState.STA);
                    worker.Start();
                }
                return;
            }
            if (message.Msg == RecentWorkspaceMessage)
            {
                if (!workspaceInputEnabled || CloseBackdropOnForegroundMonitor()) return;
                ThreadPool.QueueUserWorkItem(state =>
                {
                    lock (recentWorkspaceLock)
                    {
                        if (workspaceInputEnabled) SwitchRecentWorkspace();
                    }
                });
                return;
            }
            if (message.Msg == GamingClickMessage)
            {
                var window = message.WParam;
                ThreadPool.QueueUserWorkItem(state =>
                {
                    if (workspaceInputEnabled) FocusGamingWorkspaceOnClick(window);
                });
                return;
            }
            if (message.Msg == GamingRefocusMessage)
            {
                ThreadPool.QueueUserWorkItem(state =>
                {
                    if (workspaceInputEnabled) RefocusGamingWorkspace();
                });
                return;
            }
            base.WndProc(ref message);
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            if (hook != IntPtr.Zero) UnhookWindowsHookEx(hook);
            if (mouseHook != IntPtr.Zero) UnhookWindowsHookEx(mouseHook);
            foreach (var id in registered) UnregisterHotKey(Handle, id);
            registered.Clear();
            base.OnHandleDestroyed(e);
        }
    }

    private static int RunScratchpad(string name = ScratchpadWorkspace)
    {
        SetProcessDpiAwarenessContext(new IntPtr(-4)); // Per-monitor DPI awareness v2.
        try
        {
            using (var closeSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ScratchpadSignal))
            using (var instance = new Mutex(false, ScratchpadSignal + "-owner"))
            {
                bool acquired;
                try { acquired = instance.WaitOne(0); }
                catch (AbandonedMutexException) { acquired = true; }
                var deadline = DateTime.UtcNow.AddSeconds(3);
                while (!acquired)
                {
                    if (NotifyOpenBackdrop(name)) return 0;
                    if (DateTime.UtcNow >= deadline) return 1;
                    // A prior key may still be creating the backdrop, or just finishing a plain switch.
                    try { acquired = instance.WaitOne(20); }
                    catch (AbandonedMutexException) { acquired = true; }
                }

                try
                {
                    closeSignal.Reset();
                    while (name != null)
                        name = ShowScratchpad(closeSignal, name);
                }
                finally { instance.ReleaseMutex(); }
            }
            return 0;
        }
        catch (Exception error) { return LogScratchpadError(error); }
    }

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);

    private static void OpenWorkspaceStartMenu(int side)
    {
        try
        {
            WithScratchpadConnection((socket, token) => WithWorkspaceLock(() => OpenAvailableWorkspace(socket, token, side)));
            // Allow Alt+C to finish and let the empty
            // desktop focus handler in Zebar to settle before opening Start.
            Thread.Sleep(220);
            for (int i = 0; i < 200 && GetAsyncKeyState(0x12) < 0; i++) Thread.Sleep(10);
            if (GetAsyncKeyState(0x12) < 0) return;
            // Send a standalone left Windows key with its extended scan code.
            const byte win = 0x5B, scan = 0x5B;
            const uint extended = 1, up = 2;
            keybd_event(win, scan, extended, UIntPtr.Zero);
            try { Thread.Sleep(45); }
            finally { keybd_event(win, scan, extended | up, UIntPtr.Zero); }
        }
        catch (Exception error) { LogScratchpadError(error); }
    }

    private static void OpenAvailableWorkspace(ClientWebSocket socket, CancellationToken token, int side)
    {
        var monitors = ScratchpadMonitors(socket, token);
        var monitor = monitors.Single(m => side == 0 ? Equals(m["hasFocus"], true)
            : Prefix(m) == (side == 1 ? "L" : "R"));
        var prefix = Prefix(monitor);
        var active = ScratchpadChildren(monitor).Single(w => Equals(w["isDisplayed"], true));
        var name = (string)active["name"];
        if (!Equals(monitor["hasFocus"], true))
            Request(socket, token, "command focus --workspace " + name);
        if (IsLocal(name) && !ScratchpadChildren(active).Any()) return;

        // Match quick drops on + without renumbering existing workspaces.
        var free = Enumerable.Range(1, 10).Select(n => prefix + n)
            .FirstOrDefault(n => !monitors.Any(m => WorkspaceOnMonitor(m, n) != null));
        if (free != null) Request(socket, token, "command focus --workspace " + free);
    }

    private static int LogScratchpadError(Exception error)
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GlazeWM-shortcuts");
        Directory.CreateDirectory(directory);
        File.AppendAllText(Path.Combine(directory, "scratchpad.log"),
            DateTime.Now.ToString("s") + " " + error.Message + Environment.NewLine);
        return 1;
    }

    private static int StashSpecialWorkspace(string name)
    {
        try
        {
            WithScratchpadConnection((socket, token) =>
            {
                var focused = ScratchpadQuery(socket, token, "focused", "focused");
                if (!Equals(focused["type"], "window")) return;

                ScratchpadWindowCommand(socket, token, focused, "move --workspace " + name);
                ScratchpadWindowCommand(socket, token, focused, "set-floating --centered");
            });
            return 0;
        }
        catch (Exception error) { return LogScratchpadError(error); }
    }

    private static string ShowScratchpad(EventWaitHandle closeSignal, string name)
    {
        string origin = null;
        string originId = null;
        string originDisplay = null;
        var windows = new List<Dictionary<string, object>>();
        ScratchpadBackdrop backdrop = null;
        var switched = false;
        var revision = 0;
        string requestedAfterClose = null;
        Action restoreWorkspace = () =>
        {
            if (!switched) return;
            RestoreScratchpadOrigin(originDisplay, originId, origin, name);
            switched = false;
        };

        using (var events = new ClientWebSocket())
        using (var stopEvents = new CancellationTokenSource())
        {
            try
            {
                WithScratchpadConnection((socket, token) =>
                {
                    var monitors = ScratchpadMonitors(socket, token);
                    var monitor = monitors.FirstOrDefault(item => Equals(item["hasFocus"], true));
                    if (monitor == null) return;
                    if (!IsOverlayMonitor(monitor))
                    {
                        BringWorkspace(socket, token, name, monitors);
                        return;
                    }
                    var displayed = ScratchpadChildren(monitor).First(item => Equals(item["isDisplayed"], true));
                    origin = (string)displayed["name"];
                    originId = (string)displayed["id"];
                    originDisplay = (string)monitor["deviceName"];
                    if (origin == name)
                    {
                        FocusRecentOnMonitor(socket, token);
                        return;
                    }

                    windows = PrepareSpecialWorkspace(socket, token, monitors, monitor, name);

                    var bounds = new Rectangle(Convert.ToInt32(monitor["x"]), Convert.ToInt32(monitor["y"]),
                        Convert.ToInt32(monitor["width"]), Convert.ToInt32(monitor["height"]));
                    var game = FindLiveGamingUnderlay(socket, token, monitors, monitor);
                    var liveBackdrop = game != IntPtr.Zero;
                    var frames = liveBackdrop ? VisibleWorkspaceFrames(displayed, game, bounds) : new Rectangle[0];
                    var display = new IntPtr(Convert.ToInt64(monitor["handle"]));
                    backdrop = new ScratchpadBackdrop(bounds, liveBackdrop, display, frames);
                    backdrop.TrackScratchpadWindows(name, windows);
                    backdrop.PresentWorkspaceBackdrop();
                    // Paint the captured workspace before GlazeWM hides the real windows.
                    backdrop.Show();
                    backdrop.Update();
                    DwmFlush();

                    Request(socket, token, "command focus --workspace " + name);
                    switched = true;
                    backdrop.PositionBehindWorkspace();
                });

                if (backdrop == null) return null;
                backdrop.DismissRequested += backdrop.Close;
                backdrop.WorkspaceRequested += requested =>
                {
                    try
                    {
                        var close = false;
                        WithScratchpadConnection((socket, token) =>
                        {
                            var monitors = ScratchpadMonitors(socket, token);
                            var monitor = monitors.FirstOrDefault(item => Equals(item["hasFocus"], true));
                            if (monitor == null || !Equals(monitor["deviceName"], originDisplay))
                            {
                                requestedAfterClose = requested;
                                close = true;
                            }
                            else if (requested == name)
                            {
                                close = true;
                            }
                            else
                            {
                                var nextWindows = PrepareSpecialWorkspace(socket, token, monitors, monitor, requested);
                                Request(socket, token, "command focus --workspace " + requested);
                                Volatile.Write(ref name, requested);
                                Interlocked.Increment(ref revision);
                                windows = nextWindows;
                                backdrop.TrackScratchpadWindows(name, windows);
                                backdrop.PositionBehindWorkspace();
                            }
                        });
                        if (close) backdrop.Close();
                    }
                    catch (Exception error) { LogScratchpadError(error); }
                };
                backdrop.FormClosing += (sender, args) =>
                {
                    try { restoreWorkspace(); }
                    catch (Exception error) { LogScratchpadError(error); }
                };

                using (var cycleSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ScratchpadCycleSignal))
                {
                    RunScratchpadOverlay(events, stopEvents, closeSignal, cycleSignal, backdrop,
                        originDisplay, () => Volatile.Read(ref name), () => Volatile.Read(ref revision));
                }
            }
            finally
            {
                try { restoreWorkspace(); }
                finally { if (backdrop != null) backdrop.Dispose(); }
            }
        }
        return requestedAfterClose;
    }

    private static List<Dictionary<string, object>> PrepareSpecialWorkspace(ClientWebSocket socket,
        CancellationToken token, Dictionary<string, object>[] monitors, Dictionary<string, object> monitor,
        string name)
    {
        var windows = new List<Dictionary<string, object>>();
        var source = monitors.FirstOrDefault(item => WorkspaceOnMonitor(item, name) != null);
        if (source == null) return windows;

        var workspace = WorkspaceOnMonitor(source, name);
        CollectWindows(workspace, windows, false);
        if (source != monitor)
        {
            var direction = DirectionToMonitor(monitors, source, monitor);
            if (direction == null)
                throw new InvalidOperationException("The special workspace is on a non-adjacent monitor.");
            ScratchpadWindowCommand(socket, token, workspace, "move-workspace --direction " + direction);
        }

        return windows;
    }

    private static void RunScratchpadOverlay(ClientWebSocket events, CancellationTokenSource stopEvents,
        EventWaitHandle closeSignal, EventWaitHandle cycleSignal, ScratchpadBackdrop backdrop,
        string display, Func<string> activeWorkspace, Func<int> revision)
    {
        var stop = ThreadPool.RegisterWaitForSingleObject(closeSignal,
            (state, timedOut) => CloseScratchpadBackdrop(backdrop), null, Timeout.Infinite, true);
        var cycle = ThreadPool.RegisterWaitForSingleObject(cycleSignal, (state, timedOut) =>
        {
            try { backdrop.BeginInvoke(new Action(() => CycleScratchpadWindows(activeWorkspace()))); }
            catch (InvalidOperationException) { } // The overlay already closed.
        }, null, Timeout.Infinite, false);
        try
        {
            var listener = Task.Run(() => WatchScratchpad(events, stopEvents.Token, backdrop,
                display, activeWorkspace, revision));
            Application.Run(backdrop);
            stopEvents.Cancel();
            listener.GetAwaiter().GetResult();
        }
        finally
        {
            cycle.Unregister(null);
            stop.Unregister(null);
        }
    }

    private static void CycleScratchpadWindows(string name)
    {
        try
        {
            WithScratchpadConnection((socket, token) =>
            {
                var data = (Dictionary<string, object>)Request(socket, token, "query workspaces")["data"];
                var workspace = ((object[])data["workspaces"]).Cast<Dictionary<string, object>>()
                    .FirstOrDefault(item => Equals(item["name"], name) && Equals(item["isDisplayed"], true));
                if (workspace == null) return;
                var windows = new List<Dictionary<string, object>>();
                CollectWindows(workspace, windows, false);
                if (windows.Count == 0) return;
                var focused = windows.FindIndex(window => Equals(window["hasFocus"], true));
                var next = windows[(focused + 1) % windows.Count];
                Request(socket, token, "command focus --container-id " + next["id"]);
            });
        }
        catch (Exception error) { LogScratchpadError(error); }
    }

    private static void RestoreScratchpadOrigin(string display, string originId, string origin, string name)
    {
        WithScratchpadConnection((socket, token) =>
        {
            var monitors = ScratchpadMonitors(socket, token);
            var monitor = monitors.FirstOrDefault(item => Equals(item["deviceName"], display));
            var scratchpad = monitor == null ? null : WorkspaceOnMonitor(monitor, name);
            if (scratchpad == null || !Equals(scratchpad["isDisplayed"], true)) return;

            var otherMonitor = monitors.FirstOrDefault(item => item != monitor && Equals(item["hasFocus"], true));
            var otherWorkspace = otherMonitor == null ? null : ScratchpadChildren(otherMonitor)
                .FirstOrDefault(workspace => Equals(workspace["isDisplayed"], true));
            var previous = ScratchpadChildren(monitor).FirstOrDefault(w => Equals(w["id"], originId));
            if (previous != null) origin = (string)previous["name"];
            Request(socket, token, "command focus --workspace " + origin);
            if (otherWorkspace != null)
                Request(socket, token, "command focus --workspace " + (string)otherWorkspace["name"]);
        });
    }

    private static async Task WatchScratchpad(ClientWebSocket events, CancellationToken token,
        ScratchpadBackdrop backdrop, string display, Func<string> activeWorkspace, Func<int> revision)
    {
        var buffer = new ArraySegment<byte>(new byte[8192]);
        try
        {
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(3));
                await events.ConnectAsync(new Uri("ws://127.0.0.1:6123"), timeout.Token).ConfigureAwait(false);
                Request(events, timeout.Token, "sub -e focus_changed focused_container_moved window_managed window_unmanaged workspace_updated workspace_deactivated monitor_updated monitor_removed application_exiting");
            }

            while (!token.IsCancellationRequested)
            {
                var observedRevision = revision();
                var name = activeWorkspace();
                Dictionary<string, object> workspace = null;
                var windows = new List<Dictionary<string, object>>();
                WithScratchpadConnection((socket, queryToken) =>
                {
                    var monitor = ScratchpadMonitors(socket, queryToken)
                        .FirstOrDefault(item => Equals(item["deviceName"], display));
                    if (monitor != null) workspace = WorkspaceOnMonitor(monitor, name);
                    if (workspace == null || !Equals(workspace["isDisplayed"], true)) return;
                    CollectWindows(workspace, windows, false);
                });
                backdrop.BeginInvoke(new Action(() =>
                {
                    // A newer switch may have completed while this query was in flight.
                    if (backdrop.IsDisposed || revision() != observedRevision) return;
                    if (workspace == null || !Equals(workspace["isDisplayed"], true))
                    {
                        backdrop.Close();
                        return;
                    }
                    backdrop.TrackScratchpadWindows(name, windows);
                }));

                WebSocketReceiveResult message;
                do
                {
                    message = await events.ReceiveAsync(buffer, token).ConfigureAwait(false);
                    if (message.MessageType == WebSocketMessageType.Close) return;
                }
                while (!message.EndOfMessage);
            }
        }
        catch (OperationCanceledException) { }
        catch (InvalidOperationException)
        {
            if (!token.IsCancellationRequested && !backdrop.IsDisposed) throw;
        }
        finally { CloseScratchpadBackdrop(backdrop); }
    }

    private static void CloseScratchpadBackdrop(Form backdrop)
    {
        try { backdrop.BeginInvoke(new Action(backdrop.Close)); }
        catch (InvalidOperationException) { } // The form has already closed.
    }

    private static void WithScratchpadConnection(Action<ClientWebSocket, CancellationToken> action,
        CancellationToken cancellation = default(CancellationToken))
    {
        using (var socket = new ClientWebSocket())
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation, CancellationToken.None))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            var token = timeout.Token;
            socket.ConnectAsync(new Uri("ws://127.0.0.1:6123"), token).GetAwaiter().GetResult();
            action(socket, token);
            socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", token).GetAwaiter().GetResult();
        }
    }

    private static Dictionary<string, object> ScratchpadQuery(ClientWebSocket socket, CancellationToken token,
        string query, string key)
    {
        var response = (Dictionary<string, object>)Request(socket, token, "query " + query)["data"];
        return (Dictionary<string, object>)response[key];
    }

    private static Dictionary<string, object>[] ScratchpadMonitors(ClientWebSocket socket, CancellationToken token)
    {
        var data = (Dictionary<string, object>)Request(socket, token, "query monitors")["data"];
        return ((object[])data["monitors"]).Cast<Dictionary<string, object>>().ToArray();
    }

    private static IEnumerable<Dictionary<string, object>> ScratchpadChildren(Dictionary<string, object> parent)
    {
        return ((object[])parent["children"]).Cast<Dictionary<string, object>>();
    }

    private static Dictionary<string, object> WorkspaceOnMonitor(Dictionary<string, object> monitor, string name)
    {
        return ScratchpadChildren(monitor).FirstOrDefault(item => Equals(item["name"], name));
    }

    private static void ScratchpadWindowCommand(ClientWebSocket socket, CancellationToken token,
        Dictionary<string, object> subject, string command)
    {
        Request(socket, token, "command --id " + Guid.Parse((string)subject["id"]) + " " + command);
    }

    private sealed class ScratchpadBackdrop : Form
    {
        private readonly Bitmap snapshot;
        private readonly bool compositeBackdrop;
        private readonly System.Windows.Forms.Timer stackTimer = new System.Windows.Forms.Timer { Interval = 50 };
        private string workspaceName;
        private HashSet<IntPtr> scratchWindows = new HashSet<IntPtr>();
        public event Action<string> WorkspaceRequested;
        public event Action DismissRequested;

        public ScratchpadBackdrop(Rectangle bounds, bool liveBackdrop, IntPtr display, Rectangle[] workspaceFrames)
        {
            compositeBackdrop = liveBackdrop;
            FormBorderStyle = FormBorderStyle.None;
            Text = BackdropTitle;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            Bounds = bounds;
            BackColor = Color.Black;
            if (compositeBackdrop)
            {
                snapshot = CaptureWorkspaceBackdrop(bounds, workspaceFrames);
            }
            else
            {
                snapshot = new Bitmap(bounds.Width, bounds.Height);
                try
                {
                    using (var graphics = Graphics.FromImage(snapshot))
                    {
                        graphics.CopyFromScreen(bounds.Location, System.Drawing.Point.Empty, bounds.Size);
                        using (var dim = new SolidBrush(Color.FromArgb(140, Color.Black)))
                            graphics.FillRectangle(dim, 0, 0, bounds.Width, bounds.Height);
                        var zebar = FindZebarOnMonitor(display);
                        Rect barBounds;
                        if (zebar != IntPtr.Zero && GetWindowRect(zebar, out barBounds))
                        {
                            var bar = Rectangle.Intersect(bounds, Rectangle.FromLTRB(
                                barBounds.Left, barBounds.Top, barBounds.Right, barBounds.Bottom));
                            if (bar.Width > 0 && bar.Height > 0)
                            {
                                bar.Offset(-bounds.X, -bounds.Y);
                                graphics.FillRectangle(Brushes.Black, bar);
                            }
                        }
                    }
                }
                catch
                {
                    snapshot.Dispose();
                    throw;
                }
            }
            DoubleBuffered = true;
            // Native layout changes can finish after GlazeWM sends its events.
            stackTimer.Tick += (sender, args) => PositionBehindWorkspace();
            Shown += (sender, args) => stackTimer.Start();
        }

        private static Bitmap CaptureWorkspaceBackdrop(Rectangle bounds, Rectangle[] frames)
        {
            var backdrop = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppPArgb);
            try
            {
                using (var graphics = Graphics.FromImage(backdrop))
                {
                    graphics.Clear(Color.FromArgb(140, Color.Black));
                    if (frames.Length != 0)
                    {
                        var area = frames.Aggregate(Rectangle.Union);
                        using (var capture = new Bitmap(area.Width, area.Height, PixelFormat.Format24bppRgb))
                        {
                            using (var captureGraphics = Graphics.FromImage(capture))
                            using (var dim = new SolidBrush(Color.FromArgb(140, Color.Black)))
                            {
                                captureGraphics.CopyFromScreen(bounds.X + area.X, bounds.Y + area.Y, 0, 0, area.Size);
                                captureGraphics.FillRectangle(dim, 0, 0, area.Width, area.Height);
                            }

                            graphics.CompositingMode = CompositingMode.SourceCopy;
                            foreach (var frame in frames)
                            {
                                var source = frame;
                                source.Offset(-area.X, -area.Y);
                                graphics.DrawImage(capture, frame, source, GraphicsUnit.Pixel);
                            }
                        }
                    }
                }
                return backdrop;
            }
            catch
            {
                backdrop.Dispose();
                throw;
            }
        }

        public void PresentWorkspaceBackdrop()
        {
            if (!compositeBackdrop) return;
            if (scratchWindows.Count != 0)
            {
                PresentLayeredBitmap(Handle, Bounds, snapshot);
                return;
            }

            using (var empty = (Bitmap)snapshot.Clone())
            {
                using (var graphics = Graphics.FromImage(empty))
                using (var layout = new StringFormat { Alignment = StringAlignment.Center,
                    LineAlignment = StringAlignment.Center })
                    graphics.DrawString(EmptyWorkspaceText(), Font, Brushes.White, ClientRectangle, layout);
                PresentLayeredBitmap(Handle, Bounds, empty);
            }
        }

        public void TrackScratchpadWindows(string name, List<Dictionary<string, object>> windows)
        {
            var handles = new HashSet<IntPtr>(
                windows.Select(window => new IntPtr(Convert.ToInt64(window["handle"]))));
            if (workspaceName == name && scratchWindows.SetEquals(handles)) return;

            var redraw = workspaceName != name || (scratchWindows.Count == 0) != (handles.Count == 0);
            workspaceName = name;
            scratchWindows = handles;
            if (redraw)
            {
                if (compositeBackdrop && IsHandleCreated)
                    PresentWorkspaceBackdrop();
                else
                    Invalidate();
            }
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == CloseSpecialWorkspaceMessage)
            {
                var dismiss = DismissRequested;
                if (dismiss != null) dismiss();
                return;
            }
            if (message.Msg == SwitchSpecialWorkspaceMessage)
            {
                var name = ((char)message.WParam.ToInt32()).ToString();
                var request = WorkspaceRequested;
                if (request != null && IsSpecialWorkspace(name)) request(name);
                return;
            }
            base.WndProc(ref message);
        }

        public void PositionBehindWorkspace()
        {
            if (IsDisposed || !IsHandleCreated || !Visible) return;

            // Keep the backdrop in the normal Z-order band, below the lowest workspace
            // window in that band. Topmost windows are already above it.
            const uint previousWindow = 3; // GW_HWNDPREV
            const uint reorderOnly = 0x0013; // No move, size, or activation.
            // An anchor can become topmost between enumeration and SetWindowPos.
            if (IsTopmost(Handle))
                SetWindowPos(Handle, new IntPtr(-2), 0, 0, 0, 0, reorderOnly); // HWND_NOTOPMOST

            var anchor = IntPtr.Zero; // HWND_TOP, when there are no normal workspace windows.
            if (scratchWindows.Count != 0)
            {
                EnumWindows((window, state) =>
                {
                    if (scratchWindows.Contains(window) && !IsTopmost(window) &&
                        IsWindowVisible(window) && !IsIconic(window))
                    {
                        int cloaked;
                        if (GetDwmWindowValue(window, 14, out cloaked, sizeof(int)) != 0 || cloaked == 0)
                            anchor = window;
                    }
                    return true;
                }, IntPtr.Zero);
            }

            var previous = GetWindow(Handle, previousWindow);
            var alreadyPlaced = anchor == IntPtr.Zero
                ? previous == IntPtr.Zero || IsTopmost(previous)
                : previous == anchor;
            if (!alreadyPlaced)
                SetWindowPos(Handle, anchor, 0, 0, 0, 0, reorderOnly);
        }

        private static bool IsTopmost(IntPtr window)
        {
            return (GetWindowStyle(window, -20) & 0x00000008) != 0;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                stackTimer.Dispose();
                if (snapshot != null) snapshot.Dispose();
            }
            base.Dispose(disposing);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (compositeBackdrop) return;
            if (snapshot != null) e.Graphics.DrawImageUnscaled(snapshot, 0, 0);
            if (scratchWindows.Count != 0) return;

            TextRenderer.DrawText(e.Graphics, EmptyWorkspaceText(),
                Font, ClientRectangle, Color.White,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }

        private string EmptyWorkspaceText()
        {
            return workspaceName + " is empty\nAlt+" + workspaceName + " to close";
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                parameters.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE. The backdrop still intercepts mouse input.
                if (compositeBackdrop) parameters.ExStyle |= 0x00080000; // WS_EX_LAYERED.
                return parameters;
            }
        }

    }
}
