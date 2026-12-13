using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace AS2.ModApi
{
    /// <summary>The one "Mod Menu" button inside the game's settings dialog, and the hub it opens</summary>
    // Belongs to the framework, not to any one mod. The settings dialog has room for exactly one
    // extra button, so every mod adding its own overflows the row after the second and orders them
    // by plugin load order
    // The API owns the button and mods register an entry:
    //     AS2ModMenu.Register("Skin and Mode Settings", "Configure skins and modes.", OpenMyPanel);
    // Listed alphabetically, so the menu does not reshuffle when load order changes
    public static class AS2ModMenu
    {
        private static IDisposable _inputLock;
        private static Vector2 _scroll;

        /// <summary>Whether the hub itself is on screen</summary>
        public static bool IsOpen { get; private set; }

        /// <summary>Adds an entry. Safe to call from any thread</summary>
        // Registering the same title twice from the same mod replaces the first, so a plugin that
        // reloads is not listed twice. A title another mod already holds is listed as
        // "Title (YourAssembly)" instead of taking its place #81
        // The caller is the assembly that calls this. NoInlining is what makes that true: an inlined
        // Register would be asked about, and would answer with, its caller's caller
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Register(string title, string description, Action open)
        {
            ModMenuRegistry.Register(title, description, open, CallerName(Assembly.GetCallingAssembly()));
        }

        /// <summary>Removes the calling mod's entry by title. Safe to call from any thread</summary>
        // Another mod's entry of the same title is left where it is #81
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Unregister(string title)
        {
            ModMenuRegistry.Unregister(title, CallerName(Assembly.GetCallingAssembly()));
        }

        /// <summary>
        /// The assembly's simple name. Not its full name, because a plugin that reloads comes back as
        /// a new assembly with the same name and a new identity, and that is the case this exists to
        /// recognise
        /// </summary>
        private static string CallerName(Assembly caller)
        {
            try { return caller.GetName().Name; }
            catch { return ""; }
        }

        /// <summary>Opens the hub. Main thread only, unlike Register</summary>
        // It takes the game's input lock, and the drawing state it sets is read by OnGUI
        public static void Open()
        {
            if (IsOpen) return;
            IsOpen = true;
            _scroll = Vector2.zero;
            _inputLock = AS2Input.Lock();
        }

        public static void Close()
        {
            if (!IsOpen) return;
            IsOpen = false;
            if (_inputLock != null) { _inputLock.Dispose(); _inputLock = null; }
        }

        /// <summary>Called from the API plugin's OnGUI. Mods should not call this</summary>
        internal static void Draw()
        {
            if (IsOpen) { DrawHub(); return; }

            // The button only exists inside the game's own settings dialog.
            if (ModMenuRegistry.Snapshot.Length > 0 && AS2Ui.SettingsDialogOpen
                && AS2Ui.Button(AS2Ui.EntryButtonRect, "Mod Menu"))
                Open();
        }

        private static void DrawHub()
        {
            // A mod that opened its own panel from here has taken over the screen; stand aside.
            if (!AS2Ui.SettingsDialogOpen) { Close(); return; }

            // One read of the snapshot for the whole frame. Reading it again further down would let
            // a registration from another thread land between the count in the header and the loop
            // that draws the rows, and IMGUI replays this structure for the input and Repaint events
            // of the same frame -- so the count, the scroll content and the rows all have to come
            // from one list.
            ModMenuEntry[] entries = ModMenuRegistry.Snapshot;

            Rect dialog = AS2Ui.DialogRect;
            float u = AS2Ui.Unit;

            AS2Ui.Fill(AS2Ui.FullScreen, AS2Ui.Backdrop);
            AS2Ui.Panel(dialog);

            // Use the shared panel geometry and measure each card from its registered text.
            float headerH = AS2Ui.Header(dialog, "Mod Menu",
                                         entries.Length + " installed mod" + (entries.Length == 1 ? "" : "s"));

            Rect body = AS2Ui.BodyRect(dialog, headerH, AS2Ui.FooterHeight);

            DrawEntries(body, entries, u);

            if (AS2Ui.Button(AS2Ui.FooterButtonRect(dialog, 200f, true), "Close"))
                Close();

            Event e2 = Event.current;
            if (e2 != null && e2.type == EventType.KeyDown && e2.keyCode == KeyCode.Escape)
            {
                Close();
                e2.Use();
            }
        }

        private struct EntryHeight
        {
            internal float Title;
            internal float Description;
        }

        private static EntryHeight[] _entryHeights = new EntryHeight[0];

        private static void DrawEntries(Rect body, ModMenuEntry[] entries, float unit)
        {
            float paddingX = 24f * unit;
            float paddingY = 16f * unit;
            float lineGap = 6f * unit;
            float rowGap = 12f * unit;
            float textWidth = Mathf.Max(0f, AS2Ui.ScrollRowsWidth(body) - 2f * paddingX);
            if (_entryHeights.Length < entries.Length) _entryHeights = new EntryHeight[entries.Length];

            float contentHeight = 0f;
            for (int i = 0; i < entries.Length; i++)
            {
                float title = Mathf.Ceil(AS2Ui.TextHeight(AS2Ui.LabelWrap, entries[i].Title, textWidth));
                float description = Mathf.Ceil(AS2Ui.TextHeight(AS2Ui.DimWrap, entries[i].Description, textWidth));
                _entryHeights[i] = new EntryHeight { Title = title, Description = description };
                contentHeight += title + description + (description > 0f ? lineGap : 0f) + 2f * paddingY + rowGap;
            }

            Rect content = AS2Ui.BeginScroll(body, ref _scroll, Mathf.Max(0f, contentHeight - rowGap));
            try
            {
                float y = 0f;
                for (int i = 0; i < entries.Length; i++)
                {
                    ModMenuEntry entry = entries[i];
                    EntryHeight height = _entryHeights[i];
                    float gap = height.Description > 0f ? lineGap : 0f;
                    float rowHeight = height.Title + height.Description + gap + 2f * paddingY;
                    var row = new Rect(0f, y, content.width, rowHeight);

                    if (AS2Ui.Button(row, ""))
                    {
                        Close();
                        try { entry.Open(); }
                        catch (Exception e) { ModApiPlugin.Log.LogError("Mod Menu entry '" + entry.Title + "' threw on open: " + e); }
                    }

                    float textY = y + paddingY;
                    if (height.Title > 0f)
                        GUI.Label(new Rect(paddingX, textY, textWidth, height.Title), entry.Title, AS2Ui.LabelWrap);
                    if (height.Description > 0f)
                        GUI.Label(new Rect(paddingX, textY + height.Title + gap, textWidth, height.Description),
                                  entry.Description, AS2Ui.DimWrap);

                    y += rowHeight + rowGap;
                }
            }
            finally { AS2Ui.EndScroll(ref _scroll); }
        }
    }
}
