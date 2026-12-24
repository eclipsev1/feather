using System.Text.RegularExpressions;

namespace Lightning;

/// <summary>Voice commands for the on-screen text and drawing layer.</summary>
internal static class CanvasSkill
{
    const RegexOptions Rx = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;
    static readonly TimeSpan RxTimeout = TimeSpan.FromMilliseconds(50);

    static readonly Regex WriteRx = new(@"^(?:write|put|show|display|print)\s+(.+?)\s+on\s+(?:the\s+)?screen$", Rx, RxTimeout);
    static readonly Regex ShowRx = new(@"^(?:show|display)\s+(?:that|it|the answer)(?:\s+on\s+(?:the\s+)?screen)?$", Rx, RxTimeout);
    static readonly Regex BiggerRx = new(@"^(?:make\s+(?:it|that|the\s+text)\s+)?(?:bigger|larger|zoom\s+in)$", Rx, RxTimeout);
    static readonly Regex SmallerRx = new(@"^(?:make\s+(?:it|that|the\s+text)\s+)?(?:smaller|zoom\s+out)$", Rx, RxTimeout);
    static readonly Regex MoveRx = new(@"^move\s+(?:it|that|the\s+text)\s+(up|down|left|right)(?:\s+a\s+(?:bit|little))?$", Rx, RxTimeout);
    static readonly Regex AnnotateRx = new(@"^(?:annotate|label)\s+(?:this|here|it)(?:\s+(?:as|with))?\s+(.+)$", Rx, RxTimeout);
    static readonly Regex EraseLastRx = new(@"^(?:erase|remove|delete)\s+(?:that|it|the\s+text|the\s+last\s+thing|the\s+arrow|the\s+circle|the\s+annotation|the\s+drawing)$", Rx, RxTimeout);
    static readonly Regex ClearShapesRx = new(@"^(?:clear|erase)\s+(?:the\s+)?(?:drawings?|shapes?)$", Rx, RxTimeout);
    static readonly Regex ClearAllRx = new(@"^(?:clear|erase)\s+(?:the\s+)?(?:screen|board|overlay|everything)$", Rx, RxTimeout);
    static readonly Regex DrawRx = new(@"^(?:(?<markverb>mark)|draw)\s+(?:with\s+(?:a\s+)?(?<marker>marker)\s+)?(?:a\s+|an\s+)?(circle|box|rectangle|underline|arrow|line|check|tick|cross|x)(?:\s+(?:in\s+)?(red|green|blue|gold|yellow|white|cyan|orange|pink))?$", Rx, RxTimeout);
    static readonly Regex QuickShapeRx = new(@"^(circle|underline|box|arrow|highlight)\s+(?:this|here|that|it)$", Rx, RxTimeout);

    internal static bool TryHandle(string text, bool final, out string reply, out string overlay)
    {
        reply = "";
        overlay = "";
        if (!final || string.IsNullOrWhiteSpace(text)) return false;
        if (text.Length > 2000) return false;
        string input = text.Trim().TrimEnd('.', '!').Trim();
        if (input.Length == 0 || input.Length > 1000) return false;
        try
        {
            return HandleCore(input, out reply, out overlay);
        }
        catch (RegexMatchTimeoutException)
        {
            reply = "";
            overlay = "";
            return false;
        }
    }

    static bool HandleCore(string input, out string reply, out string overlay)
    {
        reply = "";
        overlay = "";
        var board = AnnotationBoard.I;

        // Check the deictic "show that/the answer on screen" form before the generic write form,
        // otherwise WriteRx captures "that"/"the answer" as literal text.
        if (ShowRx.IsMatch(input))
        {
            if (board == null) { reply = "On-screen text is not available."; return true; }
            string current = board.CurrentText;
            if (current.Length == 0) { reply = "There's nothing on screen yet."; return true; }
            board.ShowResponse(current);
            overlay = "screen text";
            return true;
        }
        var write = WriteRx.Match(input);
        if (write.Success)
        {
            string payload = write.Groups[1].Value.Trim();
            if (payload.Length == 0) return false;
            if (board == null) { reply = "On-screen text is not available."; return true; }
            board.ShowText(payload, size: 1f);
            overlay = "screen text";
            return true;
        }
        if (BiggerRx.IsMatch(input))
        {
            if (board == null) { reply = "On-screen text is not available."; return true; }
            board.ResizeLast(1.25f);
            overlay = "screen text bigger";
            return true;
        }
        if (SmallerRx.IsMatch(input))
        {
            if (board == null) { reply = "On-screen text is not available."; return true; }
            board.ResizeLast(0.8f);
            overlay = "screen text smaller";
            return true;
        }
        var move = MoveRx.Match(input);
        if (move.Success)
        {
            if (board == null) { reply = "On-screen text is not available."; return true; }
            string dir = move.Groups[1].Value.ToLowerInvariant();
            switch (dir)
            {
                case "up": board.MoveLast(0, -60); break;
                case "down": board.MoveLast(0, 60); break;
                case "left": board.MoveLast(-80, 0); break;
                default: board.MoveLast(80, 0); break;
            }
            overlay = "screen text moved " + dir;
            return true;
        }
        var annotate = AnnotateRx.Match(input);
        if (annotate.Success)
        {
            if (board == null) { reply = "On-screen annotations aren't available."; return true; }
            var c = Actions.Cursor();
            board.ShowAnnotation(annotate.Groups[1].Value.Trim(), c.X, c.Y, withArrow: true);
            overlay = "annotated";
            return true;
        }
        if (EraseLastRx.IsMatch(input))
        {
            if (board == null) { reply = "On-screen annotations aren't available."; return true; }
            board.EraseLast();
            overlay = "screen text erased";
            return true;
        }
        if (ClearShapesRx.IsMatch(input))
        {
            if (board == null) { reply = "On-screen annotations aren't available."; return true; }
            board.ClearShapes();
            overlay = "drawings cleared";
            return true;
        }
        if (ClearAllRx.IsMatch(input))
        {
            if (board == null) { reply = "On-screen annotations aren't available."; return true; }
            board.Clear();
            overlay = "screen cleared";
            return true;
        }
        var draw = DrawRx.Match(input);
        if (draw.Success)
        {
            if (board == null) { reply = "On-screen annotations aren't available."; return true; }
            string shape = draw.Groups[1].Value.ToLowerInvariant();
            if (shape == "tick") shape = "check";
            else if (shape == "x") shape = "cross";
            string color = draw.Groups[2].Success ? draw.Groups[2].Value.ToLowerInvariant() : "blue";
            bool marker = draw.Groups["markverb"].Success || draw.Groups["marker"].Success;
            board.DrawShape(shape, color, marker);
            overlay = "drew " + shape;
            return true;
        }
        var quickShape = QuickShapeRx.Match(input);
        if (quickShape.Success)
        {
            if (board == null) { reply = "On-screen annotations aren't available."; return true; }
            string s = quickShape.Groups[1].Value.ToLowerInvariant();
            bool marker = s == "highlight";
            if (marker) s = "underline";
            board.DrawShape(s, "blue", marker);
            overlay = "drew " + s;
            return true;
        }
        return false;
    }
}
