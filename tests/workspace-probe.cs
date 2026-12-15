using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;

// Compile alongside the shortcut sources with /main:WorkspaceProbe. Read-only.
internal static class WorkspaceProbe
{
    public static void Main() { CycleWindows.Probe(); }
}

internal static partial class CycleWindows
{
    public static void Probe()
    {
        if (ShortcutSlot(9) != -1 || ShortcutSlot(0xC0) != 0 || ShortcutSlot('0') != 10 ||
            ShortcutSlot('A') != null || ShortcutSlot(0x60) != null ||
            Enumerable.Range(1, 9).Any(n => ShortcutSlot('0' + n) != n))
            throw new Exception("Incorrect workspace key mapping");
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
