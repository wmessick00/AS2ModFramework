using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using BepInEx;
using static AS2.Tests.Check;

namespace AS2.ModApi.Tests
{
    /// <summary>Cold checks for TargetResolver's path and key logic</summary>
    // These matter most for the escape rejections
    // FolderForKey and Normalize stop a key naming a location outside the install, whether the path
    // says so or hides it behind a junction
    // A key is built from a Workshop folder name, or read back out of some mod's saved JSON
    // Exactly the kind of guard a later refactor removes by accident, and without this it would
    // take a manual launch and a careful read of the log to notice
    // Run with `dotnet run --project tests/AS2.ModApi.Tests`. Exit code 0 means all passed
    internal static class Program
    {
        private static readonly List<string> Junctions = new List<string>();
        private static string _root;
        private static string _outside;

        private static int Main()
        {
            string stem = Path.Combine(Path.GetTempPath(), "as2-tests-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            _root = stem;
            _outside = stem + "-outside";
            Paths.GameRootPath = _root;

            try
            {
                BuildFixture();

                NormalizeAcceptsWhatTheGameHandsOut();
                NormalizeRejectsEscapes();
                SelectedTargets();
                NormalizeResolvesCasingAgainstDisk();
                KeyForFolderContainment();
                FolderForKeyContainment();
                FileNameGuards();
                EnumerateFindsEveryFolderShape();
                NegativeCasingResultsAreNotCached();
                AmbiguousCasingIsNotGuessed();
                LinkedFoldersAreNotFollowed();
                DigitNamedFoldersAreTargetsToo();

                SurfaceChecks.Run();
                StoreChecks.Run();
                ConcurrencyChecks.Run();
                MenuChecks.Run();
                HandleChecks.Run();
                ControlIdChecks.Run();
                ScrollChecks.Run();
                UiGeometryChecks.Run();
                PatchChecks.Run();
                ScorecardChecks.Run();
                FaultChecks.Run();
            }
            catch (Exception e)
            {
                Fail("A test threw, which is itself a failure: " + e);
            }
            finally
            {
                Cleanup();
            }

            return Report();
        }

        /// <summary>
        /// Junctions come out first and one at a time. Directory.Delete(recursive) is documented not
        /// to follow reparse points, but "documented not to" is a thin thing to bet somebody's temp
        /// folder on, and removing the link itself never touches what it points at.
        /// </summary>
        private static void Cleanup()
        {
            foreach (string junction in Junctions)
            {
                try { if (Directory.Exists(junction)) Directory.Delete(junction, false); } catch { }
            }
            try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
            try { if (Directory.Exists(_outside)) Directory.Delete(_outside, true); } catch { }
        }

        // ---- The fixture --------------------------------------------------------------------
        //
        // Every folder shape TargetResolver documents, so Enumerate and the key builders are
        // exercised against the real thing rather than against one easy case.

        private const string Schema = "modsettings.lua";

        private static void BuildFixture()
        {
            MakeTarget("skins/Plain");                    // plain local skin
            MakeTarget("skins/123456/FromWorkshop");      // Workshop item, all-digit container
            MakeTarget("mods/mymode");                    // a mode
            MakeTarget("mods/mymode/skins/Dedicated");    // skin dedicated to that mode
            Directory.CreateDirectory(Path.Combine(_root, "skins", "NoSchema"));  // must be ignored
        }

        private static void MakeTarget(string relative)
        {
            string dir = Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, Schema), "-- fixture");
        }

        private static string Abs(string relative)
        {
            return Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));
        }

        // ---- Normalize ----------------------------------------------------------------------

        /// <summary>Check both selector paths and editor fallbacks against the requested kind.</summary>
        private static void SelectedTargets()
        {
            foreach (string key in new[] { "skins/Plain", "skins/123456/FromWorkshop",
                "mods/mymode/skins/Dedicated", "mods/123/mymode/skins/456/Custom" })
            {
                RingDesignManager.selectedSkinRelativePath = "/" + key;
                Same("selected skin " + key, AS2Events.CurrentKey(SelectorKind.Skin), key);
            }
            foreach (string invalid in new[] { "skins/other/nested", "skins/CON", "skins/Plain.",
                "BepInEx/plugins", "mods/other/nested/skins/Test", "skins/123/Foo/Extra" })
            {
                RingDesignManager.selectedSkinRelativePath = invalid;
                Null("reject invalid skin key " + invalid, AS2Events.CurrentKey(SelectorKind.Skin));
            }
            RingDesignManager.selectedSkinRelativePath = "mods/mymode";
            Null("a mode cannot supply the skin key", AS2Events.CurrentKey(SelectorKind.Skin));
            RingDesignManager.selectedSkinRelativePath = null;
            CodeEditor.skinPath = Abs("BepInEx/plugins");
            Null("unrelated editor folder", AS2Events.CurrentKey(SelectorKind.Skin));
            CodeEditor.skinPath = null;
            ModeSelect.selectedModeScript = new Mode { relativePath = "123/mymode" };
            Same("Workshop mode", AS2Events.CurrentKey(SelectorKind.Mode), "mods/123/mymode");
            Null("unknown selector", AS2Events.CurrentKey((SelectorKind)99));
            ModeSelect.selectedModeScript.relativePath = "mymode/skins/Dedicated";
            Null("dedicated skin is not a mode", AS2Events.CurrentKey(SelectorKind.Mode));
            ModeSelect.selectedModeScript.relativePath = null;
            CodeEditor.modPath = Abs("mods/mymode");
            Same("editor mode", AS2Events.CurrentKey(SelectorKind.Mode), "mods/mymode");
            CodeEditor.modPath = null;
            ModeSelect.selectedModeScript = null;
        }

        private static void NormalizeAcceptsWhatTheGameHandsOut()
        {
            // The game reports selectedSkinRelativePath with a leading slash, and is not consistent
            // about separators or doubled ones.
            Same("Normalize strips the game's leading slash", TargetResolver.Normalize("/skins/Plain"), "skins/Plain");
            Same("Normalize converts backslashes", TargetResolver.Normalize(@"skins\Plain"), "skins/Plain");
            Same("Normalize collapses doubled separators", TargetResolver.Normalize("skins//Plain"), "skins/Plain");
            Same("Normalize handles a nested key", TargetResolver.Normalize("/mods/mymode/skins/Dedicated"),
                 "mods/mymode/skins/Dedicated");

            Null("Normalize(null) is null", TargetResolver.Normalize(null));
            Null("Normalize(\"\") is null", TargetResolver.Normalize(""));
            Null("Normalize(\"   \") is null", TargetResolver.Normalize("   "));
            Null("Normalize(\"/\") is null", TargetResolver.Normalize("/"));

            // A key naming nothing on disk still passes through: this must never turn a usable key
            // into null just because the folder is missing.
            Same("Normalize keeps an unknown key rather than nulling it",
                 TargetResolver.Normalize("skins/NotInstalled"), "skins/NotInstalled");
        }

        private static void NormalizeRejectsEscapes()
        {
            foreach (string bad in new[] { "../outside", "skins/../../outside", "./skins/Plain", "skins/./Plain", ".." })
            {
                ModApiPlugin.Log.Clear();
                Null("Normalize rejects '" + bad + "'", TargetResolver.Normalize(bad));
                True("Normalize says why it refused '" + bad + "'", ModApiPlugin.Log.Mentions("Refusing"));
            }

            foreach (string rooted in new[] { "C:/Windows", "C:/Windows/System32", "c:/windows", "skins/Plain:stream" })
            {
                ModApiPlugin.Log.Clear();
                Null("Normalize rejects the absolute or stream-qualified '" + rooted + "'",
                     TargetResolver.Normalize(rooted));
                True("Normalize says why it refused '" + rooted + "'", ModApiPlugin.Log.Mentions("Refusing"));
            }
        }

        private static void NormalizeResolvesCasingAgainstDisk()
        {
            // The reason this method exists: the game reports the same skin two ways, and a key that
            // forks in spelling strands a mod's saved settings.
            Same("Normalize corrects a lowercased key to the on-disk casing",
                 TargetResolver.Normalize("skins/plain"), "skins/Plain");
            Same("Normalize corrects an uppercased key",
                 TargetResolver.Normalize("SKINS/PLAIN"), "skins/Plain");
            Same("Normalize corrects casing at every level",
                 TargetResolver.Normalize("MODS/MYMODE/SKINS/DEDICATED"), "mods/mymode/skins/Dedicated");
        }

        // ---- Containment --------------------------------------------------------------------

        private static void KeyForFolderContainment()
        {
            Same("KeyForFolder builds a key for a folder in the install",
                 TargetResolver.KeyForFolder(Abs("skins/Plain")), "skins/Plain");

            Null("KeyForFolder refuses a folder outside the install",
                 TargetResolver.KeyForFolder(@"C:\Windows\System32"));

            // The trailing-separator case the RootPrefix comment calls out: a sibling install whose
            // name merely starts with the root's would pass a naive StartsWith.
            Null("KeyForFolder refuses a sibling whose path starts with the root",
                 TargetResolver.KeyForFolder(_root + " Backup"));

            Null("KeyForFolder(null) is null", TargetResolver.KeyForFolder(null));
        }

        private static void FolderForKeyContainment()
        {
            Same("FolderForKey resolves a good key to its folder",
                 TargetResolver.FolderForKey("skins/Plain"), Abs("skins/Plain"));

            foreach (string escape in new[] { "../outside", "../../Windows", "skins/../../outside" })
            {
                ModApiPlugin.Log.Clear();
                Null("FolderForKey refuses the traversal '" + escape + "'", TargetResolver.FolderForKey(escape));
            }

            foreach (string rooted in new[] { "C:/Windows", @"C:\Windows" })
            {
                ModApiPlugin.Log.Clear();
                // Path.Combine returns a rooted second argument whole and throws the root away, so
                // this is the case that most needs the containment test rather than a dot-segment scan.
                Null("FolderForKey refuses the rooted key '" + rooted + "'", TargetResolver.FolderForKey(rooted));
                True("FolderForKey says why it refused '" + rooted + "'", ModApiPlugin.Log.Mentions("outside the game root"));
            }

            Null("FolderForKey(null) is null", TargetResolver.FolderForKey(null));
        }

        // ---- File-name guards ----------------------------------------------------------------

        private static void FileNameGuards()
        {
            True("HasFile finds a schema that is really there", TargetResolver.HasFile("skins/Plain", Schema));
            False("HasFile is false for a folder without one", TargetResolver.HasFile("skins/NoSchema", Schema));

            foreach (string bad in new[] { "../secrets.json", @"..\secrets.json", "sub/dir.json", @"C:\Windows\win.ini", "..", "" })
            {
                ModApiPlugin.Log.Clear();
                False("HasFile refuses the non-plain name '" + bad + "'", TargetResolver.HasFile("skins/Plain", bad));
            }

            // An absolute file name would make the File.Exists test true for every folder inspected,
            // so Enumerate would answer "all of them" -- a wrong answer that looks like a working one.
            string everywhere = Path.Combine(Abs("skins/Plain"), Schema);
            ModApiPlugin.Log.Clear();
            List<Target> bogus = TargetResolver.Enumerate(everywhere);
            True("Enumerate refuses an absolute file name", bogus != null && bogus.Count == 0);
            True("Enumerate says why it refused", ModApiPlugin.Log.Mentions("Refusing"));

            DeviceNamesAreRefused();
            WildcardsAreRefusedWhateverThePlatformThinks();
            TrailingDotsAndSpacesAreRefused();
        }

        // ---- Regression: issue #88 -------------------------------------------------------------

        /// <summary>
        /// Win32 drops a trailing dot or space before it opens a name, so "Foo." and "Foo" are one
        /// file there and two under Proton. A guard that let both through let two keys share one
        /// data file on Windows only.
        /// </summary>
        private static void TrailingDotsAndSpacesAreRefused()
        {
            TrailingDotsReallyAlias();

            foreach (string bad in new[] { "a.", "a ", "nul. ", "settings.json.", "Foo ", "x. .", "..." })
            {
                ModApiPlugin.Log.Clear();
                False("issue #88: HasFile refuses '" + bad + "', which Win32 would open as another name",
                      TargetResolver.HasFile("skins/Plain", bad));
                True("issue #88: and says it refused the name", ModApiPlugin.Log.Mentions("Refusing the file name"));
            }

            // Win32 keeps a leading space and an inner dot, so neither aliases anything and both are
            // still plain names.
            foreach (string ordinary in new[] { " leading.json", "a.b", "trailing-dash-", "x.json" })
                True("issue #88: '" + ordinary + "' is still a plain file name", PathGuard.IsPlainFileName(ordinary));
        }

        /// <summary>The hazard itself, probed rather than assumed. Reports, and never fails</summary>
        private static void TrailingDotsReallyAlias()
        {
            string real = Path.Combine(Abs("skins/Plain"), "alias.json");
            string spelled = real + ".";

            try
            {
                File.WriteAllText(spelled, "written through the dotted name");
                bool aliased = File.Exists(real) && File.ReadAllText(real) == "written through the dotted name";
                if (aliased) Pass("issue #88: a write to 'alias.json.' really lands in 'alias.json' here");
                else Skip("The trailing-dot alias did not reproduce: this platform kept 'alias.json.' as a name "
                        + "of its own. Windows strips the dot, so the guard still has to refuse it.");
            }
            catch (Exception e)
            {
                Skip("The trailing-dot probe could not write: " + e.GetType().Name + ". The guard refuses the name either way.");
            }
            finally
            {
                try { File.Delete(real); } catch { }
                try { File.Delete(spelled); } catch { }
            }
        }


        // ---- Regression: issue #54 -------------------------------------------------------------

        /// <summary>
        /// The disallowed set is written out in PathGuard rather than asked of the platform, and
        /// these two checks are what keep that honest.
        ///
        /// The first is the contract: a name carrying a wildcard, a redirection character or a
        /// control character is not a bare file name and is refused. On Windows it passed before
        /// the fix too, because GetInvalidFileNameChars() returns all of these here -- it is the
        /// platform this suite runs on that makes the fix look like it changed nothing.
        ///
        /// The second is the one that can fail. It asserts the hand-written list still covers
        /// everything the running platform would have rejected on its own, so a list that falls
        /// behind is caught here rather than by a player. On Windows that compares against the full
        /// set of about forty, which is the only place the list can be shown to be complete.
        /// </summary>
        private static void WildcardsAreRefusedWhateverThePlatformThinks()
        {
            var refused = new List<string>
            {
                "wild*card.json", "who?.json", "say\"quote\".json",
                "less<than.json", "more>than.json", "pipe|it.json"
            };

            // Built rather than written, because a control character in a source literal is a
            // character the next reader cannot see.
            refused.Add("bell" + (char)7 + ".json");
            refused.Add("tab" + (char)9 + "stop.json");

            foreach (string bad in refused)
            {
                ModApiPlugin.Log.Clear();
                False("HasFile refuses '" + Readable(bad) + "', whatever this platform calls legal",
                      TargetResolver.HasFile("skins/Plain", bad));

                // False on its own proves nothing here: a name nobody created is missing as
                // well as refused, and both answer false. The log line is what says which.
                True("and says it refused the name rather than simply not finding it",
                     ModApiPlugin.Log.Mentions("Refusing the file name"));
            }

            // The check with teeth. Mono returns two characters on Linux and about forty on
            // Windows, so on this runner the comparison is against the rich set -- and a
            // hand-written list is only ever as good as what it is compared with.
            char[] ours = PathGuard.DisallowedCharacters();
            char[] platform = Path.GetInvalidFileNameChars();

            var missing = new List<char>();
            foreach (char c in platform)
                if (Array.IndexOf(ours, c) < 0) missing.Add(c);

            True("PathGuard's own list covers every character this platform calls invalid ("
                 + platform.Length + " checked, " + missing.Count + " missing)", missing.Count == 0);
        }

        /// <summary>A name as it should read in a failure message, with its control codes visible</summary>
        private static string Readable(string name)
        {
            var sb = new System.Text.StringBuilder();
            foreach (char c in name)
            {
                if (c < ' ') sb.Append("\\x").Append(((int)c).ToString("X2"));
                else sb.Append(c);
            }
            return sb.ToString();
        }

        // ---- Regression: issue #15 -------------------------------------------------------------

        /// <summary>
        /// Win32 keeps the DOS device names whatever extension follows them, so "nul.json" is the
        /// NUL device rather than a file. Writing a mod's data there throws nothing and leaves
        /// nothing: the guard is the only thing between a Workshop folder called "nul" and data
        /// that disappears every session.
        /// </summary>
        private static void DeviceNamesAreRefused()
        {
            DeviceWritesReallyDisappear();

            foreach (string device in new[] { "nul", "NUL", "nul.json", "nul.", "nul .txt", "con", "CON.txt",
                                              "aux", "prn.dat", "com1", "COM9.log", "lpt1", "conin$", "conout$.json" })
            {
                ModApiPlugin.Log.Clear();
                False("HasFile refuses the device name '" + device + "'", TargetResolver.HasFile("skins/Plain", device));
                True("HasFile says why it refused '" + device + "'", ModApiPlugin.Log.Mentions("device name"));
            }

            // Only the whole name in front of the first dot is a device. A guard that refused these
            // would be a new bug rather than a fix.
            foreach (string ordinary in new[] { "console.json", "nullable.json", "com.json", "com10.json",
                                                "lpt.json", "auxiliary.json", "skin-nul.json" })
            {
                ModApiPlugin.Log.Clear();
                TargetResolver.HasFile("skins/Plain", ordinary);
                False("HasFile accepts the ordinary name '" + ordinary + "'",
                      ModApiPlugin.Log.Mentions("plain file name"));
            }

            ModApiPlugin.Log.Clear();
            List<Target> devices = TargetResolver.Enumerate("nul.json");
            True("Enumerate refuses a device name", devices != null && devices.Count == 0);
            True("Enumerate says why it refused a device name", ModApiPlugin.Log.Mentions("device name"));
        }

        /// <summary>The hazard itself, probed rather than assumed</summary>
        // How far it reaches depends on the machine:
        //     Microsoft's docs, and Windows 10    nul -> device, nul.json -> device
        //     Windows 11 build 26200              nul -> device, nul.json -> ordinary file
        // Checked on 26200 through cmd.exe and File.WriteAllText together
        // A player on Windows 10 loses the data a player on 26200 keeps
        // That split is the argument for the guard, not a reason to doubt it -- a file name is not
        // something a mod can test on its author's machine and rely on
        // So this reports which machine it ran on and never fails
        // A skip means this build kept the file. The rejections below hold either way, because the
        // guard refuses the name and does not ask the OS
        private static void DeviceWritesReallyDisappear()
        {
            foreach (string name in new[] { "nul.json", "nul" })
            {
                string sink = Path.Combine(Abs("skins/Plain"), name);

                try
                {
                    File.WriteAllText(sink, "data a mod would expect to read back next launch");
                }
                catch (Exception e)
                {
                    Pass("'" + name + "' is no ordinary file name here: the write threw " + e.GetType().Name);
                    return;
                }

                if (!File.Exists(sink))
                {
                    Pass("a write to '" + name + "' really does vanish, which is what the guard is for");
                    return;
                }

                try { File.Delete(sink); } catch { }
            }

            Skip("The device-name hazard did not reproduce: this machine wrote real files for both "
               + "'nul.json' and 'nul'. Windows 10 loses both, so the guard still has to refuse them.");
        }

        // ---- Enumerate ------------------------------------------------------------------------

        private static void EnumerateFindsEveryFolderShape()
        {
            List<Target> found = TargetResolver.Enumerate(Schema);

            var keys = new List<string>();
            foreach (Target t in found) keys.Add(t.Key);

            True("Enumerate finds the plain skin", keys.Contains("skins/Plain"));
            True("Enumerate descends into an all-digit Workshop container", keys.Contains("skins/123456/FromWorkshop"));
            True("Enumerate finds the mode", keys.Contains("mods/mymode"));
            True("Enumerate finds a mode's dedicated skin", keys.Contains("mods/mymode/skins/Dedicated"));
            False("Enumerate skips a folder with no schema", keys.Contains("skins/NoSchema"));
            Same("Enumerate found exactly the four fixtures", found.Count.ToString(), "4");

            // Skins first, then modes; that ordering is what keeps a settings list stable.
            True("Enumerate returns skins before modes",
                 found.Count == 4 && found[0].Kind == SelectorKind.Skin && found[3].Kind == SelectorKind.Mode);

            foreach (Target t in found)
                True("Enumerate's FolderPath for " + t.Key + " exists", Directory.Exists(t.FolderPath));
        }

        // ---- Regression: issue #2 -------------------------------------------------------------

        private static void NegativeCasingResultsAreNotCached()
        {
            // A Workshop item that is still downloading when something first asks about it. Caching
            // the failed lookup pinned the asker's spelling for the rest of the process, so the
            // folder's real casing was never picked up again that session.
            const string key = "skins/999888/LateArrival";

            Same("before it lands, the key passes through unchanged",
                 TargetResolver.Normalize(key), "skins/999888/LateArrival");

            // It arrives, and Steam spells the folder differently from the caller.
            Directory.CreateDirectory(Path.Combine(_root, "skins", "999888", "latearrival"));

            Same("once it lands, the next call picks up the on-disk casing",
                 TargetResolver.Normalize(key), "skins/999888/latearrival");
        }

        // ---- Regression: issue #78 -------------------------------------------------------------

        /// <summary>Two folders that differ only in case are two targets, not one</summary>
        // #78 -- the walk matched each segment case-insensitively and took the first hit
        // On Windows that is the only hit, because the filesystem folds case itself
        // The game is commonly played on Linux through Proton, where the filesystem does not, and
        // "skins/Test" and "skins/test" are two real folders that can each hold a schema
        // The first hit there is whichever one Directory.GetDirectories happened to list, and
        // Canonicalize cached it, so for the rest of the session both folders keyed to the winner
        // and one folder's saved settings were applied to the other
        // The list checks come first and use synthetic names, because the on-disk fixture cannot be
        // built on Windows and CI runs on Windows -- a check that always skips proves nothing
        private static void AmbiguousCasingIsNotGuessed()
        {
            bool ambiguous;

            Same("one case-insensitive match is adopted",
                 TargetResolver.MatchSegment(new[] { "skins", "mods" }, "SKINS", out ambiguous), "skins");
            False("and one match is not ambiguous", ambiguous);

            Same("an exact match wins over a sibling spelled differently",
                 TargetResolver.MatchSegment(new[] { "Test", "test" }, "test", out ambiguous), "test");
            False("and an exact match is never ambiguous", ambiguous);

            Same("an exact match wins whatever order the filesystem lists it in",
                 TargetResolver.MatchSegment(new[] { "test", "Test" }, "Test", out ambiguous), "Test");

            Same("an exact match still wins after two inexact ones",
                 TargetResolver.MatchSegment(new[] { "Test", "tEst", "TEST" }, "TEST", out ambiguous), "TEST");
            False("and it clears the ambiguity those two raised", ambiguous);

            Null("two inexact matches name no one folder",
                 TargetResolver.MatchSegment(new[] { "Test", "test" }, "TEST", out ambiguous));
            True("and that reads as ambiguous rather than as absent", ambiguous);

            Null("no match at all is null",
                 TargetResolver.MatchSegment(new[] { "skins" }, "mods", out ambiguous));
            False("and absent is not ambiguous", ambiguous);

            Null("an empty container is null",
                 TargetResolver.MatchSegment(new string[0], "skins", out ambiguous));
            False("and empty is not ambiguous either", ambiguous);

            CaseSensitiveDiskChecks();
        }

        /// <summary>
        /// The same guard end to end, on a filesystem that can really hold both folders.
        ///
        /// Skipped on Windows, where building the fixture builds one folder. The list checks above
        /// are what covers the decision on CI. This covers the walk, the cache and Enumerate
        /// together, on the kind of machine the bug was reported from.
        /// </summary>
        private static void CaseSensitiveDiskChecks()
        {
            MakeTarget("skins/Twin");
            MakeTarget("skins/twin");

            var names = new List<string>();
            foreach (string dir in Directory.GetDirectories(Abs("skins")))
                names.Add(new DirectoryInfo(dir).Name);

            if (!names.Contains("Twin") || !names.Contains("twin"))
            {
                Skip("Case-sensitive folder handling is unverified: this filesystem folds case, so " +
                     "'skins/Twin' and 'skins/twin' are one folder. CI runs on Windows, which always does.");
                RemoveTwins();
                return;
            }

            Same("a key that spells one twin exactly keeps its own spelling",
                 TargetResolver.Normalize("skins/Twin"), "skins/Twin");
            Same("and the other twin keeps its own, not the first one's",
                 TargetResolver.Normalize("skins/twin"), "skins/twin");

            ModApiPlugin.Log.Clear();
            Same("a key that spells neither twin is left as it came",
                 TargetResolver.Normalize("skins/TWIN"), "skins/TWIN");
            True("and the log says the two folders differ only in case",
                 ModApiPlugin.Log.Mentions("apart from case"));

            var keys = new List<string>();
            foreach (Target t in TargetResolver.Enumerate(Schema)) keys.Add(t.Key);

            True("Enumerate lists both twins rather than folding them together",
                 keys.Contains("skins/Twin") && keys.Contains("skins/twin"));

            RemoveTwins();
        }

        /// <summary>Takes the twins back out, because the counts below are built on the declared fixture</summary>
        private static void RemoveTwins()
        {
            foreach (string relative in new[] { "skins/Twin", "skins/twin" })
            {
                try { if (Directory.Exists(Abs(relative))) Directory.Delete(Abs(relative), true); } catch { }
            }
        }

        // ---- Regression: issue #13 -------------------------------------------------------------

        /// <summary>A junction under skins\ or mods\ is refused, not followed</summary>
        // #13 -- containment used to be string comparison alone, which cannot see a junction
        // "<root>\skins\Linked" reads as inside the install whatever it points at, and every path
        // call underneath follows it out without a word
        // Creating a junction on Windows needs no elevation, so this is not a privileged trick
        // Runs last, because it adds link fixtures the earlier counts do not expect
        private static void LinkedFoldersAreNotFollowed()
        {
            // What the links point at: a schema at the top, and one a level down, so both a link at
            // the target folder and a link on the way to it are covered.
            Directory.CreateDirectory(_outside);
            File.WriteAllText(Path.Combine(_outside, Schema), "-- outside the install");
            Directory.CreateDirectory(Path.Combine(_outside, "Deep"));
            File.WriteAllText(Path.Combine(_outside, "Deep", Schema), "-- outside the install");

            // A mode whose dedicated skins folder is the link. That folder is composed rather than
            // listed, so it is the one container the subdirectory filter never sees.
            Directory.CreateDirectory(Abs("mods/linkedmode"));

            if (!TryMakeJunction(Abs("skins/Linked"), _outside) ||
                !TryMakeJunction(Abs("mods/linkedmode/skins"), _outside))
            {
                Skip("Link containment is unverified: this machine would not create a junction. " +
                     "CI runs on Windows, where mklink /J needs no elevation.");
                return;
            }

            // Without this the rest could pass because nothing was following anything. The junction
            // has to really work for the checks below to mean what they say.
            True("the fixture junction really does resolve",
                 File.Exists(Path.Combine(Abs("skins/Linked"), Schema)));

            ModApiPlugin.Log.Clear();
            Null("KeyForFolder refuses a linked folder inside the install",
                 TargetResolver.KeyForFolder(Abs("skins/Linked")));
            True("KeyForFolder says the folder was a link",
                 ModApiPlugin.Log.Mentions("junction or symbolic link"));

            Null("KeyForFolder refuses a folder reached through a link",
                 TargetResolver.KeyForFolder(Abs("skins/Linked/Deep")));

            ModApiPlugin.Log.Clear();
            Null("FolderForKey refuses a key naming a linked folder", TargetResolver.FolderForKey("skins/Linked"));
            True("FolderForKey says the key went through a link",
                 ModApiPlugin.Log.Mentions("junction or symbolic link"));

            Null("FolderForKey refuses a key that only passes through a link",
                 TargetResolver.FolderForKey("skins/Linked/Deep"));

            False("HasFile does not report a schema behind a link",
                  TargetResolver.HasFile("skins/Linked", Schema));

            // Adopting the on-disk casing would be this API saying the folder is install content.
            Same("Normalize does not adopt a linked folder's casing",
                 TargetResolver.Normalize("skins/linked"), "skins/linked");

            List<Target> found = TargetResolver.Enumerate(Schema);
            var keys = new List<string>();
            foreach (Target t in found) keys.Add(t.Key);

            False("Enumerate does not list a linked skin folder", keys.Contains("skins/Linked"));
            False("Enumerate does not descend through a mode's linked skins folder",
                  keys.Contains("mods/linkedmode/skins/Deep"));
            Same("Enumerate still found exactly the four real fixtures", found.Count.ToString(), "4");

            OpenFileProvesContainmentOnTheHandle();
        }


        // ---- Regression: issue #56 -------------------------------------------------------------

        /// <summary>
        /// OpenFile is the containment check and the open as one step, so there is no window
        /// between them for a component to become a junction in.
        ///
        /// Runs inside the link fixture above, because a junction is the only way to show the
        /// difference: FolderForKey and OpenFile both refuse one, and the point of the second is
        /// not that it refuses more but that what it returns is a handle on the file it proved
        /// rather than a string somebody opens later.
        /// </summary>
        private static void OpenFileProvesContainmentOnTheHandle()
        {
            Same("ReadFile reads a file that really is inside the folder",
                 TargetResolver.ReadFile("skins/Plain", Schema), "-- fixture");

            ModApiPlugin.Log.Clear();
            Null("ReadFile refuses a file inside a linked folder",
                 TargetResolver.ReadFile("skins/Linked", Schema));
            True("and says the folder was a link",
                 ModApiPlugin.Log.Mentions("junction or symbolic link"));

            Null("ReadFile refuses a file reached through a link on the way",
                 TargetResolver.ReadFile("skins/Linked/Deep", Schema));

            ModApiPlugin.Log.Clear();
            Null("ReadFile refuses a name that is a path rather than a file name",
                 TargetResolver.ReadFile("skins/Plain", "../secrets.json"));
            True("and says it refused the name", ModApiPlugin.Log.Mentions("Refusing the file name"));

            Null("ReadFile is null for a file that is not there",
                 TargetResolver.ReadFile("skins/Plain", "absent.json"));

            // The handle is the point. A caller holding this is holding the file, not a path that
            // described it a moment ago -- so the read below cannot be pointed anywhere else.
            using (Stream stream = TargetResolver.OpenFile("skins/Plain", Schema))
            {
                True("OpenFile hands back a readable stream", stream != null && stream.CanRead);
                if (stream != null)
                {
                    using (var reader = new StreamReader(stream))
                        Same("and the stream reads the file it proved", reader.ReadToEnd(), "-- fixture");
                }
            }

            // The pin: while that handle is open the file cannot be renamed out from under it, which
            // is what stops anything being swapped in between the check and the read.
            using (Stream held = TargetResolver.OpenFile("skins/Plain", Schema))
            {
                True("OpenFile opened the file to pin it", held != null);

                bool renamed = true;
                try { File.Move(Path.Combine(Abs("skins/Plain"), Schema), Path.Combine(Abs("skins/Plain"), "moved.json")); }
                catch { renamed = false; }

                False("and a held file cannot be renamed away underneath the read", renamed);

                if (renamed)
                    File.Move(Path.Combine(Abs("skins/Plain"), "moved.json"), Path.Combine(Abs("skins/Plain"), Schema));
            }
        }

        // ---- Regression: issue #33 -------------------------------------------------------------

        /// <summary>A skin or mode whose folder name happens to be all digits</summary>
        // #33 -- Steam names a Workshop container after the item's numeric id, and CollectFrom read
        // that name as proof of what the folder was
        // It looked inside such a folder and never offered the folder itself as a target
        // Nothing stops an author numbering a plain skin or mode folder, and one shipping its schema
        // directly was dropped from every list Enumerate builds, with no log line to say so
        // Runs after the link checks, because it adds fixtures the earlier counts do not expect
        private static void DigitNamedFoldersAreTargetsToo()
        {
            MakeTarget("skins/2024");                 // a numbered local skin
            MakeTarget("mods/7");                     // a numbered mode
            MakeTarget("mods/7/skins/Numbered");      // and a skin dedicated to it

            List<Target> found = TargetResolver.Enumerate(Schema);
            var keys = new List<string>();
            foreach (Target t in found) keys.Add(t.Key);

            True("Enumerate finds a skin whose folder name is all digits", keys.Contains("skins/2024"));
            True("Enumerate finds a mode whose folder name is all digits", keys.Contains("mods/7"));
            True("Enumerate still walks a digit-named mode's own skins folder",
                 keys.Contains("mods/7/skins/Numbered"));

            // The reading this replaces has to keep working. A real Workshop container ships no
            // schema of its own, so it is offered, rejected and never listed, and the item one
            // level inside it is still found.
            True("Enumerate still descends into a Workshop container",
                 keys.Contains("skins/123456/FromWorkshop"));
            False("Enumerate does not list the Workshop container itself", keys.Contains("skins/123456"));
        }

        /// <summary>
        /// Creates an NTFS junction, or returns false if this machine will not make one.
        ///
        /// A junction rather than a symbolic link because creating one needs neither elevation nor
        /// developer mode -- which is precisely why it is worth guarding against -- and mklink is
        /// the only way to get one without P/Invoke.
        /// </summary>
        private static bool TryMakeJunction(string link, string target)
        {
            try
            {
                var startInfo = new ProcessStartInfo("cmd.exe", "/c mklink /J \"" + link + "\" \"" + target + "\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                using (Process p = Process.Start(startInfo))
                {
                    // Read before waiting: a full pipe buffer would deadlock the wait.
                    p.StandardOutput.ReadToEnd();
                    p.StandardError.ReadToEnd();
                    p.WaitForExit(10000);
                }

                if (!Directory.Exists(link)) return false;
                Junctions.Add(link);
                return true;
            }
            catch { return false; }
        }
    }
}
