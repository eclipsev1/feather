using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace Lightning;

/// <summary>
/// Click-through, capture-excluded floating Feather cursor + Skydive-style pill tag
/// using ui/assets/Cursor.png (upper-right hotspot 105/128, 13/128).
/// 60 fps physics: smooth fade-in/out, velocity-driven feather banking tilt, tactile click squish,
/// concentric hotspot landing ripples, soft drop shadow, spring-width action pill, and subtle idle float.
/// Never mutates Windows system cursors.
/// </summary>
internal static class FeatherCursor
{
    const float HotXNorm = 105f / 128f;
    const float HotYNorm = 13f / 128f;
    const int FadeInMs = 140;
    const int FadeOutMs = 300;
    const int ClickAnimMs = 360;

    static readonly object Gate = new();
    static readonly ImageAttributes ShadowAttrs = BuildShadowAttrs();
    static Control marshal;
    static System.Windows.Forms.Timer timer;
    static LayerWindow window;
    static Bitmap cursorArt;
    static bool initialized;
    static bool disposed;
    static bool active;
    static bool speedMode;
    static string label = "";
    static long showStartAt;
    static long holdUntil;
    static long clickAt = -10000;
    static bool clickRight;
    static Point clickOrigin;

    // 60 fps smoothed physics state (UI thread only).
    static long lastTickAt;
    static PointF prevCursor = new(float.NaN, float.NaN);
    static float tiltDeg;
    static float smoothPillW;
    static Point lastRenderedPos = new(int.MinValue, int.MinValue);
    static string lastRenderedLabel = "";
    static bool lastRenderedSpeed;
    static byte lastRenderedAlpha;
    static bool wasVisible;

    internal static bool Active { get { lock (Gate) return active || Environment.TickCount64 < holdUntil; } }

    internal static void Initialize()
    {
        lock (Gate)
        {
            if (initialized || disposed) return;
            initialized = true;
        }
        try
        {
            marshal = new Control();
            marshal.CreateControl();
            timer = new System.Windows.Forms.Timer { Interval = 16 };
            timer.Tick += (_, _) => TickUi();
            LoadArtwork();
        }
        catch (Exception ex)
        {
            Program.Log("FeatherCursor init: " + ex.Message);
        }
    }

    static ImageAttributes BuildShadowAttrs()
    {
        var attrs = new ImageAttributes();
        attrs.SetColorMatrix(new ColorMatrix(
        [
            [0f, 0f, 0f, 0f, 0f],
            [0f, 0f, 0f, 0f, 0f],
            [0f, 0f, 0f, 0f, 0f],
            [0f, 0f, 0f, 0.38f, 0f],
            [0f, 0f, 0f, 0f, 1f]
        ]));
        return attrs;
    }

    static void LoadArtwork()
    {
        if (cursorArt != null) return;
        string[] candidates =
        {
            Path.Combine(AppContext.BaseDirectory, "ui", "assets", "Cursor.png"),
            Path.Combine(AppContext.BaseDirectory, "ui", "assets", "Feather.png"),
        };
        foreach (string path in candidates)
        {
            if (!File.Exists(path)) continue;
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var img = Image.FromStream(fs);
                cursorArt = new Bitmap(img);
                return;
            }
            catch (Exception ex)
            {
                Program.Log("FeatherCursor art load failed: " + ex.Message);
            }
        }
        Program.Log("FeatherCursor: Cursor.png asset missing");
    }

    static void PostUi(Action action)
    {
        if (disposed || !initialized) return;
        var host = marshal;
        if (host == null || host.IsDisposed || !host.IsHandleCreated) return;
        try
        {
            if (host.InvokeRequired) host.BeginInvoke(action);
            else action();
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
    }

    internal static void SetActive(bool on, bool fast = false, string tag = null)
    {
        if (Actions.ForegroundWindowOverride != null || Actions.ClickAtOverride != null) return;
        bool startNeeded = false;
        lock (Gate)
        {
            if (disposed) return;
            speedMode = fast;
            if (tag != null) label = Clip(tag);
            long now = Environment.TickCount64;
            if (on)
            {
                if (!active && now >= holdUntil + FadeOutMs) showStartAt = now;
                active = true;
                holdUntil = Math.Max(holdUntil, now + 700);
                startNeeded = true;
            }
            else if (active)
            {
                active = false;
                holdUntil = Math.Max(holdUntil, now + 420);
            }
        }
        if (startNeeded) PostUi(EnsureRunningUi);
    }

    internal static void Pulse(string tag = null, int holdMs = 950, bool? fast = null)
    {
        if (Actions.ForegroundWindowOverride != null || Actions.ClickAtOverride != null) return;
        lock (Gate)
        {
            if (disposed || !initialized) return;
            long now = Environment.TickCount64;
            if (!active && now >= holdUntil + FadeOutMs) showStartAt = now;
            if (fast.HasValue) speedMode = fast.Value;
            if (tag != null) label = Clip(tag);
            holdUntil = Math.Max(holdUntil, now + Math.Clamp(holdMs, 260, 2600));
        }
        PostUi(EnsureRunningUi);
    }

    internal static void NotifyClick(int x, int y, bool right = false)
    {
        if (Actions.ForegroundWindowOverride != null || Actions.ClickAtOverride != null) return;
        lock (Gate)
        {
            if (disposed || !initialized) return;
            long now = Environment.TickCount64;
            if (!active && now >= holdUntil + FadeOutMs) showStartAt = now;
            clickAt = now;
            clickRight = right;
            clickOrigin = new Point(x, y);
            holdUntil = Math.Max(holdUntil, now + 850);
        }
        PostUi(EnsureRunningUi);
    }

    internal static void Restore()
    {
        lock (Gate)
        {
            active = false;
            holdUntil = 0;
        }
        PostUi(HideUi);
    }

    internal static void Dispose()
    {
        lock (Gate)
        {
            if (disposed) return;
            disposed = true;
            active = false;
            holdUntil = 0;
        }
        try
        {
            var host = marshal;
            if (host != null && !host.IsDisposed && host.IsHandleCreated)
            {
                if (host.InvokeRequired) host.BeginInvoke(DisposeUi);
                else DisposeUi();
            }
            else DisposeUi();
        }
        catch { }
    }

    static void EnsureRunningUi()
    {
        if (disposed || timer == null) return;
        if (!timer.Enabled)
        {
            lastTickAt = Environment.TickCount64;
            timer.Start();
        }
        TickUi();
    }

    static void HideUi()
    {
        try
        {
            timer?.Stop();
            if (window != null && !window.IsDisposed && window.Visible) window.Hide();
            lastRenderedAlpha = 0;
            wasVisible = false;
            tiltDeg = 0;
            prevCursor = new PointF(float.NaN, float.NaN);
        }
        catch { }
    }

    static void DisposeUi()
    {
        try { timer?.Stop(); timer?.Dispose(); timer = null; } catch { }
        try { window?.Dispose(); window = null; } catch { }
        try { cursorArt?.Dispose(); cursorArt = null; } catch { }
        try { marshal?.Dispose(); marshal = null; } catch { }
    }

    static void TickUi()
    {
        if (disposed) { HideUi(); return; }
        bool isActive, fast, isRightClick;
        string currentLabel;
        long startAt, until, cAt;
        Point cOrigin;
        lock (Gate)
        {
            isActive = active;
            fast = speedMode;
            currentLabel = label;
            startAt = showStartAt;
            until = holdUntil;
            cAt = clickAt;
            isRightClick = clickRight;
            cOrigin = clickOrigin;
        }

        long now = Environment.TickCount64;
        float dt = lastTickAt > 0 ? Math.Clamp((now - lastTickAt) / 1000f, 0.008f, 0.06f) : 0.016f;
        lastTickAt = now;

        // Smooth cubic fade-in on appear and cubic fade-out on hide.
        byte alpha;
        if (isActive || now < until)
        {
            float inT = Math.Clamp((now - startAt) / (float)FadeInMs, 0f, 1f);
            float easeIn = 1f - (1f - inT) * (1f - inT) * (1f - inT);
            alpha = (byte)Math.Clamp((int)Math.Round(255f * easeIn), 0, 255);
        }
        else
        {
            long over = now - until;
            if (over >= FadeOutMs)
            {
                HideUi();
                return;
            }
            float outT = Math.Clamp(over / (float)FadeOutMs, 0f, 1f);
            float easeOut = 1f - outT * outT;
            alpha = (byte)Math.Clamp((int)Math.Round(255f * easeOut), 0, 255);
            if (alpha == 0) { HideUi(); return; }
        }

        var pt = Actions.Cursor();
        var pos = new Point(pt.X, pt.Y);
        float vx = float.IsNaN(prevCursor.X) ? 0f : (pos.X - prevCursor.X) / dt;
        prevCursor = new PointF(pos.X, pos.Y);

        // Velocity-driven feather banking tilt: leans subtly into travel and settles upright smoothly.
        float targetTilt = Math.Clamp(vx * 0.0095f, -14f, 14f);
        float tiltLerp = 1f - MathF.Exp(-dt * (Math.Abs(targetTilt) > Math.Abs(tiltDeg) ? 16f : 11f));
        tiltDeg += (targetTilt - tiltDeg) * tiltLerp;
        if (Math.Abs(tiltDeg) < 0.08f && Math.Abs(targetTilt) < 0.08f) tiltDeg = 0f;

        // Tactile click squish (1.0 -> 0.84 -> 1.035 -> 1.0) + ripple timing.
        float clickAge = now - cAt;
        bool clicking = clickAge >= 0 && clickAge < ClickAnimMs;
        float clickT = clicking ? clickAge / ClickAnimMs : 1f;
        float pressScale = 1f;
        if (clicking)
        {
            if (clickT < 0.22f)
            {
                float k = clickT / 0.22f;
                pressScale = 1f - 0.16f * (1f - (1f - k) * (1f - k));
            }
            else
            {
                float k = (clickT - 0.22f) / 0.78f;
                pressScale = 0.84f + 0.16f * (1f - MathF.Exp(-5.5f * k) * MathF.Cos(7.5f * k));
            }
        }

        bool idleAnimating = Math.Abs(tiltDeg) > 0.1f || clicking || alpha < 255 || !string.IsNullOrEmpty(currentLabel);
        bool same = wasVisible && pos == lastRenderedPos && currentLabel == lastRenderedLabel &&
                    fast == lastRenderedSpeed && alpha == lastRenderedAlpha && !idleAnimating;
        if (same) return;

        try
        {
            if (cursorArt == null) LoadArtwork();
            window ??= new LayerWindow(clickThrough: true);

            float dpiScale = Math.Clamp(window.DeviceDpi / 96f, 1f, 3f);
            bool hasTag = !string.IsNullOrWhiteSpace(currentLabel) &&
                          !currentLabel.Equals("Feather", StringComparison.OrdinalIgnoreCase) &&
                          !currentLabel.Equals("Feather working", StringComparison.OrdinalIgnoreCase);

            int iconSize = (int)Math.Round(34 * dpiScale);
            int hotX = (int)Math.Round(iconSize * HotXNorm);
            int hotY = (int)Math.Round(iconSize * HotYNorm);

            using var font = new Font("Segoe UI Semibold", 11.5f * dpiScale, FontStyle.Regular, GraphicsUnit.Pixel);
            int targetPillW = 0;
            int pillH = (int)Math.Round(24 * dpiScale);
            int dot = (int)Math.Round(6 * dpiScale);
            int padX = (int)Math.Round(10 * dpiScale);
            if (hasTag)
            {
                Size textSize = TextRenderer.MeasureText(currentLabel, font);
                targetPillW = Math.Clamp(textSize.Width + dot + padX * 2 + (int)(6 * dpiScale), (int)(66 * dpiScale), (int)(228 * dpiScale));
            }
            if (targetPillW > 0)
            {
                if (smoothPillW < 10f) smoothPillW = targetPillW;
                else smoothPillW += (targetPillW - smoothPillW) * (1f - MathF.Exp(-dt * 18f));
                if (Math.Abs(smoothPillW - targetPillW) < 0.7f) smoothPillW = targetPillW;
            }
            else smoothPillW = 0f;
            int pillW = (int)Math.Round(smoothPillW);

            // Generous transparent canvas around hotspot so banking tilt + double ripple never clip.
            int pad = (int)Math.Round(34 * dpiScale);
            int rightExt = Math.Max(pad, pillW + (int)(18 * dpiScale));
            int bottomExt = Math.Max(pad, iconSize + pillH + (int)(14 * dpiScale));
            int width = pad + rightExt;
            int height = pad + bottomExt;

            // Keep the cursor hotspot locked strictly at (pos.X, pos.Y) even during tilt/squish.
            int winX = pos.X - pad;
            int winY = pos.Y - pad;
            var bounds = new Rectangle(winX, winY, width, height);

            float floatY = (isActive && !clicking) ? MathF.Sin(now * 0.0042f) * 0.9f * dpiScale : 0f;
            Color accent = fast ? Color.FromArgb(255, 218, 108) : Color.FromArgb(99, 212, 250);
            Color rim = fast ? Color.FromArgb(228, 255, 224, 128) : Color.FromArgb(140, 255, 255, 255);
            Color pillBg = fast ? Color.FromArgb(238, 48, 32, 9) : Color.FromArgb(232, 20, 21, 25);

            window.Present(bounds, g =>
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;

                // 1. Concentric click ripple right at hotspot (or click origin when cursor drifted slightly).
                if (clicking)
                {
                    float rx = Math.Clamp(cOrigin.X - winX, 12 * dpiScale, width - 12 * dpiScale);
                    float ry = Math.Clamp(cOrigin.Y - winY, 12 * dpiScale, height - 12 * dpiScale);
                    float easeOut = 1f - MathF.Pow(1f - clickT, 3f);
                    Color ringCol = isRightClick ? Color.FromArgb(165, 198, 255) : accent;

                    // Outer soft wave
                    float r1 = (5f + 26f * easeOut) * dpiScale;
                    int a1 = (int)Math.Round(190f * (1f - clickT) * (1f - clickT));
                    if (a1 > 2)
                    {
                        using var p1 = new Pen(Color.FromArgb(a1, ringCol), Math.Max(1.1f, (2.2f - 1.1f * easeOut) * dpiScale));
                        g.DrawEllipse(p1, rx - r1, ry - r1, r1 * 2f, r1 * 2f);
                    }
                    // Inner delayed crisp pulse
                    if (clickT > 0.14f)
                    {
                        float k2 = Math.Clamp((clickT - 0.14f) / 0.86f, 0f, 1f);
                        float e2 = 1f - MathF.Pow(1f - k2, 3f);
                        float r2 = (3f + 16f * e2) * dpiScale;
                        int a2 = (int)Math.Round(160f * (1f - k2));
                        if (a2 > 2)
                        {
                            using var p2 = new Pen(Color.FromArgb(a2, Color.White), Math.Max(1f, 1.3f * dpiScale));
                            g.DrawEllipse(p2, rx - r2, ry - r2, r2 * 2f, r2 * 2f);
                        }
                    }
                }

                // 2. Soft feathered ambient glow + shadow centered behind the Feather icon.
                float drawIconX = pad - hotX;
                float drawIconY = pad - hotY + floatY;
                using (var gp = new GraphicsPath())
                {
                    float gr = (fast ? 26f : 21f) * dpiScale;
                    float gcx = drawIconX + iconSize * 0.5f;
                    float gcy = drawIconY + iconSize * 0.5f;
                    gp.AddEllipse(gcx - gr, gcy - gr, gr * 2f, gr * 2f);
                    using var pg = new PathGradientBrush(gp)
                    {
                        CenterColor = fast ? Color.FromArgb(95, 255, 206, 78) : Color.FromArgb(44, 99, 212, 250),
                        SurroundColors = [Color.FromArgb(0, fast ? 255 : 99, fast ? 186 : 212, fast ? 40 : 250)]
                    };
                    g.FillPath(pg, gp);
                }

                // 3. Draw cursor art pivoting around its exact hotspot tip (pad, pad).
                var saved = g.Save();
                g.TranslateTransform(pad, pad + floatY);
                g.RotateTransform(tiltDeg);
                g.ScaleTransform(pressScale, pressScale);
                g.TranslateTransform(-hotX, -hotY);
                if (cursorArt != null)
                {
                    // Soft dark translucent drop shadow for clean legibility over bright or dark surfaces.
                    g.DrawImage(cursorArt, new PointF[]
                    {
                        new(1.2f * dpiScale, 2.4f * dpiScale),
                        new(1.2f * dpiScale + iconSize, 2.4f * dpiScale),
                        new(1.2f * dpiScale, 2.4f * dpiScale + iconSize)
                    }, new RectangleF(0, 0, cursorArt.Width, cursorArt.Height), GraphicsUnit.Pixel, ShadowAttrs);
                    g.DrawImage(cursorArt, new RectangleF(0, 0, iconSize, iconSize));
                }
                else
                {
                    using var fallbackPen = new Pen(accent, 2f * dpiScale);
                    g.DrawEllipse(fallbackPen, hotX - 6 * dpiScale, hotY - 6 * dpiScale, 12 * dpiScale, 12 * dpiScale);
                }
                g.Restore(saved);

                // 4. Compact floating pill tag (only for meaningful verbs like "Opening Helium", "Clicking Send", "Typing").
                if (hasTag && pillW >= 40)
                {
                    float breath = 0.72f + 0.28f * MathF.Sin(now * 0.008f);
                    int pillX = pad + (int)(2 * dpiScale);
                    int pillY = pad + (int)(18 * dpiScale) + (int)Math.Round(floatY * 0.5f);
                    pillX = Math.Clamp(pillX, 4, Math.Max(4, width - pillW - 4));
                    pillY = Math.Clamp(pillY, 4, Math.Max(4, height - pillH - 4));
                    var pillRect = new Rectangle(pillX, pillY, pillW, pillH);

                    // Soft pill shadow
                    var shRect = new Rectangle(pillX, pillY + (int)(2 * dpiScale), pillW, pillH);
                    using (var shPath = RoundedRect(shRect, pillH / 2))
                    using (var shBrush = new SolidBrush(Color.FromArgb(68, 0, 0, 0)))
                        g.FillPath(shBrush, shPath);

                    using var path = RoundedRect(pillRect, pillH / 2);
                    using var bgBrush = new SolidBrush(pillBg);
                    using var borderPen = new Pen(rim, fast ? 1.25f * dpiScale : 1f);
                    g.FillPath(bgBrush, path);
                    g.DrawPath(borderPen, path);

                    int dotX = pillX + padX;
                    int dotY = pillY + (pillH - dot) / 2;
                    using var dotGlow = new SolidBrush(Color.FromArgb((int)(80 * breath), accent));
                    g.FillEllipse(dotGlow, dotX - 2f * dpiScale, dotY - 2f * dpiScale, dot + 4f * dpiScale, dot + 4f * dpiScale);
                    using var dotBrush = new SolidBrush(accent);
                    g.FillEllipse(dotBrush, dotX, dotY, dot, dot);

                    var textRect = new RectangleF(dotX + dot + 6 * dpiScale, pillY - 0.5f, pillW - (dot + padX + 9 * dpiScale), pillH);
                    using var fmt = new StringFormat
                    {
                        Alignment = StringAlignment.Near,
                        LineAlignment = StringAlignment.Center,
                        Trimming = StringTrimming.EllipsisCharacter,
                        FormatFlags = StringFormatFlags.NoWrap
                    };
                    using var textBrush = new SolidBrush(fast ? Color.FromArgb(255, 249, 232) : Color.FromArgb(245, 247, 252));
                    g.DrawString(currentLabel, font, textBrush, textRect, fmt);
                }
            }, alpha);

            if (!window.Visible) window.Show();
            wasVisible = true;
            lastRenderedPos = pos;
            lastRenderedLabel = currentLabel;
            lastRenderedSpeed = fast;
            lastRenderedAlpha = alpha;
        }
        catch (Exception ex)
        {
            Program.Log("FeatherCursor render: " + ex.Message);
        }
    }

    static GraphicsPath RoundedRect(Rectangle rect, int radius)
    {
        int d = Math.Min(radius * 2, Math.Min(rect.Width, rect.Height));
        var path = new GraphicsPath();
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    static string Clip(string text)
    {
        string t = (text ?? "").Trim();
        return t.Length <= 28 ? t : t[..27] + "…";
    }
}
