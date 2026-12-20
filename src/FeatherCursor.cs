using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace Lightning;

/// <summary>
/// Click-through, capture-excluded floating Feather cursor + Skydive-style pill tag
/// using the supplied ui/assets/Cursor.png (upper-right hotspot 105/128, 13/128).
/// Never mutates Windows system cursors, works over every window/control type,
/// tracks at ~60 fps while Feather is controlling the PC, and holds briefly after fast actions.
/// </summary>
internal static class FeatherCursor
{
    const float HotXNorm = 105f / 128f;
    const float HotYNorm = 13f / 128f;
    const int FadeMs = 260;

    static readonly object Gate = new();
    static Control marshal;
    static System.Windows.Forms.Timer timer;
    static LayerWindow window;
    static Bitmap cursorArt;
    static bool initialized;
    static bool disposed;
    static bool active;
    static bool speedMode;
    static string label = "Feather";
    static long holdUntil;
    static Point lastCursor = new(int.MinValue, int.MinValue);
    static string lastRenderedLabel = "";
    static bool lastRenderedSpeed;
    static byte lastRenderedAlpha;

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
            if (!string.IsNullOrWhiteSpace(tag)) label = Clip(tag);
            if (on)
            {
                active = true;
                holdUntil = Math.Max(holdUntil, Environment.TickCount64 + 650);
                startNeeded = true;
            }
            else if (active)
            {
                active = false;
                holdUntil = Math.Max(holdUntil, Environment.TickCount64 + 450);
            }
        }
        if (startNeeded) PostUi(EnsureRunningUi);
    }

    internal static void Pulse(string tag = null, int holdMs = 850, bool? fast = null)
    {
        if (Actions.ForegroundWindowOverride != null || Actions.ClickAtOverride != null) return;
        lock (Gate)
        {
            if (disposed || !initialized) return;
            if (fast.HasValue) speedMode = fast.Value;
            if (!string.IsNullOrWhiteSpace(tag)) label = Clip(tag);
            holdUntil = Math.Max(holdUntil, Environment.TickCount64 + Math.Clamp(holdMs, 250, 2500));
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
        if (!timer.Enabled) timer.Start();
        TickUi();
    }

    static void HideUi()
    {
        try
        {
            timer?.Stop();
            if (window != null && !window.IsDisposed && window.Visible) window.Hide();
            lastRenderedAlpha = 0;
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
        bool isActive, fast;
        string currentLabel;
        long until;
        lock (Gate)
        {
            isActive = active;
            fast = speedMode;
            currentLabel = string.IsNullOrWhiteSpace(label) ? "Feather" : label;
            until = holdUntil;
        }

        long now = Environment.TickCount64;
        byte alpha;
        if (isActive || now < until)
        {
            alpha = 255;
        }
        else
        {
            long over = now - until;
            if (over >= FadeMs)
            {
                HideUi();
                return;
            }
            alpha = (byte)Math.Clamp((int)Math.Round(255.0 * (1.0 - over / (double)FadeMs)), 0, 255);
            if (alpha == 0) { HideUi(); return; }
        }

        var pt = Actions.Cursor();
        var pos = new Point(pt.X, pt.Y);
        bool same = window != null && window.Visible && pos == lastCursor &&
                    currentLabel == lastRenderedLabel && fast == lastRenderedSpeed && alpha == lastRenderedAlpha;
        if (same) return;

        try
        {
            if (cursorArt == null) LoadArtwork();
            window ??= new LayerWindow(clickThrough: true);

            float dpiScale = Math.Clamp(window.DeviceDpi / 96f, 1f, 3f);
            int iconSize = (int)Math.Round(34 * dpiScale);
            int hotX = (int)Math.Round(iconSize * HotXNorm);
            int hotY = (int)Math.Round(iconSize * HotYNorm);

            using var font = new Font("Segoe UI Semibold", 11.5f * dpiScale, FontStyle.Regular, GraphicsUnit.Pixel);
            Size textSize = TextRenderer.MeasureText(currentLabel, font);
            int dot = (int)Math.Round(6 * dpiScale);
            int padX = (int)Math.Round(10 * dpiScale);
            int pillH = (int)Math.Round(24 * dpiScale);
            int pillW = Math.Clamp(textSize.Width + dot + padX * 2 + (int)(8 * dpiScale), (int)(74 * dpiScale), (int)(248 * dpiScale));

            int margin = (int)Math.Round(4 * dpiScale);
            int width = Math.Max(iconSize + margin * 2, pillW + margin * 2 + (int)(10 * dpiScale));
            int height = iconSize + pillH + margin * 2;

            // Place the feather icon on the top-left of the layered surface so its upper-right tip (hotX, hotY)
            // aligns directly with the live OS cursor position (pos.X, pos.Y).
            int iconX = margin;
            int iconY = margin;
            int winX = pos.X - (iconX + hotX);
            int winY = pos.Y - (iconY + hotY);
            var bounds = new Rectangle(winX, winY, width, height);

            Color accent = fast ? Color.FromArgb(255, 222, 118) : Color.FromArgb(98, 178, 255);
            Color border = fast ? Color.FromArgb(235, 255, 216, 108) : Color.FromArgb(200, 110, 184, 255);
            Color pillBg = fast ? Color.FromArgb(242, 58, 40, 12) : Color.FromArgb(236, 26, 28, 33);

            window.Present(bounds, g =>
            {
                if (fast)
                {
                    using var aura = new SolidBrush(Color.FromArgb(72, 255, 214, 102));
                    g.FillEllipse(aura, iconX - 2 * dpiScale, iconY - 2 * dpiScale, iconSize + 4 * dpiScale, iconSize + 4 * dpiScale);
                }
                if (cursorArt != null)
                {
                    g.DrawImage(cursorArt, new Rectangle(iconX, iconY, iconSize, iconSize));
                }
                else
                {
                    using var p = new Pen(accent, 2f * dpiScale);
                    g.DrawEllipse(p, iconX + hotX - 6, iconY + hotY - 6, 12, 12);
                }

                int pillX = Math.Max(margin, iconX + (int)(2 * dpiScale));
                int pillY = iconY + iconSize - (int)(2 * dpiScale);
                var pillRect = new Rectangle(pillX, pillY, pillW, pillH);
                int r = pillH / 2;
                using var path = RoundedRect(pillRect, r);
                using var bgBrush = new SolidBrush(pillBg);
                using var borderPen = new Pen(border, Math.Max(1f, 1.2f * dpiScale));
                g.FillPath(bgBrush, path);
                g.DrawPath(borderPen, path);

                int dotX = pillX + padX;
                int dotY = pillY + (pillH - dot) / 2;
                using var dotBrush = new SolidBrush(accent);
                g.FillEllipse(dotBrush, dotX, dotY, dot, dot);

                var textRect = new RectangleF(dotX + dot + 5 * dpiScale, pillY, pillW - (dot + padX + 8 * dpiScale), pillH);
                using var fmt = new StringFormat
                {
                    Alignment = StringAlignment.Near,
                    LineAlignment = StringAlignment.Center,
                    Trimming = StringTrimming.EllipsisCharacter,
                    FormatFlags = StringFormatFlags.NoWrap
                };
                g.DrawString(currentLabel, font, Brushes.White, textRect, fmt);
            }, alpha);

            if (!window.Visible) window.Show();
            lastCursor = pos;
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
        string t = text.Trim();
        return t.Length <= 30 ? t : t[..29] + "…";
    }
}
