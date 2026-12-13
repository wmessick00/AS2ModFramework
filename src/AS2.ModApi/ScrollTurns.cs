using System.Reflection;

namespace AS2.ModApi
{
    /// <summary>What <c>AS2Ui.BeginScroll</c> should do about the one shared scroll view</summary>
    internal struct ScrollBegin
    {
        /// <summary>Whether the caller should open a scroll view of its own</summary>
        internal bool Open;

        /// <summary>What to warn about, or null when nothing is wrong</summary>
        internal string Warning;
    }

    /// <summary>What <c>AS2Ui.EndScroll</c> should do about the one shared scroll view</summary>
    internal struct ScrollEnd
    {
        /// <summary>Whether the caller should close the scroll view and draw the scrollbar</summary>
        internal bool Close;

        /// <summary>What to warn about, or null when nothing is wrong</summary>
        internal string Warning;
    }

    // Scroll view ownership
    // ===========================================================================================
    // IMGUI keeps one clip stack, so AS2Ui can have one scroll view open however many mods draw
    // #38 -- the bookkeeping used to be a global depth counter, so a mod whose OnGUI returned
    // between BeginScroll and EndScroll left it standing, and every mod drawn after it read that as
    // "you are nesting" and was refused a scroll view of its own
    // The fix is an owner: each turn carries a caller token, and AS2Ui passes the calling assembly
    // A Begin from a different mod can only mean the owner never closed its view, so the owner's
    // turn is dropped, the warning names the owner, and the new caller gets a real scroll view
    // Tokens compare by reference and are never held beyond the turn, so a mod that unloads leaves
    // nothing behind. A name is read off a token only to write a warning, so the draw path does not
    // allocate
    // A turn lasts one IMGUI event, not one frame (#89, see GuiEvents)
    // Nothing locks. OnGUI runs on the main thread only, which is the one assumption in this file
    // and the same one every GUI call in AS2Ui already makes
    // No Unity and no BepInEx here, so tests\AS2.ModApi.Tests compiles it and drives it cold
    // AS2Ui cannot go there, being IMGUI end to end, and these rules are the half a reader cannot
    // check by looking (see ScrollChecks.cs)

    /// <summary>Numbers IMGUI events, so a scroll turn can last one event rather than one frame</summary>
    // #89. A turn used to be scoped to Time.frameCount. Unity calls OnGUI several times a frame --
    // Layout, then Repaint, and more for each input event -- and every one of those calls sees the
    // same frame number, so a view a mod leaked in the Layout pass read as that same mod nesting its
    // lists in the Repaint pass. The inner call was refused GUI.BeginScrollView and its rows drew
    // unclipped from 0,0 for the rest of the frame
    // A new event is a new frame or a new event type. AS2Ui passes Event.rawType, not type: a
    // control that calls Use() changes type partway through one OnGUI call, and splitting real
    // nesting into two turns opens a second scroll view that no EndScrollView ever closes, which is
    // worse than the bug
    // AS2Ui only sees an event when a mod calls it, so ModApiPlugin's own OnGUI reports every event
    // it is handed too. Otherwise Layout, a MouseMove nobody drew in, and Layout again would read as
    // one event
    // What this cannot do is tell two OnGUI calls inside one event apart. Unity hands every
    // MonoBehaviour the same event, and nothing public says which one is drawing, so one mod with
    // two MonoBehaviours, one leaking and one drawing after it, still reads as nesting there. The
    // nesting warning says so
    internal sealed class GuiEvents
    {
        private int _count;
        private int _frame = -1;
        private int _type = -1;

        /// <summary>The number of the event in progress. It moves on when the frame or the event type does</summary>
        internal int Current(int frame, int eventType)
        {
            if (frame != _frame || eventType != _type)
            {
                _count++;
                _frame = frame;
                _type = eventType;
            }
            return _count;
        }
    }

    /// <summary>Decides whose turn the one shared scroll view is, and names the mod on a bad turn</summary>
    internal sealed class ScrollTurns
    {
        /// <summary>The caller that opened the view, or null when no view is open</summary>
        private object _owner;

        /// <summary>How many Begin calls the owner has made and not yet ended</summary>
        // More than one is the owner nesting its own lists
        // Counted here so the inner End closes the inner call, not the view the outer one opened
        private int _depth;

        /// <summary>Whether the owner's outermost Begin really opened a scroll view</summary>
        // Every entry point in AS2Ui may give up and draw nothing, so "did we open one" does not
        // follow from "was Begin called"
        // GUI.BeginScrollView and GUI.EndScrollView must balance exactly or Unity logs for the
        // rest of the session
        private bool _active;

        /// <summary>The IMGUI event the owner opened its view in, numbered by <see cref="GuiEvents"/></summary>
        private int _event;

        /// <summary>
        /// Claims the scroll view for <paramref name="caller"/> in IMGUI event <paramref name="imguiEvent"/>.
        /// </summary>
        internal ScrollBegin Begin(object caller, int imguiEvent)
        {
            var turn = new ScrollBegin();

            if (_depth > 0)
            {
                // The owner nesting its own lists is the one case that is not a leak. AS2Ui cannot
                // draw a scroll view inside a scroll view, so the inner list is refused -- but the
                // outer view stays open and stays the owner's, which is why the depth counts.
                // The second half of the warning is the case GuiEvents cannot tell from nesting.
                if (ReferenceEquals(_owner, caller) && _event == imguiEvent)
                {
                    _depth++;
                    turn.Warning = "AS2Ui.BeginScroll does not nest. " + Name(caller)
                                 + " already has a scroll view open in this IMGUI event, so its inner list "
                                 + "will not scroll. If it does not nest its lists, one of its OnGUI methods "
                                 + "returned without calling AS2Ui.EndScroll.";
                    return turn;
                }

                // Anyone else asking means the owner never called EndScroll. Drop its turn and give
                // this caller a real view; refusing one is what issue #38 was.
                //
                // No GUI.EndScrollView goes with this. The owner drew from its own OnGUI, that call
                // has already returned, and Unity resets the clip stack between OnGUI calls -- so
                // there is nothing left to pop, and popping anyway would take a control off some
                // other mod's stack.
                turn.Warning = "AS2Ui.BeginScroll dropped a scroll view that " + Name(_owner)
                             + (_event == imguiEvent ? " opened earlier in this IMGUI event"
                                                     : " opened in an earlier IMGUI event")
                             + " and never closed. That mod has to call AS2Ui.EndScroll on every path "
                             + "out of its OnGUI. " + Name(caller) + " gets a scroll view of its own.";
            }

            _owner = caller;
            _depth = 1;
            _event = imguiEvent;
            _active = false;

            turn.Open = true;
            return turn;
        }

        /// <summary>
        /// Records whether the owner's <c>GUI.BeginScrollView</c> call went through, which decides
        /// whether there is anything for <see cref="End"/> to close.
        /// </summary>
        internal void Opened(bool success)
        {
            _active = success;
        }

        /// <summary>Gives the scroll view back, if <paramref name="caller"/> is the one holding it</summary>
        internal ScrollEnd End(object caller)
        {
            var turn = new ScrollEnd();

            if (_depth == 0)
            {
                turn.Warning = "AS2Ui.EndScroll was called by " + Name(caller)
                             + " with no scroll view open, so it did nothing. Every EndScroll needs "
                             + "a matching BeginScroll.";
                return turn;
            }

            if (!ReferenceEquals(_owner, caller))
            {
                // Closing somebody else's view would leave that mod drawing its rows into a clip it
                // no longer has, which is the same silent breakage from the other direction.
                turn.Warning = "AS2Ui.EndScroll was called by " + Name(caller) + ", but " + Name(_owner)
                             + " holds the open scroll view. AS2Ui ignored the call.";
                return turn;
            }

            _depth--;
            if (_depth > 0) return turn;   // an inner call of the owner's own; the view stays open

            _owner = null;
            turn.Close = _active;
            _active = false;
            return turn;
        }

        /// <summary>
        /// A caller as it should read in a warning. The real token is the mod's own assembly, so its
        /// simple name is the DLL a reader has to go and look at.
        /// </summary>
        private static string Name(object caller)
        {
            if (caller == null) return "an unidentified mod";

            try
            {
                var assembly = caller as Assembly;
                string name = assembly != null ? assembly.GetName().Name : caller.ToString();
                return string.IsNullOrEmpty(name) ? "an unidentified mod" : name;
            }
            catch
            {
                // A name that throws must not cost the warning it was meant to carry.
                return "an unidentified mod";
            }
        }
    }
}
