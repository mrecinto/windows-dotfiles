using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Threading;
using System.Text;
using Windows.Media.Control;
using Windows.Foundation;
using System.Windows.Automation;

// Read render-session peak levels only. No microphone or audio capture.
// Unused COM methods retain their native vtable positions.
internal static class Playback
{
    [ComImport, Guid("bcde0395-e52f-467c-8e3d-c4579291692e")]
    private class DeviceEnumerator { }

    [ComImport, Guid("a95664d2-9614-4f35-a746-de8db63617e6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDevices { void EnumAudioEndpoints(int flow, uint state, out ICollection devices); }

    [ComImport, Guid("0bd7a1be-7a1a-44db-8397-cc5392387b5e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICollection
    {
        void GetCount(out int count);
        void Item(int index, out IDevice device);
    }

    [ComImport, Guid("d666063f-1587-4e43-81f1-b948e807363f"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDevice
    {
        void Activate(ref Guid id, int context, IntPtr args, [MarshalAs(UnmanagedType.IUnknown)] out object manager);
    }

    [ComImport, Guid("77aa99a0-1bd6-484f-8bc7-2c654c9a9b6f"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IManager
    {
        void GetAudioSessionControl();
        void GetSimpleAudioVolume();
        void GetSessionEnumerator(out ISessions sessions);
    }

    [ComImport, Guid("e2f5bb11-0570-40ca-acdd-3aa01277dee8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISessions
    {
        void GetCount(out int count);
        void GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object session);
    }

    [ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IControl
    {
        void GetState(out int state);
        void GetDisplayName();
        void SetDisplayName();
        void GetIconPath();
        void SetIconPath();
        void GetGroupingParam();
        void SetGroupingParam();
        void RegisterAudioSessionNotification();
        void UnregisterAudioSessionNotification();
        void GetSessionIdentifier();
        void GetSessionInstanceIdentifier();
        void GetProcessId(out int pid);
    }

    [ComImport, Guid("c02216f6-8c67-4b5b-9d00-d008e73e0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMeter { void GetPeakValue(out float peak); }

    [ComImport, Guid("87ce5498-68d6-44e5-9215-6da47ef883d8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IVolume
    {
        void SetMasterVolume();
        void GetMasterVolume(out float volume);
        void SetMute();
        void GetMute(out int muted);
    }

    private static void Release(object item)
    {
        if (item != null) Marshal.ReleaseComObject(item);
    }

    private static void Discover(List<object> meters)
    {
        var devices = (IDevices)new DeviceEnumerator();
        ICollection outputs = null;
        try
        {
            devices.EnumAudioEndpoints(0, 1, out outputs); // eRender, DEVICE_STATE_ACTIVE
            int count;
            outputs.GetCount(out count);
            for (int i = 0; i < count; i++)
            {
                IDevice device = null;
                object manager = null;
                ISessions sessions = null;
                try
                {
                    outputs.Item(i, out device);
                    var id = typeof(IManager).GUID;
                    device.Activate(ref id, 23, IntPtr.Zero, out manager);
                    ((IManager)manager).GetSessionEnumerator(out sessions);
                    int size;
                    sessions.GetCount(out size);
                    for (int j = 0; j < size; j++)
                    {
                        object session;
                        sessions.GetSession(j, out session);
                        if (session is IControl && session is IMeter && session is IVolume) meters.Add(session);
                        else Release(session);
                    }
                }
                catch (COMException) { } // Endpoint unplugged or in exclusive use.
                finally { Release(sessions); Release(manager); Release(device); }
            }
        }
        finally { Release(outputs); Release(devices); }
    }

    private static int AudibleProcess(object meter)
    {
        int state, muted, pid;
        float peak, volume;
        var control = (IControl)meter;
        control.GetState(out state);
        if (state != 1) return 0;
        ((IMeter)meter).GetPeakValue(out peak);
        if (peak < 0.0001f) return 0;
        ((IVolume)meter).GetMute(out muted);
        ((IVolume)meter).GetMasterVolume(out volume);
        if (muted != 0 || volume <= 0) return 0;
        control.GetProcessId(out pid);
        return pid;
    }

    private delegate bool WindowCallback(IntPtr window, IntPtr data);
    [DllImport("user32.dll")]
    private static extern bool EnumWindows(WindowCallback callback, IntPtr data);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr window, StringBuilder text, int capacity);

    private static GlobalSystemMediaTransportControlsSessionManager media;

    // Compare locally. No window titles or media metadata are sent to the widget.
    private static T ReadMedia<T>(IAsyncOperation<T> operation) where T : class
    {
        // The native watcher runs on its own MTA thread, never Zebar's UI thread.
        var timer = Stopwatch.StartNew();
        var info = (IAsyncInfo)operation;
        while (info.Status == AsyncStatus.Started)
        {
            if (timer.ElapsedMilliseconds >= 250) { info.Cancel(); return null; }
            Thread.Sleep(5);
        }
        return info.Status == AsyncStatus.Completed ? operation.GetResults() : null;
    }

    internal static Action<string> Diagnostic { get; set; }

    private static List<string> PlayingTitles()
    {
        var titles = new List<string>();
        try
        {
            if (media == null)
            {
                media = ReadMedia(GlobalSystemMediaTransportControlsSessionManager.RequestAsync());
                if (media == null) return titles;
            }
            var sessions = media.GetSessions();
            if (Diagnostic != null) Diagnostic("Media sessions: " + sessions.Count);
            foreach (var session in sessions)
            {
                try
                {
                    var info = session.GetPlaybackInfo();
                    if (Diagnostic != null && info != null) Diagnostic("Status: " + info.PlaybackStatus);
                    if (info == null || info.PlaybackStatus != GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                        continue;
                    var properties = ReadMedia(session.TryGetMediaPropertiesAsync());
                    if (properties == null) continue;
                    var title = properties.Title;
                    if (!string.IsNullOrWhiteSpace(title)) titles.Add(title);
                }
                catch (Exception e)
                {
                    // Sessions can disappear independently during enumeration.
                    if (Diagnostic != null) Diagnostic(e.GetType().Name);
                }
            }
        }
        catch (Exception e) { if (Diagnostic != null) Diagnostic(e.GetType().Name); media = null; } // Media controls are optional.
        return titles;
    }

    // Remember a unique match while the same track plays in a background tab.
    // Replace the cache each sample so silence, closed windows and track changes expire it.
    internal static Dictionary<string, long> MatchTitles(Dictionary<long, string> captions,
        IEnumerable<string> titles, Dictionary<string, long> previous)
    {
        var matches = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var title in titles)
        {
            var candidates = captions.Where(pair =>
                pair.Value.IndexOf(title, StringComparison.OrdinalIgnoreCase) >= 0)
                .Select(pair => pair.Key).Take(2).ToArray();
            long handle;
            if (candidates.Length == 1) matches[title] = candidates[0];
            else if (candidates.Length == 0 && previous != null &&
                previous.TryGetValue(title, out handle) && captions.ContainsKey(handle))
                matches[title] = handle;
        }
        return matches;
    }

    private static Dictionary<long, string> Captions(IEnumerable<long> handles, StringBuilder text)
    {
        var captions = new Dictionary<long, string>();
        foreach (var handle in handles)
            if (GetWindowText(new IntPtr(handle), text, text.Capacity) > 0)
                captions[handle] = text.ToString();
        return captions;
    }

    // A shared audio session may publish only the latest track. Look for
    // independent unmuted players without invoking or changing any control.
    internal static bool ActionLabel(string label, string action)
    {
        if (string.IsNullOrEmpty(label)) return false;
        int shortcut = label.IndexOf(" (", StringComparison.Ordinal);
        if (shortcut > 0 && label.EndsWith(")")) label = label.Substring(0, shortcut);
        return string.Equals(label, action, StringComparison.OrdinalIgnoreCase);
    }

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);

    private static bool HasPlayer(long handle)
    {
        var root = AutomationElement.FromHandle(new IntPtr(handle));
        var buttons = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button);
        var cache = new CacheRequest();
        cache.Add(AutomationElement.NameProperty);
        using (cache.Activate())
        {
            foreach (AutomationElement button in root.FindAll(TreeScope.Descendants, buttons))
            {
                if (!ActionLabel(button.Cached.Name, "Pause")) continue;
                var panel = TreeWalker.ControlViewWalker.GetParent(button);
                if (panel == null) continue;
                foreach (AutomationElement sibling in panel.FindAll(TreeScope.Descendants, buttons))
                    if (ActionLabel(sibling.Cached.Name, "Mute")) return true;
            }
        }
        return false;
    }

    // Keep slow or unresponsive accessibility providers off the meter thread.
    // One scan at a time, with results scoped to this continuous audio session.
    private static int controlsChanged;

    internal sealed class Players
    {
        private volatile HashSet<long> found = new HashSet<long>();
        private HashSet<long> failed = new HashSet<long>();
        private int busy;
        private readonly Stopwatch age = Stopwatch.StartNew();
        private long completed = -10000;

        public IEnumerable<long> Current(long[] handles)
        {
            return age.ElapsedMilliseconds - Interlocked.Read(ref completed) < 5000
                ? handles.Intersect(found) : Enumerable.Empty<long>();
        }

        public void Scan(long[] handles, Func<long, bool> hasPlayer)
        {
            if (Diagnostic != null) Diagnostic("Candidate windows: " + handles.Length);
            if (handles.Length == 0) return;
            if (Interlocked.CompareExchange(ref busy, 1, 0) == 0)
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try
                    {
                        var next = new HashSet<long>();
                        var errors = new HashSet<long>();
                        foreach (var handle in handles)
                        {
                            try { if (hasPlayer(handle)) next.Add(handle); }
                            catch (Exception e)
                            {
                                // Bridge one failed read, never a confirmed pause.
                                errors.Add(handle);
                                if (!failed.Contains(handle) && found.Contains(handle)) next.Add(handle);
                                if (Diagnostic != null) Diagnostic(e.GetType().Name);
                            }
                        }
                        failed = errors;
                        bool changed = !found.SetEquals(next) || age.ElapsedMilliseconds - completed >= 5000;
                        found = next;
                        Interlocked.Exchange(ref completed, age.ElapsedMilliseconds);
                        if (changed) Interlocked.Exchange(ref controlsChanged, 1);
                    }
                    finally { Interlocked.Exchange(ref busy, 0); }
                });
        }
    }

    private static Func<string> Describe(IEnumerable<int> playing,
        Dictionary<int, Dictionary<string, long>> history, Dictionary<int, Players> players)
    {
        var owners = new HashSet<int>(playing);
        foreach (var pid in history.Keys.Except(owners).ToArray())
        {
            history.Remove(pid);
            players.Remove(pid);
        }
        if (owners.Count == 0) return () => "";
        // Keep direct ownership separate from same-executable helper processes.
        var windows = new Dictionary<int, List<long>>();
        EnumWindows((window, data) =>
        {
            int pid;
            List<long> handles;
            GetWindowThreadProcessId(window, out pid);
            if (!windows.TryGetValue(pid, out handles))
                windows[pid] = handles = new List<long>();
            handles.Add(window.ToInt64());
            return true;
        }, IntPtr.Zero);
        var titles = PlayingTitles().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (Diagnostic != null) Diagnostic("Playing titles: " + titles.Length);
        var text = new StringBuilder(1024);
        var result = new List<Func<string>>();
        var related = new Dictionary<string, List<long>>(StringComparer.OrdinalIgnoreCase);
        foreach (var pid in owners.OrderBy(id => id))
        {
            try
            {
                string name;
                using (var process = Process.GetProcessById(pid)) name = process.ProcessName;
                List<long> direct;
                if (!windows.TryGetValue(pid, out direct)) direct = new List<long>();
                var captions = Captions(direct, text);
                if (captions.Count == 0)
                {
                    List<long> candidates;
                    if (!related.TryGetValue(name, out candidates))
                    {
                        related[name] = candidates = new List<long>();
                        foreach (var sibling in Process.GetProcessesByName(name))
                            using (sibling)
                            {
                                List<long> handles;
                                if (windows.TryGetValue(sibling.Id, out handles)) candidates.AddRange(handles);
                            }
                    }
                    captions = Captions(candidates, text);
                }
                Dictionary<string, long> previous;
                history.TryGetValue(pid, out previous);
                var matches = MatchTitles(captions, titles, previous);
                history[pid] = matches;
                Players tracker;
                if (!players.TryGetValue(pid, out tracker)) players[pid] = tracker = new Players();
                // GlazeWM cloaks inactive workspaces, preserving WS_VISIBLE.
                // Exclude hidden helper windows from expensive accessibility scans.
                var visible = captions.Keys.Where(h => IsWindowVisible(new IntPtr(h))).ToArray();
                var candidatesForScan = visible.Length > 1
                    ? visible.Except(matches.Values).ToArray() : new long[0];
                tracker.Scan(candidatesForScan, HasPlayer);
                var prefix = pid + ":" + Uri.EscapeDataString(name) + ":" +
                    string.Join(",", direct.OrderBy(h => h)) + ":";
                result.Add(() => prefix + string.Join(",", matches.Values
                    .Union(tracker.Current(candidatesForScan)).OrderBy(h => h)));
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }
        return () => string.Join(" ", result.Select(format => format()));
    }

    // One scanner per Zebar process. Other monitors read the latest snapshot
    // and take over if the scanning helper exits, including after a monitor unplug.
    public static void WatchShared(uint zebar, Action<string> notify)
    {
        string key = @"Local\ZebarPlayback-" + zebar;
        const int capacity = 256 * 1024;
        try
        {
            using (var leader = new Mutex(false, key + "-leader"))
            using (var map = MemoryMappedFile.CreateOrOpen(key, capacity))
            using (var view = map.CreateViewAccessor())
            {
                int seen = 0;
                while (true)
                {
                    try { if (leader.WaitOne(0)) break; }
                    catch (AbandonedMutexException) { break; }
                    int version = view.ReadInt32(0);
                    if (version != seen && (version & 1) == 0)
                    {
                        int length = view.ReadInt32(4);
                        if (length > 0 && length <= capacity - 8)
                        {
                            var data = new byte[length];
                            view.ReadArray(8, data, 0, length);
                            Thread.MemoryBarrier();
                            if (version == view.ReadInt32(0))
                            {
                                notify(Encoding.UTF8.GetString(data));
                                seen = version;
                            }
                        }
                    }
                    Thread.Sleep(250);
                }
                try
                {
                    Watch(line =>
                    {
                        byte[] data = Encoding.UTF8.GetBytes(line);
                        if (data.Length > capacity - 8) data = Encoding.UTF8.GetBytes("audio");
                        int writing = view.ReadInt32(0) | 1;
                        view.Write(0, writing);
                        view.Write(4, data.Length);
                        view.WriteArray(8, data, 0, data.Length);
                        Thread.MemoryBarrier();
                        view.Write(0, writing + 1);
                        notify(line);
                    });
                }
                finally { leader.ReleaseMutex(); }
            }
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("Shared playback: " + error.Message);
            Watch(notify);
        }
    }

    public static void Watch(Action<string> notify)
    {
        while (true)
        {
            try { MonitorSessions(notify); }
            catch (Exception error)
            {
                // An audio service restart must not take down the bar's native hooks.
                Console.Error.WriteLine("Audio sessions: " + error.Message);
                notify("audio");
                Thread.Sleep(5000);
            }
        }
    }

    private static void MonitorSessions(Action<string> notify)
    {
        var clock = Stopwatch.StartNew();
        var meters = new List<object>();
        var audibleUntil = new Dictionary<int, long>();
        var history = new Dictionary<int, Dictionary<string, long>>();
        var players = new Dictionary<int, Players>();
        var expired = new List<int>();
        long refresh = 0;
        string previous = null;
        Func<string> snapshot = () => "";
        try
        {
            while (true)
            {
                var now = clock.ElapsedMilliseconds;
                bool discover = now >= refresh;
                if (discover)
                {
                    refresh = now + 2000;
                    foreach (var meter in meters) Release(meter);
                    meters.Clear();
                    Discover(meters);
                }
                var changed = discover;
                int active = 0;
                foreach (var meter in meters)
                {
                    try
                    {
                        int pid = AudibleProcess(meter);
                        if (pid <= 0) continue;
                        active++;
                        if (!audibleUntil.ContainsKey(pid)) changed = true;
                        audibleUntil[pid] = now + 900; // Bridge speech pauses and quiet beats.
                    }
                    catch (COMException) { } // A session ended between samples.
                }
                expired.Clear();
                foreach (var entry in audibleUntil)
                    if (entry.Value <= now) expired.Add(entry.Key);
                foreach (var pid in expired)
                {
                    audibleUntil.Remove(pid);
                    changed = true;
                }
                if (changed)
                {
                    snapshot = Describe(audibleUntil.Keys, history, players);
                    if (Diagnostic != null) Diagnostic("Audible meters: " + active);
                }
                if (Interlocked.Exchange(ref controlsChanged, 0) != 0 || changed)
                {
                    string next = snapshot();
                    if (next != previous) notify("audio " + next);
                    previous = next;
                }
                Thread.Sleep(audibleUntil.Count == 0 ? 300 : 150);
            }
        }
        finally
        {
            foreach (var meter in meters) Release(meter);
        }
    }
}
