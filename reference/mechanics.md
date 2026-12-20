# Feather orb and badge

Feather renders its own droplet orb (`ui/assets/App.png`, blue at rest and warm
amber in Lightning mode) centered above a compact dark capsule pill with a
circular Stop/Resume button. During startup or when WebView2 is unavailable,
`src/ListeningBadge.cs` draws the same Feather orb artwork natively so no
placeholder or third-party logo ever flashes on screen.

Behavior:
- At rest, only the Feather orb and status pill appear.
- Live speech gently animates the orb scale and glow, not the text.
- Replies and action status appear on the compact card beneath the orb.
- Pressing `Esc` twice stops active work immediately; spoken `stop`/`bye` are
  ignored so conditional goals (e.g. `"stop when score reaches 1000"`) work.
- Clicking the orb opens typed command input; right-clicking opens settings.
- Moving the mouse or pressing a key mid-task immediately yields control back.
- Only the orb and pill accept pointer input; surrounding pixels pass through.
- `SetWindowDisplayAffinity` keeps Feather invisible in screenshots.
