using System.Drawing;

namespace Lightning;

/// <summary>Deterministic no-desktop/no-model behavioral checks for Program --self-test.</summary>
static class CommandChecks
{
    internal static void Run()
    {
        try
        {
            UnverifiedVisionGroundingNeverClicks();
            PartialFinalDedupeIsUtteranceBased();
            SpeedParsingWithCommandsAndPayload();
            CorrectionSupersedesOnce();
        }
        finally
        {
            ResetHooks();
        }
    }

    static void ResetHooks()
    {
        Actions.ResetTestOverrides();
        Model.GroundOverride = null;
    }

    static void UnverifiedVisionGroundingNeverClicks()
    {
        ResetHooks();
        const string test = nameof(UnverifiedVisionGroundingNeverClicks);
        int clicks = 0;
        Actions.CaptureScreenOverride = () => new Bitmap(4, 4);
        Actions.ForegroundWindowOverride = () => (IntPtr)42;
        Actions.ClickAtOverride = (_, _, _, _, _) => clicks++;

        (int x, int y)? point = (5, 5);
        var positive = new Brain(null);
        Model.GroundOverride = (_, _, _) => Task.FromResult(point);
        positive.InjectHeard("click save", true);
        WaitIdle(positive, test);
        Check(clicks == 0, test, "vision-only grounding dispatched an unverified click");

        var brain = new Brain(null);
        Model.GroundOverride = (_, _, _) => GroundAfterInterruptIgnoringCancellation(brain);
        brain.InjectHeard("click save", true);
        WaitIdle(brain, test);
        Check(clicks == 0, test, "late grounded point produced " + clicks + " click(s)");
    }

    static async Task<(int x, int y)?> GroundAfterInterruptIgnoringCancellation(Brain brain)
    {
        brain.Interrupt();
        await Task.Yield();
        return (5, 5);
    }

    static void PartialFinalDedupeIsUtteranceBased()
    {
        ResetHooks();
        const string test = nameof(PartialFinalDedupeIsUtteranceBased);
        var brain = new Brain(null);
        int opens = 0;
        string lastTarget = "";
        Actions.OpenTargetOverride = target =>
        {
            opens++;
            lastTarget = target;
            return true;
        };
        Actions.TypeTextOverride = (_, _, _) => { };

        brain.InjectHeard("open my notes app", false);
        brain.InjectHeard("open my notes app and type hello", false);
        brain.InjectHeard("open my notes app and type hello", true);
        WaitIdle(brain, test);
        Check(opens == 1, test, "first utterance opened " + opens + " time(s)");
        Check(lastTarget == "notepad.exe", test, "unexpected target " + lastTarget);

        brain.InjectHeard("open my notes app", false);
        brain.InjectHeard("open my notes app", true);
        WaitIdle(brain, test);
        Check(opens == 2, test, "a new utterance did not run again; opens=" + opens);
    }

    static void SpeedParsingWithCommandsAndPayload()
    {
        ResetHooks();
        const string test = nameof(SpeedParsingWithCommandsAndPayload);
        var brain = new Brain(null);
        var opened = new List<string>();
        var typed = new List<string>();
        var spoken = new List<(string text, bool fast)>();
        brain.SpeakOverride = (text, fast) => spoken.Add((text, fast));
        Actions.OpenTargetOverride = target =>
        {
            opened.Add(target);
            return true;
        };
        Actions.TypeTextOverride = (text, _, _) => typed.Add(text);

        brain.Submit("open notepad as fast as you can");
        WaitIdle(brain, test);
        Check(brain.SpeedMode, test, "suffix speed did not enable SpeedMode");
        Check(opened.Count == 1 && opened[0] == "notepad.exe", test, "suffix speed lost open action");

        brain.Submit("normal speed");
        Check(!brain.SpeedMode, test, "normal speed did not disable SpeedMode");
        brain.Submit("as fast as you can open calculator");
        WaitIdle(brain, test);
        Check(brain.SpeedMode, test, "prefix speed did not enable SpeedMode");
        Check(opened.Count == 2 && opened[1] == "calc.exe", test, "prefix speed lost open action");

        brain.Submit("normal speed");
        brain.Submit("type \"open notepad as fast as you can\"");
        WaitIdle(brain, test);
        Check(typed.Count == 1 && typed[0] == "open notepad as fast as you can", test, "quoted type payload was not preserved");
        Check(!brain.SpeedMode, test, "quoted payload toggled SpeedMode");
        Check(opened.Count == 2, test, "quoted payload was routed as open");

        brain.Submit("type quote calculator as fast as you can unquote");
        WaitIdle(brain, test);
        Check(typed.Count == 2 && typed[1] == "calculator as fast as you can", test, "dictated quoted payload was not preserved");
        Check(!brain.SpeedMode, test, "dictated quoted payload toggled SpeedMode");

        brain.Submit("say \"as fast as you can\"");
        WaitIdle(brain, test);
        Check(spoken.Count > 0 && spoken[spoken.Count - 1].text == "as fast as you can", test, "quoted say payload was not preserved");
        Check(!brain.SpeedMode, test, "quoted say payload toggled SpeedMode");

        brain.Submit("type hello as fast as you can");
        WaitIdle(brain, test);
        Check(typed.Count == 3 && typed[2] == "hello", test, "unquoted suffix speed was not stripped from type payload");
        Check(brain.SpeedMode, test, "unquoted suffix speed did not accelerate type");

        brain.Submit("normal speed");
        brain.Submit("lightning mode");
        Check(brain.SpeedMode, test, "lightning mode was consumed as a wake word");
    }

    static void CorrectionSupersedesOnce()
    {
        ResetHooks();
        const string test = nameof(CorrectionSupersedesOnce);
        var brain = new Brain(null);
        int chrome = 0, notepad = 0;
        Actions.OpenTargetOverride = target =>
        {
            if (target == "chrome.exe") chrome++;
            if (target == "notepad.exe") notepad++;
            return true;
        };

        brain.InjectHeard("open chrome", false);
        WaitIdle(brain, test);
        brain.InjectHeard("no open notepad", false);
        brain.InjectHeard("no open notepad", false);
        brain.InjectHeard("no open notepad", true);
        WaitIdle(brain, test);

        Check(chrome == 1, test, "original open count changed unexpectedly: " + chrome);
        Check(notepad == 1, test, "corrected open ran " + notepad + " time(s)");
    }

    static void WaitIdle(Brain brain, string test)
    {
        if (!brain.WhenIdleForTests().Wait(TimeSpan.FromSeconds(2)))
            throw new InvalidOperationException(test + ": timed out waiting for fake work");
    }

    static void Check(bool condition, string test, string detail)
    {
        if (!condition) throw new InvalidOperationException("CommandChecks." + test + ": " + detail);
    }
}
