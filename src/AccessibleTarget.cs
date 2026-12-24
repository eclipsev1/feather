using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;

namespace Lightning;

/// <summary>
/// Foreground-window-only UI Automation invoke path. False means no invocation was committed;
/// an UncertainInvokeException means a fallback click would risk a double action.
/// </summary>
internal static class AccessibleTarget
{
    static readonly TimeSpan LookupBudget = TimeSpan.FromMilliseconds(70);
    static readonly TimeSpan InvokeOutcomeGrace = TimeSpan.FromMilliseconds(250);
    const int MaxLabelLength = 128;

    static readonly object WorkerGate = new();
    static readonly object WorkerStateGate = new();
    static InvokeRequest Pending;
    static InvokeRequest ActiveWorkerRequest;
    static bool WorkerBusy;
    static long WorkerBusySince;
    static int RetiredHungWorkers;
    static Thread Worker;

    static readonly Condition InvokableButtonCondition = new AndCondition(
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
        new PropertyCondition(AutomationElement.IsEnabledProperty, true),
        new PropertyCondition(AutomationElement.IsOffscreenProperty, false),
        new PropertyCondition(AutomationElement.IsInvokePatternAvailableProperty, true));

    static readonly HashSet<string> HighRiskTokens = new(StringComparer.Ordinal)
    {
        "DELETE", "REMOVE", "ERASE", "DESTROY", "FORMAT", "WIPE", "RESET", "CLEAR", "DISCARD",
        "OVERWRITE", "REPLACE", "UNINSTALL", "REVOKE", "SUBMIT", "SEND", "POST", "PUBLISH",
        "PURCHASE", "BUY", "ORDER", "PAY", "CHECKOUT", "TRANSFER", "AUTHORIZE", "APPROVE",
        "CONFIRM", "ACCEPT", "AGREE", "APPLY", "YES", "OK", "OKAY", "SAVE", "PASSWORD",
        "PASSPHRASE", "PIN", "CREDENTIAL", "CREDENTIALS", "SECRET", "SECRETS", "TOKEN", "OTP",
        "MFA", "2FA"
    };

    static readonly string[] HighRiskPhrases =
    {
        "SIGN IN", "SIGNIN", "LOG IN", "LOGIN", "LOG ON", "LOGON", "SIGN ON",
        "SHOW PASSWORD", "REVEAL PASSWORD", "2 FA"
    };

    [DllImport("user32.dll", ExactSpelling = true)] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", ExactSpelling = true)] static extern bool IsWindow(IntPtr hWnd);

    // Deterministic-test seam. It stays null in normal operation.
    internal static Action FinalValidationTestHook = null;

    internal static async Task<bool> TryInvokeAsync(IntPtr foreground, string target, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string normalized = NormalizeLabel(target);
        if (normalized == null || !IsLowRisk(normalized) || !IsLowRiskRaw(target)) return false;
        if (foreground == IntPtr.Zero || !IsWindow(foreground) || GetForegroundWindow() != foreground) return false;
        if (PrivacyAppPolicy.IsForegroundSensitive(foreground)) return false;

        var request = new InvokeRequest(foreground, normalized, ct);
        if (!TryStartWorker(request)) return false;

        Task<bool> completion = request.Task;
        Task timeout = Task.Delay(LookupBudget, ct);
        Task first = await Task.WhenAny(completion, timeout).ConfigureAwait(false);
        if (first == completion) return await completion.ConfigureAwait(false);

        AbandonResult abandoned = request.TryAbandon();
        if (abandoned == AbandonResult.Completed) return await completion.ConfigureAwait(false);
        if (abandoned == AbandonResult.Abandoned)
        {
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            return false;
        }

        // Invocation ownership has already been taken. Returning false here would permit a
        // fallback click to double-dispatch, so wait briefly for a definite outcome only.
        if (completion.IsCompleted) return await completion.ConfigureAwait(false);
        Task settled = await Task.WhenAny(completion, Task.Delay(InvokeOutcomeGrace)).ConfigureAwait(false);
        if (settled == completion) return await completion.ConfigureAwait(false);
        throw new UncertainInvokeException(
            "UI Automation invocation did not report an outcome within the bounded wait; suppress fallback clicks for this target.",
            null);
    }

    internal sealed class UncertainInvokeException : InvalidOperationException
    {
        internal UncertainInvokeException(string message, Exception inner) : base(message, inner) { }
    }

    static bool TryStartWorker(InvokeRequest request)
    {
        bool retireHungWorker = false;
        lock (WorkerStateGate)
        {
            if (WorkerBusy)
            {
                // A provider that hung past the caller's budget must not wedge UI Automation forever.
                // Retire the abandoned slot and let a fresh worker try, bounded to a few leaked threads.
                if (ActiveWorkerRequest != null && ActiveWorkerRequest.IsAbandoned &&
                    Environment.TickCount64 - WorkerBusySince >= 1200 && RetiredHungWorkers < 4)
                {
                    RetiredHungWorkers++;
                    ActiveWorkerRequest = null;
                    WorkerBusy = false;
                    retireHungWorker = true;
                }
                else return false;
            }
            WorkerBusy = true;
            WorkerBusySince = Environment.TickCount64;
            ActiveWorkerRequest = request;
        }

        try
        {
            lock (WorkerGate)
            {
                if (retireHungWorker) Worker = null;
                if (Worker == null)
                {
                    var worker = new Thread(WorkerLoop)
                    {
                        IsBackground = true,
                        Name = "Lightning.AccessibleTarget"
                    };
                    worker.SetApartmentState(ApartmentState.MTA);
                    worker.Start();
                    Worker = worker;
                }
                Pending = request;
                Monitor.Pulse(WorkerGate);
            }
            return true;
        }
        catch
        {
            ReleaseWorkerSlot(request);
            return false;
        }
    }

    static void ReleaseWorkerSlot(InvokeRequest request)
    {
        lock (WorkerStateGate)
        {
            if (!ReferenceEquals(ActiveWorkerRequest, request)) return;
            ActiveWorkerRequest = null;
            WorkerBusy = false;
        }
    }

    static void WorkerLoop()
    {
        while (true)
        {
            InvokeRequest request;
            lock (WorkerGate)
            {
                while (Pending == null) Monitor.Wait(WorkerGate);
                request = Pending;
                Pending = null;
            }

            try
            {
                request.Run();
            }
            catch
            {
                request.CompleteSafe(false);
            }
            finally
            {
                ReleaseWorkerSlot(request);
            }
        }
    }

    enum AbandonResult { Abandoned, Committed, Completed }
    enum Stage { Queued, Scanning, Invoking, Completed, Abandoned }

    sealed class InvokeRequest
    {
        readonly object Gate = new();
        readonly TaskCompletionSource<bool> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly IntPtr Foreground;
        readonly string NormalizedTarget;
        readonly CancellationToken Ct;
        Stage CurrentStage = Stage.Queued;

        internal InvokeRequest(IntPtr foreground, string normalizedTarget, CancellationToken ct)
        {
            Foreground = foreground;
            NormalizedTarget = normalizedTarget;
            Ct = ct;
        }

        internal Task<bool> Task => Completion.Task;

        internal bool IsAbandoned
        {
            get { lock (Gate) return CurrentStage == Stage.Abandoned || CurrentStage == Stage.Completed; }
        }

        internal AbandonResult TryAbandon()
        {
            lock (Gate)
            {
                if (CurrentStage == Stage.Invoking) return AbandonResult.Committed;
                if (CurrentStage == Stage.Completed) return AbandonResult.Completed;
                if (CurrentStage != Stage.Abandoned) CurrentStage = Stage.Abandoned;
            }
            Completion.TrySetResult(false);
            return AbandonResult.Abandoned;
        }

        internal void Run()
        {
            try
            {
                if (!TryEnterScanning()) return;
                if (!EnvironmentStillValid()) { CompleteSafe(false); return; }

                AutomationElement root = AutomationElement.FromHandle(Foreground);
                if (root == null) { CompleteSafe(false); return; }
                List<Candidate> matches = ScanCandidates(root, NormalizedTarget);
                if (matches.Count != 1) { CompleteSafe(false); return; }
                if (!EnvironmentStillValid()) { CompleteSafe(false); return; }

                Candidate candidate = matches[0];
                if (candidate.Element.GetCurrentPattern(InvokePattern.Pattern) is not InvokePattern pattern)
                {
                    CompleteSafe(false);
                    return;
                }

                FinalValidationTestHook?.Invoke();
                if (!EnvironmentStillValid() || !CurrentlyValid(candidate.Element, NormalizedTarget))
                {
                    CompleteSafe(false);
                    return;
                }
                // Show a brief pointer move to the cached control center before committing Invoke.
                try
                {
                    System.Windows.Rect r = candidate.Bounds;
                    if (ValidBounds(r))
                    {
                        int cx = (int)Math.Round(r.X + r.Width / 2), cy = (int)Math.Round(r.Y + r.Height / 2);
                        Actions.GlideTo(cx, cy, 20, Ct);
                        Actions.MouseMove(cx, cy);
                    }
                }
                catch { }
                if (!EnvironmentStillValid() || !CurrentlyValid(candidate.Element, NormalizedTarget))
                {
                    CompleteSafe(false);
                    return;
                }
                if (!TryCommitInvoke()) { CompleteSafe(false); return; }
                try
                {
                    pattern.Invoke();
                }
                catch (Exception ex)
                {
                    CompleteUncertain(ex);
                    return;
                }
                CompleteInvoked();
            }
            catch
            {
                CompleteSafe(false);
            }
        }

        bool TryEnterScanning()
        {
            lock (Gate)
            {
                if (CurrentStage != Stage.Queued) return false;
                CurrentStage = Stage.Scanning;
                return true;
            }
        }

        bool TryCommitInvoke()
        {
            lock (Gate)
            {
                if (CurrentStage != Stage.Scanning) return false;
                if (Ct.IsCancellationRequested || !IsWindow(Foreground) || GetForegroundWindow() != Foreground) return false;
                if (PrivacyAppPolicy.IsForegroundSensitive(Foreground)) return false;
                CurrentStage = Stage.Invoking;
                return true;
            }
        }

        bool EnvironmentStillValid()
        {
            if (Ct.IsCancellationRequested || !IsWindow(Foreground) || GetForegroundWindow() != Foreground) return false;
            if (PrivacyAppPolicy.IsForegroundSensitive(Foreground)) return false;
            lock (Gate) return CurrentStage == Stage.Scanning;
        }

        internal void CompleteSafe(bool result)
        {
            bool accept;
            lock (Gate)
            {
                accept = CurrentStage != Stage.Invoking;
                if (accept) CurrentStage = Stage.Completed;
            }
            if (accept)
            {
                ReleaseWorkerSlot(this);
                Completion.TrySetResult(result);
            }
            else CompleteUncertain(new InvalidOperationException("UI Automation invocation state was lost after invocation was committed."));
        }

        void CompleteInvoked()
        {
            lock (Gate) CurrentStage = Stage.Completed;
            ReleaseWorkerSlot(this);
            Completion.TrySetResult(true);
        }

        void CompleteUncertain(Exception inner)
        {
            lock (Gate) CurrentStage = Stage.Completed;
            ReleaseWorkerSlot(this);
            Completion.TrySetException(new UncertainInvokeException(
                "UI Automation invocation outcome is uncertain; suppress fallback clicks for this target.", inner));
        }
    }

    sealed class Candidate
    {
        internal readonly AutomationElement Element;
        internal readonly System.Windows.Rect Bounds;

        internal Candidate(AutomationElement element, System.Windows.Rect bounds)
        {
            Element = element;
            Bounds = bounds;
        }
    }

    static List<Candidate> ScanCandidates(AutomationElement root, string normalizedTarget)
    {
        var matches = new List<Candidate>(2);
        var cache = new CacheRequest();
        cache.Add(AutomationElement.NameProperty);
        cache.Add(AutomationElement.ControlTypeProperty);
        cache.Add(AutomationElement.IsEnabledProperty);
        cache.Add(AutomationElement.IsOffscreenProperty);
        cache.Add(AutomationElement.IsPasswordProperty);
        cache.Add(AutomationElement.BoundingRectangleProperty);
        cache.Add(AutomationElement.IsInvokePatternAvailableProperty);
        cache.TreeScope = TreeScope.Element;

        using (cache.Activate())
        {
            AutomationElementCollection elements = root.FindAll(TreeScope.Descendants, InvokableButtonCondition);
            int count = elements.Count;
            for (int i = 0; i < count; i++)
            {
                AutomationElement element = elements[i];
                if (element == null) continue;
                string rawName;
                try { rawName = GetCached<string>(element, AutomationElement.NameProperty); }
                catch { continue; }
                if (NormalizeLabel(rawName) != normalizedTarget) continue;

                ControlType controlType = GetCached<ControlType>(element, AutomationElement.ControlTypeProperty);
                bool enabled = GetCached<bool>(element, AutomationElement.IsEnabledProperty);
                bool offscreen = GetCached<bool>(element, AutomationElement.IsOffscreenProperty);
                bool password = GetCached<bool>(element, AutomationElement.IsPasswordProperty);
                bool invokable = GetCached<bool>(element, AutomationElement.IsInvokePatternAvailableProperty);
                var bounds = GetCached<System.Windows.Rect>(element, AutomationElement.BoundingRectangleProperty);
                if (controlType != ControlType.Button || !enabled || offscreen || password || !invokable || !ValidBounds(bounds))
                    throw new InvalidOperationException("Matching automation element changed or became inaccessible during validation.");

                matches.Add(new Candidate(element, bounds));
                if (matches.Count == 2) break;
            }
        }
        return matches;
    }

    static bool CurrentlyValid(AutomationElement element, string normalizedTarget)
    {
        try
        {
            AutomationElement.AutomationElementInformation current = element.Current;
            object invokable = element.GetCurrentPropertyValue(AutomationElement.IsInvokePatternAvailableProperty);
            return current.ControlType == ControlType.Button
                && current.IsEnabled
                && !current.IsOffscreen
                && !current.IsPassword
                && invokable is bool available && available
                && NormalizeLabel(current.Name) == normalizedTarget
                && ValidBounds(current.BoundingRectangle);
        }
        catch
        {
            return false;
        }
    }

    static T GetCached<T>(AutomationElement element, AutomationProperty property)
    {
        object value = element.GetCachedPropertyValue(property);
        if (value == AutomationElement.NotSupported || value is not T typed)
            throw new InvalidOperationException("Required automation property was not cached or was unsupported.");
        return typed;
    }

    static bool ValidBounds(System.Windows.Rect rect)
    {
        return !rect.IsEmpty
            && rect.Width >= 1
            && rect.Height >= 1
            && !double.IsNaN(rect.X)
            && !double.IsNaN(rect.Y)
            && !double.IsInfinity(rect.X)
            && !double.IsInfinity(rect.Y)
            && !double.IsNaN(rect.Width)
            && !double.IsNaN(rect.Height)
            && !double.IsInfinity(rect.Width)
            && !double.IsInfinity(rect.Height);
    }

    static bool IsLowRisk(string normalized) => IsLowRiskText(normalized, splitCamel: false);

    static bool IsLowRiskRaw(string raw)
    {
        // NormalizeLabel uppercases and can merge CamelCase words, so a compound label such as
        // "DeleteAll" / "SaveChanges" / "SendMessage" must also be checked before case folding.
        return !string.IsNullOrEmpty(raw) && IsLowRiskText(raw, splitCamel: true);
    }

    static bool IsLowRiskText(string text, bool splitCamel)
    {
        var tokens = new List<string>();
        var token = new StringBuilder();
        char prev = '\0';
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                if (token.Length != 0)
                {
                    tokens.Add(token.ToString().ToUpperInvariant());
                    token.Clear();
                }
                token.Append(c);
                token.Append(text[i + 1]);
                prev = text[i + 1];
                i++;
                continue;
            }
            bool boundary = splitCamel && token.Length > 0 && char.IsUpper(c) &&
                (char.IsLower(prev) || (i + 1 < text.Length && char.IsLower(text[i + 1]) && char.IsUpper(prev)));
            if (char.IsLetterOrDigit(c))
            {
                if (token.Length != 0 && (boundary || (c > 0x7F) != (token[token.Length - 1] > 0x7F)))
                {
                    tokens.Add(token.ToString().ToUpperInvariant());
                    token.Clear();
                }
                token.Append(c);
                prev = c;
            }
            else
            {
                if (token.Length != 0)
                {
                    tokens.Add(token.ToString().ToUpperInvariant());
                    token.Clear();
                }
                prev = '\0';
            }
        }
        if (token.Length != 0) tokens.Add(token.ToString().ToUpperInvariant());
        if (tokens.Count == 0) return false;

        foreach (string item in tokens) if (HighRiskTokens.Contains(item)) return false;
        string phraseText = " " + string.Join(" ", tokens) + " ";
        foreach (string phrase in HighRiskPhrases)
            if (phraseText.Contains(" " + phrase + " ", StringComparison.Ordinal)) return false;
        return true;
    }

    static string NormalizeLabel(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxLabelLength) return null;
        string text;
        try
        {
            text = value.Normalize(NormalizationForm.FormKC);
        }
        catch (ArgumentException)
        {
            return null;
        }
        text = StripAccessKeyMarkers(text);

        var result = new StringBuilder(text.Length);
        bool pendingSpace = false;
        bool wrote = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1])) return null;
            }
            else if (char.IsLowSurrogate(c)) return null;
            if (char.IsControl(c)) return null;
            if (char.IsWhiteSpace(c))
            {
                pendingSpace = wrote;
                continue;
            }
            UnicodeCategory category = CharUnicodeInfo.GetUnicodeCategory(text, i);
            if (category == UnicodeCategory.Format || category == UnicodeCategory.Surrogate || category == UnicodeCategory.PrivateUse)
                return null;
            if (pendingSpace)
            {
                result.Append(' ');
                pendingSpace = false;
            }
            result.Append(c);
            if (char.IsHighSurrogate(c))
            {
                result.Append(text[i + 1]);
                i++;
            }
            wrote = true;
        }
        if (!wrote) return null;
        string normalized = result.ToString().ToUpperInvariant();
        return normalized.Length is > 0 and <= MaxLabelLength ? normalized : null;
    }

    static string StripAccessKeyMarkers(string value)
    {
        int index = value.IndexOf('&');
        if (index < 0) return value;
        var result = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] == '&' && i + 1 < value.Length)
            {
                if (value[i + 1] == '&')
                {
                    result.Append('&');
                    i++;
                }
                continue;
            }
            if (value[i] == '&') continue;
            result.Append(value[i]);
        }
        return result.ToString();
    }
}
