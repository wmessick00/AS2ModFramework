using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using BepInEx;

namespace AS2.ModApi
{
    /// <summary>A skin or mode folder on disk</summary>
    public sealed class Target
    {
        /// <summary>Storage key: path relative to the game root, forward slashes, no leading slash</summary>
        public string Key;

        /// <summary>Absolute path of the skin/mode folder</summary>
        public string FolderPath;

        /// <summary>Folder name, suitable as a display title</summary>
        public string Name;

        public SelectorKind Kind;

        public override string ToString() { return Key; }
    }

    // Folder shapes that must all key correctly
    // ===========================================================================================
    // From RingDesignManager.FindSkins and ModeSelect.GetModFolders in the decompiled game
    //   skins/<name>                 plain local skin
    //   skins/<steamid>/<name>       Steam Workshop item, container folder name is all digits
    //   mods/<mode>/skins/<name>     skin dedicated to one mode
    //   mods/<name>                  plain local mode
    //   mods/<steamid>/<name>        Steam Workshop mode
    // Keys are the currency of the whole API -- what the game's relative paths normalise into, and
    // what mods store per-skin and per-mode data against
    // See the Targets and Keys wiki page

    /// <summary>Owns "where is the game" and "how do I name a skin or mode folder"</summary>
    public static class TargetResolver
    {
        public const string DefaultSchemaFileName = "modsettings.lua";

        private static readonly Regex WorkshopContainer = new Regex(@"^\d+$", RegexOptions.Compiled);

        /// <summary>
        /// Absolute path of the Audiosurf 2 install folder.
        ///
        /// BepInEx has already resolved this from the process path by the time any plugin loads, so
        /// there is nothing to derive: mods used to walk up from their own assembly location and
        /// fall back to the working directory, because they ran before Unity could be asked.
        /// </summary>
        public static string GameRoot { get { return Paths.GameRootPath; } }

        public static string SkinsDir { get { return Path.Combine(GameRoot, "skins"); } }

        public static string ModsDir { get { return Path.Combine(GameRoot, "mods"); } }

        /// <summary>
        /// Turns an absolute folder path into its storage key, or null if it is not under the game
        /// root.
        ///
        /// "Under the game root" is two questions, because a path can read as contained without
        /// being contained: see <see cref="PathGuard.LinkedSegment"/>.
        /// </summary>
        public static string KeyForFolder(string absoluteFolder)
        {
            if (Str.IsBlank(absoluteFolder)) return null;
            try
            {
                string full = Path.GetFullPath(absoluteFolder);
                string root = RootPrefix();
                if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;

                string linked = PathGuard.LinkedSegment(full, root);
                if (linked != null)
                {
                    ModApiPlugin.Log.LogWarning("Could not build a key for '" + absoluteFolder + "': '" + linked +
                                                "' is a junction or symbolic link, and this API does not follow one -- it cannot tell where the link really leads.");
                    return null;
                }

                return Normalize(full.Substring(root.Length));
            }
            catch (Exception e)
            {
                ModApiPlugin.Log.LogWarning("Could not build a key for '" + absoluteFolder + "': " + e.Message);
                return null;
            }
        }

        /// <summary>
        /// The game root with a trailing separator, which is what a containment test has to compare
        /// against: without it a sibling install like "...\Audiosurf 2 Backup" starts with the root
        /// as a plain string and would pass.
        /// </summary>
        private static string RootPrefix()
        {
            string root = Path.GetFullPath(GameRoot);
            if (!root.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
                root += Path.DirectorySeparatorChar;
            return root;
        }

        /// <summary>Accept the same local, Workshop and dedicated folders that Enumerate visits.</summary>
        internal static string SelectedKey(string key, SelectorKind kind)
        {
            if (Str.IsBlank(key)) return null;
            string[] parts = key.Split('/');
            if (parts.Length < 2 || parts.Length > 6) return null;
            foreach (string part in parts)
                if (!PathGuard.IsPlainFileName(part)) return null;
            bool skin = kind == SelectorKind.Skin;
            if (!skin && kind != SelectorKind.Mode) return null;
            if (string.Equals(parts[0], skin ? "skins" : "mods", StringComparison.OrdinalIgnoreCase))
                return IsTargetFolder(parts, 0, parts.Length) ? key : null;

            if (!skin || !string.Equals(parts[0], "mods", StringComparison.OrdinalIgnoreCase)) return null;
            for (int i = 2; i <= 3 && i < parts.Length; i++)
                if (string.Equals(parts[i], "skins", StringComparison.OrdinalIgnoreCase)
                    && IsTargetFolder(parts, 0, i) && IsTargetFolder(parts, i, parts.Length)) return key;
            return null;
        }

        /// <summary>A Workshop container adds one numeric segment before the target folder.</summary>
        private static bool IsTargetFolder(string[] parts, int start, int end)
        {
            return end - start == 2 || (end - start == 3 && WorkshopContainer.IsMatch(parts[start + 1]));
        }

        /// <summary>Normalises a game-relative path into a storage key</summary>
        // The game hands these out with a leading slash, and sometimes with backslashes or doubled
        // separators (RingDesignManager.selectedSkinRelativePath is "/skins/Rainbowdrive")
        // Casing then resolves against the real folder on disk, because the game is not consistent:
        // browsing the selector gives "skins/rainbowdrive" for the skin that reports
        // "skins/Rainbowdrive" once a song is set up
        // Keys end up in mods' saved JSON, so two spellings of one skin strands somebody's settings
        // The game gets away with the inconsistency on Windows, where the filesystem folds case and
        // both spellings name one folder. Under Proton on Linux they can be two real folders, which
        // is why the walk refuses a segment it cannot decide rather than picking one -- see
        // <see cref="MatchSegment"/>
        //
        // A path with "." or ".." segments is rejected, not collapsed. A key names a folder inside
        // the install, so anything that climbs is either the game behaving in a way nobody has seen
        // or somebody feeding the API a path it should not follow
        // An absolute path is rejected for the same reason
        // <see cref="FolderForKey"/> would catch one on the way back in, but this is the method
        // documented as producing a key, and a key does not stay here -- it is handed to mods and
        // combined with paths by code this API never sees. The two guards are symmetric on purpose
        public static string Normalize(string relativePath)
        {
            if (Str.IsBlank(relativePath)) return null;
            string s = relativePath.Replace('\\', '/');
            while (s.Contains("//")) s = s.Replace("//", "/");
            s = s.Trim('/');
            if (s.Length == 0) return null;
            if (HasDotSegment(s))
            {
                ModApiPlugin.Log.LogWarning("Refusing the relative path '" + relativePath + "': a key cannot contain '.' or '..' segments.");
                return null;
            }

            // A drive or stream qualifier ("C:/Windows", "skins/foo:bar") means this is not a
            // location inside the install. Path.IsPathRooted would answer the first case, but it
            // throws on invalid path characters and these strings arrive from the game and from
            // third-party mods; ':' is not legal inside a Windows path segment anyway, so testing
            // for it directly is both safer to call and stricter than the question asked.
            if (s.IndexOf(':') >= 0)
            {
                ModApiPlugin.Log.LogWarning("Refusing the relative path '" + relativePath + "': a key names a folder inside the game, so it cannot be absolute.");
                return null;
            }

            return Canonicalize(s);
        }

        /// <summary>Whether any segment of a forward-slashed key is "." or ".."</summary>
        private static bool HasDotSegment(string key)
        {
            foreach (string part in key.Split('/'))
                if (part == "." || part == "..") return true;
            return false;
        }

        // Ordinal, not OrdinalIgnoreCase. An ignore-case cache is the same merge MatchSegment
        // refuses, one layer up: on a case-sensitive filesystem "skins/Test" and "skins/test" are
        // two folders, and an ignore-case lookup hands the second caller the first one's resolution
        // whatever the walk would have said. The cost of ordinal is one extra directory walk per
        // spelling on Windows, where every spelling resolves to the same answer anyway
        private static readonly Dictionary<string, string> CanonicalCache =
            new Dictionary<string, string>(StringComparer.Ordinal);

        /// <summary>
        /// A backstop rather than the real bound. Only keys that resolved to a folder on disk are
        /// cached, so the dictionary is already limited by what the install contains; this caps it
        /// anyway rather than trusting that reasoning to survive a future edit. Clearing wholesale
        /// rather than evicting is enough -- a miss costs one directory listing.
        /// </summary>
        private const int MaxCachedKeys = 4096;

        /// <summary>Rewrites each segment of a key to the casing the folder has on disk</summary>
        // A key with no real folder comes back unchanged, so this never turns a usable key into null
        // Only successful resolutions are cached
        // A key that did not resolve is walked again next time. That costs one directory listing and
        // buys the case that actually happens -- a Workshop item still downloading when something
        // first asks about it
        // Caching the failure would pin the caller's own spelling for the rest of the process, which
        // is the fork in saved JSON this method exists to prevent
        // Successes need no equivalent. A folder on disk does not change how it spells itself
        // mid-session, and a rename is a different key, so a different cache entry and a fresh walk
        // A case-only rename is the one stale case left, and on Windows both spellings name the
        // same folder
        private static string Canonicalize(string key)
        {
            lock (CanonicalCache)
            {
                string hit;
                if (CanonicalCache.TryGetValue(key, out hit)) return hit;
            }

            string resolved = ResolveCasing(key);
            if (resolved == null) return key;

            lock (CanonicalCache)
            {
                if (CanonicalCache.Count >= MaxCachedKeys) CanonicalCache.Clear();
                CanonicalCache[key] = resolved;
            }
            return resolved;
        }

        /// <summary>
        /// The key with every segment respelled the way the folder on disk spells it, or null if
        /// the walk did not find a real folder for each one. Null is "ask me again later", which is
        /// what keeps a folder that appears mid-session from being missed for the whole session.
        /// </summary>
        private static string ResolveCasing(string key)
        {
            try
            {
                string current = GameRoot;
                string[] parts = key.Split('/');
                var rebuilt = new string[parts.Length];

                for (int i = 0; i < parts.Length; i++)
                {
                    var names = new List<string>();
                    foreach (string dir in Directory.GetDirectories(current))
                        names.Add(new DirectoryInfo(dir).Name);

                    bool ambiguous;
                    string match = MatchSegment(names, parts[i], out ambiguous);

                    if (ambiguous)
                    {
                        ModApiPlugin.Log.LogWarning(
                            "Could not resolve the casing of '" + key + "': the folder '" + current +
                            "' holds more than one directory named '" + parts[i] + "' apart from case. " +
                            "None of them spells it exactly that way, so the key names no one folder. " +
                            "The key stays as it came, so no data moves to the wrong folder. " +
                            "Rename one of the directories.");
                        return null;
                    }

                    if (match == null) return null;

                    // A linked folder is not part of the install, so there is no on-disk casing here
                    // worth adopting. Returning null leaves the key spelled the way the caller spelled
                    // it and, just as importantly, does not cache it; FolderForKey refuses it either
                    // way, and this way nothing here has quietly blessed the path as real.
                    string child = Path.Combine(current, match);
                    if (PathGuard.IsLink(child)) return null;

                    rebuilt[i] = match;
                    current = child;
                }

                return string.Join("/", rebuilt);
            }
            catch
            {
                // An unreadable directory just means we keep the key as the game spelled it -- and
                // that we do not remember having failed, since the next call may well succeed.
                return null;
            }
        }

        /// <summary>
        /// The one name in <paramref name="names"/> that spells <paramref name="wanted"/>, or null
        /// when nothing does. <paramref name="ambiguous"/> says which of the two happened.
        /// </summary>
        // On Windows the filesystem folds case itself, so at most one name can match and this is the
        // first hit it always was
        // The game is commonly played on Linux through Proton, where the filesystem is case-sensitive
        // and "skins/Test" and "skins/test" are two real folders that can each hold a schema
        // Taking whichever one Directory.GetDirectories listed first is a coin flip, and Canonicalize
        // caches the result for the session, so both folders key to the winner and one folder's saved
        // settings land on the other -- the exact fork in saved JSON Normalize exists to prevent
        // An exact match is not a guess. It settles the segment whatever else sits beside it, which is
        // also what keeps Enumerate giving those two folders two keys rather than one
        // Without one, two matches mean the key names neither folder in particular, and the honest
        // answer is the null the "no match" and "linked folder" cases already return
        // Split out from ResolveCasing so it can be checked without a case-sensitive filesystem. CI
        // runs on Windows, where the fixture this guards against cannot be built at all
        internal static string MatchSegment(IList<string> names, string wanted, out bool ambiguous)
        {
            ambiguous = false;
            string match = null;

            for (int i = 0; i < names.Count; i++)
            {
                string name = names[i];
                if (!string.Equals(name, wanted, StringComparison.OrdinalIgnoreCase)) continue;

                if (string.Equals(name, wanted, StringComparison.Ordinal))
                {
                    // Not dead. Two inexact matches earlier in the list will have raised this, and
                    // an exact match outranks any number of them.
                    ambiguous = false;
                    return name;
                }

                if (match != null) ambiguous = true;
                else match = name;
            }

            return ambiguous ? null : match;
        }

        /// <summary>The absolute folder a key names, or null when it lands outside the game root</summary>
        // Keys are untrusted on the way back in. They come out of mods' saved JSON, built by
        // third-party plugins from whatever a skin or a player handed them
        // <see cref="KeyForFolder"/> only ever emits contained keys, so this is the same check in
        // the other direction
        // Without it a ".." key, or a rooted one like "C:/Windows" that Path.Combine returns whole
        // and throws the game root away, resolves outside the install
        // The string test is necessary and not sufficient. A key can name a folder spelled inside
        // the install that is a junction elsewhere, which every path operation below would follow
        // (see <see cref="PathGuard.LinkedSegment"/>)
        //
        // What this returns is a snapshot, and #56 is about saying so rather than implying
        // otherwise. Both checks hold at the moment they run. Neither travels with the string:
        // between this returning and the caller opening anything, a component can become a
        // junction pointing outside the install, and creating one on Windows needs no
        // elevation. A Workshop folder still downloading is a folder changing under the check
        // already -- KeyForFolder says as much a few lines up
        // No return value of type string can close that, which is why the fix is a different
        // method rather than more checking here: <see cref="OpenFile"/> proves containment on
        // a handle it already holds, and a mod reading a per-target file should prefer it
        // This stays for the callers that genuinely need the folder -- enumerating it,
        // writing into it -- and they should treat the answer as where something was rather
        // than as a hold on what it is
        public static string FolderForKey(string key)
        {
            if (Str.IsBlank(key)) return null;
            try
            {
                string root = RootPrefix();
                string full = Path.GetFullPath(Path.Combine(GameRoot, key.Replace('/', Path.DirectorySeparatorChar)));
                if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                {
                    ModApiPlugin.Log.LogWarning("Refusing the key '" + key + "': it resolves outside the game root.");
                    return null;
                }

                string linked = PathGuard.LinkedSegment(full, root);
                if (linked != null)
                {
                    ModApiPlugin.Log.LogWarning("Refusing the key '" + key + "': '" + linked +
                                                "' is a junction or symbolic link, and this API does not follow one -- it cannot tell where the link really leads.");
                    return null;
                }

                return full;
            }
            catch (Exception e)
            {
                ModApiPlugin.Log.LogWarning("Could not resolve the folder for key '" + key + "': " + e.Message);
                return null;
            }
        }

        /// <summary>
        /// Whether the folder behind a key ships the given file (e.g. a settings schema).
        /// <paramref name="fileName"/> must be a plain file name; see <see cref="PathGuard"/>.
        /// </summary>
        public static bool HasFile(string key, string fileName)
        {
            if (!PathGuard.IsPlainFileName(fileName))
            {
                ModApiPlugin.Log.LogWarning("Refusing the file name '" + fileName + "': it must be a plain file name, "
                                          + "not a path, not a Windows device name, and not ending in a dot or a space.");
                return false;
            }

            string folder = FolderForKey(key);
            if (folder == null) return false;
            try { return File.Exists(Path.Combine(folder, fileName)); }
            catch { return false; }
        }

        /// <summary>Opens a file inside a target's folder, with the containment check and the open as one step</summary>
        // #56. FolderForKey proves containment and hands back a string. Whatever the caller does
        // with that string happens later, and the proof does not travel with it: between the two,
        // a component can become a junction pointing anywhere, and creating one on Windows needs no
        // elevation. A Workshop folder still downloading is a folder changing under the check
        // already, which TargetResolver's own comments say
        //
        // This is the answer to that for a mod reading a per-skin or per-mode file. There is no
        // window because there is no second step: the file is opened and then proved, on the handle
        // already held. See <see cref="PathGuard.OpenContained"/> for why that order and not the
        // obvious one
        //
        // Prefer this to FolderForKey plus a File.ReadAllText. FolderForKey stays, because a mod
        // that needs to enumerate or to write has to have the folder -- but a path is a snapshot of
        // where something was, and only a handle is a hold on what it is
        //
        // The caller disposes the stream. Returns null when the key or the name is refused, when
        // the file is not there, and when it is there but does not really live inside the folder
        public static Stream OpenFile(string key, string fileName)
        {
            if (!PathGuard.IsPlainFileName(fileName))
            {
                ModApiPlugin.Log.LogWarning("Refusing the file name '" + fileName + "': it must be a plain file name, "
                                          + "not a path, not a Windows device name, and not ending in a dot or a space.");
                return null;
            }

            string folder = FolderForKey(key);
            if (folder == null) return null;

            try { return PathGuard.OpenContained(Path.Combine(folder, fileName), RootPrefix()); }
            catch (Exception e)
            {
                ModApiPlugin.Log.LogWarning("Could not open '" + fileName + "' under the key '" + key + "': " + e.Message);
                return null;
            }
        }

        /// <summary>The whole text of a file inside a target's folder, or null</summary>
        // The common case of <see cref="OpenFile"/>, so that reading a schema or a manifest is one
        // call rather than a using block every mod writes slightly differently
        public static string ReadFile(string key, string fileName)
        {
            Stream stream = OpenFile(key, fileName);
            if (stream == null) return null;

            try
            {
                using (stream)
                using (var reader = new StreamReader(stream))
                    return reader.ReadToEnd();
            }
            catch (Exception e)
            {
                ModApiPlugin.Log.LogWarning("Could not read '" + fileName + "' under the key '" + key + "': " + e.Message);
                return null;
            }
        }


        /// <summary>Every skin and mode folder that ships <paramref name="fileName"/></summary>
        // Skins first, each group sorted by name
        // <paramref name="fileName"/> must be a plain file name. An absolute one makes the existence
        // test below true for every folder inspected, so this answers "all of them" -- a wrong
        // answer that looks exactly like a working one
        public static List<Target> Enumerate(string fileName)
        {
            var found = new List<Target>();

            if (!PathGuard.IsPlainFileName(fileName))
            {
                ModApiPlugin.Log.LogWarning("Refusing to enumerate targets for '" + fileName + "': it must be a plain "
                                          + "file name, not a path, not a Windows device name, and not ending in a dot or a space.");
                return found;
            }

            // Ordinal, for the reason CanonicalCache is: this holds keys, and on a case-sensitive
            // filesystem "skins/Test" and "skins/test" are two folders with two keys. Folding case
            // here would drop the second one from every list with nothing said. Two keys that differ
            // only in case cannot both exist on Windows, so nothing there changes.
            var seen = new HashSet<string>(StringComparer.Ordinal);

            CollectFrom(SkinsDir, SelectorKind.Skin, fileName, found, seen);

            // Modes live directly under mods/, and each mode may carry its own dedicated skins folder.
            List<string> modeFolders = CollectFrom(ModsDir, SelectorKind.Mode, fileName, found, seen);
            foreach (string modeFolder in modeFolders)
                CollectFrom(Path.Combine(modeFolder, "skins"), SelectorKind.Skin, fileName, found, seen);

            found.Sort(delegate (Target a, Target b)
            {
                if (a.Kind != b.Kind) return a.Kind == SelectorKind.Skin ? -1 : 1;
                return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });
            return found;
        }

        /// <summary>Scans one container a level deep, and a level deeper through digit-named ones</summary>
        // Returns every candidate folder inspected, not just the matches, so callers walk further down
        // #33 -- an all-digit name is a hint and not a verdict
        // Steam names a Workshop container after the item's numeric id, but nothing stops an author
        // naming a plain skin or mode folder "2024" or "7"
        // This once read that name as "container" and looked only inside, so such a folder never
        // reached <see cref="Consider"/> and vanished from every list, silently
        // A digit-named folder is now offered as a target and descended into as well
        // Offering a real container costs one File.Exists that comes back false, because a container
        // carries no schema of its own. The name alone cannot tell the two apart, but the file can
        //
        // The container itself is link-checked because it is the one path here that does not arrive
        // through <see cref="SafeSubdirectories"/> -- skins\, mods\ and a mode's own skins\ are
        // composed rather than listed
        // KeyForFolder would refuse whatever came back anyway, but only after walking somebody
        // else's disk
        private static List<string> CollectFrom(string containerDir, SelectorKind kind, string fileName,
                                                List<Target> into, HashSet<string> seen)
        {
            var inspected = new List<string>();
            if (Str.IsBlank(containerDir) || !SafeDirExists(containerDir)) return inspected;

            if (PathGuard.IsLink(containerDir))
            {
                ModApiPlugin.Log.LogWarning("Not looking inside '" + containerDir +
                                            "': it is a junction or symbolic link, and this API only manages folders that really live in the game folder.");
                return inspected;
            }

            foreach (string dir in SafeSubdirectories(containerDir))
            {
                inspected.Add(dir);
                Consider(dir, kind, fileName, into, seen);

                string name = new DirectoryInfo(dir).Name;
                if (!WorkshopContainer.IsMatch(name)) continue;

                foreach (string inner in SafeSubdirectories(dir))
                {
                    inspected.Add(inner);
                    Consider(inner, kind, fileName, into, seen);
                }
            }
            return inspected;
        }

        private static void Consider(string folder, SelectorKind kind, string fileName,
                                     List<Target> into, HashSet<string> seen)
        {
            try
            {
                if (!File.Exists(Path.Combine(folder, fileName))) return;
                string key = KeyForFolder(folder);
                if (key == null || !seen.Add(key)) return;
                into.Add(new Target
                {
                    Key = key,
                    FolderPath = folder,
                    Name = new DirectoryInfo(folder).Name,
                    Kind = kind
                });
            }
            catch (Exception e)
            {
                ModApiPlugin.Log.LogWarning("Skipped '" + folder + "': " + e.Message);
            }
        }

        private static bool SafeDirExists(string path)
        {
            try { return Directory.Exists(path); }
            catch { return false; }
        }

        /// <summary>
        /// The subdirectories of a folder that are really there. Links are dropped rather than
        /// followed, which is what keeps an enumeration from wandering off the install: a junction
        /// under skins\ is listed by Directory.GetDirectories exactly like a folder, and everything
        /// downstream -- the recursion into a mode's skins\, the File.Exists, the key -- would treat
        /// its contents as install content.
        /// </summary>
        private static string[] SafeSubdirectories(string path)
        {
            string[] all;
            try { all = Directory.GetDirectories(path); }
            catch (Exception e)
            {
                ModApiPlugin.Log.LogWarning("Could not list '" + path + "': " + e.Message);
                return new string[0];
            }

            var real = new List<string>(all.Length);
            foreach (string dir in all)
            {
                if (PathGuard.IsLink(dir))
                {
                    ModApiPlugin.Log.LogWarning("Skipped '" + dir +
                                                "': it is a junction or symbolic link, and this API only manages folders that really live in the game folder.");
                    continue;
                }
                real.Add(dir);
            }
            return real.ToArray();
        }
    }
}
