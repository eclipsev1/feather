# Feather overlay

Open index.html for an offline charcoal preview. Click the feather and type a speed phrase in the pill. Press Enter. Drag the drop to reposition it. The circular button interrupts immediately and becomes Resume. Esc cancels text entry or interrupts.

## Host integration

Open index.html?overlay or Feather.html?overlay in a transparent host. This makes the document background transparent. Windows compositing, topmost placement, DPI, input pass-through outside the widget, and microphone recognition belong to the native host. For corner lighting, match the transparent surface to the monitor bounds. For a cropped widget surface, render the glow on a separate non-interactive monitor-sized layer using the light function in overlay.js and the #sun rules in overlay.css.

Feather never opens the microphone, speaks, sends requests or operates the desktop. Listening is a visual state. Forward one completed utterance at a time. The speed event communicates a request to the host, which decides how to schedule work.

```js
Feather.setState('listening')
Feather.setAudioLevel(0.54)
Feather.setTranscript('go faster', true)
Feather.setAction('Sorting photos')
Feather.setTranscript('normal speed', true)
Feather.interrupt()
```

All methods also exist on window.

| Method | Behavior |
| --- | --- |
| setTranscript(text, isFinal = true) | Ignores partial results. Final phrases such as “go faster”, “go fastest”, “go lightning”, and “do it as fast as you can” turn on gold. “Slow down”, “normal speed” and “lightning off” restore blue. Other text leaves speed unchanged. No transcript surface. |
| setSpeedMode(enabled) | Applies a Boolean directly. Repeated values never restart the pulse. |
| setState(name) | Accepts idle, connecting, listening, thinking, acting, working, interrupted, success, error and paused. Returns false for unknown names. |
| setAudioLevel(level) | Clamps normalized microphone amplitude to 0–1. |
| setAction(description) | Displays a short task in the existing pill. An empty description restores Working. |
| interrupt() | Clears input, level, task and Ultrafast mode. Settles to paused after 520 ms unless a new state arrives. |
| getState() | Returns state, lightning, level and action. |

Listen on window for CustomEvent names feather:speed, feather:state, feather:command, feather:interrupt and feather:resume. Payloads in event.detail contain enabled, state or text respectively for the first three. In WebView2, attach a bridge after navigation if desired.

```js
for (const type of ['speed','state','command','interrupt','resume']) {
  window.addEventListener('feather:' + type, ({detail}) => {
    window.chrome?.webview?.postMessage({type, ...detail})
  })
}
```

For incoming transcripts, serialize values in the .NET host before evaluating JavaScript.

```cs
string argument = System.Text.Json.JsonSerializer.Serialize(transcript);
await webView.CoreWebView2.ExecuteScriptAsync($"Feather.setTranscript({argument}, true)");
```

## Design tokens

- 54 × 54 DIP drop, 84 × 28 DIP Listening pill, 6 DIP overlap, 16 DIP stop circle, 6 DIP square. Segoe UI Semibold at 11 DIP.
- orb.svg contains the editable static glass and feather. The same vector is inline in index.html. The animated contour in motion.js uses five cubic segments. The feather remains steady as the glass flexes.
- motion.js defines blue, champagne and muted palettes, phase rate, breathing, contour travel and mic gain. Audio envelope attack takes 44 ms and release 136 ms. Gold interpolates with a 166 ms time constant. Reduced motion removes deformation, travel and pulses.
- overlay.js computes a stable dithered corner texture once. The four reflections use the same mirrored texture. The surface has no pointer events.
- assets includes the mark, wordmarks, cursor and multi-size Windows icons. Feather.cur uses the upper-right tip as its hot spot. No system cursor changes are made.

