using System;
using System.Reflection;
using HarmonyLib;

namespace AS2.ModApi
{
    /// <summary>Copies the game's end-of-ride totals into a <see cref="RideResult"/></summary>
    // Every member resolves by name through AccessTools and reads with FieldInfo.GetValue
    // No SetValue anywhere in this file, and no compile-time reference to ScorecardFinal, for the
    // same reason Patches.cs resolves by name: the patch ships a modified Assembly-CSharp, and a
    // member that moves should cost one null field and one warning, not the whole event
    //
    // Song.GetIdentifier() is deliberately not called. It looks like the obvious way to a stable
    // song key and it is a trap twice over:
    //   -it memoises into the song's own identifier field, so calling it writes to a game object
    //   -on a miss it computes an MD5 over the whole audio file, on the game thread, inside a
    //    Messenger broadcast with no exception handler
    // So this reads the identifier field as the game left it, and lets <see cref="SongInfo.Key"/>
    // use the last identifier seen for that path when the field is empty
    internal static class ScorecardReader
    {
        internal static SongKeyHistory SongKeys { get; set; }

        private static bool _resolved;
        private static bool _usable;

        private static FieldInfo _songJustScored;
        private static FieldInfo _songSeconds;
        private static FieldInfo _greysHit;
        private static FieldInfo _colorsHit;
        private static FieldInfo _numJumps;
        private static FieldInfo _totalTrickPoints;
        private static FieldInfo _scoreFinalizedByLua;

        /// <summary>
        /// Builds the result for the ride that just ended. `score` is the value the game passed to
        /// the SendingRideScore broadcast, which is authoritative; the rest is best-effort, and a
        /// counter the game did not report comes back as -1 rather than as a plausible 0.
        /// </summary>
        internal static RideResult Read(int score)
        {
            Resolve();
            if (!_usable) return new RideResult(default(SongInfo), score, -1, -1, -1, -1, 0f, false);

            return new RideResult(
                Describe(ReadValue(_songJustScored) as Song),
                score,
                ReadInt(_greysHit),
                ReadInt(_colorsHit),
                ReadInt(_numJumps),
                ReadInt(_totalTrickPoints),
                ReadFloat(_songSeconds),
                ReadBool(_scoreFinalizedByLua));
        }

        /// <summary>
        /// Copies one of the game's Song objects into our own struct. Field reads only -- every
        /// member used here is a public field on Song, so nothing in this method is a call into the
        /// game and nothing can write back.
        /// </summary>
        internal static SongInfo Describe(Song song)
        {
            if (song == null) return default(SongInfo);

            try
            {
                string path = song.Path;
                string artist = song.artist != null ? song.artist.Name : null;
                bool isYouTube = !Str.IsBlank(path)
                                 && path.StartsWith("youtube:", StringComparison.OrdinalIgnoreCase);

                string identifier = song.identifier;
                string rememberedKey = null;
                SongKeyHistory keys = SongKeys;
                if (keys != null && !isYouTube && !Str.IsBlank(path))
                {
                    try { rememberedKey = keys.Resolve(path, identifier); }
                    catch (Exception e)
                    {
                        ModApiPlugin.Log.LogWarning("Could not use song key history: " + e.Message);
                    }
                }

                return new SongInfo(song.Name, artist, path, identifier,
                                    song.DurationSeconds, isYouTube, rememberedKey);
            }
            catch (Exception e)
            {
                ModApiPlugin.Log.LogWarning("Could not read the current song: " + e.Message);
                return default(SongInfo);
            }
        }

        /// <summary>
        /// Looks the scorecard up once. ScorecardFinal is a static-only class, so there is no
        /// instance to find and no lifetime to track -- but it is also absent from the probe dump in
        /// docs/reference, so treat it as less certain than the types Patches.cs targets.
        /// </summary>
        private static void Resolve()
        {
            if (_resolved) return;
            _resolved = true;

            try
            {
                Type t = AccessTools.TypeByName("ScorecardFinal");
                if (t == null)
                {
                    ModApiPlugin.Log.LogWarning(
                        "ScorecardFinal not found in this build; RideScored will carry the score only.");
                    return;
                }

                Bind(t);
            }
            catch (Exception e)
            {
                ModApiPlugin.Log.LogWarning("Could not resolve ScorecardFinal: " + e.Message);
            }
        }

        /// <summary>Looks each field up on <paramref name="scorecard"/>, warning once for every one missing</summary>
        // #96. These used to be assigned without a look, and ReadValue turns a null FieldInfo into a
        // default without a word, so a renamed field cost its value and said nothing
        // songJustScored is the one that hurts: without it every RideResult.Song is empty, and a mod
        // that keys its records on Song.Key records no ride at all
        // songSeconds and scoreFinalizedByLua are next, because 0 and false read as real answers in a
        // way the int counters' -1 does not
        // Split from Resolve so the cold checks can hand it a stand-in with a field missing
        internal static void Bind(Type scorecard)
        {
            // ScorecardFinal.finalScore is deliberately not read. The score comes from the
            // SendingRideScore broadcast, which is authoritative, so Read() takes it as a
            // parameter and the field would only be a second, later answer to the same question.
            _songJustScored = Find(scorecard, "songJustScored",
                                   "RideResult.Song will be empty on every ride, so a mod that keys its records "
                                   + "on Song.Key will record none");
            _songSeconds = Find(scorecard, "songSeconds", "RideResult.SongSeconds will read 0");
            _greysHit = Find(scorecard, "greysHit", "RideResult.GreysHit will read -1");
            _colorsHit = Find(scorecard, "colorsHit", "RideResult.ColorsHit will read -1");
            _numJumps = Find(scorecard, "numJumps", "RideResult.NumJumps will read -1");
            _totalTrickPoints = Find(scorecard, "totalTrickPoints", "RideResult.TotalTrickPoints will read -1");
            _scoreFinalizedByLua = Find(scorecard, "scoreFinalizedByLua",
                                        "RideResult.ScoredByMode will read false, so a ride a mode scored itself "
                                        + "will look like an ordinary one");

            _usable = true;
        }

        /// <summary>One field of the scorecard, or null and a warning that says what reads in its place</summary>
        private static FieldInfo Find(Type scorecard, string name, string consequence)
        {
            FieldInfo field = AccessTools.Field(scorecard, name);
            if (field == null)
                ModApiPlugin.Log.LogWarning(scorecard.Name + "." + name + " not found in this build; " + consequence + ".");
            return field;
        }

        // ---- Reads ---------------------------------------------------------------------------
        //
        // GetValue only. A missing field is a null FieldInfo rather than a throw, because AccessTools
        // returns null for a name it cannot find, so each of these has to tolerate one.

        private static object ReadValue(FieldInfo field)
        {
            if (field == null) return null;
            try { return field.GetValue(null); }
            catch (Exception e)
            {
                ModApiPlugin.Log.LogWarning("Could not read ScorecardFinal." + field.Name + ": " + e.Message);
                return null;
            }
        }

        private static int ReadInt(FieldInfo field)
        {
            object v = ReadValue(field);
            if (v is int) return (int)v;
            if (v is float) return (int)(float)v;
            return -1;
        }

        private static float ReadFloat(FieldInfo field)
        {
            object v = ReadValue(field);
            if (v is float) return (float)v;
            if (v is int) return (int)v;
            return 0f;
        }

        private static bool ReadBool(FieldInfo field)
        {
            object v = ReadValue(field);
            return v is bool && (bool)v;
        }
    }
}
