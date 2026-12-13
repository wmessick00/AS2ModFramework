using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace AS2.ModApi
{
    /// <summary>The rules, applied wherever this API turns a caller-supplied name into a path</summary>
    // Every name reaching these methods is less trusted than it looks
    // Storage keys are built from Workshop folder names their authors chose. Data file names are
    // built by third-party plugins, sometimes out of those same keys
    // Path.Combine returns an absolute second argument whole and throws the first away, so one
    // unchecked name lands a write meant for BepInEx\data somewhere else entirely
    // IsPlainFileName checks a file name. TargetResolver.FolderForKey is the same idea in the
    // game-root direction
    // IsLink and LinkedSegment answer the half of containment no string handling can: whether a
    // path that reads as inside the install actually leads there
    internal static class PathGuard
    {
        /// <summary>Every character a plain file name may not carry, written out rather than asked for</summary>
        // #54. This was Path.GetInvalidFileNameChars(), and the separators below were tested by
        // hand precisely because Mono decides that array's contents by platform -- the reasoning
        // was right, and it was applied to three characters out of the set
        // Windows returns about 40. Mono on Linux returns two, NUL and '/', and Audiosurf 2 is
        // commonly played on Linux through Proton with this framework under it. So a Workshop key
        // or a third-party data file name carrying '*', '?', '"', '<', '>' or '|' passed there and
        // failed here: the guard that answers "is this a bare, unambiguous file name" gave two
        // different answers depending on where the game was running
        // Written out, it is the same answer everywhere. The check in tests/ asserts this covers
        // everything the running platform would itself have rejected, so the list cannot fall
        // behind the array it replaced
        private static readonly char[] Disallowed = BuildDisallowed();

        private static char[] BuildDisallowed()
        {
            // 0 to 31 are the control characters. Win32 refuses them in a file name, and a name
            // carrying one arrives in a log line or a message box as something unreadable wherever
            // it does not.
            var bad = new List<char>();
            for (int c = 0; c < 32; c++) bad.Add((char)c);

            // The separators and the stream qualifier are here as well as tested by name below, so
            // this array is the whole answer on its own and a reader does not have to hold both
            // halves at once. The rest are the wildcards and the redirection characters Win32
            // reserves.
            bad.AddRange(new[] { '"', '<', '>', '|', '*', '?', ':', '/', '\\' });
            return bad.ToArray();
        }

        /// <summary>The set <see cref="IsPlainFileName"/> refuses, for the check that keeps it honest</summary>
        // Handed out as a copy. A check that could edit the guard's own array would be checking
        // whatever it had just written
        internal static char[] DisallowedCharacters() { return (char[])Disallowed.Clone(); }

        /// <summary>Whether a name is a single file name and nothing more</summary>
        // No directory separator, no drive or stream qualifier, not "." or "..", and not a device
        // The three separators are still tested by name, ahead of the array, because they are the
        // characters containment depends on and a failure on one should read that way
        // <see cref="Disallowed"/> catches the rest -- control characters, wildcards -- which matter
        // for a well-formed path rather than for escaping one
        // The dot names need spelling out separately: they contain no invalid character at all
        // Nor do the device names, and those fail worse (see <see cref="IsDeviceName"/>)
        // Nor does a name ending in a dot or a space (see <see cref="EndsInWhatWin32Strips"/>)
        internal static bool IsPlainFileName(string name)
        {
            if (Str.IsBlank(name)) return false;
            if (name == "." || name == "..") return false;
            if (name.IndexOf('/') >= 0 || name.IndexOf('\\') >= 0 || name.IndexOf(':') >= 0) return false;
            if (IsDeviceName(name)) return false;
            if (EndsInWhatWin32Strips(name)) return false;
            return name.IndexOfAny(Disallowed) < 0;
        }

        /// <summary>Whether a name ends in a dot or a space, which Win32 drops before it opens anything</summary>
        // #88. "settings.json." and "settings.json " open settings.json, and "Foo." opens Foo, so two
        // keys a mod holds apart land on one file and one skin's settings overwrite another's
        // Proton keeps the three names apart, so without this the guard answers differently by
        // platform -- the same split #54 closed for the character list
        // Leading spaces are kept: Win32 does not strip them, so " Foo" is its own file and refusing
        // it would only break a mod whose data file already has that name
        private static bool EndsInWhatWin32Strips(string name)
        {
            char last = name[name.Length - 1];
            return last == '.' || last == ' ';
        }

        /// <summary>The device names that are a fixed word. The numbered ports are IsPortName's</summary>
        private static readonly string[] DeviceNames = { "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$" };

        /// <summary>Whether Win32 opens a device rather than a file for this name</summary>
        // #15 -- a mod that writes to a device gets no exception and no file. The write reports
        // success, the bytes go nowhere, and the next launch reads back nothing
        // Every other rejection here stops a write landing in the wrong place. This one stops a
        // write landing nowhere at all
        // The name is often not the mod author's own: AS2Paths.DataFile documents the temptation to
        // name a per-skin file after its storage key, and a key comes from a Workshop folder name
        // Win32 tests the part before the first dot, spaces ignored, so "nul", "NUL", "nul.json",
        // "nul." and "nul .txt" are one device. The whole part must match, so "console.json" and
        // "nullable.json" are ordinary files
        //
        // How far it reaches is not the same on every machine, which is why this refuses by name
        // rather than trying the write and reading the result:
        //     Microsoft's docs, and Windows 10    nul -> device, nul.json -> device
        //     Windows 11 build 26200              nul -> device, nul.json -> ordinary file
        // Checked through cmd.exe and File.WriteAllText together, so it is Windows and not one
        // runtime (see DeviceWritesReallyDisappear in tests/AS2.ModApi.Tests)
        // One player's saved settings survive and another player's do not
        private static bool IsDeviceName(string name)
        {
            int dot = name.IndexOf('.');
            string stem = (dot < 0 ? name : name.Substring(0, dot)).Trim();
            if (stem.Length == 0) return false;

            for (int i = 0; i < DeviceNames.Length; i++)
                if (string.Equals(stem, DeviceNames[i], StringComparison.OrdinalIgnoreCase)) return true;

            return IsPortName(stem);
        }

        /// <summary>
        /// The serial and parallel port devices, COM0-COM9 and LPT0-LPT9.
        ///
        /// Windows also accepts a superscript digit for the first three of each. That is the one part
        /// of this rule a reader would take for a typo, so the three code points are named rather
        /// than typed: every source file here stays ASCII.
        /// </summary>
        private static bool IsPortName(string stem)
        {
            const char SuperscriptOne = (char)0x00B9;
            const char SuperscriptTwo = (char)0x00B2;
            const char SuperscriptThree = (char)0x00B3;

            if (stem.Length != 4) return false;

            bool port = stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
                     || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase);
            if (!port) return false;

            char c = stem[3];
            if (c >= '0' && c <= '9') return true;
            return c == SuperscriptOne || c == SuperscriptTwo || c == SuperscriptThree;
        }

        /// <summary>Whether a folder is a junction, a symbolic link or any other reparse point</summary>
        // A name that can lead somewhere other than where it is spelled
        // Containment everywhere else compares strings, and a string comparison cannot see a link
        // "<game>\skins\Foo" is lexically inside the install whether the folder is really there or
        // is a junction to D:\somewhere-else, and GetDirectories and File.Exists follow it either way
        // Creating a junction on Windows needs no elevation, so this is not a privileged trick
        // Win32 GetFileAttributes reports the link's own attributes rather than its target's, which
        // is what makes this answerable -- resolving to the target needs .NET 6 or P/Invoke, and
        // this assembly has neither
        // A path that cannot be read counts as a link. A guard that cannot answer has to refuse, or
        // a failed attribute read quietly switches the check off
        // Only "it is not there" counts as "not a link", because callers legitimately ask about
        // folders that do not exist yet -- a Workshop item still downloading, a key out of saved JSON
        internal static bool IsLink(string path)
        {
            if (Str.IsBlank(path)) return false;
            try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
            catch { return true; }
        }

        /// <summary>The first linked component below the root, or null when the path is all real</summary>
        // Every component matters, not just the last. A junction at "skins\Foo" leads as far out as
        // one at "skins\Foo\Bar\Baz"
        // The walk starts below the root, because the root is not ours to judge. BepInEx resolves it
        // from the running process, and a Steam library reached through a junction -- a second
        // drive, an install moved to make room -- is somebody's ordinary setup
        // <paramref name="rootPrefix"/> must already end in a separator, and
        // <paramref name="fullPath"/> must already have passed the lexical containment test
        // This answers the question that test cannot
        internal static string LinkedSegment(string fullPath, string rootPrefix)
        {
            if (Str.IsBlank(fullPath) || Str.IsBlank(rootPrefix)) return null;

            for (int i = rootPrefix.Length; i <= fullPath.Length; i++)
            {
                if (i < fullPath.Length && !IsSeparator(fullPath[i])) continue;

                string sofar = fullPath.Substring(0, i);
                if (sofar.Length <= rootPrefix.Length) continue;              // the root itself
                if (IsSeparator(sofar[sofar.Length - 1])) continue;           // a trailing separator
                if (IsLink(sofar)) return sofar;
            }
            return null;
        }

        private static bool IsSeparator(char c)
        {
            return c == Path.DirectorySeparatorChar || c == Path.AltDirectorySeparatorChar;
        }

        /// <summary>Opens a file for reading, and only if it really lives inside the root</summary>
        // #56. LinkedSegment answers about a path. This answers about a file, which is a different
        // question and the one a caller actually has
        // The gap it closes: every other guard here proves containment, hands the caller a string,
        // and the caller opens it a moment later. Proving something about a name at one instant
        // does not preserve it across the file operation that follows, and a junction on Windows
        // needs no elevation to create. A Workshop folder mid-download is a folder changing under
        // the check already -- TargetResolver's own comments say so
        //
        // The order is the whole point, and it is the opposite of the obvious one:
        //
        //   1. Open first. On Windows a handle held without delete sharing pins the file: it
        //      cannot be renamed or deleted while this is open, so nothing can be swapped in
        //      underneath it after this line
        //   2. Check second, against the path the handle was opened from. A parent component
        //      swapped to a junction before the open means the open followed it -- and the check
        //      then sees the junction and this refuses, having read nothing
        //   3. Read from the returned stream. Never re-derive the path and open it again; that
        //      puts the window straight back
        //
        // Checking first and opening second is the bug, not the fix: it leaves exactly the window
        // between the two that this exists to remove
        //
        // A component swapped to a junction *after* the open makes this refuse a file that was
        // legitimate. That is the safe direction to be wrong in, and it costs a schema reload
        //
        // FileShare.Read, not ReadWrite: sharing the write is sharing the delete, and the delete is
        // what the pin is for. An author editing the file while the game runs sees one refused read
        // and the next one works
        //
        // Returns null for every refusal and every failure, the same way the guards above do. The
        // caller cannot act differently on "not there" and "not allowed", and a guard that throws
        // inside somebody's game is a guard that takes the game down
        internal static FileStream OpenContained(string fullPath, string rootPrefix)
        {
            if (Str.IsBlank(fullPath) || Str.IsBlank(rootPrefix)) return null;

            FileStream stream = null;
            try
            {
                stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);

                string linked = LinkedSegment(fullPath, rootPrefix);
                if (linked != null)
                {
                    stream.Dispose();
                    ModApiPlugin.Log.LogWarning(
                        "Refusing to read '" + fullPath + "': '" + linked + "' is a junction or "
                        + "symbolic link, and this API does not follow one -- it cannot tell where "
                        + "the link really leads.");
                    return null;
                }

                // #84. The check above asks the disk about the path now, and the open it follows may
                // have gone through a link that is no longer there. This asks the handle
                string lives = LivesOutside(stream, rootPrefix);
                if (lives != null)
                {
                    stream.Dispose();
                    ModApiPlugin.Log.LogWarning(
                        "Refusing to read '" + fullPath + "': the file that was opened is at '" + lives
                        + "', outside the install, so a link was followed on the way to it even though "
                        + "none can be seen there now.");
                    return null;
                }

                return stream;
            }
            catch (Exception e)
            {
                if (stream != null) { try { stream.Dispose(); } catch { /* already failing */ } }

                // Absent is the ordinary case and says nothing worth a line in somebody's log.
                if (!(e is FileNotFoundException) && !(e is DirectoryNotFoundException))
                    ModApiPlugin.Log.LogWarning("Could not open " + fullPath + ": " + e.Message);

                return null;
            }
        }

        // ---- Where the handle really is -----------------------------------------------------------
        //
        // #84. OpenContained opens first so that nothing can be swapped in under the handle, then asks
        // LinkedSegment whether any component of the path is a link. That second question is about
        // the path as it is now, and the open was about the path as it was a moment earlier. A parent
        // that was a junction at the open and an ordinary folder by the check -- another process, a
        // Workshop sync, a script on a Proton install, swapping it in and back within milliseconds --
        // makes the open follow the link and the check find nothing. The caller is handed a stream on
        // a file outside the install, proved contained. It is the mirror of #56: that one was a link
        // swapped in after the check, this is one swapped out before it
        //
        // Nothing that looks at the path can close this, because the path is the thing that changed
        // back. The handle is the one witness that did not. Windows will say where an open handle
        // really lives, and that answer does not depend on how the name resolves afterwards
        //
        // The root is asked the same way, and the handle is compared to that rather than to the
        // string the caller gave. A Steam library on a second drive reached through a junction is
        // somebody's ordinary setup, the root is not ours to judge (see LinkedSegment), and a name
        // spelled with 8.3 short names or a mapped drive letter has a different spelling from what
        // the OS reports for it. The OS spells both the same way
        //
        // Both lookups are replaceable, for the same reason FilePresence's probe is in the sibling
        // repository: the case worth checking is a link that has already gone, and nobody can stage
        // that on a runner. And both answer null when they cannot tell -- off Windows, where there is
        // no such call, or when the call fails -- in which case this check says nothing and the one
        // above stands alone, exactly as it did. A lookup that cannot answer is not a reason to
        // refuse every read the API makes

        /// <summary>Where an open file really is, or null when that cannot be told</summary>
        internal static Func<FileStream, string> HandlePathOf = NativeHandlePath;

        /// <summary>Where a folder really is, spelled the way <see cref="HandlePathOf"/> spells it, or null</summary>
        internal static Func<string, string> FolderPathOf = NativeFolderPath;

        /// <summary>The place the handle really is when that is not inside the root, or null</summary>
        // Null for "inside it" and for "cannot tell". Containment is the whole of what is asked: the
        // guarantee is that a key cannot reach outside the install. Whether the file is spelled the
        // way the caller wrote it is not, and asking would refuse a path that carries a short name
        private static string LivesOutside(FileStream stream, string rootPrefix)
        {
            string actual, root;
            try
            {
                actual = HandlePathOf(stream);
                if (actual == null) return null;

                root = FolderPathOf(rootPrefix);
                if (root == null) return null;
            }
            catch
            {
                return null;
            }

            return IsInside(actual, root) ? null : actual;
        }

        /// <summary>Whether a path is under a folder, comparing both the way Windows does</summary>
        internal static bool IsInside(string path, string folder)
        {
            string prefix = Separated(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return Separated(path).StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        private static string Separated(string path)
        {
            return path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        }

        /// <summary>Windows's own spelling of a path, without the prefix it adds, or null if it is not one we know</summary>
        // The call answers \\?\C:\dir\file, and \\?\UNC\server\share\file for a share. Anything
        // else is not read: a string this does not recognise is not one to compare against
        internal static string WithoutPrefix(string raw)
        {
            if (raw == null) return null;

            const string Unc = @"\\?\UNC\";
            const string Dos = @"\\?\";

            if (raw.StartsWith(Unc, StringComparison.OrdinalIgnoreCase)) return @"\\" + raw.Substring(Unc.Length);

            if (raw.StartsWith(Dos, StringComparison.Ordinal))
            {
                string rest = raw.Substring(Dos.Length);
                bool drive = rest.Length >= 3 && char.IsLetter(rest[0]) && rest[1] == ':' && rest[2] == '\\';
                return drive ? rest : null;
            }

            return null;
        }

        private static bool OnWindows { get { return Path.DirectorySeparatorChar == '\\'; } }

        private static string NativeHandlePath(FileStream stream)
        {
            if (!OnWindows) return null;

            try { return FinalPath(stream.SafeFileHandle.DangerousGetHandle()); }
            catch { return null; }
        }

        private static string NativeFolderPath(string folder)
        {
            if (!OnWindows) return null;

            IntPtr handle = IntPtr.Zero;
            try
            {
                // No access at all, which is all a final path needs, and every sharing mode so that
                // asking never fails because somebody else has the folder open. A folder is only
                // opened with the backup-semantics flag
                handle = CreateFileW(folder, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
                if (handle == InvalidHandle) { handle = IntPtr.Zero; return null; }

                return FinalPath(handle);
            }
            catch
            {
                return null;
            }
            finally
            {
                if (handle != IntPtr.Zero) CloseHandle(handle);
            }
        }

        private static string FinalPath(IntPtr handle)
        {
            var buffer = new StringBuilder(512);
            uint length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);

            // A result at or past the buffer is the size it needed, counting the terminator
            if (length >= buffer.Capacity)
            {
                buffer = new StringBuilder((int)length + 1);
                length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
            }

            if (length == 0 || length >= buffer.Capacity) return null;

            return WithoutPrefix(buffer.ToString());
        }

        private static readonly IntPtr InvalidHandle = new IntPtr(-1);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(IntPtr file, StringBuilder path, uint length, uint flags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr security,
                                                  uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);
    }
}
