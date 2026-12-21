using System.Text.RegularExpressions;

namespace Lightning;

/// <summary>Voice commands for the on-screen text and drawing layer.</summary>
internal static class CanvasSkill
{
    const RegexOptions Rx = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    internal static bool TryHandle(string text, bool final, out string reply, out string overlay)
    {
        reply = "";
        overlay = "";
        if (!final || string.IsNullOrWhiteSpace(text)) return false;
        string input = text.Trim().TrimEnd('.', '!');
        var board = AnnotationBoard.I;

        var write = Regex.Match(input, @"^(?:write|put|show|display|print)\s+(.+?)\s+on\s+(?:the\s+)?screen$", Rx);
        if (write.Success)
        {
            string payload = write.Groups[1].Value.Trim();
            if (board == null) { reply = "On-screen text is not available."; return true; }
            board.ShowText(payload, size: 1f);
            reply = "";
            overlay = "screen text";
            return true;
        }
        if (Regex.IsMatch(input, @"^(?:show|display)\s+(?:that|it|the answer)(?:\s+on\s+screen)?$", Rx))
        {
            if (board == null) { reply = "On-screen text is not available."; return true; }
            string current = board.CurrentText;
            if (current.Length == 0) { reply = "There's nothing on screen yet."; return true; }
            board.ShowResponse(current);
            reply = "";
            overlay = "screen text";
            return true;
        }
        if (Regex.IsMatch(input, @"^(?:make\s+(?:it|that|the\s+text)\s+)?(?:bigger|larger|zoom\s+in)$", Rx))
        {
            board?.ResizeLast(1.25f);
            reply = "";
            overlay = "screen text bigger";
            return true;
        }
        if (Regex.IsMatch(input, @"^(?:make\s+(?:it|that|the\s+text)\s+)?(?:smaller|zoom\s+out)$", Rx))
        {
            board?.ResizeLast(0.8f);
            reply = "";
            overlay = "screen text smaller";
            return true;
        }
        var move = Regex.Match(input, @"^move\s+(?:it|that|the\s+text)\s+(up|down|left|right)(?:\s+a\s+(?:bit|little))?$", Rx);
        if (move.Success)
        {
            switch (move.Groups[1].Value.ToLowerInvariant())
            {
                case "up": board?.MoveLast(0, -60); break;
                case "down": board?.MoveLast(0, 60); break;
                case "left": board?.MoveLast(-80, 0); break;
                default: board?.MoveLast(80, 0); break;
            }
            reply = "";
            overlay = "screen text moved " + move.Groups[1].Value.ToLowerInvariant();
            return true;
        }
        var annotate = Regex.Match(input, @"^(?:annotate|label)\s+(?:this|here|it)(?:\s+(?:as|with))?\s+(.+)$", Rx);
        if (annotate.Success)
        {
            if (board == null) { reply = "On-screen annotations aren't available."; return true; }
            var c = Actions.Cursor();
            board.ShowAnnotation(annotate.Groups[1].Value.Trim(), c.X, c.Y, withArrow: true);
            reply = "";
            overlay = "annotated";
            return true;
        }
        if (Regex.IsMatch(input, @"^(?:erase|remove|delete)\s+(?:that|it|the\s+text|the\s+last\s+thing|the\s+arrow|the\s+circle|the\s+annotation|the\s+drawing)$", Rx))
        {
            board?.EraseLast();
            reply = "";
            overlay = "screen text erased";
            return true;
        }
        if (Regex.IsMatch(input, @"^(?:clear|erase)\s+(?:the\s+)?(?:drawings?|shapes?)$", Rx))
        {
            board?.ClearShapes();
            reply = "";
            overlay = "drawings cleared";
            return true;
        }
        if (Regex.IsMatch(input, @"^(?:clear|erase)\s+(?:the\s+)?(?:screen|board|overlay|everything)$", Rx))
        {
            board?.Clear();
            reply = "";
            overlay = "screen cleared";
            return true;
        }
        var draw = Regex.Match(input, @"^(?:draw|mark)\s+(?:with\s+(?:a\s+)?marker\s+)?(?:a\s+|an\s+)?(circle|box|rectangle|underline|arrow|line|check|tick|cross|x)(?:\s+(?:in\s+)?(red|green|blue|gold|yellow|white|cyan|orange|pink))?$", Rx);
        if (draw.Success)
        {
            string shape = draw.Groups[1].Value.ToLowerInvariant();
            if (shape == "tick") shape = "check";
            if (shape == "x") shape = "cross";
            string color = draw.Groups[2].Success ? draw.Groups[2].Value : "blue";
            bool marker = Regex.IsMatch(input, @"\bmarker\b|\bmark\b", Rx);
            board?.DrawShape(shape, color, marker);
            reply = "";
            overlay = "drew " + shape;
            return true;
        }
        var quickShape = Regex.Match(input, @"^(circle|underline|box|arrow|highlight)\s+(?:this|here|that|it)$", Rx);
        if (quickShape.Success)
        {
            string s = quickShape.Groups[1].Value.ToLowerInvariant();
            bool marker = s == "highlight";
            if (marker) s = "underline";
            board?.DrawShape(s, "blue", marker);
            reply = "";
            overlay = "drew " + s;
            return true;
        }
        return false;
    }
}
