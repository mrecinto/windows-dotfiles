using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

// Read only session metadata. Log counts, not process names or window handles.
internal static class PlaybackProbe
{
    public static void Main(string[] args)
    {
        var windows = new Dictionary<long, string> { { 1, "Jazz - Zen" }, { 2, "News - Zen" } };
        var titles = new[] { "Jazz", "News" };
        var both = Playback.MatchTitles(windows, titles, null);
        if (both.Count != 2) throw new Exception("Concurrent playback");
        windows[1] = "Mail";
        var background = Playback.MatchTitles(windows, new[] { "Jazz" }, both);
        if (background.Count != 1 || background["Jazz"] != 1) throw new Exception("Background tab");
        windows[1] = "News";
        if (Playback.MatchTitles(windows, new[] { "News" }, both).Count != 0)
            throw new Exception("Ambiguous title");
        windows.Remove(1);
        if (Playback.MatchTitles(windows, titles, both).ContainsKey("Jazz"))
            throw new Exception("Closed window");
        if (!Playback.ActionLabel("Pause (k)", "Pause") || !Playback.ActionLabel("Mute", "Mute") ||
            Playback.ActionLabel("Unmute", "Mute") || Playback.ActionLabel("Paused", "Pause"))
            throw new Exception("Player control labels");
        var tracker = new Playback.Players();
        var candidates = new long[] { 1, 3 };
        Func<long, bool> playingPanel = handle => handle == 1;
        tracker.Scan(candidates, playingPanel);
        if (!SpinWait.SpinUntil(() => tracker.Current(candidates).SequenceEqual(new long[] { 1 }), 1000))
            throw new Exception("Additional player not detected");
        var latest = Playback.MatchTitles(new Dictionary<long, string> { { 2, "News" } }, new[] { "News" }, null);
        if (latest.Values.Union(tracker.Current(candidates)).Count() != 2)
            throw new Exception("Shared session lost a window");
        if (!SpinWait.SpinUntil(() => { tracker.Scan(candidates, handle => false); return !tracker.Current(candidates).Any(); }, 1000))
            throw new Exception("Paused player retained");
        Playback.Diagnostic = Console.WriteLine;
        int reports = 0;
        bool shared = args.Length > 1 && args[0] == "--shared";
        Action<string> report = line =>
        {
            var playing = line.Trim().Split(' ').Skip(1).ToArray();
            var matches = playing.SelectMany(item => item.Split(':')[2].Split(',')).Intersect(args).Count();
            var identified = playing.SelectMany(item => item.Split(':')[3].Split(',')).Intersect(args).Count();
            Console.WriteLine("Playing processes: {0}, matching GlazeWM windows: {1}, unique media matches: {2}",
                playing.Length, matches, identified);
            if (line.StartsWith("audio ")) Interlocked.Increment(ref reports);
        };
        var thread = new Thread(() =>
        {
            if (shared) Playback.WatchShared(uint.Parse(args[1]), report);
            else Playback.Watch(report);
        }) { IsBackground = true };
        thread.Start();
        Thread.Sleep(shared ? int.Parse(args[2]) : 4500);
        if (reports == 0) Environment.ExitCode = 1;
        Console.WriteLine("CPU time (ms): " + Process.GetCurrentProcess().TotalProcessorTime.TotalMilliseconds);
    }
}
