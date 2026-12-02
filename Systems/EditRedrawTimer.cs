using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace MedianGrassReplacement.Systems
{
    // TEST CANDIDATE ONLY: remove before a public release.
    // Measures how long committed paint takes to catch up after an edit.
    // A window opens when any stage reports work, and closes after 20 frames
    // with every stage idle (or after 10 s). One log line per window, at most
    // 25 per session. Main-thread counters only; no ECS access.
    internal static class EditRedrawTimer
    {
        private const int MaxLogs = 25, QuietFrames = 20;
        private const double TimeoutMs = 10000;
        private sealed class Stage
        {
            internal long Items; internal int Frames, Pending;
            internal double First = -1, Done = -1, Busiest, Total;
        }
        private static readonly Dictionary<string, Stage> stages = new Dictionary<string, Stage>();
        private static readonly SortedDictionary<string, double> counters = new SortedDictionary<string, double>();
        private static long start;
        private static int frame0, lastFrame, quiet, logs;
        private static bool active, busyThisFrame;

        private static double Now() => (Stopwatch.GetTimestamp() - start) * 1000d / Stopwatch.Frequency;

        // newWork: items handled in this update; pending: items still queued.
        internal static void Report(string stage, int newWork, int pending, long updateStart)
        {
            if (logs >= MaxLogs) return;
            int frame = UnityEngine.Time.frameCount;
            if (!active)
            {
                if (newWork <= 0) return;
                active = true; start = updateStart; frame0 = lastFrame = frame; quiet = 0;
                stages.Clear(); counters.Clear(); busyThisFrame = false;
            }
            if (frame != lastFrame) { Advance(frame); if (!active) return; }
            double t = Now();
            double cost = (Stopwatch.GetTimestamp() - updateStart) * 1000d / Stopwatch.Frequency;
            if (!stages.TryGetValue(stage, out var s)) stages[stage] = s = new Stage();
            if (newWork > 0 || pending > 0)
            {
                busyThisFrame = true;
                if (s.First < 0) s.First = t;
                s.Items += newWork; s.Frames++; s.Total += cost;
                if (cost > s.Busiest) s.Busiest = cost;
            }
            s.Pending = pending;
            if (pending == 0 && newWork > 0) s.Done = t;
            else if (pending > 0) s.Done = -1;
        }

        internal static void Count(string name, double add = 1)
        {
            if (!active) return;
            counters.TryGetValue(name, out var value); counters[name] = value + add;
        }

        internal static void Max(string name, double value)
        {
            if (!active) return;
            if (!counters.TryGetValue(name, out var old) || value > old) counters[name] = value;
        }

        private static void Advance(int frame)
        {
            quiet = busyThisFrame ? 0 : quiet + (frame - lastFrame);
            busyThisFrame = false; lastFrame = frame;
            bool timeout = Now() >= TimeoutMs;
            if (quiet < QuietFrames && !timeout) return;
            var line = new StringBuilder("Edit redraw timing #").Append(logs + 1)
                .Append(timeout ? " (timeout)" : "").Append(": frames=").Append(frame - frame0 - quiet);
            foreach (var pair in stages)
            {
                var s = pair.Value;
                if (s.Frames == 0) continue;
                line.Append("; ").Append(pair.Key).Append(" items=").Append(s.Items)
                    .Append(" start=").Append(Ms(s.First)).Append(" done=").Append(s.Done < 0 ? "pending(" + s.Pending + ")" : Ms(s.Done))
                    .Append(" frames=").Append(s.Frames).Append(" busiest=").Append(Ms(s.Busiest)).Append(" total=").Append(Ms(s.Total));
            }
            if (counters.Count > 0)
            {
                line.Append("; events");
                foreach (var pair in counters) line.Append(' ').Append(pair.Key).Append('=').Append(pair.Value.ToString("0.###", CultureInfo.InvariantCulture));
            }
            MedianGrassReplacement.Mod.Log.Info(line.ToString());
            logs++; active = false; stages.Clear(); counters.Clear();
        }

        private static string Ms(double value) => value.ToString("0.0", CultureInfo.InvariantCulture) + "ms";
    }
}
