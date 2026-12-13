using System;
using UnityEngine;
using static AS2.Tests.Check;

namespace AS2.ModApi.Tests
{
    /// <summary>One broken handler on a busy event costs a few log lines, not one per raise</summary>
    // #94. Every subscriber is caught on its own, and the catch used to log the full exception on
    // every raise. TrafficCollected fires once per block, so a mod with an NRE in that handler wrote
    // thousands of stack traces a song, each formatted on the game thread inside the game's own
    // broadcast
    // Each check subscribes a handler of its own, because SubscriberFaults keeps its counts for the
    // session and a handler shared between checks would start the second one part-way through
    internal static class FaultChecks
    {
        private static readonly Vector3 Somewhere = new Vector3(1f, 2f, 3f);

        internal static void Run()
        {
            ABrokenHandlerLogsItsTraceOnce();
            TwoBrokenHandlersAreReportedApart();
            OneHandlerOnTwoEventsIsReportedForEach();
            AS2EventsCountsRepeatsToo();
        }

        private static void ABrokenHandlerLogsItsTraceOnce()
        {
            int healthyCalls = 0;
            Action<int, int, Vector3> broken = delegate { throw new NullReferenceException("a mod's own bug"); };
            Action<int, int, Vector3> healthy = delegate { healthyCalls++; };

            AS2GameEvents.TrafficCollected += broken;
            AS2GameEvents.TrafficCollected += healthy;
            ModApiPlugin.Log.Clear();

            try
            {
                for (int i = 0; i < 1000; i++) AS2GameEvents.RaiseTrafficCollected(1, 2, Somewhere);
            }
            finally
            {
                AS2GameEvents.TrafficCollected -= broken;
                AS2GameEvents.TrafficCollected -= healthy;
            }

            int traces = Count("a mod's own bug");
            int lines = ModApiPlugin.Log.Warnings.Count;

            True("issue #94: a handler that throws on every one of 1000 raises logs its trace once, got " + traces,
                 traces == 1);
            True("issue #94: and four lines in all -- the trace, then the count at 10, 100 and 1000 -- got " + lines,
                 lines == 4);
            True("issue #94: the last of which says how many", ModApiPlugin.Log.Mentions("has now thrown 1000 times"));
            True("issue #94: and the first line names the handler that threw",
                 ModApiPlugin.Log.Mentions("subscriber to TrafficCollected (AS2.ModApi.Tests.FaultChecks"));
            True("the handler beside it still ran every time, " + healthyCalls + " of 1000", healthyCalls == 1000);
        }

        private static void TwoBrokenHandlersAreReportedApart()
        {
            Action<float> first = delegate { throw new InvalidOperationException("first mod"); };
            Action<float> second = delegate { throw new InvalidOperationException("second mod"); };

            AS2GameEvents.ScoreUpdated += first;
            AS2GameEvents.ScoreUpdated += second;
            ModApiPlugin.Log.Clear();

            try
            {
                for (int i = 0; i < 5; i++) AS2GameEvents.RaiseScoreUpdated(i);
            }
            finally
            {
                AS2GameEvents.ScoreUpdated -= first;
                AS2GameEvents.ScoreUpdated -= second;
            }

            True("issue #94: one broken handler does not silence another on the same event",
                 Count("first mod") == 1 && Count("second mod") == 1);
        }

        private static void OneHandlerOnTwoEventsIsReportedForEach()
        {
            Action<float> broken = Throw;

            AS2GameEvents.ScoreUpdated += broken;
            AS2GameEvents.PlayerJumped += broken;
            ModApiPlugin.Log.Clear();

            try
            {
                for (int i = 0; i < 5; i++)
                {
                    AS2GameEvents.RaiseScoreUpdated(i);
                    AS2GameEvents.RaisePlayerJumped(i);
                }
            }
            finally
            {
                AS2GameEvents.ScoreUpdated -= broken;
                AS2GameEvents.PlayerJumped -= broken;
            }

            True("issue #94: one handler on two events logs one trace for each, got " + Count("shared handler"),
                 Count("shared handler") == 2);
        }

        private static void Throw(float value) { throw new InvalidOperationException("shared handler"); }

        /// <summary>The menu events go through the same reporter, though they fire far less often</summary>
        private static void AS2EventsCountsRepeatsToo()
        {
            Action<bool> broken = delegate { throw new InvalidOperationException("settings handler"); };

            AS2Events.SettingsDialogToggled += broken;
            ModApiPlugin.Log.Clear();

            try
            {
                for (int i = 0; i < 12; i++) AS2Events.RaiseSettingsDialog(i % 2 == 0);
            }
            finally
            {
                AS2Events.SettingsDialogToggled -= broken;
            }

            True("issue #94: an AS2Events handler that throws 12 times logs its trace once, got "
                 + Count("settings handler"), Count("settings handler") == 1);
            True("issue #94: and its count at 10", ModApiPlugin.Log.Mentions("has now thrown 10 times"));
        }

        /// <summary>How many log lines so far contain the fragment</summary>
        private static int Count(string fragment)
        {
            int n = 0;
            foreach (string line in ModApiPlugin.Log.Warnings)
                if (line.IndexOf(fragment, StringComparison.Ordinal) >= 0) n++;
            return n;
        }
    }
}
