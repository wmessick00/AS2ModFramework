using System.Reflection;
using static AS2.Tests.Check;

namespace AS2.ModApi.Tests
{
    /// <summary>Regression cover for #38 -- one mod's unclosed scroll view stopped every other mod</summary>
    // AS2Ui keeps one scroll view, because IMGUI keeps one clip stack and every mod draws into it
    // The bookkeeping decides what one mod's mistake costs everybody else, which is the same class
    // of bug as #16 and #26 in ConcurrencyChecks.cs
    // The rules live in ScrollTurns rather than AS2Ui so they can be exercised here. AS2Ui is IMGUI
    // end to end and needs Unity. The arbitration is arithmetic over a caller token and an event
    // number, and needs nothing. GuiEvents, which numbers the events, is arithmetic too (#89)
    // Every check below was run against the unfixed shape -- one global depth counter, healed only
    // when the frame number moved on -- before it was trusted
    // The ones that already passed against it hold the behaviour the fix had to keep
    internal static class ScrollChecks
    {
        /// <summary>
        /// A caller token, standing in for the mod assembly AS2Ui passes. ScrollTurns compares these
        /// by reference and reads a name only to write a warning, so any object serves.
        /// </summary>
        private sealed class Mod
        {
            private readonly string _name;
            internal Mod(string name) { _name = name; }
            public override string ToString() { return _name; }
        }

        internal static void Run()
        {
            ALeakedViewDoesNotStopTheNextMod();
            TheLeakWarningNamesBothMods();
            TheNextModOwnsTheViewItWasGiven();
            AModCannotNestItsOwnScrollView();
            AViewLeftOpenAcrossAFrameIsDropped();
            EndFromAModThatDoesNotHoldTheViewIsIgnored();
            EndWithNothingOpenIsIgnored();
            AnOpenThatFailedIsNeverClosed();
            AnAssemblyCallerIsNamedByItsAssemblyName();

            ALeakInTheLayoutPassIsNotNestingInTheRepaint();
            NestingInsideOneEventIsStillNesting();
            EachEventOfAFrameGetsItsOwnNumber();
            TwoCallbacksSharingOneEventHaveSeparateTurns();
        }

        // ---- Regression: issue #38 ---------------------------------------------------------------
        //
        // Each mod draws from its own OnGUI, and Unity calls those in a fixed order within one frame.
        // A mod whose OnGUI returns between BeginScroll and EndScroll -- an early return on some
        // branch, which needs no exception -- used to leave the shared depth counter standing. Every
        // later mod in that same frame then read the standing count as "you are nesting", was refused
        // its GUI.BeginScrollView, and silently stopped scrolling. Healing only when the frame number
        // changed could not help: the leaker re-leaked at the top of every frame, before anybody else
        // ran.

        private static void ALeakedViewDoesNotStopTheNextMod()
        {
            var turns = new ScrollTurns();
            var leaker = new Mod("LeakyMod");
            var victim = new Mod("TidyMod");

            ScrollBegin first = turns.Begin(leaker, 100);
            turns.Opened(true);
            True("issue #38: the first mod is given its scroll view", first.Open);

            // No End from the leaker. The next mod draws in the same frame.
            ScrollBegin second = turns.Begin(victim, 100);

            True("issue #38: a mod that leaked a scroll view does not stop the next mod scrolling",
                 second.Open);
        }

        private static void TheLeakWarningNamesBothMods()
        {
            var turns = new ScrollTurns();
            var leaker = new Mod("LeakyMod");
            var victim = new Mod("TidyMod");

            turns.Begin(leaker, 100);
            turns.Opened(true);
            ScrollBegin second = turns.Begin(victim, 100);

            string warning = second.Warning ?? "";
            True("issue #38: the warning names the mod that leaked the view -- got " + Quote(warning),
                 warning.Contains("LeakyMod"));
            True("issue #38: and the mod that had to drop it -- got " + Quote(warning),
                 warning.Contains("TidyMod"));
        }

        private static void TheNextModOwnsTheViewItWasGiven()
        {
            var turns = new ScrollTurns();
            var leaker = new Mod("LeakyMod");
            var victim = new Mod("TidyMod");

            turns.Begin(leaker, 100);
            turns.Opened(true);
            turns.Begin(victim, 100);
            turns.Opened(true);

            ScrollEnd end = turns.End(victim, 100);

            True("issue #38: and the view it was given is its own to close", end.Close);
            Null("issue #38: which is no misuse, so it warns about nothing", end.Warning);
        }

        // ---- The behaviour the fix had to keep ---------------------------------------------------

        private static void AModCannotNestItsOwnScrollView()
        {
            var turns = new ScrollTurns();
            var mod = new Mod("NestingMod");

            turns.Begin(mod, 100);
            turns.Opened(true);
            ScrollBegin inner = turns.Begin(mod, 100);

            False("a mod that nests its own scroll view is refused the inner one", inner.Open);
            True("and is told which mod did it -- got " + Quote(inner.Warning),
                 (inner.Warning ?? "").Contains("NestingMod"));

            // The inner End closes the inner call, not the view the outer call opened.
            False("closing the inner call does not close the outer view", turns.End(mod, 100).Close);
            True("which the outer End still closes", turns.End(mod, 100).Close);
        }

        private static void AViewLeftOpenAcrossAFrameIsDropped()
        {
            var turns = new ScrollTurns();
            var mod = new Mod("LeakyMod");

            turns.Begin(mod, 100);
            turns.Opened(true);

            // Nobody else draws, so only the next frame can notice.
            ScrollBegin next = turns.Begin(mod, 101);

            True("a view left open across a frame is dropped and the caller drawn again", next.Open);
            True("with a warning that names the mod -- got " + Quote(next.Warning),
                 (next.Warning ?? "").Contains("LeakyMod"));
        }

        private static void EndFromAModThatDoesNotHoldTheViewIsIgnored()
        {
            var turns = new ScrollTurns();
            var owner = new Mod("OwnerMod");
            var stray = new Mod("StrayMod");

            turns.Begin(owner, 100);
            turns.Opened(true);

            ScrollEnd wrong = turns.End(stray, 100);

            False("EndScroll from a mod that does not hold the view closes nothing", wrong.Close);
            True("and says which mod does hold it -- got " + Quote(wrong.Warning),
                 (wrong.Warning ?? "").Contains("OwnerMod"));
            True("while the mod that holds it can still close it", turns.End(owner, 100).Close);
        }

        private static void EndWithNothingOpenIsIgnored()
        {
            var turns = new ScrollTurns();
            var mod = new Mod("EagerMod");

            ScrollEnd end = turns.End(mod, 100);

            False("EndScroll with no view open closes nothing", end.Close);
            True("and names the mod that called it -- got " + Quote(end.Warning),
                 (end.Warning ?? "").Contains("EagerMod"));
        }

        private static void AnOpenThatFailedIsNeverClosed()
        {
            var turns = new ScrollTurns();
            var mod = new Mod("UnluckyMod");

            turns.Begin(mod, 100);
            turns.Opened(false);   // GUI.BeginScrollView threw, so there is nothing to close

            False("a scroll view that never opened is never closed", turns.End(mod, 100).Close);
        }

        private static void AnAssemblyCallerIsNamedByItsAssemblyName()
        {
            var turns = new ScrollTurns();
            Assembly self = typeof(ScrollChecks).Assembly;

            // The real caller is always an assembly, and a name read off one has to survive the trip
            // into a warning. Any misuse will do to produce one.
            ScrollEnd end = turns.End(self, 100);

            True("an assembly caller is named by its assembly name -- got " + Quote(end.Warning),
                 (end.Warning ?? "").Contains(self.GetName().Name));
        }

        // ---- Regression: issue #89 ---------------------------------------------------------------
        //
        // A turn was scoped to Time.frameCount, and Unity calls OnGUI several times a frame -- Layout,
        // then Repaint, and more for input -- with the same frame number each time. A view a mod left
        // open in the Layout pass therefore read as that mod nesting its lists in the Repaint pass,
        // and its list drew unclipped. GuiEvents numbers events instead. The values are Unity's
        // EventType numbers, which AS2Ui passes as rawType.

        private const int Repaint = 7;
        private const int Layout = 8;
        private const int MouseMove = 2;

        private static void ALeakInTheLayoutPassIsNotNestingInTheRepaint()
        {
            var turns = new ScrollTurns();
            var events = new GuiEvents();
            var mod = new Mod("LeakyMod");

            turns.Begin(mod, events.Current(100, Layout));
            turns.Opened(true);

            // No End: the mod's OnGUI returned early in the Layout pass. Same frame, next event.
            ScrollBegin repaint = turns.Begin(mod, events.Current(100, Repaint));

            True("issue #89: a view a mod leaked in the Layout pass does not refuse it one in the Repaint pass",
                 repaint.Open);
            True("issue #89: and the warning calls it a leak from an earlier event -- got " + Quote(repaint.Warning),
                 (repaint.Warning ?? "").Contains("earlier OnGUI invocation"));
        }

        private static void NestingInsideOneEventIsStillNesting()
        {
            var turns = new ScrollTurns();
            var events = new GuiEvents();
            var mod = new Mod("NestingMod");

            turns.Begin(mod, events.Current(100, Repaint));
            turns.Opened(true);
            ScrollBegin inner = turns.Begin(mod, events.Current(100, Repaint));

            False("issue #89: a second BeginScroll in the same event is still nesting, and still refused", inner.Open);
            True("issue #89: and the warning identifies the current invocation -- got " + Quote(inner.Warning),
                 (inner.Warning ?? "").Contains("this OnGUI invocation"));
        }

        private static void EachEventOfAFrameGetsItsOwnNumber()
        {
            var events = new GuiEvents();

            int layout = events.Current(100, Layout);
            int sameLayout = events.Current(100, Layout);
            int move = events.Current(100, MouseMove);
            int secondLayout = events.Current(100, Layout);
            int repaint = events.Current(100, Repaint);
            int nextFrame = events.Current(101, Repaint);

            True("issue #89: two calls inside one event get one number", layout == sameLayout);
            True("issue #89: Layout, MouseMove, Layout and Repaint in one frame are four events",
                 layout != move && move != secondLayout && secondLayout != repaint && layout != secondLayout);
            True("issue #89: and the same event type in the next frame is a new event", nextFrame != repaint);
        }

        private static void TwoCallbacksSharingOneEventHaveSeparateTurns()
        {
            var turns = new ScrollTurns();
            var events = new GuiEvents();
            var mod = new Mod("SameAssembly");

            events.BeginInvocation();
            turns.Begin(mod, events.Current(100, Repaint));
            turns.Opened(true);

            events.BeginInvocation();
            int second = events.Current(100, Repaint);
            True("issue #89: a second OnGUI in the same event can open a view", turns.Begin(mod, second).Open);
            turns.Opened(true);
            False("issue #89: real nesting within the second callback is still refused",
                  turns.Begin(mod, events.Current(100, Repaint)).Open);
            False("issue #89: ending the nested call leaves the outer view open", turns.End(mod, second).Close);

            events.BeginInvocation();
            False("issue #89: EndScroll cannot pop a view from a previous callback",
                  turns.End(mod, events.Current(100, Repaint)).Close);
        }

        /// <summary>A warning as it should read inside a failure message</summary>
        private static string Quote(string warning)
        {
            return warning == null ? "<null>" : "'" + warning + "'";
        }
    }
}
