using System;
using System.Collections.Generic;
using System.Reflection;

namespace AS2.ModApi
{
    /// <summary>Reports a subscriber that threw, without letting one broken handler flood the log</summary>
    // #94. AS2Events and AS2GameEvents catch every handler on its own, which is right, and the catch
    // used to log the whole exception every time. TrafficCollected and TrafficMissed fire once per
    // block, ScoreUpdated and PlayerJumped all ride long, so one mod with an NRE in one handler
    // wrote thousands of stack traces a song. Each one is formatted and written on the game thread,
    // inside the game's own broadcast, which the player sees as hitches and blames on the game, and
    // the log grows until the first trace -- the useful one -- is buried
    // So the first throw from each handler on each event is logged in full, and after that only
    // the count is, at 10, 100, 1000 and so on. A handler that recovers stops showing up, and one
    // that never does still says so, in a handful of lines rather than one per block
    // Keyed on the event and the handler's method, not on the delegate: two instances of one
    // plugin type have one bug between them, and a fresh delegate per subscription is ordinary
    // No game type and no Unity type, so the cold checks cover it
    internal static class SubscriberFaults
    {
        private static readonly object Gate = new object();

        /// <summary>How many times each handler has thrown, by event and method</summary>
        // Never trimmed. An entry is one handler that threw at least once, and there are only so
        // many of those in a session
        private static readonly Dictionary<string, int> Counts = new Dictionary<string, int>(StringComparer.Ordinal);

        /// <summary>Records one throw from <paramref name="handler"/> while it handled <paramref name="eventName"/></summary>
        // Never throws. It runs inside a catch on the game thread, and a reporter that can fail there
        // is the one thing worse than the flood it exists to stop
        internal static void Report(string eventName, Delegate handler, Exception e)
        {
            try
            {
                MethodInfo method = handler == null ? null : handler.Method;
                string who = Describe(method);

                // The metadata token keeps two overloads of one name apart without lengthening the line
                string key = eventName + "|" + who + "|" + (method == null ? 0 : method.MetadataToken);

                int count;
                lock (Gate)
                {
                    Counts.TryGetValue(key, out count);
                    count++;
                    Counts[key] = count;
                }

                if (count == 1)
                {
                    ModApiPlugin.Log.LogError(
                        "A subscriber to " + eventName + " (" + who + ") threw: " + e
                        + Environment.NewLine + "Later throws from it are counted rather than logged, and the "
                        + "count is logged at 10, 100, 1000 and so on.");
                }
                else if (IsPowerOfTen(count))
                {
                    ModApiPlugin.Log.LogError(
                        "A subscriber to " + eventName + " (" + who + ") has now thrown " + count
                        + " times. The first exception is logged above.");
                }
            }
            catch { /* the handler's exception is already caught; losing its log line costs nothing more */ }
        }

        /// <summary>The handler as a reader can find it: the declaring type and the method</summary>
        // A lambda reads as Plugin+&lt;&gt;c.&lt;Awake&gt;b__0_0, which still names the plugin type
        private static string Describe(MethodInfo method)
        {
            if (method == null) return "an unknown handler";

            Type type = method.DeclaringType;
            return (type == null ? "" : type.FullName + ".") + method.Name;
        }

        private static bool IsPowerOfTen(int n)
        {
            if (n < 10) return false;
            while (n % 10 == 0) n /= 10;
            return n == 1;
        }
    }
}
