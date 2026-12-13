using System;
using System.IO;
using static AS2.Tests.Check;

namespace AS2.ModApi.Tests
{
    /// <summary>A scorecard field the game renames costs that field and one warning, not silence</summary>
    // #96. ScorecardReader resolves the game's ScorecardFinal fields by name, so a patch update that
    // renames one cannot break RideScored. It assigned what it found without looking, though, and a
    // null field reads back as a default, so a rename cost the value and said nothing
    // songJustScored is the case that matters. Without it every RideResult.Song is empty, and
    // AS2-MusicFolders drops every ride from its play counts with nothing in LogOutput.log
    // The stand-ins are handed to ScorecardReader.Bind directly. None is called ScorecardFinal, so
    // nothing that resolves the real name by itself can find them
    internal static class ScorecardChecks
    {
        /// <summary>Every field ScorecardReader reads, in the shape the game declares them</summary>
        private static class WholeScorecard
        {
            internal static Song songJustScored;
            internal static float songSeconds;
            internal static int greysHit;
            internal static int colorsHit;
            internal static int numJumps;
            internal static int totalTrickPoints;
            internal static bool scoreFinalizedByLua;
        }

        /// <summary>The same, after a build renamed the one field that names the song</summary>
        private static class ScorecardWithoutTheSong
        {
            internal static float songSeconds;
            internal static int greysHit;
            internal static int colorsHit;
            internal static int numJumps;
            internal static int totalTrickPoints;
            internal static bool scoreFinalizedByLua;
        }

        /// <summary>A build that renamed all of them</summary>
        private static class EmptyScorecard { }

        private static readonly string[] Fields =
        {
            "songJustScored", "songSeconds", "greysHit", "colorsHit", "numJumps", "totalTrickPoints",
            "scoreFinalizedByLua"
        };

        internal static void Run()
        {
            AWholeScorecardReadsAndSaysNothing();
            AMissingSongFieldIsNamedAndCostsOnlyTheSong();
            EveryMissingFieldGetsItsOwnWarning();
            TheLastKnownKeySurvivesMissingAudioAndRestart();
            InvalidHistoryIsPreserved();
        }

        private static void AWholeScorecardReadsAndSaysNothing()
        {
            WholeScorecard.songJustScored = new Song { Name = "Song", Path = @"C:\Music\song.mp3", identifier = "md5" };
            WholeScorecard.songSeconds = 180f;
            WholeScorecard.numJumps = 3;
            WholeScorecard.scoreFinalizedByLua = true;

            ModApiPlugin.Log.Clear();
            ScorecardReader.Bind(typeof(WholeScorecard));
            False("issue #96: a scorecard with every field says nothing", ModApiPlugin.Log.Mentions("not found"));

            RideResult r = ScorecardReader.Read(500);
            Same("and the ride carries its song", r.Song.Key, "md5");
            True("and the counters, the length and the mode flag", r.NumJumps == 3 && r.SongSeconds == 180f && r.ScoredByMode);
        }

        private static void AMissingSongFieldIsNamedAndCostsOnlyTheSong()
        {
            ScorecardWithoutTheSong.numJumps = 4;

            ModApiPlugin.Log.Clear();
            ScorecardReader.Bind(typeof(ScorecardWithoutTheSong));

            True("issue #96: a missing songJustScored is named in a warning",
                 ModApiPlugin.Log.Mentions("songJustScored not found"));
            True("issue #96: which says what reads in its place", ModApiPlugin.Log.Mentions("RideResult.Song will be empty"));
            True("issue #96: and it is the only warning", ModApiPlugin.Log.Warnings.Count == 1);

            RideResult r = ScorecardReader.Read(500);
            Null("the ride then carries no song key", r.Song.Key);
            True("but every other field still reads", r.NumJumps == 4 && r.Score == 500);
        }

        private static void TheLastKnownKeySurvivesMissingAudioAndRestart()
        {
            const string path = @"E:\Music\song.mp3";
            string historyFile = Path.Combine(Path.GetTempPath(), "as2-song-history-" + Guid.NewGuid() + ".tsv");
            SongKeyHistory original = ScorecardReader.SongKeys;
            try
            {
                ScorecardReader.SongKeys = new SongKeyHistory(() => historyFile);
                var song = new Song { Path = path };
                Same("issue #90: an unseen path has a usable fallback", ScorecardReader.Describe(song).Key, path);

                song.identifier = "first";
                Same("issue #90: the game identifier takes precedence", ScorecardReader.Describe(song).Key, "first");
                song.identifier = null;
                SongInfo missing = ScorecardReader.Describe(song);
                Same("issue #90: a missing file keeps its known key in this session", missing.Key, "first");
                Null("issue #90: Identifier still reports what the game supplied", missing.Identifier);

                ScorecardReader.SongKeys = new SongKeyHistory(() => historyFile);
                Same("issue #90: a missing file keeps its key across a restart", ScorecardReader.Describe(song).Key, "first");

                song.identifier = "replacement";
                Same("issue #90: a replacement song at the same path gets its own key",
                     ScorecardReader.Describe(song).Key, "replacement");
                ScorecardReader.SongKeys = new SongKeyHistory(() => historyFile);
                Same("issue #90: the replacement identifier survives a restart",
                     ScorecardReader.Describe(new Song { Path = path }).Key, "replacement");
                var video = new Song { Path = "youtube:abc", identifier = "stream-id" };
                Same("issue #90: a stream's own identifier still works", ScorecardReader.Describe(video).Key, "stream-id");
                video.identifier = null;
                Same("issue #90: streams use the existing pseudo-path fallback", ScorecardReader.Describe(video).Key, video.Path);
                Null("an empty song still has no key", default(SongInfo).Key);
            }
            finally
            {
                ScorecardReader.SongKeys = original;
                File.Delete(historyFile);
                File.Delete(historyFile + ".prev");
                File.Delete(historyFile + ".tmp");
            }
        }

        private static void InvalidHistoryIsPreserved()
        {
            string historyFile = Path.GetTempFileName();
            try
            {
                File.WriteAllText(historyFile, "unrecognized history");
                var history = new SongKeyHistory(() => historyFile);
                history.Resolve("track.mp3", "session-key");
                Same("issue #90: session history still works if the disk history cannot be parsed",
                     history.Resolve("track.mp3", null), "session-key");
                Same("issue #90: recording a song does not overwrite unreadable history",
                     File.ReadAllText(historyFile), "unrecognized history");
            }
            finally { File.Delete(historyFile); }
        }

        private static void EveryMissingFieldGetsItsOwnWarning()
        {
            ModApiPlugin.Log.Clear();
            ScorecardReader.Bind(typeof(EmptyScorecard));

            foreach (string field in Fields)
                True("issue #96: a missing " + field + " is named in a warning of its own",
                     ModApiPlugin.Log.Mentions(field + " not found"));

            True("issue #96: one warning each, " + ModApiPlugin.Log.Warnings.Count + " in all",
                 ModApiPlugin.Log.Warnings.Count == Fields.Length);

            RideResult r = ScorecardReader.Read(500);
            True("and the ride still carries its score, with every counter at -1",
                 r.Score == 500 && r.GreysHit == -1 && r.ColorsHit == -1 && r.NumJumps == -1 && r.TotalTrickPoints == -1);

            // Left bound to a whole scorecard, so nothing run after this inherits a broken one.
            ScorecardReader.Bind(typeof(WholeScorecard));
        }
    }
}
