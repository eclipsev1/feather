# Changelog

All notable changes to **Feather** (`eclipsev1/feather`), the fast, local-first Windows desktop agent.

---

## [0.5.1] - 2026-12-22

Reliability, speed, preemption, and browser-matching fixes (100% general, zero site/game hardcoding):

- **Pre-click invalidation and `actionEpoch` preemption:** Queued motor actions (`click_id`, `click_label`, `click`, `double_click`, `right_click`, `drag`, `type_id`, `type`, `key`) now abort cleanly and grab a fresh frame when preempted by a new voice steer/turn or when the foreground HWND changes since capture (also checked right before UIA `TryInvokeElementAsync`).
- **20s Silero `activeSpeech` safety cap:** Prevents continuous ambient noise from wedging voice listening by clearing `activeSpeech`, resetting `sileroVad`, and resetting Earlybird state if un-flushed speech reaches 20s.
- **Browser suffix app matching:** `ResolveDynamicAppFuzzy` and `OpenAppDynamic` now strip trailing `browser` / `web browser` so `"open brave browser"` resolves to Brave instead of fuzzy-matching Opera Browser.
- **Autonomous play and form-field entry:** Added `AllowsPlayInput`, `AllowsFieldEntry`, `focusedEditableInput`, `IsSensitiveFieldName`, and `IsNonTypingGoal` so active browser games and non-sensitive labeled inputs work without false `"Did you want me to type that?"` pauses.
- **Viewport speed, OCR ranking, and fallback:** Faster normal click settle polls (`18/42 ms` fast, `35/75 ms` normal), skipped redundant OCR on unchanged viewport frames, deferred `low -> medium` escalation inside viewports to protect prompt cache hits, restricted OCR boosts to true non-Latin scripts (`-2000` demotion for static banners), kept `discover` marked blocked when Wikipedia returns zero hits, and added an automatic `discover -> find_place` fallback.
- **Observability:** Logged Fireworks `x-request-id` (`req=`) on stream and non-stream calls in `Model.cs`.
- **Credits:** Updated `README.md` credits from `deegolol/echo` to `Swooplet-Omni-2B`.

---

## [0.5.0] - 2026-12-21

Your PC just learned to see, read, and stop clicking the ocean.

This update upgrades Feather across vision, maps, search, speed, caching, tab/app matching, and voice reliability without adding a single hardcoded site or game rule.

### Headline upgrades
- **Automatic 0-VRAM scene and map OCR:** On every new viewport frame, Feather scans the screen body for street signs, shopfronts, non-Latin scripts, and country/city labels and hands back `0..1000` coordinates. Tiny crops get `3x` bicubic upscaling plus an auto-inverted contrast retry for faded or light-on-dark signs. Static repeated banners, ads, and footers sitting in the same spot across 3+ frames are demoted automatically (`SceneLinePersistence` with punctuation-normalized keys) so fresh labels stay at the top (`600`-char cap, up to `20` boxes).
- **Open-water pin guard and calibrated `0..1000` ruler:** `ShouldCheckWaterPin` now covers both `minimap` and `mini-map` targets (while keeping `hover` unblocked) and blocks up to 2 repeated clicks on the same flat blue water cell. Added a per-turn `0..1000` ruler anchor and `XyRescaled` history warning whenever a planner emits `1280x720` pixel coordinates above `1000`.
- **37.1 CPS visual tracker (freeze-free):** Fixed the DXGI stall and cursor-occlusion rejections in `VisualTargetTracker`. Verified live at **371 clicks in 10.0s (37.1 CPS, 41 ms max gap)** on a pure canvas reaction grid with zero freezes.
- **2x prompt cache hit rate:** Wired `prompt_cache_key`, chunked append-only history, and stable prefix ordering across `Model.cs`, `AgentLoop.cs`, and `Live.cs`. Live Fireworks cache hits jumped from **31.8% to 57-61%**.
- **Search and geocoding fallbacks:** When DuckDuckGo returns HTTP 202 or a challenge, `Knowledge.DiscoverAsync` cleanly falls back to the public Wikipedia Search API. `FindPlaceAsync` adds an English Komoot Photon fallback, country codes, and bounding-box zoom hints (`~Xkm/street`, `~Xkm/city`, `~Xkm/region`).
- **Delta-atlas and sub-millisecond scroll vision:** Ported `AtlasLayout` (shelf-packed multi-region change crops), `ScrollMatch` (`<1 ms` row-signature vertical scroll verification), and `ScreenInsights` (duplicate-control peer context, action feedback pause guards, and horizontal + vertical oscillation guards).

### Voice, tab/app matching, and reliability
- **Smarter app & tab matching:** Added whole-word matching (`ContainsWholeWord`) and tighter fuzzy edit distance (`<= 1`) so `"open Wordle"` never opens Microsoft Word. Upgraded `ScoreTabTitleMatch` to strip Brave/Chrome memory suffixes and rank exact trailing site suffixes (` - `, ` / `, ` | `) ahead of incidental mentions inside page titles, including single-character site names (`"open x"`).
- **Mode, pause, and ASR fixes:** Softened `TrimDeadAir` thresholds so opening words aren't clipped off short commands (`"Open brave"`), added jammed single-word fusion (`"OpenX"` + `"Uh open X."`), fixed `StripSpeedPhrases` leaving `"use"` behind, stopped bare `"pause"` from arming standby (routes to active media pause instead), added `continue playing`/`resume playing` to `InferMode` (`Continuous`), and added `hey feather` standby wake support.
- **Cleaner grounding & navigation:** Added `ShouldSkipSwoopletForGoal` for ordinal/visual queries and duplicate control labels (e.g. two `"Restore"` icons), `CanSkipVerifyAfterBatch` (explicitly keeping navigation-prep keys `ctrl+t`/`ctrl+l`/`ctrl+k`/`ctrl+f` from exiting multi-turn navigation early), and `Actions.ScrollInActiveWindow` so scrolling moves out of chrome/edges into the active body first.
- **Better bleed and ambient speech filtering:** Acoustic echo/bleed gating runs even before voiceprint enrollment, steady-music bleed is caught more reliably, and desktop call/video/music awareness (`ConversationContext`) ignores casual chatter when nobody is talking to Feather.
- **Cleaner memory and handles:** Raised the reasoning-tail JSON salvage buffer to a rolling `12288` chars, added a 3-day TTL and transient-target filter to `LessonsStore`, fixed `:0.1` elapsed-time formatting typos, trimmed stray leading punctuation on live handoffs, and disposed COM `AudioSessionControl` and `Process` handles cleanly.

### Verified
- `dotnet build Lightning.csproj -c Release`: 0 errors
- `Feather.exe --self-test`: pass (covers OCR persistence, water-guard, rescale, oscillation, whole-word focus, tab suffix, `InferMode`, `CanSkipVerifyAfterBatch`, and TTL tests)
- Secret scan: `LEAKS=0`

---

## [0.4.0] - 2026-12-21

**Ultrafast mode, 100% local GPU speech, zero Groq.**

- Removed Groq STT completely. Speech runs locally with CUDA `whisper-server.exe` + Parakeet TDT v2 + SmartTurn v3.2 endpointing.
- Restored the classic warm gold orb and HUD palette under Ultrafast mode.
- Fixed Windows focus-locking (`ForceForegroundWindow`), `TabItem` high-risk approval false positives, and literal voice rescues (`24-8` to `2048`).
- Added `LessonsStore` per-app mistake memory, stuck-only advisor escalation, `SwoopletClient` 224x128 closeup crops, and DeskDive window scoring (`DWMWA_CLOAKED` aware).

---

## [0.3.0] - 2026-12-20

**Precision cursor physics, streaming cards, and live self-correction.**

- Added Skydive-style cursor physics, frosted streaming reply cards, and pearl/champagne branding inside the horizontal bar.
- Added 2-stage native-resolution fovea grounding, Set-of-Mark badges placed outside small icons, and red missed-click crosshair self-correction.
- Added DXGI Desktop Duplication capture (`<0.05 ms` no-change polls), SmartTurn v3.2 endpointing, `SpeakerGate` voiceprint support, and optional local CLI planner hooks.

---

## [0.2.0] - 2026-12-20

**Autonomous desktop control with zero hardcoded site rules.**

- Removed hardcoded app/site routing in favor of Windows UI Automation (`click_id`, `type_id`), keyboard shortcuts, OCR snapping, and live vision.
- Added steerable mid-run voice updates, voice/card approval gates for risky clicks, a screen-recording consent prompt, and double-`Esc` instant stop (so spoken `"stop"` or `"bye"` won't accidentally kill long runs).
- Added a visual 4x4 grid reader + expectimax loop, browser-tab-safe `ctrl+w` handling, and automatic fallback cooldowns for optional external planners.

---

## [0.1.0] - 2026-12-19

**First release: meet Feather.**

- Initial local-first Windows 10/11 desktop assistant built on `.NET 9` and WebView2.
- Sits quietly at the top of your screen as a small floating orb, hidden from screen captures.
- Speak or type naturally to open apps, click, type, navigate, and ask about what is on your screen.
- Runs locally with Ollama by default with zero telemetry. MIT licensed.
