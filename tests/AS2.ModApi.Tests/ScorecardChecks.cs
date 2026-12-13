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
            AKeyChangesWhileTheFileIsMissing();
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

        // ---- SongInfo.Key, issue #90 -------------------------------------------------------------
        //
        // Key used to be documented as stable, with the fallback to Path letting a song whose file
        // has gone missing "group with itself". It does not: the game leaves the identifier null for
        // a file that is not there, so the same song is keyed one way while its file is present and
        // another while it is not. This pins the behaviour the corrected doc describes, so a change
        // to it is a decision rather than an accident.

        private static void AKeyChangesWhileTheFileIsMissing()
        {
            const string Where = @"E:\Music\song.mp3";

            SongInfo present = ScorecardReader.Describe(new Song { Name = "Song", Path = Where, identifier = "d41d8cd9" });
            SongInfo missing = ScorecardReader.Describe(new Song { Name = "Song", Path = Where, identifier = null });

            Same("issue #90: a song whose file is there is keyed by its identifier", present.Key, "d41d8cd9");
            Same("issue #90: the same song with its file missing is keyed by its path", missing.Key, Where);
            Null("and a song the framework knows nothing about has no key", default(SongInfo).Key);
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
