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
    private const string ScratchpadSignal = @"Local\GlazeWM-Scratchpad-Close";
    private const string ScratchpadCycleSignal = @"Local\GlazeWM-Scratchpad-Cycle";
    private const string HotkeyStopSignal = @"Local\GlazeWM-Scratchpad-Stop";
    private const int SwitchSpecialWorkspaceMessage = 0x8051;
    private const int CloseSpecialWorkspaceMessage = 0x8053;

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
                if (data.Stride == rowBytes)
                    CopyBitmapPixels(pixels, data.Scan0, new UIntPtr(checked((uint)(rowBytes * bitmap.Height))));
                else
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
        return name != null && name.Length == 1 && WorkspaceProtocol.SpecialWorkspaces.Contains(name);
    }

    private static bool IsOverlayMonitor(Dictionary<string, object> monitor)
    {
        return Prefix(monitor) == "L";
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
                    var shortcuts = Task.Run(() => window.ProcessSwitches(lifetime.Token));
                    var hoverFocus = Task.Run(() => window.WatchHoverFocus(lifetime.Token));
                    try { Application.Run(); }
                    finally
                    {
                        wait.Unregister(null);
                        lifetime.Cancel();
                        Task.WhenAll(workspaceState, hoverFocus, shortcuts).GetAwaiter().GetResult();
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
        var backdrop = FindWindow(null, WorkspaceProtocol.BackdropTitle);
        return backdrop != IntPtr.Zero && PostMessage(backdrop, CloseSpecialWorkspaceMessage,
            IntPtr.Zero, IntPtr.Zero);
    }

    private static bool CloseBackdropOnForegroundMonitor()
    {
        var backdrop = FindWindow(null, WorkspaceProtocol.BackdropTitle);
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
        var host = FindWindow(null, WorkspaceProtocol.HotkeysWindowTitle);
        if (host != IntPtr.Zero && PostMessage(host, WorkspaceProtocol.HotkeyMessage, new IntPtr(name[0]), IntPtr.Zero))
            return 0;
        return RunScratchpad(name);
    }

    private static bool NotifyOpenBackdrop(string name)
    {
        var backdrop = FindWindow(null, WorkspaceProtocol.BackdropTitle);
        return backdrop != IntPtr.Zero && PostMessage(backdrop, SwitchSpecialWorkspaceMessage,
            new IntPtr(name[0]), IntPtr.Zero);
    }

    // One connection per serial consumer. Never replay a partially completed command.
    private sealed class CommandSession : IDisposable
    {
        private ClientWebSocket socket;

        public void Run(CancellationToken cancellation, Action<ClientWebSocket, CancellationToken> action)
        {
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(3));
                try
                {
                    if (socket == null || socket.State != WebSocketState.Open)
                    {
                        Dispose();
                        socket = new ClientWebSocket();
                        socket.ConnectAsync(GlazeEndpoint, timeout.Token).GetAwaiter().GetResult();
                    }
                    action(socket, timeout.Token);
                }
                catch
                {
                    Dispose();
                    throw;
                }
            }
        }

        public void Dispose()
        {
            if (socket != null) socket.Dispose();
            socket = null;
        }
    }

    private static int? ShortcutSlot(int key)
    {
        if (key == 9) return -1; // Alt+Tab
        if (key == 0xC0) return 0; // Win+backtick or Alt+backtick
        if (key == '0') return SlotCount;
        if (key >= '1' && key <= '9') return key - '0';
        return null;
    }

    private sealed class ScratchpadHotkeys : Form
    {
        private readonly List<int> registered = new List<int>();
        private readonly Dictionary<long, EventWaitHandle> specialWorkspaceBars =
            new Dictionary<long, EventWaitHandle>();
        private readonly object recentWorkspaceLock = new object();
        private readonly InputHook recentWorkspaceHook;
        private readonly IntPtr hook;
        private volatile bool workspaceInputEnabled;
        private volatile Overview overview;
        private readonly HashSet<int> capturedKeys = new HashSet<int>();
        private readonly System.Collections.Concurrent.BlockingCollection<SwitchRequest> switches =
            new System.Collections.Concurrent.BlockingCollection<SwitchRequest>(32);

        private struct SwitchRequest
        {
            public int Slot;
            public bool RecentSpecial;
            public PickerGesture Gesture;
            public bool PickWindow { get { return Gesture != null; } }
            public string WorkspaceId;
            public Overview Source;
            public string Side; // Keyboard shortcuts use the focused monitor.
        }

        // Special workspaces can move between monitors. Seed from GlazeWM's
        // per-monitor order, then keep one history across both displays.
        private static readonly List<string> specialHistory = new List<string>();

        internal static string PreviousSpecial(Dictionary<string, object>[] monitors)
        {
            var active = monitors.SelectMany(ScratchpadChildren).FirstOrDefault(w => Equals(w["hasFocus"], true));
            if (active == null) return null;
            var current = (string)active["name"];
            var available = new List<string>();
            foreach (var monitor in monitors.OrderByDescending(m => Equals(m["hasFocus"], true)))
            {
                var children = ScratchpadChildren(monitor).ToDictionary(w => (string)w["id"]);
                foreach (string id in (object[])monitor["childFocusOrder"])
                {
                    Dictionary<string, object> workspace;
                    if (!children.TryGetValue(id, out workspace)) continue;
                    var name = (string)workspace["name"];
                    if (IsSpecialWorkspace(name) && ScratchpadChildren(workspace).Any()) available.Add(name);
                }
            }
            lock (specialHistory)
            {
                specialHistory.RemoveAll(name => !available.Contains(name));
                foreach (var name in available)
                    if (!specialHistory.Contains(name)) specialHistory.Add(name);
                if (specialHistory.Remove(current)) specialHistory.Insert(0, current);
                return specialHistory.FirstOrDefault(name => name != current);
            }
        }

        // The keyboard hook must never wait on IPC. Keep rapid Alt presses in order.
        public void ProcessSwitches(CancellationToken token)
        {
            using (var session = new CommandSession())
            try
            {
                foreach (var request in switches.GetConsumingEnumerable(token))
                {
                    var slot = request.Slot;
                    string special = null;
                    var destinationWindow = IntPtr.Zero;
                    IntPtr[] outgoing = null;
                    try
                    {
                        lock (recentWorkspaceLock)
                        {
                            if (!workspaceInputEnabled || token.IsCancellationRequested) continue;
                            if (!request.PickWindow && picker != null) BeginInvoke(new Action(() => { if (picker != null) picker.Close(); }));
                            if ((request.PickWindow || request.RecentSpecial || slot != 0) && overview != null) BeginInvoke(new Action(() => { if (overview != null) overview.Close(); }));
                            if (slot < 0 && CloseBackdropOnForegroundMonitor()) continue;
                            session.Run(token, (socket, timeout) =>
                            {
                                if (slot < 0)
                                    special = FocusRecentOnMonitor(socket, timeout, true);
                                else
                                {
                                    var monitors = ScratchpadMonitors(socket, timeout);
                                    var monitor = monitors.FirstOrDefault(m =>
                                        request.Side == null ? Equals(m["hasFocus"], true) : Prefix(m) == request.Side);
                                    if (monitor == null) return;
                                    if (request.RecentSpecial) special = PreviousSpecial(monitors);
                                    else if (request.PickWindow) OpenPicker(socket, timeout, monitor, request.Gesture);
                                    else if (request.WorkspaceId != null)
                                    {
                                        var target = Overview.Entries(monitor, monitors)
                                            .FirstOrDefault(w => Equals(w["id"], request.WorkspaceId));
                                        if (target != null && IsSpecialWorkspace((string)target["name"]))
                                        {
                                            if (Equals(monitor["hasFocus"], true) &&
                                                !ScratchpadChildren(monitor).Any(w => Equals(w["isDisplayed"], true) &&
                                                    Equals(w["id"], request.WorkspaceId)))
                                                special = (string)target["name"];
                                            return;
                                        }
                                        if (target != null)
                                        {
                                            outgoing = WorkspaceHandles(ScratchpadChildren(monitor)
                                                .FirstOrDefault(w => Equals(w["isDisplayed"], true)));
                                            var window = OverviewWindow(target);
                                            // Focusing a hidden child can change focus without displaying its tiles.
                                            // The overview already covers the transition, so skip the outgoing mirror.
                                            Request(socket, timeout, "command focus --workspace " + (string)target["name"]);
                                            if (window != null)
                                                destinationWindow = new IntPtr(Convert.ToInt64(window["handle"]));
                                            WaitForDestination(target);
                                        }
                                    }
                                    else if (slot == 0) BeginInvoke(new Action(() => ToggleOverview(monitor, monitors)));
                                    else FocusWithFrame(socket, timeout, monitor, Prefix(monitor) + slot);
                                }
                            });
                            if (request.Source == null && special != null) OpenRecentSpecialWorkspace(special);
                        }
                    }
                    catch (Exception error)
                    {
                        if (!token.IsCancellationRequested) LogScratchpadError(error);
                    }
                    finally
                    {
                        if (request.Source != null && !token.IsCancellationRequested)
                            BeginInvoke(new Action(() =>
                            {
                                if (overview != request.Source) return;
                                // Remove the grid before the overlay captures its backdrop.
                                if (special != null)
                                {
                                    request.Source.Close();
                                    OpenRecentSpecialWorkspace(special);
                                    return;
                                }
                                // Closing the form can restore the previous foreground app.
                                // Leave unrelated focus changes (e.g. another monitor) alone.
                                if (destinationWindow != IntPtr.Zero && GetForegroundWindow() == request.Source.Handle &&
                                    Presented(destinationWindow)) ActivateWindow(destinationWindow);
                                request.Source.Close();
                                var active = GetForegroundWindow();
                                if (destinationWindow != IntPtr.Zero && active != destinationWindow &&
                                    outgoing.Contains(active) && Presented(destinationWindow))
                                    ActivateWindow(destinationWindow);
                            }));
                    }
                }
            }
            catch (OperationCanceledException) { }
        }

        private volatile Overview picker;
        private PickerGesture heldPicker;

        private sealed class PickerGesture
        {
            public int Steps = 1;
            public volatile bool Released;
        }

        // Pass our replay of native Win+Tab through the hook exactly once.
        private const int TaskViewTag = 0x475457;
        private async void OpenTaskView()
        {
            for (int i = 0; i < 200; i++)
            {
                await Task.Delay(15);
                if (IsDisposed || !workspaceInputEnabled) return;
                if (capturedKeys.Contains(9) || GetAsyncKeyState(0x10) < 0 ||
                    GetAsyncKeyState(0x5B) < 0 || GetAsyncKeyState(0x5C) < 0) continue;
                if (GetAsyncKeyState(0x11) < 0 || GetAsyncKeyState(0x12) < 0) return;
                var tag = new UIntPtr(TaskViewTag);
                keybd_event(0x5B, 0x5B, 1, tag);
                keybd_event(9, 0x0F, 0, tag);
                keybd_event(9, 0x0F, 2, tag);
                keybd_event(0x5B, 0x5B, 3, tag);
                return;
            }
        }

        [DllImport("user32.dll")]
        private static extern bool ShowWindowAsync(IntPtr window, int command);

        private static void RunWindowAction(string workspaceId, string windowId, bool close)
        {
            try
            {
                WithScratchpadConnection((socket, token) =>
                {
                    var current = ScratchpadMonitors(socket, token).SelectMany(ScratchpadChildren)
                        .FirstOrDefault(w => Equals(w["id"], workspaceId) && Equals(w["hasFocus"], true));
                    if (current == null) return;
                    var windows = new List<Dictionary<string, object>>();
                    CollectWindows(current, windows, true);
                    var target = windows.FirstOrDefault(w => Equals(w["id"], windowId));
                    if (target == null) return;
                    if (close)
                    {
                        ScratchpadWindowCommand(socket, token, target, "close");
                        return;
                    }
                    FocusPickerWindow(socket, token, target);
                });
            }
            catch (Exception error) { LogScratchpadError(error); }
        }

        private static void FocusPickerWindow(ClientWebSocket socket, CancellationToken token,
            Dictionary<string, object> target)
        {
            var handle = new IntPtr(Convert.ToInt64(target["handle"]));
            if (Equals(((Dictionary<string, object>)target["state"])["type"], "minimized"))
                ShowWindowAsync(handle, 9); // SW_RESTORE preserves the previous layout.
            Request(socket, token, "command focus --container-id " + Guid.Parse((string)target["id"]));
            ActivateWindow(handle);
        }

        private void OpenPicker(ClientWebSocket socket, CancellationToken token,
            Dictionary<string, object> monitor, PickerGesture gesture)
        {
            var workspace = ScratchpadChildren(monitor).FirstOrDefault(w => Equals(w["hasFocus"], true));
            if (workspace == null) return;
            var workspaceId = (string)workspace["id"];
            var windows = PickerWindows(workspace);
            if (windows.Length == 0) return;
            int start = Equals(windows[0]["hasFocus"], true) ? 0 : -1;
            if (gesture.Released)
            {
                var target = windows[(start + gesture.Steps) % windows.Length];
                if (!Equals(target["hasFocus"], true))
                    FocusPickerWindow(socket, token, target);
                return;
            }
            BeginInvoke(new Action(() =>
            {
                if (!workspaceInputEnabled) return;
                if (gesture.Released)
                {
                    var target = windows[(start + gesture.Steps) % windows.Length];
                    Task.Run(() => RunWindowAction(workspaceId, (string)target["id"], false));
                }
                else if (heldPicker == gesture)
                    ShowPicker(monitor, workspaceId, gesture, start + gesture.Steps);
            }));
        }

        private void ShowPicker(Dictionary<string, object> monitor, string workspaceId, PickerGesture gesture, int steps)
        {
            var view = new Overview(monitor, workspaceId: workspaceId);
            view.Advance(steps);
            picker = view;
            view.FormClosed += (s, e) =>
            {
                if (heldPicker == gesture) heldPicker = null;
                if (picker == view) picker = null;
            };
            Action<string, bool> run = (id, close) =>
            {
                view.Close();
                Task.Run(() => RunWindowAction(workspaceId, id, close));
            };
            view.Chosen += id => run(id, false);
            view.CloseRequested += id => run(id, true);
            view.Show();
            ActivateWindow(view.Handle);
            view.WatchLayout(Prefix(monitor));
        }

        private void ToggleOverview(Dictionary<string, object> monitor, Dictionary<string, object>[] monitors)
        {
            if (overview != null) { overview.Close(); return; }
            if (!workspaceInputEnabled) return;
            var side = Prefix(monitor);
            // AltSnap can consume the button press while a native move is active.
            bool dragging = movingWindow != IntPtr.Zero || GetAsyncKeyState(1) < 0;
            var view = new Overview(monitor, monitors, dragging);
            overview = view;
            view.FormClosed += (sender, args) => overview = null;
            view.CloseRequested += id =>
            {
                view.Close();
                if (!workspaceInputEnabled) return;
                var worker = new Thread(() => CloseWorkspace(id)) { IsBackground = true };
                worker.SetApartmentState(ApartmentState.STA);
                worker.Start();
            };
            view.Chosen += id =>
            {
                if (!switches.TryAdd(new SwitchRequest { Side = side, WorkspaceId = id, Source = view }))
                    view.Close();
            };
            view.Show();
            if (!dragging) ActivateWindow(view.Handle);
            view.WatchLayout(side);
        }

        private delegate void MoveEvent(IntPtr hook, uint kind, IntPtr window, int obj, int child, uint thread, uint time);
        [DllImport("user32.dll")]
        private static extern IntPtr SetWinEventHook(uint first, uint last, IntPtr module, MoveEvent callback,
            uint process, uint thread, uint flags);
        [DllImport("user32.dll")]
        private static extern bool UnhookWinEvent(IntPtr hook);
        private readonly MoveEvent moveCallback;
        private readonly IntPtr moveHook;
        private IntPtr movingWindow;

        public ScratchpadHotkeys()
        {
            Text = WorkspaceProtocol.HotkeysWindowTitle;
            Overview.WarmUp();
            const uint alt = 1, noRepeat = 0x4000;
            var unavailable = new List<char>();
            foreach (var key in WorkspaceProtocol.SpecialWorkspaces + "C")
            {
                if (RegisterHotKey(Handle, key, noRepeat | alt, key))
                    registered.Add(key);
                else
                    unavailable.Add(key);
            }
            if (unavailable.Count > 0)
                LogScratchpadError(new InvalidOperationException(
                    "Could not reserve these Alt shortcuts: " + new string(unavailable.ToArray())));

            const uint moveStart = 10, moveEnd = 11;
            moveCallback = (handle, kind, window, obj, child, thread, time) =>
            {
                if (kind == moveStart) movingWindow = window;
                else if (window == movingWindow) movingWindow = IntPtr.Zero;
            };
            moveHook = SetWinEventHook(moveStart, moveEnd, IntPtr.Zero, moveCallback, 0, 0, 0);
            recentWorkspaceHook = OnKeyboardInput;
            hook = SetWindowsHookEx(13, recentWorkspaceHook, GetModuleHandle(null), 0);
            if (hook == IntPtr.Zero)
                LogScratchpadError(new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
        }

        private IntPtr OnKeyboardInput(int code, IntPtr message, IntPtr key)
        {
            const int altDown = 0x20, keyUp = 0x80;
            var vk = code >= 0 ? Marshal.ReadInt32(key) : 0;
            if (heldPicker != null && (vk == 0x5B || vk == 0x5C) &&
                (Marshal.ReadInt32(key, 8) & keyUp) != 0 && GetAsyncKeyState(vk == 0x5B ? 0x5C : 0x5B) >= 0)
            {
                var gesture = heldPicker;
                heldPicker = null;
                gesture.Released = true;
                if (picker != null)
                {
                    var view = picker;
                    BeginInvoke(new Action(() =>
                    {
                        if (view != picker) return;
                        if (workspaceInputEnabled) view.AcceptSelection();
                        else view.Close();
                    }));
                }
            }
            if (vk == 0x1B && heldPicker != null && picker == null &&
                (Marshal.ReadInt32(key, 8) & keyUp) == 0)
            {
                heldPicker = null;
                return new IntPtr(1);
            }
            var slot = ShortcutSlot(vk);
            if (slot.HasValue)
            {
                var flags = Marshal.ReadInt32(key, 8);
                if (vk == 9 && (flags & 0x10) != 0 && Marshal.ReadIntPtr(key, 16).ToInt64() == TaskViewTag)
                    return CallNextHookEx(IntPtr.Zero, code, message, key);
                if (capturedKeys.Contains(vk))
                {
                    if ((flags & keyUp) != 0) capturedKeys.Remove(vk);
                    return new IntPtr(1);
                }
                if ((vk == 9 || vk == 0xC0) && workspaceInputEnabled && (flags & (altDown | keyUp)) == 0 &&
                    GetAsyncKeyState(0x11) >= 0 && (GetAsyncKeyState(0x5B) < 0 || GetAsyncKeyState(0x5C) < 0))
                {
                    if (vk == 9)
                    {
                        if (GetAsyncKeyState(0x10) < 0) BeginInvoke(new Action(OpenTaskView));
                        else if (!switches.TryAdd(new SwitchRequest { Slot = 0 }))
                            return CallNextHookEx(IntPtr.Zero, code, message, key);
                    }
                    else if (GetAsyncKeyState(0x10) < 0)
                        return CallNextHookEx(IntPtr.Zero, code, message, key);
                    else if (heldPicker == null)
                    {
                        var gesture = new PickerGesture();
                        if (!switches.TryAdd(new SwitchRequest { Gesture = gesture }))
                            return CallNextHookEx(IntPtr.Zero, code, message, key);
                        heldPicker = gesture;
                    }
                    else if (picker != null) picker.Advance(1);
                    else heldPicker.Steps++;
                    capturedKeys.Add(vk);
                    // Mask the standalone Win release so Start does not cover the previews.
                    keybd_event(0xE8, 0, 0, UIntPtr.Zero);
                    keybd_event(0xE8, 0, 2, UIntPtr.Zero);
                    return new IntPtr(1);
                }
                if (workspaceInputEnabled && (flags & (altDown | keyUp)) == altDown &&
                    GetAsyncKeyState(0x10) >= 0 && GetAsyncKeyState(0x11) >= 0 &&
                    GetAsyncKeyState(0x5B) >= 0 && GetAsyncKeyState(0x5C) >= 0 &&
                    switches.TryAdd(new SwitchRequest { Slot = slot.Value, RecentSpecial = slot == 0 }))
                {
                    capturedKeys.Add(vk);
                    return new IntPtr(1);
                }
            }
            return CallNextHookEx(IntPtr.Zero, code, message, key);
        }

        public async Task WatchHoverFocus(CancellationToken token)
        {
            Point previousPosition;
            GetPhysicalCursorPos(out previousPosition);
            var previousForeground = IntPtr.Zero;
            var previousTarget = IntPtr.Zero;
            var previousMonitor = IntPtr.Zero;
            using (var session = new CommandSession())
            try
            {
                while (true)
                {
                    // Keep hover responsive while active and back off when shortcuts are paused.
                    await Task.Delay(workspaceInputEnabled ? 16 : 100, token).ConfigureAwait(false);
                    Point position;
                    if (!GetPhysicalCursorPos(out position)) continue;
                    var moved = position.X != previousPosition.X || position.Y != previousPosition.Y;
                    previousPosition = position;
                    if (!workspaceInputEnabled || overview != null || picker != null || MouseButtonHeld())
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
                        session.Run(token, (socket, timeout) =>
                            FocusHoveredWindow(socket, timeout, foreground, target, monitor));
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
            if (token.IsCancellationRequested || !workspaceInputEnabled || overview != null || picker != null || MouseButtonHeld() ||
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
                        WorkspaceProtocol.SpecialSignal + monitor));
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
                        bool paused;
                        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
                        {
                            timeout.CancelAfter(TimeSpan.FromSeconds(3));
                            await events.ConnectAsync(GlazeEndpoint, timeout.Token).ConfigureAwait(false);
                            Request(events, timeout.Token,
                                "sub -e pause_changed application_exiting focus_changed workspace_activated workspace_updated workspace_deactivated monitor_removed monitor_added monitor_updated");
                            await queries.ConnectAsync(GlazeEndpoint, timeout.Token).ConfigureAwait(false);
                            paused = Equals(Request(queries, timeout.Token, "query paused")["data"], true);
                            workspaceInputEnabled = !paused;
                            SyncDesktopBindings(queries, timeout.Token);
                            var monitors = ScratchpadMonitors(queries, timeout.Token);
                            RememberWindow(monitors);
                            PreviousSpecial(monitors);
                            UpdateSpecialWorkspaceBars(monitors);
                            if (!paused) CompactWorkspaces(queries, timeout.Token, monitors);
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
                                }
                                if (Convert.ToString(data["eventType"]).StartsWith("monitor_"))
                                    SyncDesktopBindings(queries, timeout.Token);
                                var monitors = ScratchpadMonitors(queries, timeout.Token);
                                RememberWindow(monitors);
                                PreviousSpecial(monitors);
                                UpdateSpecialWorkspaceBars(monitors);
                                if (!paused && !Equals(data["eventType"], "focus_changed"))
                                    CompactWorkspaces(queries, timeout.Token, monitors);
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
            if (message.Msg == WorkspaceProtocol.FocusWorkspaceMessage)
            {
                if (!workspaceInputEnabled) return;
                int slot = message.WParam.ToInt32();
                string side = ((char)message.LParam.ToInt32()).ToString();
                // As with Win+Tab, zero requests the overview, never a workspace named zero.
                if (slot >= 0 && slot <= SlotCount && (side == "L" || side == "R") &&
                    switches.TryAdd(new SwitchRequest { Slot = slot, Side = side }))
                    message.Result = new IntPtr(1);
                return;
            }
            if (message.Msg == WorkspaceProtocol.HotkeyMessage || message.Msg == WorkspaceProtocol.NewWorkspaceMessage)
            {
                var name = ((char)message.WParam.ToInt32()).ToString();
                if (name == "C" && workspaceInputEnabled)
                {
                    var side = message.Msg == WorkspaceProtocol.NewWorkspaceMessage ? message.LParam.ToInt32() : 0;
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
            base.WndProc(ref message);
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            if (moveHook != IntPtr.Zero) UnhookWinEvent(moveHook);
            if (hook != IntPtr.Zero) UnhookWindowsHookEx(hook);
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
            // Leave time for Zebar's empty-desktop focus check before opening Start.
            Thread.Sleep(120);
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
        var free = AutomaticSlots.Select(n => prefix + n)
            .FirstOrDefault(n => !monitors.Any(m => WorkspaceOnMonitor(m, n) != null));
        if (free != null) Request(socket, token, "command focus --workspace " + free);
    }

    private static int LogScratchpadError(Exception error)
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GlazeWM-shortcuts");
        try
        {
            Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory, "scratchpad.log"),
                DateTime.Now.ToString("s") + " " + error.Message + Environment.NewLine);
        }
        catch (IOException) { Console.Error.WriteLine(error.Message); }
        catch (UnauthorizedAccessException) { Console.Error.WriteLine(error.Message); }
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
        // Only the UI thread uses this connection. The event listener has its own.
        using (var commands = new CommandSession())
        using (var events = new ClientWebSocket())
        using (var stopEvents = new CancellationTokenSource())
        {
            Action restoreWorkspace = () =>
            {
                if (!switched || backdrop.WorkspaceReplaced) return;
                commands.Run(CancellationToken.None, (socket, token) =>
                    RestoreScratchpadOrigin(socket, token, ScratchpadMonitors(socket, token),
                        originDisplay, originId, origin, name));
                switched = false;
            };

            try
            {
                commands.Run(CancellationToken.None, (socket, token) =>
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
                    var game = FindLiveUnderlay(monitors, monitor);
                    var liveBackdrop = game != IntPtr.Zero;
                    var frames = liveBackdrop ? VisibleWorkspaceFrames(displayed, game, bounds) : new Rectangle[0];
                    var display = new IntPtr(Convert.ToInt64(monitor["handle"]));
                    backdrop = new ScratchpadBackdrop(bounds, liveBackdrop, display, frames,
                        liveBackdrop ? null : WorkspaceHandles(displayed));
                    backdrop.TrackScratchpadWindows(name, windows, true);
                    // Present the backdrop before GlazeWM hides the real windows.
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
                        commands.Run(CancellationToken.None, (socket, token) =>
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
                                // Toggling the same tab already supplied a fresh snapshot.
                                RestoreScratchpadOrigin(socket, token, monitors, originDisplay, originId, origin, name);
                                switched = false;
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

    private static void RestoreScratchpadOrigin(ClientWebSocket socket, CancellationToken token,
        Dictionary<string, object>[] monitors, string display, string originId, string origin, string name)
    {
        var monitor = monitors.FirstOrDefault(item => Equals(item["deviceName"], display));
        var scratchpad = monitor == null ? null : WorkspaceOnMonitor(monitor, name);
        if (scratchpad == null || !Equals(scratchpad["isDisplayed"], true)) return;

        var otherMonitor = monitors.FirstOrDefault(item => item != monitor && Equals(item["hasFocus"], true));
        var otherWorkspace = otherMonitor == null ? null : ScratchpadChildren(otherMonitor)
            .FirstOrDefault(workspace => Equals(workspace["isDisplayed"], true));
        var previous = ScratchpadChildren(monitor).FirstOrDefault(w => Equals(w["id"], originId));
        if (previous != null) origin = (string)previous["name"];
        Request(socket, token, "command focus --workspace " + origin);
        WaitForDestination(previous ?? WorkspaceOnMonitor(monitor, origin));
        if (otherWorkspace != null)
            Request(socket, token, "command focus --workspace " + (string)otherWorkspace["name"]);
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
                await events.ConnectAsync(GlazeEndpoint, timeout.Token).ConfigureAwait(false);
                Request(events, timeout.Token, "sub -e focus_changed focused_container_moved window_managed window_unmanaged workspace_updated workspace_deactivated monitor_updated monitor_removed application_exiting");
            }

            using (var session = new CommandSession())
            while (!token.IsCancellationRequested)
            {
                var observedRevision = revision();
                var name = activeWorkspace();
                Dictionary<string, object> workspace = null, replacement = null;
                var windows = new List<Dictionary<string, object>>();
                session.Run(token, (socket, queryToken) =>
                {
                    var monitor = ScratchpadMonitors(socket, queryToken)
                        .FirstOrDefault(item => Equals(item["deviceName"], display));
                    if (monitor != null) workspace = WorkspaceOnMonitor(monitor, name);
                    if (workspace == null || !Equals(workspace["isDisplayed"], true))
                    {
                        if (monitor != null) replacement = ScratchpadChildren(monitor)
                            .FirstOrDefault(w => Equals(w["isDisplayed"], true));
                        return;
                    }
                    CollectWindows(workspace, windows, false);
                });
                if (replacement != null) WaitForDestination(replacement);
                backdrop.BeginInvoke(new Action(() =>
                {
                    // A newer switch may have completed while this query was in flight.
                    if (backdrop.IsDisposed || revision() != observedRevision) return;
                    if (workspace == null || !Equals(workspace["isDisplayed"], true))
                    {
                        // The new workspace is already displayed. Do not query or
                        // restore the old origin when closing over a numbered tab.
                        backdrop.WorkspaceReplaced = true;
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
            socket.ConnectAsync(GlazeEndpoint, token).GetAwaiter().GetResult();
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

    // Windows Mixed Reality stacks its virtual desktops above the primary screen.
    private static bool HeadsetDisplay(Dictionary<string, object> m)
    {
        return Equals(m["hardwareId"], "Default_Monitor") && Convert.ToInt32(m["y"]) < 0;
    }

    private static Dictionary<string, object>[] AllDisplays(ClientWebSocket socket, CancellationToken token)
    {
        var data = (Dictionary<string, object>)Request(socket, token, "query monitors")["data"];
        var all = ((object[])data["monitors"]).Cast<Dictionary<string, object>>().ToArray();
        for (int i = 0; i < all.Length; i++) all[i]["bindingIndex"] = i;
        return all;
    }

    private static Dictionary<string, object>[] ScratchpadMonitors(ClientWebSocket socket, CancellationToken token)
    {
        return AllDisplays(socket, token).Where(m => !HeadsetDisplay(m)).ToArray();
    }

    private static void SyncDesktopBindings(ClientWebSocket socket, CancellationToken token)
    {
        var all = AllDisplays(socket, token);
        var physical = all.Where(m => !HeadsetDisplay(m)).OrderBy(m => Convert.ToInt32(m["x"])).ToArray();
        if (physical.Length != 2) return;
        var path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.yaml");
        var yaml = File.ReadAllText(path);
        var newline = yaml.Contains("\r\n") ? "\r\n" : "\n";
        var slots = new List<string>();
        foreach (var m in all.Where(HeadsetDisplay))
            slots.Add("  - name: 'VR" + m["bindingIndex"] + "'" + newline + "    bind_to_monitor: " + m["bindingIndex"]);
        var updated = System.Text.RegularExpressions.Regex.Replace(yaml,
            @"(?m)^  - name: 'VR\d+'\r?\n    bind_to_monitor: \d+\r?\n", "");
        updated = System.Text.RegularExpressions.Regex.Replace(updated,
            @"(?m)^(  - name: '([LR])\d+'\r?\n    bind_to_monitor: )\d+",
            match => match.Groups[1].Value + physical[match.Groups[2].Value == "L" ? 0 : 1]["bindingIndex"]);
        if (slots.Count > 0)
            updated = updated.Replace("  - name: 'L1'", string.Join(newline, slots) + newline + "  - name: 'L1'");
        if (updated != yaml)
        {
            var temp = path + ".display.tmp";
            File.WriteAllText(temp, updated);
            File.Replace(temp, path, null);
            Request(socket, token, "command wm-reload-config");
        }

        // Reloading changes future assignments, but leaves existing workspaces in place.
        var virtualScreens = all.Where(HeadsetDisplay).ToArray();
        if (virtualScreens.Length == 0) return;
        var original = physical.Where(m => Equals(m["hasFocus"], true))
            .SelectMany(ScratchpadChildren).FirstOrDefault(w => Equals(w["isDisplayed"], true));
        var restore = false;
        try
        {
            foreach (var screen in virtualScreens)
            {
                if (ScratchpadChildren(screen).Any(w => ((string)w["name"]).StartsWith("VR"))) continue;
                var slot = virtualScreens.Select(m => "VR" + m["bindingIndex"])
                    .FirstOrDefault(n => !all.Any(m => WorkspaceOnMonitor(m, n) != null));
                if (slot == null) break;
                restore = true;
                Request(socket, token, "command focus --workspace " + slot);
                all = AllDisplays(socket, token);
            }
            var displaced = all.Where(HeadsetDisplay).SelectMany(ScratchpadChildren)
                .Where(w => IsLocal((string)w["name"]) || IsSpecialWorkspace((string)w["name"]))
                .OrderBy(w => (string)w["name"]).ToArray();
            foreach (var workspace in displaced)
            {
                var name = (string)workspace["name"];
                for (int hop = 0; hop <= virtualScreens.Length; hop++)
                {
                    var source = all.FirstOrDefault(m => WorkspaceOnMonitor(m, name) != null);
                    if (source == null) break;
                    var direction = HeadsetDisplay(source) ? "down" :
                        name.StartsWith("R") && Equals(source["id"], physical[0]["id"]) ? "right" : null;
                    if (direction == null) break;
                    restore = true;
                    Request(socket, token, "command --id " + Guid.Parse((string)workspace["id"]) +
                        " move-workspace --direction " + direction);
                    all = AllDisplays(socket, token);
                }
            }
        }
        finally
        {
            if (restore && original != null && !all.Where(m => Equals(m["hasFocus"], true))
                .SelectMany(ScratchpadChildren).Any(w => Equals(w["id"], original["id"]) && Equals(w["isDisplayed"], true)))
                Request(socket, token, "command focus --workspace " + original["name"]);
        }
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

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr window);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr window, IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int width, int height);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr dest, int x, int y, int width, int height,
        IntPtr source, int sourceX, int sourceY, uint operation);

    [DllImport("msimg32.dll")]
    private static extern bool AlphaBlend(IntPtr dest, int x, int y, int width, int height,
        IntPtr source, int sourceX, int sourceY, int sourceWidth, int sourceHeight, LayeredWindowBlend blend);

    // Keep the desktop snapshot in a display-compatible surface. The game overlay
    // still needs a separate per-pixel alpha mask so its underlay can remain live.
    private sealed class DesktopSnapshot : IDisposable
    {
        private const uint Black = 0x00000042;
        private IntPtr dc, bitmap, previous;
        private readonly Size size;

        public DesktopSnapshot(Rectangle bounds)
        {
            size = bounds.Size;
            var screen = GetDC(IntPtr.Zero);
            if (screen == IntPtr.Zero) throw new InvalidOperationException("Desktop unavailable.");
            try
            {
                dc = CreateCompatibleDC(screen);
                bitmap = CreateCompatibleBitmap(screen, size.Width, size.Height);
                if (dc == IntPtr.Zero || bitmap == IntPtr.Zero)
                    throw new InvalidOperationException("Could not allocate the desktop snapshot.");
                previous = SelectObject(dc, bitmap);
                var blend = new LayeredWindowBlend { Opacity = 255 - BackdropDim };
                if (previous == IntPtr.Zero || previous == new IntPtr(-1) ||
                    !BitBlt(dc, 0, 0, size.Width, size.Height, IntPtr.Zero, 0, 0, Black) ||
                    !AlphaBlend(dc, 0, 0, size.Width, size.Height, screen, bounds.X, bounds.Y,
                        size.Width, size.Height, blend))
                    throw new InvalidOperationException("Could not capture the desktop.");
            }
            catch { Dispose(); throw; }
            finally { ReleaseDC(IntPtr.Zero, screen); }
        }

        public void Paint(Graphics graphics)
        {
            var target = graphics.GetHdc();
            try
            {
                const uint copy = 0x00CC0020;
                if (!BitBlt(target, 0, 0, size.Width, size.Height, dc, 0, 0, copy))
                    BitBlt(target, 0, 0, size.Width, size.Height, IntPtr.Zero, 0, 0, Black);
            }
            finally { graphics.ReleaseHdc(target); }
        }

        public void Dispose()
        {
            if (previous != IntPtr.Zero && previous != new IntPtr(-1)) SelectObject(dc, previous);
            if (dc != IntPtr.Zero) DeleteDC(dc);
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            dc = bitmap = previous = IntPtr.Zero;
        }
    }

    // A completed focus command doesn't mean the corresponding HWNDs have
    // been uncloaked yet. Never wait indefinitely for a closed or hung window.
    private static IntPtr[] WorkspaceHandles(Dictionary<string, object> workspace)
    {
        var windows = new List<Dictionary<string, object>>();
        if (workspace != null) CollectWindows(workspace, windows, false);
        return windows.Select(w => new IntPtr(Convert.ToInt64(w["handle"]))).ToArray();
    }

    private static bool Presented(IntPtr window)
    {
        int cloaked;
        return IsWindowVisible(window) && !IsIconic(window) &&
            GetDwmWindowValue(window, 14, out cloaked, sizeof(int)) == 0 && cloaked == 0;
    }

    private static void WaitForDestination(Dictionary<string, object> workspace)
    {
        var handles = WorkspaceHandles(workspace);
        if (handles.Length == 0) return;
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        const int readinessTimeoutMs = 64;
        while (!handles.All(Presented) && elapsed.ElapsedMilliseconds < readinessTimeoutMs) Thread.Sleep(1);
        DwmFlush();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ThumbnailProperties
    {
        public uint Flags;
        public Rect Destination, Source;
        public byte Opacity;
        public int Visible, ClientOnly;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmRegisterThumbnail(IntPtr destination, IntPtr source, out IntPtr thumbnail);

    [DllImport("dwmapi.dll")]
    private static extern int DwmUpdateThumbnailProperties(IntPtr thumbnail, ref ThumbnailProperties properties);

    [DllImport("dwmapi.dll")]
    private static extern int DwmUnregisterThumbnail(IntPtr thumbnail);

    // Mirror just the outgoing windows at their original locations. Keep
    // desktop gaps transparent and leave the topmost Zebar strip alone.
    private sealed class SwitchFrame : NativeWindow, IDisposable
    {
        private readonly List<IntPtr> previews = new List<IntPtr>();

        public SwitchFrame(Rectangle bounds, IntPtr[] sources)
        {
            const int popup = unchecked((int)0x80000000);
            const int noSurface = 0x200000, transparent = 0x20, tool = 0x80, noActivate = 0x08000000;
            try
            {
                CreateHandle(new CreateParams { Style = popup, ExStyle = noSurface | transparent | tool | noActivate,
                    X = bounds.X, Y = bounds.Y, Width = bounds.Width, Height = bounds.Height });
                var ordered = new List<IntPtr>();
                EnumWindows((window, state) =>
                {
                    if (sources.Contains(window) && Presented(window)) ordered.Add(window);
                    return ordered.Count != sources.Length;
                }, IntPtr.Zero);
                ordered.Reverse();
                foreach (var window in ordered)
                {
                    Rect frame;
                    IntPtr preview;
                    if (GetDwmWindowRect(window, 9, out frame, Marshal.SizeOf(typeof(Rect))) != 0 ||
                        DwmRegisterThumbnail(Handle, window, out preview) != 0) continue;
                    const uint destinationRect = 1, visible = 8;
                    var properties = new ThumbnailProperties {
                        Flags = destinationRect | visible, Visible = 1,
                        Destination = new Rect { Left = frame.Left - bounds.X, Top = frame.Top - bounds.Y,
                            Right = frame.Right - bounds.X, Bottom = frame.Bottom - bounds.Y }
                    };
                    if (DwmUpdateThumbnailProperties(preview, ref properties) == 0) previews.Add(preview);
                    else DwmUnregisterThumbnail(preview);
                }
                if (previews.Count == 0) return;
                const uint show = 0x40, keepSizeAndPosition = 3, withoutFocus = 16;
                SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, show | keepSizeAndPosition | withoutFocus);
            }
            catch { Dispose(); throw; }
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == 0x84) { message.Result = new IntPtr(-1); return; } // HTTRANSPARENT
            base.WndProc(ref message);
        }

        public void Dispose()
        {
            foreach (var preview in previews) DwmUnregisterThumbnail(preview);
            previews.Clear();
            if (Handle != IntPtr.Zero) DestroyHandle();
        }
    }

    private static void FocusWithFrame(ClientWebSocket socket, CancellationToken token,
        Dictionary<string, object> monitor, string name)
    {
        var destination = WorkspaceOnMonitor(monitor, name);
        var current = ScratchpadChildren(monitor).FirstOrDefault(w => Equals(w["isDisplayed"], true));
        SwitchFrame frame = null;
        var sources = WorkspaceHandles(current);
        if (current != destination && WorkspaceHandles(destination).Length != 0 &&
            sources.Any(Presented) && !ScratchpadHotkeys.MouseButtonHeld())
        {
            var display = new IntPtr(Convert.ToInt64(monitor["handle"]));
            var rect = DisplayBounds(monitor);
            var overlay = FindWindow(null, WorkspaceProtocol.BackdropTitle);
            if ((overlay == IntPtr.Zero || MonitorFromWindow(overlay, 0) != display) &&
                FindFullscreenWindow(display, rect) == IntPtr.Zero)
            {
                try
                {
                    var bounds = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
                    frame = new SwitchFrame(bounds, sources);
                }
                catch (System.ComponentModel.Win32Exception error) { LogScratchpadError(error); }
                catch (InvalidOperationException error) { LogScratchpadError(error); }
            }
        }
        using (frame)
        {
            Request(socket, token, "command focus --workspace " + name);
            if (frame != null && IsWindowVisible(frame.Handle)) WaitForDestination(destination);
        }
    }

    private const int BackdropDim = 140;

    private sealed class ScratchpadBackdrop : Form
    {
        private readonly SwitchFrame mirror;
        private readonly DesktopSnapshot desktop;
        private readonly Rectangle barMask;
        private readonly Bitmap snapshot;
        private readonly bool compositeBackdrop;
        private readonly System.Windows.Forms.Timer stackTimer = new System.Windows.Forms.Timer { Interval = 50 };
        private string workspaceName;
        private HashSet<IntPtr> scratchWindows = new HashSet<IntPtr>();
        public bool WorkspaceReplaced { get; set; }
        public event Action<string> WorkspaceRequested;
        public event Action DismissRequested;

        public ScratchpadBackdrop(Rectangle bounds, bool liveBackdrop, IntPtr display, Rectangle[] workspaceFrames,
            IntPtr[] sources = null)
        {
            compositeBackdrop = liveBackdrop;
            FormBorderStyle = FormBorderStyle.None;
            Text = WorkspaceProtocol.BackdropTitle;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            Bounds = bounds;
            BackColor = Color.Black;
            // DWM keeps the original windows live under a translucent, clickable dimmer.
            if (sources != null && sources.Length != 0)
            {
                mirror = new SwitchFrame(bounds, sources);
                if (!IsWindowVisible(mirror.Handle))
                {
                    mirror.Dispose();
                    mirror = null;
                }
            }
            if (mirror != null)
                Opacity = BackdropDim / 255.0;
            else if (compositeBackdrop)
            {
                snapshot = CaptureWorkspaceBackdrop(bounds, workspaceFrames);
            }
            else
            {
                var zebar = FindZebarOnMonitor(display);
                Rect barBounds;
                if (zebar != IntPtr.Zero && GetWindowRect(zebar, out barBounds))
                {
                    var bar = Rectangle.Intersect(bounds, Rectangle.FromLTRB(
                        barBounds.Left, barBounds.Top, barBounds.Right, barBounds.Bottom));
                    bar.Offset(-bounds.X, -bounds.Y);
                    barMask = bar;
                }
                desktop = new DesktopSnapshot(bounds);
            }
            DoubleBuffered = compositeBackdrop;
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
                    graphics.Clear(Color.FromArgb(BackdropDim, Color.Black));
                    if (frames.Length != 0)
                    {
                        var area = frames.Aggregate(Rectangle.Union);
                        using (var capture = new Bitmap(area.Width, area.Height, PixelFormat.Format24bppRgb))
                        {
                            using (var captureGraphics = Graphics.FromImage(capture))
                            using (var dim = new SolidBrush(Color.FromArgb(BackdropDim, Color.Black)))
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

        public void TrackScratchpadWindows(string name, List<Dictionary<string, object>> windows, bool initial = false)
        {
            var handles = new HashSet<IntPtr>(
                windows.Select(window => new IntPtr(Convert.ToInt64(window["handle"]))));
            if (workspaceName == name && scratchWindows.SetEquals(handles)) return;

            // Only the empty-state label depends on the workspace name.
            var redraw = scratchWindows.Count == 0 || handles.Count == 0;
            workspaceName = name;
            scratchWindows = handles;
            if (redraw)
            {
                if (compositeBackdrop && (initial || IsHandleCreated))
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
            if (mirror != null && GetWindow(mirror.Handle, previousWindow) != Handle)
                SetWindowPos(mirror.Handle, Handle, 0, 0, 0, 0, reorderOnly);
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
                if (mirror != null) mirror.Dispose();
                if (desktop != null) desktop.Dispose();
                if (snapshot != null) snapshot.Dispose();
            }
            base.Dispose(disposing);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            // The prepared snapshot covers the client area in one blit.
            if (desktop == null) base.OnPaintBackground(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (compositeBackdrop) return;
            if (desktop != null) desktop.Paint(e.Graphics);
            if (barMask.Width > 0) e.Graphics.FillRectangle(Brushes.Black, barMask);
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
