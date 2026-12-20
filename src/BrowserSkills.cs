using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Playwright;

namespace Lightning;

/// <summary>
/// Browser-backed skills using one dedicated automation browser. Contexts are
/// non-persistent and per-workflow; no user profile, cookies, account session,
/// or game-state mutation is used. JavaScript evaluation below is read-only
/// observation plus a passive input witness used to fail closed on user input.
/// </summary>
internal static class BrowserSkills
{
    const string GameUrl = "https://2048game.com/";
    const string SearchUrl = "https://www.bing.com/search?setlang=en-us&cc=us&q=";
    const float OperationTimeoutMs = 15000f;

    static readonly SemaphoreSlim Gate = new(1, 1);
    static IPlaywright _playwright;
    static IBrowser _browser;
    static IBrowserContext _context;
    static IPage _page;
    static bool _browserHeadless;
    static string _channel = "";

    const string InputWitnessScript = """
(() => {
  if (window.__lightningInputWitness) return;
  const state = { count: 0, events: [] };
  Object.defineProperty(window, '__lightningInputWitness', { value: state, configurable: false });
  const record = (type, key) => {
    state.count++;
    state.events.push({ type, key: key || '', at: Math.round(performance.now()) });
    if (state.events.length > 32) state.events.splice(0, state.events.length - 32);
  };
  window.addEventListener('keydown', e => record('keydown', e.key), true);
  window.addEventListener('pointerdown', e => record('pointerdown', String(e.button || 0)), true);
  window.addEventListener('touchstart', () => record('touchstart', ''), true);
  window.addEventListener('wheel', () => record('wheel', ''), { capture: true, passive: true });
})()
""";

    const string ObserveGameScript = """
(() => {
  const q = s => document.querySelector(s);
  const tileNodes = [...document.querySelectorAll('.tile-container .tile')];
  const tiles = tileNodes.map(el => {
    const cls = el.className || '';
    const pm = cls.match(/(?:^|\s)tile-position-(\d+)-(\d+)(?:\s|$)/);
    const vm = cls.match(/(?:^|\s)tile-(\d+)(?:\s|$)/);
    return {
      x: pm ? Number(pm[1]) : 0,
      y: pm ? Number(pm[2]) : 0,
      value: vm ? Number(vm[1]) : 0,
      text: (el.textContent || '').trim(),
      isNew: el.classList.contains('tile-new'),
      isMerged: el.classList.contains('tile-merged')
    };
  });
  const scoreNode = q('.score-container .value');
  let scoreText = '';
  if (scoreNode) {
    scoreText = scoreNode.firstChild && scoreNode.firstChild.nodeType === 3
      ? scoreNode.firstChild.nodeValue
      : (scoreNode.textContent || '');
  }
  const score = /^\s*\d+/.test(scoreText) ? Number(scoreText.trim().match(/^\d+/)[0]) : -1;
  const msg = q('.game-message');
  const witness = window.__lightningInputWitness || { count: -1, events: [] };
  return JSON.stringify({
    url: location.href,
    ready: document.readyState,
    hasTileContainer: !!q('.tile-container'),
    tiles,
    score,
    messageClass: msg ? (msg.className || '') : '',
    messageText: msg && msg.querySelector('p') ? (msg.querySelector('p').textContent || '') : '',
    witness: {
      present: !!window.__lightningInputWitness,
      count: witness.count,
      events: witness.events || []
    }
  });
})()
""";

    const string ObserveSearchScript = """
(() => {
  const input = document.querySelector('input[name="q"]');
  const content = document.querySelector('#b_content');
  const contentStyle = content ? getComputedStyle(content) : null;
  const captchaNode = document.querySelector('#captcha, .captcha, #challenge-form, iframe[src*="captcha" i], iframe[src*="challenge" i]');
  const results = [...document.querySelectorAll('li.b_algo')].slice(0, 8).map(li => {
    const a = li.querySelector('h2 a');
    const p = li.querySelector('.b_caption p') || li.querySelector('p');
    const r = li.getBoundingClientRect();
    const cs = getComputedStyle(li);
    return {
      title: a ? (a.textContent || '').trim() : '',
      href: a ? (a.href || '') : '',
      snippet: p ? (p.textContent || '').trim() : '',
      visible: r.width > 5 && r.height > 5 && cs.display !== 'none' && cs.visibility === 'visible'
    };
  });
  const body = (document.body && document.body.innerText || '').slice(0, 5000);
  const witness = window.__lightningInputWitness || { count: -1, events: [] };
  return JSON.stringify({
    url: location.href,
    title: document.title || '',
    ready: document.readyState,
    inputValue: input ? input.value : null,
    contentVisible: !!content && contentStyle && contentStyle.visibility === 'visible',
    resultCount: document.querySelectorAll('li.b_algo').length,
    results,
    hasCaptchaNode: !!captchaNode,
    body,
    witness: {
      present: !!window.__lightningInputWitness,
      count: witness.count,
      events: witness.events || []
    }
  });
})()
""";

    internal static async Task<string> PlayAsync(int moves, Func<bool> fast, CancellationToken ct, bool headless = false)
    {
        if (fast == null) throw new ArgumentNullException(nameof(fast));
        var stats = new PlayStats { Requested = moves };
        var total = Stopwatch.StartNew();
        if (moves <= 0) return FormatPlay(false, "invalid", stats, total, 0, "invalid-moves", "move count must be positive", "");

        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string result = await PlayCoreAsync(moves, fast, ct, headless, stats, total).ConfigureAwait(false);
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (SkillFailure failure)
        {
            return FormatPlay(false, "failed", stats, total, stats.Score, failure.Reason, failure.Detail, _channel);
        }
        catch (Exception ex)
        {
            return FormatPlay(false, "failed", stats, total, stats.Score, "browser-error", Clean(ex.Message, 140), _channel);
        }
        finally
        {
            Gate.Release();
        }
    }

    internal static async Task<string> SearchAsync(string query, CancellationToken ct, bool headless = false)
    {
        var total = Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(query) || query.Length > 300)
            return FormatSearch(false, query ?? "", 0, 0, "0/0", "", 0, total, "invalid-query", "query is empty or over 300 characters", "");

        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await SearchCoreAsync(query.Trim(), ct, headless, total).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (SkillFailure failure)
        {
            return FormatSearch(false, query, 0, 0, "0/0", "", 0, total, failure.Reason, failure.Detail, _channel);
        }
        catch (Exception ex)
        {
            return FormatSearch(false, query, 0, 0, "0/0", "", 0, total, "browser-error", Clean(ex.Message, 140), _channel);
        }
        finally
        {
            Gate.Release();
        }
    }

    internal static async Task CloseAsync()
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await CloseBrowserNoGateAsync().ConfigureAwait(false);
        }
        finally
        {
            Gate.Release();
        }
    }

    static async Task<string> PlayCoreAsync(int moves, Func<bool> fast, CancellationToken ct, bool headless, PlayStats stats, Stopwatch total)
    {
        IPage page = await NewIsolatedPageAsync(headless, ct, true).ConfigureAwait(false);
        var setupWatch = Stopwatch.StartNew();
        IResponse response = await page.GotoAsync(GameUrl, new PageGotoOptions
        {
            WaitUntil = WaitUntilState.DOMContentLoaded,
            Timeout = OperationTimeoutMs
        }).WaitAsync(ct).ConfigureAwait(false);
        if (response == null || response.Status < 200 || response.Status >= 400)
            throw new SkillFailure("bad-response", "2048game.com returned HTTP " + (response == null ? "none" : response.Status.ToString(CultureInfo.InvariantCulture)));

        string locationKey = UrlKey(page.Url);
        Observation initial = await WaitForInitialGameAsync(page, locationKey, ct).ConfigureAwait(false);
        stats.Score = initial.Score;

        int[] board = new int[16];
        Array.Copy(initial.Board, board, 16);
        _ = TilePlayer.Pack(board);
        stats.SetupMs = setupWatch.Elapsed.TotalMilliseconds;
        stats.MaxTile = TilePlayer.MaxTile(board);
        int score = initial.Score;
        int witnessCount = initial.WitnessCount;
        if (!headless) await page.BringToFrontAsync().ConfigureAwait(false);

        for (int moveIndex = 0; moveIndex < moves; moveIndex++)
        {
            ct.ThrowIfCancellationRequested();

            var observeWatch = Stopwatch.StartNew();
            Observation pre = await ObserveGameAsync(page, ct).ConfigureAwait(false);
            stats.ObserveMs += observeWatch.Elapsed.TotalMilliseconds;
            AssertSameGameLocation(pre.Url, locationKey);
            if (!pre.WitnessPresent) throw new SkillFailure("input-witness-missing", "passive input witness is not present");
            if (pre.WitnessCount != witnessCount) throw new SkillFailure("user-input", "input reached the page before move " + (moveIndex + 1).ToString(CultureInfo.InvariantCulture));
            if (!SameBoard(pre.Board, board) || pre.Score != score)
                throw new SkillFailure("stale-board", "observed board or score no longer matches the last verified state");

            bool fastNow = fast();
            ct.ThrowIfCancellationRequested();

            var planWatch = Stopwatch.StartNew();
            int direction = TilePlayer.ChooseMove(board, fastNow, out int nodes);
            stats.PlanningMs += planWatch.Elapsed.TotalMilliseconds;
            stats.PlannerNodes += nodes;
            if (direction < 0)
            {
                if (!AnyLegalMove(board)) break;
                throw new SkillFailure("planner-state-mismatch", "planner found no move although a legal move exists");
            }

            int[] afterMove = new int[16];
            bool legal = TilePlayer.TryMoveValues(board, direction, afterMove, out int gained, out bool[] merged);
            if (!legal) throw new SkillFailure("planner-illegal", "planner selected a move that does not change the board");
            int expectedScore = score + gained;
            string key = KeyForDirection(direction);

            ct.ThrowIfCancellationRequested();
            int baselineWitness = pre.WitnessCount;
            var actionWatch = Stopwatch.StartNew();
            await page.Keyboard.PressAsync(key).ConfigureAwait(false);
            stats.ActionMs += actionWatch.Elapsed.TotalMilliseconds;
            ct.ThrowIfCancellationRequested();

            var verifyWatch = Stopwatch.StartNew();
            Observation post = await WaitForVerifiedMoveAsync(page, locationKey, board, direction, expectedScore, afterMove, merged, fastNow, ct).ConfigureAwait(false);
            stats.VerificationMs += verifyWatch.Elapsed.TotalMilliseconds;

            string inputFailure = ValidateActionWitness(post, baselineWitness, key);
            if (inputFailure != null) throw new SkillFailure("user-input", inputFailure);

            witnessCount = post.WitnessCount;
            Array.Copy(post.Board, board, 16);
            score = post.Score;
            stats.Completed++;
            stats.Score = score;
            stats.MaxTile = Math.Max(stats.MaxTile, TilePlayer.MaxTile(board));
            if (stats.FirstVerifiedMs == 0) stats.FirstVerifiedMs = total.Elapsed.TotalMilliseconds;

            if (post.Won)
            {
                stats.Outcome = "won";
                break;
            }
            if (post.Over)
            {
                stats.Outcome = "gameover";
                break;
            }
        }

        if (stats.Outcome == "playing" && !AnyLegalMove(board)) stats.Outcome = "gameover";
        return FormatPlay(true, stats.Outcome, stats, total, score, null, null, _channel);
    }

    static async Task<string> SearchCoreAsync(string query, CancellationToken ct, bool headless, Stopwatch total)
    {
        IPage page = await NewIsolatedPageAsync(headless, ct).ConfigureAwait(false);
        string url = SearchUrl + Uri.EscapeDataString(query);
        IResponse response = await page.GotoAsync(url, new PageGotoOptions
        {
            WaitUntil = WaitUntilState.DOMContentLoaded,
            Timeout = OperationTimeoutMs
        }).WaitAsync(ct).ConfigureAwait(false);
        if (response == null || response.Status < 200 || response.Status >= 400)
            throw new SkillFailure(response != null && (response.Status == 202 || response.Status == 403 || response.Status == 429) ? "captcha" : "bad-response",
                "Bing returned HTTP " + (response == null ? "none" : response.Status.ToString(CultureInfo.InvariantCulture)));

        if (!headless) await page.BringToFrontAsync().ConfigureAwait(false);
        var deadline = Stopwatch.StartNew();
        string lastReason = "results-timeout";
        string lastDetail = "visible verified results did not appear";
        double firstSeenMs = 0;

        while (deadline.Elapsed.TotalMilliseconds < 12000)
        {
            ct.ThrowIfCancellationRequested();
            SearchObservation obs;
            try
            {
                obs = await ObserveSearchAsync(page, ct).ConfigureAwait(false);
            }
            catch (PlaywrightException ex) when (IsNavigationRace(ex))
            {
                await Task.Delay(150, ct).ConfigureAwait(false);
                continue;
            }

            if (!IsBingSearchUrl(obs.Url)) throw new SkillFailure("page-navigated", "search page navigated to " + Clean(obs.Url, 100));
            if (!obs.WitnessPresent) throw new SkillFailure("input-witness-missing", "passive input witness is not present");
            if (obs.WitnessCount != 0) throw new SkillFailure("user-input", "input reached the search page during verification");
            if (IsCaptcha(obs)) throw new SkillFailure("captcha", "search engine presented a challenge; it was not solved");

            if (obs.ResultCount > 0 && firstSeenMs == 0) firstSeenMs = total.Elapsed.TotalMilliseconds;
            string validation = ValidateSearch(obs, query, out int visible, out int matched, out int termCount, out string firstTitle);
            if (validation == null)
            {
                double firstResultMs = firstSeenMs == 0 ? total.Elapsed.TotalMilliseconds : firstSeenMs;
                return FormatSearch(true, query, obs.ResultCount, visible,
                    matched.ToString(CultureInfo.InvariantCulture) + "/" + termCount.ToString(CultureInfo.InvariantCulture),
                    firstTitle, firstResultMs, total, null, null, _channel);
            }
            lastReason = validation;
            lastDetail = "input=" + Clean(obs.InputValue ?? "<null>", 80) + " count=" + obs.ResultCount.ToString(CultureInfo.InvariantCulture) +
                         " contentVisible=" + obs.ContentVisible.ToString() + " url=" + Clean(obs.Url, 100);
            await Task.Delay(180, ct).ConfigureAwait(false);
        }

        throw new SkillFailure(lastReason, lastDetail);
    }

    static async Task<Observation> WaitForInitialGameAsync(IPage page, string locationKey, CancellationToken ct)
    {
        var deadline = Stopwatch.StartNew();
        string last = "initial board not rendered";
        while (deadline.Elapsed.TotalMilliseconds < 8000)
        {
            ct.ThrowIfCancellationRequested();
            Observation obs = await ObserveGameAsync(page, ct).ConfigureAwait(false);
            AssertSameGameLocation(obs.Url, locationKey);
            if (!obs.WitnessPresent) throw new SkillFailure("input-witness-missing", "passive input witness is not present");
            if (obs.WitnessCount != 0) throw new SkillFailure("user-input", "input reached the game before automation started");
            string invalid = ValidateInitial(obs);
            if (invalid == null) return obs;
            last = invalid;
            await Task.Delay(90, ct).ConfigureAwait(false);
        }
        throw new SkillFailure("initial-board-timeout", last);
    }

    static async Task<Observation> WaitForVerifiedMoveAsync(IPage page, string locationKey, int[] before, int direction, int expectedScore, int[] afterMove, bool[] merged, bool fastNow, CancellationToken ct)
    {
        var deadline = Stopwatch.StartNew();
        double timeout = fastNow ? 1500 : 2200;
        string lastReason = "verification-timeout";
        string lastDetail = "post-move board did not reach a verified state";
        bool sawBoardChange = false;

        while (deadline.Elapsed.TotalMilliseconds < timeout)
        {
            ct.ThrowIfCancellationRequested();
            Observation obs = await ObserveGameAsync(page, ct).ConfigureAwait(false);
            AssertSameGameLocation(obs.Url, locationKey);
            if (!SameBoard(obs.Board, before)) sawBoardChange = true;

            string invalid = ValidatePostMove(obs, expectedScore, afterMove, merged, out string detail);
            if (invalid == null) return obs;
            lastReason = invalid;
            lastDetail = detail;
            await Task.Delay(fastNow ? 14 : 24, ct).ConfigureAwait(false);
        }

        if (!sawBoardChange) throw new SkillFailure("stale-board", "board was unchanged after the key dispatch window");
        throw new SkillFailure(lastReason, lastDetail);
    }

    static string ValidateInitial(Observation obs)
    {
        if (!obs.HasTileContainer) return "tile container missing";
        if (obs.InvalidTiles != 0 || obs.DuplicateCells != 0) return "initial tile DOM is inconsistent";
        if (obs.TileCount != 2) return "expected two initial tiles, observed " + obs.TileCount.ToString(CultureInfo.InvariantCulture);
        if (CountTrue(obs.New) != 2) return "initial tiles do not both carry tile-new";
        if (obs.Score != 0) return "initial score is not zero";
        if (obs.Won || obs.Over) return "fresh game already has a termination overlay";
        for (int i = 0; i < 16; i++)
        {
            if (obs.Board[i] != 0 && obs.Board[i] != 2 && obs.Board[i] != 4) return "initial tile value is not 2 or 4";
        }
        return null;
    }

    static string ValidatePostMove(Observation obs, int expectedScore, int[] afterMove, bool[] merged, out string detail)
    {
        detail = "";
        if (!obs.HasTileContainer) return Fail("tile-container-missing", out detail);
        if (obs.InvalidTiles != 0) return Fail("invalid-tile-dom", out detail, "tile class, text, or position mismatch");
        if (obs.DuplicateCells != 0) return Fail("duplicate-tile-position", out detail, "two rendered tiles occupy one cell");
        if (obs.TileCount != CountTiles(afterMove) + 1) return Fail("tile-count-mismatch", out detail, "expected moved tiles plus exactly one spawned tile");
        if (CountTrue(obs.New) != 1) return Fail("new-tile-count-mismatch", out detail, "expected exactly one rendered tile-new marker");
        if (obs.Score != expectedScore) return Fail("score-mismatch", out detail, "expected score " + expectedScore.ToString(CultureInfo.InvariantCulture) + ", observed " + obs.Score.ToString(CultureInfo.InvariantCulture));

        int spawnCount = 0;
        int spawnIndex = -1;
        for (int i = 0; i < 16; i++)
        {
            int expected = afterMove[i];
            int actual = obs.Board[i];
            if (actual == expected) continue;
            if (expected == 0 && (actual == 2 || actual == 4))
            {
                spawnCount++;
                spawnIndex = i;
                if (!obs.New[i]) return Fail("new-tile-class-missing", out detail, "spawned tile lacks tile-new at cell " + i.ToString(CultureInfo.InvariantCulture));
            }
            else
            {
                return Fail("board-mismatch", out detail, "cell " + i.ToString(CultureInfo.InvariantCulture) + " expected " + expected.ToString(CultureInfo.InvariantCulture) + ", observed " + actual.ToString(CultureInfo.InvariantCulture));
            }
        }
        if (spawnCount != 1) return Fail("spawn-count-mismatch", out detail, "observed " + spawnCount.ToString(CultureInfo.InvariantCulture) + " spawned cells");
        if (spawnIndex < 0 || (obs.Board[spawnIndex] != 2 && obs.Board[spawnIndex] != 4)) return Fail("spawn-value-invalid", out detail);

        if (CountTrue(obs.Merged) != CountTrue(merged)) return Fail("merge-count-mismatch", out detail, "rendered tile-merged markers do not match expected merges");
        for (int i = 0; i < 16; i++)
        {
            if (merged[i] && !obs.Merged[i]) return Fail("merge-class-missing", out detail, "merged tile lacks tile-merged at cell " + i.ToString(CultureInfo.InvariantCulture));
        }

        bool has2048 = false;
        for (int i = 0; i < 16; i++) has2048 |= obs.Board[i] >= 2048;
        if (has2048 != obs.Won) return Fail("win-flag-mismatch", out detail, "2048 tile and game-won termination do not agree");
        if (obs.Won && obs.Over) return Fail("termination-conflict", out detail);
        bool legalExists = AnyLegalMove(obs.Board);
        if (obs.Over == legalExists) return Fail("game-over-flag-mismatch", out detail, "game-over termination and legal-move state do not agree");
        return null;
    }

    static string Fail(string reason, out string detail, string text = null)
    {
        detail = text ?? reason;
        return reason;
    }

    static string ValidateActionWitness(Observation post, int baselineWitness, string expectedKey)
    {
        if (!post.WitnessPresent) return "passive input witness is not present after the move";
        int delta = post.WitnessCount - baselineWitness;
        if (delta != 1)
            return "expected exactly one automation keydown after move dispatch, observed " + delta.ToString(CultureInfo.InvariantCulture);
        if (!"keydown".Equals(post.LastEventType, StringComparison.Ordinal) || !expectedKey.Equals(post.LastEventKey, StringComparison.Ordinal))
            return "unexpected last input " + post.LastEventType + ":" + post.LastEventKey;
        return null;
    }

    static string ValidateSearch(SearchObservation obs, string query, out int visible, out int matched, out int termCount, out string firstTitle)
    {
        visible = 0;
        matched = 0;
        termCount = 0;
        firstTitle = "";
        if (!obs.ContentVisible) return "results-not-visible";
        if (!QueryEchoMatches(obs, query)) return "query-echo-mismatch";

        var wanted = SignificantTokens(query);
        termCount = wanted.Count;
        int required = termCount == 0 ? 0 : termCount == 1 ? 1 : (int)Math.Ceiling(termCount * 0.6);
        foreach (var result in obs.Results)
        {
            if (!result.Visible || string.IsNullOrWhiteSpace(result.Title)) continue;
            visible++;
            if (firstTitle.Length == 0) firstTitle = result.Title;
            var resultTokens = SignificantTokens(result.Title + " " + result.Snippet, includeStopWords: true);
            int hits = wanted.Count(resultTokens.Contains);
            matched = Math.Max(matched, hits);
        }

        if (visible == 0) return "no-visible-results";
        if (matched < required) return "results-do-not-match-query";
        return null;
    }

    static bool QueryEchoMatches(SearchObservation obs, string query)
    {
        if (obs.InputValue != null && NormalizeSpace(obs.InputValue).Equals(NormalizeSpace(query), StringComparison.OrdinalIgnoreCase)) return true;
        if (!Uri.TryCreate(obs.Url, UriKind.Absolute, out Uri uri)) return false;
        foreach (string part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] pair = part.Split('=', 2);
            if (pair.Length != 2 || !pair[0].Equals("q", StringComparison.OrdinalIgnoreCase)) continue;
            string value = Uri.UnescapeDataString(pair[1].Replace('+', ' '));
            if (NormalizeSpace(value).Equals(NormalizeSpace(query), StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    static HashSet<string> SignificantTokens(string text, bool includeStopWords = false)
    {
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in Regex.Matches((text ?? "").ToLowerInvariant(), @"[\p{L}\p{N}]+"))
        {
            string token = match.Value;
            if (token.Length < 3) continue;
            if (!includeStopWords && IsStopWord(token)) continue;
            tokens.Add(token);
        }
        return tokens;
    }

    static bool IsStopWord(string token)
    {
        switch (token)
        {
            case "the": case "and": case "for": case "with": case "what": case "how": case "who":
            case "when": case "where": case "why": case "are": case "was": case "were": case "from":
            case "that": case "this": case "about": case "latest": case "news":
                return true;
            default:
                return false;
        }
    }

    static bool IsCaptcha(SearchObservation obs)
    {
        if (obs.HasCaptchaNode) return true;
        string body = (obs.Body ?? "").ToLowerInvariant();
        if (obs.ResultCount > 0) return false;
        return body.Contains("unusual traffic") ||
               body.Contains("verify you're not a bot") ||
               body.Contains("verify you are human") ||
               body.Contains("complete the following challenge") ||
               body.Contains("select all squares") ||
               body.Contains("drag the slider");
    }

    static bool IsBingSearchUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri uri)) return false;
        return (uri.Host.Equals("bing.com", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".bing.com", StringComparison.OrdinalIgnoreCase)) &&
               uri.AbsolutePath.Equals("/search", StringComparison.OrdinalIgnoreCase);
    }

    static async Task<Observation> ObserveGameAsync(IPage page, CancellationToken ct)
    {
        string json = await page.EvaluateAsync<string>(ObserveGameScript).WaitAsync(ct).ConfigureAwait(false);
        return Observation.Parse(json);
    }

    static async Task<SearchObservation> ObserveSearchAsync(IPage page, CancellationToken ct)
    {
        string json = await page.EvaluateAsync<string>(ObserveSearchScript).WaitAsync(ct).ConfigureAwait(false);
        return SearchObservation.Parse(json);
    }

    static async Task<IPage> NewIsolatedPageAsync(bool headless, CancellationToken ct, bool blockGameTrackers = false)
    {
        ct.ThrowIfCancellationRequested();
        if (_browser != null && (!_browser.IsConnected || _browserHeadless != headless))
            await CloseBrowserNoGateAsync().ConfigureAwait(false);

        if (_browser == null)
        {
            if (_playwright == null) _playwright = await Playwright.CreateAsync().WaitAsync(ct).ConfigureAwait(false);
            Exception last = null;
            foreach (string channel in new[] { "msedge", "chrome" })
            {
                try
                {
                    _browser = await _playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
                    {
                        Channel = channel,
                        Headless = headless,
                        Timeout = 10000,
                        Args = new[]
                        {
                            "--no-first-run",
                            "--no-default-browser-check",
                            "--disable-session-crashed-bubble",
                            "--hide-crash-restore-bubble"
                        }
                    }).WaitAsync(ct).ConfigureAwait(false);
                    _browserHeadless = headless;
                    _channel = channel;
                    break;
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    last = ex;
                    try
                    {
                        if (_browser != null) await _browser.CloseAsync().ConfigureAwait(false);
                    }
                    catch { }
                    _browser = null;
                }
            }
            if (_browser == null) throw new SkillFailure("browser-launch-failed", Clean(last == null ? "neither msedge nor chrome launched" : last.Message, 140));
        }

        if (_context != null)
        {
            try { await _context.CloseAsync().ConfigureAwait(false); } catch { }
            _context = null;
            _page = null;
        }

        _context = await _browser.NewContextAsync(new BrowserNewContextOptions
        {
            AcceptDownloads = false,
            Locale = "en-US",
            ViewportSize = new ViewportSize { Width = 980, Height = 900 }
        }).WaitAsync(ct).ConfigureAwait(false);
        _context.SetDefaultTimeout(5000);
        _context.SetDefaultNavigationTimeout(OperationTimeoutMs);
        if (blockGameTrackers)
        {
            await _context.RouteAsync("**/*", async route =>
            {
                if (IsFirstPartyGameAsset(route.Request.Url)) await route.ContinueAsync().ConfigureAwait(false);
                else await route.AbortAsync().ConfigureAwait(false);
            }).WaitAsync(ct).ConfigureAwait(false);
        }
        await _context.AddInitScriptAsync(InputWitnessScript).WaitAsync(ct).ConfigureAwait(false);
        _page = await _context.NewPageAsync().WaitAsync(ct).ConfigureAwait(false);
        return _page;
    }

    static async Task CloseBrowserNoGateAsync()
    {
        if (_context != null)
        {
            try { await _context.CloseAsync().ConfigureAwait(false); } catch { }
            _context = null;
        }
        _page = null;
        if (_browser != null)
        {
            try { await _browser.CloseAsync().ConfigureAwait(false); } catch { }
            _browser = null;
        }
        if (_playwright != null)
        {
            try { _playwright.Dispose(); } catch { }
            _playwright = null;
        }
        _channel = "";
    }


    static bool IsFirstPartyGameAsset(string url)
    {
        if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || url.StartsWith("blob:", StringComparison.OrdinalIgnoreCase)) return true;
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri uri)) return true;
        return uri.Host.Equals("2048game.com", StringComparison.OrdinalIgnoreCase) ||
               uri.Host.Equals("www.2048game.com", StringComparison.OrdinalIgnoreCase);
    }

    static void AssertSameGameLocation(string observedUrl, string expectedKey)
    {
        string observedKey;
        try { observedKey = UrlKey(observedUrl); } catch { observedKey = observedUrl ?? ""; }
        if (!observedKey.Equals(expectedKey, StringComparison.OrdinalIgnoreCase))
            throw new SkillFailure("page-navigated", "game page navigated from " + expectedKey + " to " + Clean(observedUrl, 100));
    }

    static string UrlKey(string url)
    {
        var uri = new Uri(url);
        return uri.Scheme + "://" + uri.Host + uri.AbsolutePath;
    }

    static string KeyForDirection(int direction)
    {
        return direction switch
        {
            TilePlayer.Up => "ArrowUp",
            TilePlayer.Right => "ArrowRight",
            TilePlayer.Down => "ArrowDown",
            TilePlayer.Left => "ArrowLeft",
            _ => throw new ArgumentOutOfRangeException(nameof(direction))
        };
    }

    static bool SameBoard(int[] a, int[] b)
    {
        for (int i = 0; i < 16; i++) if (a[i] != b[i]) return false;
        return true;
    }

    static int CountTiles(int[] board)
    {
        int count = 0;
        for (int i = 0; i < 16; i++) if (board[i] != 0) count++;
        return count;
    }

    static int CountTrue(bool[] flags)
    {
        int count = 0;
        for (int i = 0; i < flags.Length; i++) if (flags[i]) count++;
        return count;
    }

    static bool AnyLegalMove(int[] board)
    {
        for (int y = 0; y < 4; y++)
        {
            for (int x = 0; x < 4; x++)
            {
                int value = board[y * 4 + x];
                if (value == 0) return true;
                if (x + 1 < 4 && board[y * 4 + x + 1] == value) return true;
                if (y + 1 < 4 && board[(y + 1) * 4 + x] == value) return true;
            }
        }
        return false;
    }

    static bool IsNavigationRace(PlaywrightException ex)
    {
        string message = ex.Message ?? "";
        return message.IndexOf("Execution context was destroyed", StringComparison.OrdinalIgnoreCase) >= 0 ||
               message.IndexOf("frame was detached", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    static string FormatPlay(bool ok, string outcome, PlayStats stats, Stopwatch total, int score, string reason, string detail, string channel)
    {
        int divisor = Math.Max(1, stats.Completed);
        var sb = new StringBuilder(256);
        sb.Append(ok ? "2048 ok" : "2048 fail");
        if (!ok) sb.Append(" reason=").Append(reason ?? "unknown");
        sb.Append(" outcome=").Append(outcome)
          .Append(" moves=").Append(stats.Completed).Append('/').Append(stats.Requested)
          .Append(" score=").Append(score)
          .Append(" maxTile=").Append(stats.MaxTile)
          .Append(" firstVerifiedMs=").Append(Num(stats.FirstVerifiedMs))
          .Append(" setupMs=").Append(Num(stats.SetupMs))
          .Append(" planAvgMs=").Append(Num(stats.PlanningMs / divisor))
          .Append(" observeAvgMs=").Append(Num(stats.ObserveMs / divisor))
          .Append(" actionAvgMs=").Append(Num(stats.ActionMs / divisor))
          .Append(" verifyAvgMs=").Append(Num(stats.VerificationMs / divisor))
          .Append(" plannerNodesAvg=").Append((stats.PlannerNodes / divisor).ToString(CultureInfo.InvariantCulture))
          .Append(" e2eMs=").Append(Num(total.Elapsed.TotalMilliseconds));
        if (!string.IsNullOrEmpty(channel)) sb.Append(" channel=").Append(channel);
        if (!string.IsNullOrEmpty(detail)) sb.Append(" detail=\"").Append(Clean(detail, 140)).Append('"');
        return sb.ToString();
    }

    static string FormatSearch(bool ok, string query, int results, int visible, string terms, string firstTitle, double firstResultMs, Stopwatch total, string reason, string detail, string channel)
    {
        var sb = new StringBuilder(256);
        sb.Append(ok ? "search ok" : "search fail");
        if (!ok) sb.Append(" reason=").Append(reason ?? "unknown");
        sb.Append(" engine=bing")
          .Append(" query=\"").Append(Clean(query, 100)).Append('"')
          .Append(" results=").Append(results)
          .Append(" visible=").Append(visible)
          .Append(" terms=").Append(terms)
          .Append(" first=\"").Append(Clean(firstTitle, 90)).Append('"')
          .Append(" firstResultMs=").Append(Num(firstResultMs))
          .Append(" e2eMs=").Append(Num(total.Elapsed.TotalMilliseconds));
        if (!string.IsNullOrEmpty(channel)) sb.Append(" channel=").Append(channel);
        if (!string.IsNullOrEmpty(detail)) sb.Append(" detail=\"").Append(Clean(detail, 140)).Append('"');
        return sb.ToString();
    }

    static string Num(double value) => value.ToString("0.0", CultureInfo.InvariantCulture);

    static string Clean(string text, int max)
    {
        if (string.IsNullOrEmpty(text)) return "";
        string cleaned = Regex.Replace(text, "\\s+", " ").Replace('"', '\'').Trim();
        return cleaned.Length <= max ? cleaned : cleaned.Substring(0, max - 1) + "…";
    }

    static string NormalizeSpace(string text) => Regex.Replace((text ?? "").Trim(), "\\s+", " ");

    sealed class PlayStats
    {
        internal int Requested;
        internal int Completed;
        internal int Score;
        internal int MaxTile;
        internal string Outcome = "playing";
        internal double FirstVerifiedMs;
        internal double SetupMs;
        internal double PlanningMs;
        internal double ObserveMs;
        internal double ActionMs;
        internal double VerificationMs;
        internal long PlannerNodes;
    }

    sealed class Observation
    {
        internal string Url = "";
        internal bool HasTileContainer;
        internal int TileCount;
        internal int InvalidTiles;
        internal int DuplicateCells;
        internal int Score = -1;
        internal bool Won;
        internal bool Over;
        internal bool WitnessPresent;
        internal int WitnessCount = -1;
        internal string LastEventType = "";
        internal string LastEventKey = "";
        internal readonly int[] Board = new int[16];
        internal readonly bool[] New = new bool[16];
        internal readonly bool[] Merged = new bool[16];

        internal static Observation Parse(string json)
        {
            using var doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            var obs = new Observation
            {
                Url = GetString(root, "url"),
                HasTileContainer = GetBool(root, "hasTileContainer"),
                Score = GetInt(root, "score")
            };
            string messageClass = GetString(root, "messageClass") ?? "";
            obs.Won = messageClass.Contains("game-won", StringComparison.Ordinal);
            obs.Over = messageClass.Contains("game-over", StringComparison.Ordinal);

            foreach (JsonElement tile in root.GetProperty("tiles").EnumerateArray())
            {
                obs.TileCount++;
                int x = GetInt(tile, "x");
                int y = GetInt(tile, "y");
                int value = GetInt(tile, "value");
                string text = GetString(tile, "text") ?? "";
                bool valid = x >= 1 && x <= 4 && y >= 1 && y <= 4 && value >= 2 && (value & (value - 1)) == 0 &&
                             text == value.ToString(CultureInfo.InvariantCulture);
                if (!valid)
                {
                    obs.InvalidTiles++;
                    continue;
                }
                int index = (y - 1) * 4 + (x - 1);
                if (obs.Board[index] != 0) obs.DuplicateCells++;
                obs.Board[index] = value;
                obs.New[index] = GetBool(tile, "isNew");
                obs.Merged[index] = GetBool(tile, "isMerged");
            }

            JsonElement witness = root.GetProperty("witness");
            obs.WitnessPresent = GetBool(witness, "present");
            obs.WitnessCount = GetInt(witness, "count");
            if (witness.TryGetProperty("events", out JsonElement events) && events.ValueKind == JsonValueKind.Array)
            {
                int count = events.GetArrayLength();
                if (count > 0)
                {
                    JsonElement last = events[count - 1];
                    obs.LastEventType = GetString(last, "type") ?? "";
                    obs.LastEventKey = GetString(last, "key") ?? "";
                }
            }
            return obs;
        }
    }

    sealed class SearchObservation
    {
        internal string Url = "";
        internal string InputValue;
        internal bool ContentVisible;
        internal int ResultCount;
        internal bool HasCaptchaNode;
        internal string Body = "";
        internal bool WitnessPresent;
        internal int WitnessCount = -1;
        internal readonly List<SearchResult> Results = new();

        internal static SearchObservation Parse(string json)
        {
            using var doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            var obs = new SearchObservation
            {
                Url = GetString(root, "url"),
                InputValue = root.TryGetProperty("inputValue", out JsonElement input) && input.ValueKind == JsonValueKind.String ? input.GetString() : null,
                ContentVisible = GetBool(root, "contentVisible"),
                ResultCount = GetInt(root, "resultCount"),
                HasCaptchaNode = GetBool(root, "hasCaptchaNode"),
                Body = GetString(root, "body")
            };
            foreach (JsonElement item in root.GetProperty("results").EnumerateArray())
            {
                obs.Results.Add(new SearchResult
                {
                    Title = GetString(item, "title"),
                    Href = GetString(item, "href"),
                    Snippet = GetString(item, "snippet"),
                    Visible = GetBool(item, "visible")
                });
            }
            JsonElement witness = root.GetProperty("witness");
            obs.WitnessPresent = GetBool(witness, "present");
            obs.WitnessCount = GetInt(witness, "count");
            return obs;
        }
    }

    sealed class SearchResult
    {
        internal string Title = "";
        internal string Href = "";
        internal string Snippet = "";
        internal bool Visible;
    }

    sealed class SkillFailure : Exception
    {
        internal readonly string Reason;
        internal readonly string Detail;

        internal SkillFailure(string reason, string detail = null) : base(detail ?? reason)
        {
            Reason = reason;
            Detail = detail ?? reason;
        }
    }

    static string GetString(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    static int GetInt(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out JsonElement value)) return 0;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number) ? number : 0;
    }

    static bool GetBool(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.True;
    }
}
