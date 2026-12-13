using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace AS2.ModApi
{
    /// <summary>Remembers the last identifier the game reported for each local song path</summary>
    internal sealed class SongKeyHistory
    {
        private readonly object _gate = new object();
        private readonly Func<string> _dataFile;
        private readonly Dictionary<string, string> _known = new Dictionary<string, string>(
            Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        private string _file;
        private bool _loaded;
        private bool _invalid;
        private bool _dirty;

        internal SongKeyHistory(Func<string> dataFile) { _dataFile = dataFile; }

        internal string Resolve(string path, string identifier)
        {
            lock (_gate)
            {
                if (!_loaded && !_invalid) Load();

                string previous;
                _known.TryGetValue(path, out previous);
                if (!string.IsNullOrEmpty(identifier) && identifier != previous)
                {
                    _known[path] = identifier;
                    _dirty = true;
                }

                if (_dirty && _loaded && AS2Store.WriteAtomic(_file, Serialize()))
                    _dirty = false;

                return string.IsNullOrEmpty(identifier) ? previous ?? path : identifier;
            }
        }

        private void Load()
        {
            if (_file == null) _file = _dataFile();
            string contents;
            if (!AS2Store.TryRead(_file, out contents)) return;

            try
            {
                var stored = new Dictionary<string, string>(_known.Comparer);
                using (var reader = new StringReader(contents ?? ""))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        string[] fields = line.Split('\t');
                        if (fields.Length != 2) throw new FormatException("Expected two fields per song.");
                        string path = Decode(fields[0]);
                        string identifier = Decode(fields[1]);
                        if (path.Length == 0 || identifier.Length == 0)
                            throw new FormatException("A song path or identifier is empty.");
                        stored[path] = identifier;
                    }
                }

                // Observations from a temporary read failure are newer than the disk snapshot.
                foreach (var entry in stored)
                    if (!_known.ContainsKey(entry.Key)) _known.Add(entry.Key, entry.Value);
                _loaded = true;
            }
            catch (FormatException e)
            {
                // Preserve the original file. New observations can still help in this session.
                _invalid = true;
                ModApiPlugin.Log.LogWarning("Could not parse song key history at " + _file + ": " + e.Message);
            }
        }

        private string Serialize()
        {
            var contents = new StringBuilder();
            // Base64 keeps tabs, line breaks and Unicode in song paths round-trippable.
            foreach (var entry in _known)
                contents.Append(Encode(entry.Key)).Append('\t').Append(Encode(entry.Value)).Append('\n');
            return contents.ToString();
        }

        private static string Encode(string value) { return Convert.ToBase64String(Encoding.UTF8.GetBytes(value)); }
        private static string Decode(string value) { return Encoding.UTF8.GetString(Convert.FromBase64String(value)); }
    }
}
