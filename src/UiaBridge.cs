using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace Lightning;

/// <summary>Bounded foreground-window UI Automation context and activation for the agent loop.</summary>
internal static class UiaBridge
{
    internal sealed class ElementInfo
    {
        public string Name = "";
        public string Type = "";
        public int X, Y, W, H;
        public bool Enabled;
    }

    static readonly HashSet<string> HighRisk = new(StringComparer.OrdinalIgnoreCase)
    {
        "DELETE", "REMOVE", "ERASE", "SUBMIT", "SEND", "POST", "PUBLISH", "BUY", "PURCHASE",
        "PAY", "CHECKOUT", "TRANSFER", "CONFIRM", "APPROVE", "SAVE", "PASSWORD", "RESET", "CLEAR"
    };

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();

    static T OnMta<T>(Func<T> work, int timeoutMs, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return default;
        T result = default;
        Exception failure = null;
        var thread = new Thread(() =>
        {
            try { result = work(); }
            catch (Exception ex) { failure = ex; }
        })
        { IsBackground = true, Name = "Feather.UiaBridge" };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        if (!thread.Join(timeoutMs)) return default;
        return failure == null ? result : default;
    }

    internal static bool IsHighRisk(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return true;
        string upper = name.ToUpperInvariant();
        foreach (string word in upper.Split(new[] { ' ', '-', '_', '.', ':', '(', ')', '/', '\\' }, StringSplitOptions.RemoveEmptyEntries))
            if (HighRisk.Contains(word)) return true;
        return upper.Contains("SIGN IN") || upper.Contains("LOG IN") || upper.Contains("LOGIN");
    }

    internal static async Task<List<ElementInfo>> ListAsync(IntPtr foreground, int max = 36, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return await Task.Run(() => OnMta(() => ListCore(foreground, max), 220, ct), ct).ConfigureAwait(false)
            ?? new List<ElementInfo>();
    }

    static List<ElementInfo> ListCore(IntPtr foreground, int max)
    {
        var list = new List<ElementInfo>();
        if (foreground == IntPtr.Zero) return list;
        AutomationElement root = AutomationElement.FromHandle(foreground);
        if (root == null) return list;
        AutomationElementCollection all = root.FindAll(TreeScope.Descendants, Condition.TrueCondition);
        int count = Math.Min(all.Count, 600);
        for (int i = 0; i < count && list.Count < max; i++)
        {
            AutomationElement e;
            try { e = all[i]; } catch { continue; }
            try
            {
                var type = e.Current.ControlType;
                bool relevant = type == ControlType.Button || type == ControlType.Edit || type == ControlType.Hyperlink ||
                    type == ControlType.MenuItem || type == ControlType.ListItem || type == ControlType.TabItem ||
                    type == ControlType.CheckBox || type == ControlType.RadioButton || type == ControlType.ComboBox;
                if (!relevant) continue;
                if (e.Current.IsOffscreen || !e.Current.IsEnabled || e.Current.IsPassword) continue;
                string name = (e.Current.Name ?? "").Trim();
                if (name.Length == 0 && type == ControlType.Edit) name = "text field";
                if (name.Length == 0) continue;
                if (name.Length > 90) name = name[..90];
                System.Windows.Rect r = e.Current.BoundingRectangle;
                if (double.IsInfinity(r.Width) || double.IsNaN(r.Width) || r.Width < 2 || r.Height < 2) continue;
                list.Add(new ElementInfo
                {
                    Name = name,
                    Type = type.ProgrammaticName.Replace("ControlType.", ""),
                    X = (int)Math.Round(r.X), Y = (int)Math.Round(r.Y),
                    W = (int)Math.Round(r.Width), H = (int)Math.Round(r.Height),
                    Enabled = e.Current.IsEnabled
                });
            }
            catch { }
        }
        return list;
    }

    internal static async Task<bool> ClickByNameAsync(IntPtr foreground, string name, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name) || IsHighRisk(name)) return false;
        ct.ThrowIfCancellationRequested();
        return await Task.Run(() => OnMta(() => ClickCore(foreground, name.Trim(), ct), 320, ct), ct).ConfigureAwait(false);
    }

    static bool ClickCore(IntPtr foreground, string target, CancellationToken ct)
    {
        if (GetForegroundWindow() != foreground) return false;
        AutomationElement root = AutomationElement.FromHandle(foreground);
        if (root == null) return false;
        AutomationElementCollection all = root.FindAll(TreeScope.Descendants, Condition.TrueCondition);
        int count = Math.Min(all.Count, 600);
        AutomationElement best = null;
        string normalized = Normalize(target);
        int bestScore = 0;
        for (int i = 0; i < count; i++)
        {
            AutomationElement e;
            try { e = all[i]; } catch { continue; }
            try
            {
                if (e.Current.IsOffscreen || !e.Current.IsEnabled || e.Current.IsPassword) continue;
                string label = Normalize(e.Current.Name ?? "");
                if (label.Length == 0) continue;
                int score = label == normalized ? 100 : label.Contains(normalized) || normalized.Contains(label) ? 60 : 0;
                if (score == 0) continue;
                var type = e.Current.ControlType;
                if (type != ControlType.Button && type != ControlType.Hyperlink && type != ControlType.MenuItem &&
                    type != ControlType.ListItem && type != ControlType.TabItem && type != ControlType.CheckBox &&
                    type != ControlType.RadioButton && type != ControlType.Edit && type != ControlType.ComboBox) continue;
                System.Windows.Rect r = e.Current.BoundingRectangle;
                if (double.IsNaN(r.Width) || r.Width < 2 || r.Height < 2) continue;
                if (type == ControlType.Button) score += 10;
                if (score > bestScore) { bestScore = score; best = e; }
            }
            catch { }
        }
        if (best == null) return false;
        if (IsHighRisk(best.Current.Name ?? "")) return false;
        try
        {
            if (best.TryGetCurrentPattern(InvokePattern.Pattern, out object pattern))
            {
                ((InvokePattern)pattern).Invoke();
                return true;
            }
        }
        catch { }
        try
        {
            System.Windows.Rect r = best.Current.BoundingRectangle;
            int cx = (int)Math.Round(r.X + r.Width / 2), cy = (int)Math.Round(r.Y + r.Height / 2);
            if (cx < 0 || cy < 0 || cx > Actions.VirtualScreen.Right || cy > Actions.VirtualScreen.Bottom) return false;
            if (GetForegroundWindow() != foreground) return false;
            Actions.GlideTo(cx, cy, 90, ct);
            Actions.ClickAt(cx, cy, false, 0, ct);
            return true;
        }
        catch { return false; }
    }

    internal static async Task<bool> FocusByNameAsync(IntPtr foreground, string name, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        ct.ThrowIfCancellationRequested();
        return await Task.Run(() => OnMta(() => FocusCore(foreground, name.Trim(), ct), 320, ct), ct).ConfigureAwait(false);
    }

    static bool FocusCore(IntPtr foreground, string target, CancellationToken ct)
    {
        if (GetForegroundWindow() != foreground) return false;
        AutomationElement root = AutomationElement.FromHandle(foreground);
        if (root == null) return false;
        AutomationElementCollection all = root.FindAll(TreeScope.Descendants, Condition.TrueCondition);
        int count = Math.Min(all.Count, 600);
        string normalized = Normalize(target);
        for (int i = 0; i < count; i++)
        {
            AutomationElement e;
            try { e = all[i]; } catch { continue; }
            try
            {
                if (e.Current.IsOffscreen || !e.Current.IsEnabled || e.Current.IsPassword) continue;
                var type = e.Current.ControlType;
                if (type != ControlType.Edit && type != ControlType.ComboBox && type != ControlType.Document) continue;
                string label = Normalize((e.Current.Name ?? "") + " " + (e.Current.AutomationId ?? ""));
                bool match = label == normalized || label.Contains(normalized) || normalized.Contains(label) || normalized == "text field" || normalized == "text";
                if (!match) continue;
                try { e.SetFocus(); } catch { }
                System.Windows.Rect r = e.Current.BoundingRectangle;
                if (!double.IsNaN(r.Width) && r.Width > 2 && r.Height > 2)
                {
                    if (GetForegroundWindow() != foreground) return false;
                    Actions.ClickAt((int)Math.Round(r.X + r.Width / 2), (int)Math.Round(r.Y + r.Height / 2), false, 0, ct);
                }
                return true;
            }
            catch { }
        }
        return false;
    }

    internal static async Task<string> TitleAsync(IntPtr foreground, CancellationToken ct = default)
    {
        return await Task.Run(() => OnMta(() =>
        {
            try
            {
                AutomationElement root = AutomationElement.FromHandle(foreground);
                return root?.Current.Name ?? "";
            }
            catch { return ""; }
        }, 150, ct), ct).ConfigureAwait(false) ?? "";
    }

    static string Normalize(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var chars = new List<char>(s.Length);
        bool space = false;
        foreach (char c in s.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c)) { chars.Add(c); space = false; }
            else if (!space && chars.Count > 0) { chars.Add(' '); space = true; }
        }
        return new string(chars.ToArray()).Trim();
    }
}
