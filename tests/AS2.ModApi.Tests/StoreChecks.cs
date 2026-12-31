using System;
using System.IO;
using static AS2.Tests.Check;

namespace AS2.ModApi.Tests
{
    /// <summary>Cold checks for <see cref="AS2Store"/></summary>
    // A player's saved data, and every failure mode here loses it quietly
    // The checks that matter assert what happens when something goes wrong:
    //   -a write that fails leaves the old file intact
    //   -an unreadable file is kept, not overwritten
    internal static class StoreChecks
    {
        private static string _dir;

        internal static void Run()
        {
            _dir = Path.Combine(Path.GetTempPath(), "as2-store-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(_dir);

            try
            {
                ReadIsNullWhenThereIsNoFile();
                WriteThenReadRoundTrips();
                WriteOverExistingKeepsTheContent();
                WriteLeavesNoTempBehind();
                WriteCreatesAMissingDirectory();
                TheFallbackSwapRunsWhenReplaceCannot();
                AFailedFallbackSwapKeepsTheOldContents();
                QuarantineMovesRatherThanDeletes();
                QuarantineIsNullWhenThereIsNothingToMove();
                QuarantineKeepsOnlyTheMostRecentFew();
                TryReadTellsAbsentFromUnreadable();
                AFileHeldOpenIsUnreadableNotAbsent();
                ACutOffSwapIsPutBackOnRead();
                ASaveAfterACutOffSwapKeepsTheOldDataAsPrevious();
                AStaleBackupIsSetAsideNotDeleted();
                ABackupThatCannotBePutBackIsUnreadableNotAbsent();
                APreviousCopyAloneIsLeftAlone();
                ASupersededBackupDoesNotUndoAReset();
                ASupersededBackupDoesNotUndoQuarantine();
                AReplaceThatStopsHalfwayIsFinished();
                AReplaceThatCannotBeFinishedPutsTheOldDataBack();
                AReplaceThatCannotBeUndoneKeepsBothCopies();
            }
            finally
            {
                try { Directory.Delete(_dir, true); } catch { /* a temp folder left behind is not a failure */ }
            }
        }

        private static string Path_(string name) { return Path.Combine(_dir, name); }

        private static void ReadIsNullWhenThereIsNoFile()
        {
            Null("Read returns null for a file that is not there", AS2Store.Read(Path_("absent.json")));
            Null("Read returns null for a blank path", AS2Store.Read(""));
        }

        private static void WriteThenReadRoundTrips()
        {
            string p = Path_("round-trip.json");
            True("WriteAtomic reports success", AS2Store.WriteAtomic(p, "{\"a\":1}"));
            Same("the contents survive the swap", AS2Store.Read(p), "{\"a\":1}");
        }

        /// <summary>
        /// The case the atomic swap exists for. A second write must end with the new contents in
        /// place and nothing half-written, which is what File.Replace buys over open-and-truncate.
        /// </summary>
        private static void WriteOverExistingKeepsTheContent()
        {
            string p = Path_("overwrite.json");
            AS2Store.WriteAtomic(p, "first");
            True("the second write succeeds", AS2Store.WriteAtomic(p, "second"));
            Same("the second write is what is on disk", AS2Store.Read(p), "second");
        }

        /// <summary>
        /// A stray .tmp is not cosmetic. It is the same size as the real file, it sits in a folder
        /// the player is told to back up, and a later reader that globs the folder will find it.
        /// </summary>
        private static void WriteLeavesNoTempBehind()
        {
            string p = Path_("tidy.json");
            AS2Store.WriteAtomic(p, "one");
            AS2Store.WriteAtomic(p, "two");
            False("no .tmp is left after a write", File.Exists(p + ".tmp"));
        }

        private static void WriteCreatesAMissingDirectory()
        {
            string p = Path.Combine(_dir, Path.Combine("nested", "deep.json"));
            True("WriteAtomic creates the folder it needs", AS2Store.WriteAtomic(p, "x"));
            Same("and the file is readable afterwards", AS2Store.Read(p), "x");
        }

        // ---- Regression: issue #32 -------------------------------------------------------------

        /// <summary>The fallback swap doing its job: File.Replace cannot run, the write still lands</summary>
        // Occupying .prev with a directory is what makes File.Replace fail here
        // A stand-in for the cross-volume and network-share cases the fallback really exists for,
        // which no test can arrange on one machine
        // It is also the honest shape of the hazard: an unwritable .prev is one of the things that
        // makes File.Replace fail in the field
        // The first fix for #32 moved the old file aside to .prev, the name already established as
        // unavailable, so the fallback failed for the same reason the primary path had
        // Hence .bak, and hence this check, which fails against that first fix
        // The technique comes from PR #34, which reached the same fix independently
        private static void TheFallbackSwapRunsWhenReplaceCannot()
        {
            string p = Path_("no-replace.json");
            AS2Store.WriteAtomic(p, "first");

            string previous = p + ".prev";
            try { if (File.Exists(previous)) File.Delete(previous); } catch { }
            Directory.CreateDirectory(previous);

            try
            {
                ModApiPlugin.Log.Clear();
                True("WriteAtomic still succeeds when File.Replace cannot run",
                     AS2Store.WriteAtomic(p, "second"));
                True("and it really did take the fallback", ModApiPlugin.Log.Mentions("falling back to a rename"));
                Same("the new contents are what is on disk", AS2Store.Read(p), "second");
                False("the fallback leaves no .bak behind", File.Exists(p + ".bak"));
                False("the fallback leaves no .tmp behind", File.Exists(p + ".tmp"));
            }
            finally
            {
                try { Directory.Delete(previous, true); } catch { /* the fixture's own leftover */ }
            }
        }

        /// <summary>The fallback swap failing in the middle, with the player's data on the line</summary>
        // The fallback used to delete the old file, then rename the new one over it
        // A failure between those two steps left nothing: the old file was gone, and the caller's
        // cleanup deleted the temp file holding the new contents
        // WriteAtomic reported an ordinary failed write, so the log said nothing about the loss
        // The fixture holds the temp file open, sharing read and write but not delete
        // Enough to make File.Replace fail, since it needs delete access on the file it moves in,
        // and then to make the fallback's own rename of that file fail too
        // Nothing holds the real file, so the step before it succeeds and the write gets halfway
        private static void AFailedFallbackSwapKeepsTheOldContents()
        {
            string p = Path_("mid-swap.json");
            AS2Store.WriteAtomic(p, "the player's data");

            string temp = p + ".tmp";
            File.WriteAllText(temp, "");

            bool wrote;
            ModApiPlugin.Log.Clear();
            using (new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                wrote = AS2Store.WriteAtomic(p, "the replacement");
            }

            if (ModApiPlugin.Log.Mentions("falling back to a rename"))
            {
                False("a write that could not finish reports failure", wrote);
                True("the old file is still in its own name", File.Exists(p));
                Same("and it still holds every byte the player had", AS2Store.Read(p), "the player's data");
            }
            else
            {
                Skip("The mid-swap failure did not reproduce: File.Replace got past a temp file held "
                   + "open without delete sharing, so the fallback never ran on this machine.");
            }

            try { File.Delete(temp); } catch { /* the fixture's own leftover, not the code's */ }
        }

        /// <summary>
        /// The whole point of Quarantine: a file that could not be parsed is still the player's, and
        /// deleting it to start clean is the behaviour this exists to prevent.
        /// </summary>
        private static void QuarantineMovesRatherThanDeletes()
        {
            string p = Path_("corrupt.json");
            File.WriteAllText(p, "{ this is not json");

            string moved = AS2Store.Quarantine(p);

            True("Quarantine reports where it put the file", !string.IsNullOrEmpty(moved));
            False("the original is gone from its own name", File.Exists(p));
            if (!string.IsNullOrEmpty(moved))
            {
                True("the quarantined copy exists", File.Exists(moved));
                Same("and it still holds every byte", File.ReadAllText(moved), "{ this is not json");
                True("the quarantined copy is named .bad", moved.EndsWith(".bad", StringComparison.Ordinal));
            }
        }

        private static void QuarantineIsNullWhenThereIsNothingToMove()
        {
            Null("Quarantine returns null when the file is not there", AS2Store.Quarantine(Path_("never-existed.json")));
        }

        // ---- Regression: issue #92 -------------------------------------------------------------
        //
        // Read answers null for "no file" and for "a file that would not open", and a mod that saves
        // what it read loses the player's data when it takes the second for the first. TryRead says
        // which. AS2-MusicFolders lost its play counts that way (AS2-MusicFolders#76).

        private static void TryReadTellsAbsentFromUnreadable()
        {
            string contents;

            True("issue #92: TryRead answers for a file that is not there",
                 AS2Store.TryRead(Path_("try-absent.json"), out contents));
            Null("issue #92: and the answer is no contents", contents);

            string p = Path_("try-present.json");
            AS2Store.WriteAtomic(p, "kept");
            True("issue #92: TryRead answers for a file that is there", AS2Store.TryRead(p, out contents));
            Same("issue #92: with what it holds", contents, "kept");

            False("issue #92: TryRead does not vouch for a blank path", AS2Store.TryRead("", out contents));

            // File.Exists answers false here, which is how a test for presence ahead of the read
            // would call it absent. The read itself is refused, so TryRead says it could not read.
            string folder = Path_("try-a-folder.json");
            Directory.CreateDirectory(folder);
            ModApiPlugin.Log.Clear();
            False("issue #92: a folder where the file should be is unreadable, not absent",
                  AS2Store.TryRead(folder, out contents));
            True("issue #92: and the failure is logged", ModApiPlugin.Log.Mentions("Could not read"));
        }

        /// <summary>The case the issue names: something else has the file open</summary>
        // An AV scanner or a backup tool holds the file with no sharing, and the read is refused
        // Windows enforces the share mode on the open. Mono on Linux does not, so there the read
        // goes through and the check has nothing to show
        private static void AFileHeldOpenIsUnreadableNotAbsent()
        {
            string p = Path_("try-held.json");
            AS2Store.WriteAtomic(p, "the player's data");

            bool answered;
            string contents;
            using (new FileStream(p, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                answered = AS2Store.TryRead(p, out contents);
            }

            if (answered && contents != null)
            {
                Skip("A file held open with FileShare.None was still readable here, so the unreadable "
                   + "answer could not be shown. Windows refuses that read, and CI runs there.");
                return;
            }

            False("issue #92: a file held open by something else is reported as unreadable, not absent", answered);
            Null("issue #92: Read still answers null for it, as it always did", ReadWhileHeld(p));
        }

        private static string ReadWhileHeld(string p)
        {
            using (new FileStream(p, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                return AS2Store.Read(p);
        }

        // ---- Regression: issue #91 -------------------------------------------------------------
        //
        // The fallback swap moves the real file to .bak and then moves .tmp into its name. A process
        // that dies between the two leaves no real file, the old data in .bak and the new in .tmp.
        // Read answered "no file", so the mod started empty, and the next fallback write deleted the
        // .bak as a leftover. Nothing here can kill a process between two renames, so the checks build
        // the state a death leaves and go from there.

        /// <summary>The files a process that died inside RenameIntoPlace leaves behind</summary>
        private static void LeaveACutOffSwap(string p, string saved, string cutOff)
        {
            AS2Store.WriteAtomic(p, saved);
            File.Move(p, p + ".bak");
            File.WriteAllText(p + ".tmp", cutOff);
        }

        /// <summary>Runs <paramref name="body"/> with File.Replace unable to run, so every write takes the fallback</summary>
        // A folder where .prev should be, as TheFallbackSwapRunsWhenReplaceCannot explains
        private static void WithReplaceBlocked(string p, Action body)
        {
            string previous = p + ".prev";
            try { if (File.Exists(previous)) File.Delete(previous); } catch { }
            Directory.CreateDirectory(previous);

            try { body(); }
            finally
            {
                try { Directory.Delete(previous, true); } catch { /* the fixture's own leftover */ }
            }
        }

        private static void ACutOffSwapIsPutBackOnRead()
        {
            string p = Path_("cut-off.json");
            LeaveACutOffSwap(p, "the player's data", "the save that was cut off");

            ModApiPlugin.Log.Clear();
            Same("issue #91: Read finds the player's data in the .bak a cut-off save left",
                 AS2Store.Read(p), "the player's data");
            True("issue #91: and puts it back under its own name", File.Exists(p) && !File.Exists(p + ".bak"));
            True("issue #91: and says so", ModApiPlugin.Log.Mentions("Restored"));

            // The issue's own sequence: two fallback writes after the recovery. The first used to
            // leave the .bak beside a fresh file, and the second deleted it.
            WithReplaceBlocked(p, delegate
            {
                ModApiPlugin.Log.Clear();
                True("issue #91: a fallback write after the recovery succeeds",
                     AS2Store.WriteAtomic(p, "the player's data, saved again"));
                True("issue #91: a second one does too", AS2Store.WriteAtomic(p, "and once more"));
                True("issue #91: and both really took the fallback", ModApiPlugin.Log.Mentions("falling back to a rename"));
            });
            Same("issue #91: so the file holds the last save", AS2Store.Read(p), "and once more");
        }

        /// <summary>A mod that saves before it reads, straight after the crash</summary>
        private static void ASaveAfterACutOffSwapKeepsTheOldDataAsPrevious()
        {
            string p = Path_("cut-off-then-saved.json");
            LeaveACutOffSwap(p, "the player's data", "the save that was cut off");

            True("issue #91: a write straight after a cut-off save succeeds", AS2Store.WriteAtomic(p, "a fresh start"));
            False("issue #91: and leaves no .bak for a later fallback to find", File.Exists(p + ".bak"));
            True("issue #91: because the old data was put back first and became the .prev",
                 File.Exists(p + ".prev") && File.ReadAllText(p + ".prev") == "the player's data");
        }

        /// <summary>A .bak beside a real file, which the fallback used to delete</summary>
        private static void AStaleBackupIsSetAsideNotDeleted()
        {
            string p = Path_("stale-bak.json");
            AS2Store.WriteAtomic(p, "current");
            File.WriteAllText(p + ".bak", "an older copy nobody else has");

            WithReplaceBlocked(p, delegate
            {
                ModApiPlugin.Log.Clear();
                True("issue #91: a fallback write over a stale .bak succeeds", AS2Store.WriteAtomic(p, "next"));
                True("issue #91: and says it kept the .bak", ModApiPlugin.Log.Mentions("left over from an earlier save"));
            });

            bool kept = false;
            foreach (string f in Directory.GetFiles(_dir, "stale-bak.json.*.bad"))
                if (File.ReadAllText(f) == "an older copy nobody else has") kept = true;

            True("issue #91: the stale .bak is kept as a .bad copy rather than deleted", kept);
            Same("issue #91: and the write still landed", AS2Store.Read(p), "next");
        }

        /// <summary>A .bak that cannot be put back is data the store cannot read, not an absent file</summary>
        // Windows refuses to move a file another handle holds without delete sharing. Mono on Linux
        // does not, so there the recovery succeeds and the check has nothing to show
        private static void ABackupThatCannotBePutBackIsUnreadableNotAbsent()
        {
            string p = Path_("cut-off-held.json");
            LeaveACutOffSwap(p, "the player's data", "the save that was cut off");

            bool answered;
            string contents;
            ModApiPlugin.Log.Clear();
            using (new FileStream(p + ".bak", FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                answered = AS2Store.TryRead(p, out contents);
                if (!answered)
                    False("a write cannot proceed while recovery is blocked", AS2Store.WriteAtomic(p, "next"));
            }

            if (answered && contents == "the player's data")
            {
                Skip("A .bak held open was still moved here, so the failed recovery could not be shown. "
                   + "Windows refuses that move, and CI runs there.");
                return;
            }

            False("issue #91: a .bak that cannot be put back makes the read unreadable, not absent", answered);
            True("issue #91: and the log says where the data is", ModApiPlugin.Log.Mentions("Rename it to cut-off-held.json"));
            Same("issue #91: which is still there", File.ReadAllText(p + ".bak"), "the player's data");
            True("issue #100: a blocked write preserves the temporary file needed to retry recovery",
                 File.Exists(p + ".tmp"));
        }

        /// <summary>A .prev with no real file is what a player deleting the file to reset a mod leaves</summary>
        private static void APreviousCopyAloneIsLeftAlone()
        {
            string p = Path_("reset-by-hand.json");
            AS2Store.WriteAtomic(p, "first");
            AS2Store.WriteAtomic(p, "second");
            File.Delete(p);

            string contents;
            True("a file the player deleted is absent, even with a .prev beside it", AS2Store.TryRead(p, out contents));
            Null("so the mod starts empty, as the player asked", contents);
            True("and the .prev is left where it was", File.Exists(p + ".prev"));
        }

        private static void LeaveASupersededBackup(string path)
        {
            AS2Store.WriteAtomic(path, "older");
            WithReplaceBlocked(path, delegate
            {
                ModApiPlugin.Log.Clear();
                True("issue #100: the fallback installs the newer file", AS2Store.WriteAtomic(path, "newer"));
                True("issue #100: the write used the fallback", ModApiPlugin.Log.Mentions("falling back to a rename"));
            });

            // Reproduce the state if the fallback cannot rename or delete its superseded copy.
            File.WriteAllText(path + ".bak", "older");
            False("issue #100: a completed swap consumed the temporary file", File.Exists(path + ".tmp"));
        }

        private static void ASupersededBackupDoesNotUndoAReset()
        {
            string path = Path_("reset-with-superseded-backup.json");
            LeaveASupersededBackup(path);
            File.Delete(path);

            ModApiPlugin.Log.Clear();
            string contents;
            True("issue #100: a player reset leaves the live file absent", AS2Store.TryRead(path, out contents));
            Null("issue #100: reading after a reset does not restore the older copy", contents);
            False("issue #100: the reset is not reported as recovery", ModApiPlugin.Log.Mentions("Restored"));
            True("issue #100: the first save after a reset succeeds", AS2Store.WriteAtomic(path, "fresh"));
            Same("issue #100: the fresh save is readable", AS2Store.Read(path), "fresh");
            False("issue #100: the older copy never became the previous live file", File.Exists(path + ".prev"));
        }

        private static void ASupersededBackupDoesNotUndoQuarantine()
        {
            string path = Path_("quarantine-with-superseded-backup.json");
            LeaveASupersededBackup(path);
            string quarantined = AS2Store.Quarantine(path);

            True("issue #100: quarantine keeps the latest copy", quarantined != null && File.ReadAllText(quarantined) == "newer");
            Null("issue #100: a read after quarantine remains empty", AS2Store.Read(path));
            True("issue #100: the superseded copy stays available for manual recovery", File.Exists(path + ".bak"));
        }

        // ---- Regression: issue #108 ------------------------------------------------------------
        //
        // File.Replace can fail with the old file already moved to .prev and the new one still in
        // .tmp. The fallback took the real file to be in place, and both copies were lost.

        /// <summary>Runs <paramref name="body"/> with a swap that moves the old file to .prev, then fails</summary>
        private static void WithReplaceStoppingHalfway(Action<string, string> alsoDo, Action body)
        {
            Action<string, string, string> real = AS2Store.ReplaceFile;
            AS2Store.ReplaceFile = delegate (string temp, string path, string backup)
            {
                if (File.Exists(backup)) File.Delete(backup);
                File.Move(path, backup);
                if (alsoDo != null) alsoDo(temp, path);
                throw new IOException("Simulated Win32 error 1177");
            };

            try { body(); }
            finally { AS2Store.ReplaceFile = real; }
        }

        private static void AReplaceThatStopsHalfwayIsFinished()
        {
            string p = Path_("half-replaced.json");
            AS2Store.WriteAtomic(p, "old");

            WithReplaceStoppingHalfway(null, delegate
            {
                True("issue #108: a replace that stopped halfway is finished", AS2Store.WriteAtomic(p, "new"));
            });

            Same("issue #108: the new contents are in place", AS2Store.Read(p), "new");
            Same("issue #108: the old contents are the .prev", File.ReadAllText(p + ".prev"), "old");
            False("issue #108: and no .tmp is left", File.Exists(p + ".tmp"));
        }

        /// <summary>The last rename fails too, here because the .tmp has gone</summary>
        private static void AReplaceThatCannotBeFinishedPutsTheOldDataBack()
        {
            string p = Path_("half-replaced-no-temp.json");
            AS2Store.WriteAtomic(p, "old");

            WithReplaceStoppingHalfway(delegate (string temp, string path) { File.Delete(temp); }, delegate
            {
                False("issue #108: a replace that cannot be finished reports failure", AS2Store.WriteAtomic(p, "new"));
            });

            string contents;
            True("issue #108: and the file is still readable", AS2Store.TryRead(p, out contents));
            Same("issue #108: with the old contents", contents, "old");
        }

        /// <summary>Neither rename can run, here because a folder has taken the name</summary>
        private static void AReplaceThatCannotBeUndoneKeepsBothCopies()
        {
            string p = Path_("half-replaced-blocked.json");
            AS2Store.WriteAtomic(p, "old");

            ModApiPlugin.Log.Clear();
            WithReplaceStoppingHalfway(delegate (string temp, string path) { Directory.CreateDirectory(path); }, delegate
            {
                False("issue #108: a replace that cannot be undone reports failure", AS2Store.WriteAtomic(p, "new"));
            });

            Same("issue #108: the old contents are kept in .prev", File.ReadAllText(p + ".prev"), "old");
            True("issue #108: the new contents are kept in .tmp",
                 File.Exists(p + ".tmp") && File.ReadAllText(p + ".tmp") == "new");
            True("issue #108: the log names the old copy", ModApiPlugin.Log.Mentions(p + ".prev"));
            True("issue #108: and the new one", ModApiPlugin.Log.Mentions("being saved are in " + p + ".tmp"));
        }

        /// <summary>
        /// A mod that fails to parse on every launch would otherwise fill BepInEx\data with copies.
        /// Six failures must leave five files, and the five must be the newest.
        /// </summary>
        private static void QuarantineKeepsOnlyTheMostRecentFew()
        {
            string p = Path_("repeat.json");
            string[] manual = { "000-manual", "20000231-000000-0000000", "20000101-000000-000000000",
                                "20000101-000000-00000001", "20000101-000000-0000000001" };
            foreach (string label in manual) File.WriteAllText(p + "." + label + ".bad", "keep");
            string collision = p + ".20000101-000000-000000001.bad";
            File.WriteAllText(collision, "old");

            for (int i = 0; i < 8; i++)
            {
                File.WriteAllText(p, "bad " + i);
                AS2Store.Quarantine(p);
            }

            string[] kept = Directory.GetFiles(_dir, "repeat.json.*.bad");
            foreach (string label in manual)
                True("manual copy survives rotation: " + label, File.Exists(p + "." + label + ".bad"));
            True("rotation includes numbered collisions", !File.Exists(collision));
            True("only five generated backups remain", kept.Length == manual.Length + 5);

            bool newestSurvived = false;
            foreach (string f in kept)
                if (File.ReadAllText(f) == "bad 7") newestSurvived = true;
            True("the most recent failure is one of the copies kept", newestSurvived);
        }
    }
}
