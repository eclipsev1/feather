using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Lightning;

internal sealed record DiagramNode(string Title, string Detail = "", string Color = "");

internal sealed record DiagramSpec(
    string Title,
    string Subtitle = "",
    IReadOnlyList<DiagramNode> Nodes = null,
    string SideTitle = "",
    IReadOnlyList<string> SideBullets = null,
    string Takeaway = "");

/// <summary>
/// Native GDI+ renderer for dark "obsidian glass" explainer diagrams: header, up to six
/// connected stage cards (single row or two rows), optional side callout panel and bottom
/// takeaway banner. No external dependencies; fonts and the measurement surface are shared
/// process-lifetime caches, while every per-render GDI object is disposed before return.
/// </summary>
internal static class DiagramRenderer
{
    internal const int MaxJsonBytes = 16 * 1024;
    internal const int MaxNodes = 6;
    internal const int MaxSideBullets = 8;

    const int MaxTitle = 120;
    const int MaxSubtitle = 240;
    const int MaxNodeTitle = 72;
    const int MaxNodeDetail = 220;
    const int MaxSideTitle = 72;
    const int MaxBullet = 180;
    const int MaxTakeaway = 320;

    const float ShadowPad = 16f;
    const float CardPad = 28f;
    const float HeaderGap = 18f;
    const float BlockGap = 18f;
    const float TakeawayGap = 20f;
    const float ArrowGap = 28f;
    const float RowGap = 42f;
    const float NodePadTop = 16f;
    const float NodePadBottom = 16f;
    const float NodePadLeft = 18f;
    const float NodePadRight = 14f;
    const float SidePad = 16f;
    const float BulletGap = 8f;
    const float BulletIndent = 14f;

    static readonly Color[] AccentPalette =
    {
        Color.FromArgb(255, 77, 163, 255),
        Color.FromArgb(255, 56, 189, 248),
        Color.FromArgb(255, 52, 211, 153),
        Color.FromArgb(255, 251, 191, 36),
        Color.FromArgb(255, 167, 139, 250),
        Color.FromArgb(255, 251, 113, 133)
    };

    // Process-lifetime caches: only a handful of fixed sizes are ever requested.
    static readonly object FontGate = new();
    static readonly Dictionary<(int Px10, bool Bold), Font> FontCache = new();
    static readonly object MeasureGate = new();
    static readonly Bitmap MeasureBitmap = new(1, 1, PixelFormat.Format32bppPArgb);
    static readonly Graphics MeasureGraphics = CreateMeasureGraphics();

    static Graphics CreateMeasureGraphics()
    {
        var g = Graphics.FromImage(MeasureBitmap);
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        return g;
    }

    static Font GetCachedFont(float px, bool bold)
    {
        if (!float.IsFinite(px) || px <= 0f) px = 12f;
        px = Math.Clamp(px, 6f, 96f);
        int px10 = (int)Math.Round(px * 10f, MidpointRounding.AwayFromZero);
        var key = (px10, bold);
        lock (FontGate)
        {
            if (FontCache.TryGetValue(key, out var cached)) return cached;
            var created = CreateFont(px10 / 10f, bold ? FontStyle.Bold : FontStyle.Regular);
            FontCache[key] = created;
            return created;
        }
    }

    sealed class FontSet
    {
        public readonly Font Title;
        public readonly Font Subtitle;
        public readonly Font NodeTitle;
        public readonly Font NodeDetail;
        public readonly Font SideTitle;
        public readonly Font Bullet;
        public readonly Font TakeawayLabel;
        public readonly Font Takeaway;

        public FontSet()
        {
            Title = GetCachedFont(26f, true);
            Subtitle = GetCachedFont(14f, false);
            NodeTitle = GetCachedFont(15.5f, true);
            NodeDetail = GetCachedFont(12.5f, false);
            SideTitle = GetCachedFont(15f, true);
            Bullet = GetCachedFont(12.5f, false);
            TakeawayLabel = GetCachedFont(10.5f, true);
            Takeaway = GetCachedFont(14.5f, false);
        }
    }

    sealed class NodeLayout
    {
        public int Index;
        public int Row;
        public int Col;
        public RectangleF Rect;
        public RectangleF TitleRect;
        public RectangleF DetailRect;
        public bool HasDetail;
        public Color Accent;
        public string Title;
        public string Detail;
    }

    sealed class ArrowLayout
    {
        public PointF Start;
        public PointF End;
        public PointF Control;
        public PointF[] ElbowPoints;
        public bool Elbow;
        public Color Color;
    }

    sealed class BulletLayout
    {
        public RectangleF Dot;
        public RectangleF TextRect;
    }

    sealed class Layout
    {
        public float Width;
        public float Height;
        public RectangleF Card;
        public RectangleF TitleRect;
        public RectangleF SubtitleRect;
        public float HeaderHeight;
        public bool HasFlow;
        public RectangleF FlowRect;
        public List<NodeLayout> Nodes = new();
        public List<ArrowLayout> Arrows = new();
        public bool HasSide;
        public RectangleF SideRect;
        public RectangleF SideTitleRect;
        public List<BulletLayout> Bullets = new();
        public bool HasTakeaway;
        public RectangleF TakeawayRect;
        public RectangleF TakeawayLabelRect;
        public RectangleF TakeawayTextRect;
    }

    internal static DiagramSpec Normalize(DiagramSpec spec)
    {
        if (spec == null)
            return new DiagramSpec("", "", Array.Empty<DiagramNode>(), "", Array.Empty<string>(), "");

        string title = CleanText(spec.Title, MaxTitle, true);
        string subtitle = CleanText(spec.Subtitle, MaxSubtitle, true);

        var nodes = new List<DiagramNode>(MaxNodes);
        if (spec.Nodes != null)
        {
            for (int i = 0; i < spec.Nodes.Count && nodes.Count < MaxNodes; i++)
            {
                var node = spec.Nodes[i];
                if (node == null) continue;
                string nt = CleanText(node.Title, MaxNodeTitle, true);
                string nd = CleanText(node.Detail, MaxNodeDetail, true);
                if (nt.Length == 0 && nd.Length == 0) continue;
                nodes.Add(new DiagramNode(nt, nd, NormalizeColorKey(node.Color)));
            }
        }

        string sideTitle = CleanText(spec.SideTitle, MaxSideTitle, true);
        var bullets = new List<string>(MaxSideBullets);
        if (spec.SideBullets != null)
        {
            for (int i = 0; i < spec.SideBullets.Count && bullets.Count < MaxSideBullets; i++)
            {
                string b = CleanText(spec.SideBullets[i], MaxBullet, true);
                if (b.Length > 0) bullets.Add(b);
            }
        }
        if (sideTitle.Length == 0 && bullets.Count == 0) sideTitle = "";

        string takeaway = CleanText(spec.Takeaway, MaxTakeaway, true);
        return new DiagramSpec(title, subtitle, nodes, sideTitle, bullets, takeaway);
    }

    internal static bool TryParseJson(string json, out DiagramSpec spec)
    {
        spec = null;
        if (string.IsNullOrWhiteSpace(json)) return false;
        if (json.Length > MaxJsonBytes) return false;
        try
        {
            if (Encoding.UTF8.GetByteCount(json) > MaxJsonBytes) return false;
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                MaxDepth = 16,
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;

            string title = ReadString(root, "title");
            string subtitle = ReadString(root, "subtitle");
            string sideTitle = ReadStringAny(root, "sideTitle", "side_title");
            string takeaway = ReadString(root, "takeaway");

            var nodes = new List<DiagramNode>();
            if (TryGetProp(root, "nodes", out var nodesEl) && nodesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in nodesEl.EnumerateArray())
                {
                    if (nodes.Count >= MaxNodes) break;
                    if (el.ValueKind == JsonValueKind.Object)
                    {
                        string nt = ReadString(el, "title");
                        string nd = ReadString(el, "detail");
                        string nc = ReadString(el, "color");
                        if (nt.Trim().Length == 0 && nd.Trim().Length == 0) continue;
                        nodes.Add(new DiagramNode(nt, nd, nc));
                    }
                    else if (el.ValueKind == JsonValueKind.String)
                    {
                        string nt = el.GetString() ?? "";
                        if (nt.Trim().Length == 0) continue;
                        nodes.Add(new DiagramNode(nt, "", ""));
                    }
                }
            }

            var bullets = new List<string>();
            if (!TryGetProp(root, "sideBullets", out var bulletsEl))
                TryGetProp(root, "side_bullets", out bulletsEl);
            if (bulletsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in bulletsEl.EnumerateArray())
                {
                    if (bullets.Count >= MaxSideBullets) break;
                    if (el.ValueKind == JsonValueKind.String)
                    {
                        string b = el.GetString() ?? "";
                        if (b.Trim().Length > 0) bullets.Add(b);
                    }
                }
            }

            var normalized = Normalize(new DiagramSpec(title, subtitle, nodes, sideTitle, bullets, takeaway));
            if (normalized.Title.Length == 0 && normalized.Subtitle.Length == 0 &&
                normalized.Nodes.Count == 0 && normalized.SideTitle.Length == 0 &&
                normalized.SideBullets.Count == 0 && normalized.Takeaway.Length == 0)
                return false;
            spec = normalized;
            return true;
        }
        catch (JsonException) { return false; }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (FormatException) { return false; }
        catch (OverflowException) { return false; }
    }

    internal static Bitmap Render(DiagramSpec spec, float dpiScale = 1f, int maxWidth = 980)
    {
        var normalized = Normalize(spec);
        if (!float.IsFinite(dpiScale) || dpiScale <= 0f) dpiScale = 1f;
        dpiScale = Math.Clamp(dpiScale, 0.5f, 4f);
        if (maxWidth < 320) maxWidth = 320;
        if (maxWidth > 1600) maxWidth = 1600;
        float width = maxWidth;

        FontSet fonts = null;
        Bitmap output = null;
        try
        {
            fonts = new FontSet();
            using var fmt = NewFormat();
            Layout layout = null;
            lock (MeasureGate)
                layout = ComputeLayout(MeasureGraphics, normalized, width, fonts, fmt);

            float scale = dpiScale;
            if (layout.Width * scale > 4096f) scale = 4096f / layout.Width;
            if (layout.Height * scale > 4096f) scale = 4096f / layout.Height;
            if (!float.IsFinite(scale) || scale <= 0.001f) scale = 0.001f;

            int outW = Math.Clamp((int)MathF.Ceiling(layout.Width * scale), 1, 4096);
            int outH = Math.Clamp((int)MathF.Ceiling(layout.Height * scale), 1, 4096);
            output = new Bitmap(outW, outH, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(output))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.Default;
                g.CompositingQuality = CompositingQuality.Default;
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.PageUnit = GraphicsUnit.Pixel;
                g.PageScale = 1f;
                g.Clear(Color.Transparent);
                g.ScaleTransform(scale, scale);
                DrawScene(g, layout, normalized, fonts, fmt);
            }

            var result = output;
            output = null;
            return result;
        }
        catch (Exception)
        {
            try { output?.Dispose(); } catch { }
            try { return new Bitmap(1, 1, PixelFormat.Format32bppPArgb); }
            catch { return new Bitmap(1, 1); }
        }
    }

    // ---------- normalization helpers ----------

    static string CleanText(string text, int max, bool singleLine)
    {
        if (string.IsNullOrEmpty(text)) return "";
        if (max < 1) max = 1;
        string source = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var sb = new StringBuilder(Math.Min(source.Length, max + 8));
        bool lastSpace = false;
        for (int i = 0; i < source.Length; i++)
        {
            char ch = source[i];
            if (ch == '\0') continue;
            if (ch == '\n' || ch == '\t') ch = ' ';
            if (char.IsControl(ch)) continue;
            if (singleLine && char.IsWhiteSpace(ch))
            {
                if (lastSpace) continue;
                sb.Append(' ');
                lastSpace = true;
            }
            else
            {
                sb.Append(ch);
                lastSpace = false;
            }
            if (sb.Length > max + 16) break;
        }
        string s = sb.ToString().Trim();
        if (s.Length > max)
        {
            int cut = max;
            if (cut > 0 && char.IsHighSurrogate(s[cut - 1])) cut--;
            if (cut < 1) cut = 1;
            s = s[..cut].TrimEnd() + "…";
        }
        return s;
    }

    static string NormalizeColorKey(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string k = raw.Trim().ToLowerInvariant();
        if (k.StartsWith('#')) k = k[1..];
        if (k.Length == 6 && uint.TryParse(k, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _))
            return "#" + k.ToUpperInvariant();
        if (k.Length == 8 && uint.TryParse(k, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _))
            return "#" + k[..6].ToUpperInvariant();
        return k switch
        {
            "blue" => "#4DA3FF",
            "sky" or "cyan" => "#38BDF8",
            "green" or "emerald" or "teal" => "#34D399",
            "amber" or "yellow" or "gold" or "orange" => "#FBBF24",
            "violet" or "purple" => "#A78BFA",
            "rose" or "pink" or "red" => "#FB7185",
            "slate" or "gray" or "grey" => "#94A3B8",
            _ => ""
        };
    }

    static Color ResolveAccent(string colorKey, int index)
    {
        Color fallback = AccentPalette[Math.Abs(index) % AccentPalette.Length];
        if (string.IsNullOrEmpty(colorKey)) return fallback;
        string k = colorKey.Trim();
        if (k.StartsWith('#')) k = k[1..];
        if (k.Length == 6 && uint.TryParse(k, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb))
            return Color.FromArgb(255, (int)((rgb >> 16) & 0xFF), (int)((rgb >> 8) & 0xFF), (int)(rgb & 0xFF));
        return fallback;
    }

    static bool TryGetProp(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    static string ReadString(JsonElement obj, string name)
    {
        if (!TryGetProp(obj, name, out var el)) return "";
        if (el.ValueKind == JsonValueKind.String) return el.GetString() ?? "";
        if (el.ValueKind == JsonValueKind.Number || el.ValueKind == JsonValueKind.True || el.ValueKind == JsonValueKind.False)
            return el.GetRawText();
        return "";
    }

    static string ReadStringAny(JsonElement obj, string first, string second)
    {
        string value = ReadString(obj, first);
        return value.Length > 0 ? value : ReadString(obj, second);
    }

    // ---------- layout ----------

    static StringFormat NewFormat() => new(StringFormat.GenericTypographic)
    {
        Alignment = StringAlignment.Near,
        LineAlignment = StringAlignment.Near,
        Trimming = StringTrimming.EllipsisCharacter,
        FormatFlags = StringFormatFlags.LineLimit
    };

    static float MeasureWrapped(Graphics g, string text, Font font, float width, StringFormat fmt)
    {
        if (string.IsNullOrEmpty(text) || font == null || width <= 1f) return 0f;
        try
        {
            SizeF size = g.MeasureString(text, font, new SizeF(width, 100000f), fmt);
            if (!float.IsFinite(size.Height) || size.Height <= 0f) return 0f;
            return MathF.Ceiling(size.Height) + 1f;
        }
        catch
        {
            return 0f;
        }
    }

    static Font CreateFont(float px, FontStyle style)
    {
        if (!float.IsFinite(px) || px <= 0f) px = 12f;
        px = Math.Clamp(px, 6f, 96f);
        try
        {
            return new Font("Segoe UI", px, style, GraphicsUnit.Pixel);
        }
        catch
        {
            try { return new Font(FontFamily.GenericSansSerif, px, style, GraphicsUnit.Pixel); }
            catch { return new Font(SystemFonts.DefaultFont.FontFamily, px, style, GraphicsUnit.Pixel); }
        }
    }

    static Layout ComputeLayout(Graphics g, DiagramSpec s, float width, FontSet fonts, StringFormat fmt)
    {
        var layout = new Layout { Width = width };

        float contentX = ShadowPad + CardPad;
        float contentW = width - 2f * (ShadowPad + CardPad);
        if (contentW < 100f)
        {
            contentX = ShadowPad + 8f;
            contentW = MathF.Max(80f, width - 2f * ShadowPad - 16f);
        }

        float startY = ShadowPad + CardPad;
        float y = startY;

        // Header
        if (s.Title.Length > 0 || s.Subtitle.Length > 0)
        {
            float titleH = s.Title.Length > 0 ? MeasureWrapped(g, s.Title, fonts.Title, contentW, fmt) : 0f;
            float subtitleH = s.Subtitle.Length > 0 ? MeasureWrapped(g, s.Subtitle, fonts.Subtitle, contentW, fmt) : 0f;
            float titleGap = titleH > 0f && subtitleH > 0f ? 6f : 0f;
            float headerH = titleH + titleGap + subtitleH;
            if (titleH > 0f) layout.TitleRect = new RectangleF(contentX, y, contentW, titleH);
            if (subtitleH > 0f) layout.SubtitleRect = new RectangleF(contentX, y + titleH + titleGap, contentW, subtitleH);
            if (headerH > 0f)
            {
                layout.HeaderHeight = headerH;
                y += headerH + HeaderGap;
            }
        }

        // Side panel presence / placement
        bool sidePresent = s.SideTitle.Length > 0 || s.SideBullets.Count > 0;
        bool sideBySide = false;
        float sideW = 0f;
        float mainW = contentW;
        if (sidePresent && contentW >= 700f)
        {
            float candidateW = Math.Clamp(contentW * 0.29f, 200f, 280f);
            float candidateMain = contentW - candidateW - 18f;
            if (candidateMain >= 280f)
            {
                sideBySide = true;
                sideW = candidateW;
                mainW = candidateMain;
            }
        }

        float sideWidth = sideBySide ? sideW : contentW;
        float sideInnerW = MathF.Max(40f, sideWidth - 2f * SidePad);
        float sideTitleH = 0f;
        var bulletHeights = new List<float>();
        float bulletsH = 0f;
        if (sidePresent)
        {
            if (s.SideTitle.Length > 0)
                sideTitleH = MeasureWrapped(g, s.SideTitle, fonts.SideTitle, sideInnerW, fmt);
            float bulletTextW = MathF.Max(30f, sideInnerW - BulletIndent);
            for (int i = 0; i < s.SideBullets.Count; i++)
            {
                float bh = MeasureWrapped(g, s.SideBullets[i], fonts.Bullet, bulletTextW, fmt);
                bulletHeights.Add(bh);
                bulletsH += bh;
                if (i > 0) bulletsH += BulletGap;
            }
        }
        float sideContentH = sideTitleH + (sideTitleH > 0f && bulletsH > 0f ? 10f : 0f) + bulletsH;
        float sideMinH = sidePresent ? MathF.Max(64f, sideContentH + 2f * SidePad) : 0f;

        // Flow cards
        int n = s.Nodes.Count;
        float flowTop = y;
        float flowH = 0f;
        if (n > 0)
        {
            int cols = n;
            if (n > 1)
            {
                float testW = (mainW - ArrowGap * (n - 1)) / n;
                if (testW < 148f)
                {
                    cols = (n + 1) / 2;
                    if (cols < 1) cols = 1;
                    if (cols > n) cols = n;
                }
            }
            int rows = (n + cols - 1) / cols;
            float cardW = MathF.Max(60f, (mainW - ArrowGap * (cols - 1)) / cols);
            float nodeTextW = MathF.Max(28f, cardW - NodePadLeft - NodePadRight);

            var titleHs = new float[n];
            var detailHs = new float[n];
            for (int i = 0; i < n; i++)
            {
                var node = s.Nodes[i];
                titleHs[i] = MeasureWrapped(g, node.Title, fonts.NodeTitle, nodeTextW, fmt);
                detailHs[i] = node.Detail.Length > 0 ? MeasureWrapped(g, node.Detail, fonts.NodeDetail, nodeTextW, fmt) : 0f;
            }

            var rowHeights = new float[rows];
            for (int r = 0; r < rows; r++)
            {
                int rowStart = r * cols;
                int rowEnd = Math.Min(n, rowStart + cols);
                float maxContent = 0f;
                for (int i = rowStart; i < rowEnd; i++)
                {
                    float ch = titleHs[i] + (detailHs[i] > 0f ? 7f + detailHs[i] : 0f);
                    if (ch > maxContent) maxContent = ch;
                }
                rowHeights[r] = MathF.Max(96f, maxContent + NodePadTop + NodePadBottom);
            }

            var nodes = new List<NodeLayout>(n);
            float rowY = flowTop;
            for (int r = 0; r < rows; r++)
            {
                int rowStart = r * cols;
                int countInRow = Math.Min(cols, n - rowStart);
                float rowW = countInRow * cardW + MathF.Max(0f, countInRow - 1) * ArrowGap;
                float startX = contentX + MathF.Max(0f, (mainW - rowW) / 2f);
                for (int c = 0; c < countInRow; c++)
                {
                    int idx = rowStart + c;
                    float nx = startX + c * (cardW + ArrowGap);
                    var rect = new RectangleF(nx, rowY, cardW, rowHeights[r]);
                    var nodeLayout = new NodeLayout
                    {
                        Index = idx,
                        Row = r,
                        Col = c,
                        Rect = rect,
                        Accent = ResolveAccent(s.Nodes[idx].Color, idx),
                        Title = s.Nodes[idx].Title,
                        Detail = s.Nodes[idx].Detail,
                        HasDetail = detailHs[idx] > 0f
                    };
                    float ty = rowY + NodePadTop;
                    nodeLayout.TitleRect = new RectangleF(nx + NodePadLeft, ty, nodeTextW, MathF.Max(1f, titleHs[idx]));
                    if (detailHs[idx] > 0f)
                    {
                        float dy = ty + titleHs[idx] + 7f;
                        nodeLayout.DetailRect = new RectangleF(nx + NodePadLeft, dy, nodeTextW, MathF.Max(1f, detailHs[idx]));
                    }
                    nodes.Add(nodeLayout);
                }
                rowY += rowHeights[r] + RowGap;
            }

            for (int r = 0; r < rows; r++)
            {
                flowH += rowHeights[r];
                if (r < rows - 1) flowH += RowGap;
            }
            layout.FlowRect = new RectangleF(contentX, flowTop, mainW, flowH);
            layout.Nodes = nodes;
            layout.HasFlow = true;

            for (int i = 0; i + 1 < nodes.Count; i++)
            {
                var a = nodes[i];
                var b = nodes[i + 1];
                if (a.Row == b.Row)
                {
                    PointF p0 = new(a.Rect.Right + 3f, a.Rect.Top + a.Rect.Height / 2f);
                    PointF p2 = new(b.Rect.Left - 4f, b.Rect.Top + b.Rect.Height / 2f);
                    PointF ctrl = new((p0.X + p2.X) / 2f, (p0.Y + p2.Y) / 2f - 5f);
                    layout.Arrows.Add(new ArrowLayout
                    {
                        Start = p0,
                        End = p2,
                        Control = ctrl,
                        Elbow = false,
                        Color = Color.FromArgb(180, a.Accent.R, a.Accent.G, a.Accent.B)
                    });
                }
                else
                {
                    PointF p0 = new(a.Rect.Left + a.Rect.Width / 2f, a.Rect.Bottom + 3f);
                    PointF p2 = new(b.Rect.Left + b.Rect.Width / 2f, b.Rect.Top - 4f);
                    float midY = (a.Rect.Bottom + b.Rect.Top) / 2f;
                    layout.Arrows.Add(new ArrowLayout
                    {
                        Start = p0,
                        End = p2,
                        Elbow = true,
                        Color = Color.FromArgb(170, 107, 122, 144),
                        ElbowPoints = new[] { p0, new PointF(p0.X, midY), new PointF(p2.X, midY), p2 }
                    });
                }
            }
        }

        // Body: flow + side
        float bodyTop = y;
        float bodyH = n > 0 ? flowH : 0f;
        if (sidePresent)
        {
            if (sideBySide)
            {
                float sideH = MathF.Max(sideMinH, flowH);
                layout.SideRect = new RectangleF(contentX + mainW + 18f, bodyTop, sideW, sideH);
                layout.HasSide = true;
                if (sideH > bodyH) bodyH = sideH;
            }
            else
            {
                if (bodyH > 0f) bodyH += BlockGap;
                layout.SideRect = new RectangleF(contentX, bodyTop + bodyH, contentW, sideMinH);
                layout.HasSide = true;
                bodyH += sideMinH;
            }
        }
        y = bodyTop + bodyH;

        if (sidePresent && layout.HasSide)
        {
            var sr = layout.SideRect;
            float sx = sr.X + SidePad;
            float sy = sr.Y + SidePad;
            float innerW = MathF.Max(20f, sr.Width - 2f * SidePad);
            if (sideTitleH > 0f)
            {
                layout.SideTitleRect = new RectangleF(sx, sy, innerW, sideTitleH);
                sy += sideTitleH;
                if (bulletsH > 0f) sy += 10f;
            }
            float lineH;
            try { lineH = fonts.Bullet.GetHeight(g); }
            catch { lineH = fonts.Bullet.Size * 1.4f; }
            if (!float.IsFinite(lineH) || lineH <= 0f) lineH = 16f;
            const float dotSize = 4.5f;
            for (int i = 0; i < bulletHeights.Count; i++)
            {
                float bh = bulletHeights[i];
                float dotY = sy + MathF.Max(2f, (lineH - dotSize) / 2f);
                layout.Bullets.Add(new BulletLayout
                {
                    Dot = new RectangleF(sx + 1.5f, dotY, dotSize, dotSize),
                    TextRect = new RectangleF(sx + BulletIndent, sy, MathF.Max(20f, innerW - BulletIndent), MathF.Max(1f, bh))
                });
                sy += bh + BulletGap;
            }
        }

        // Takeaway banner
        if (s.Takeaway.Length > 0)
        {
            if (y > startY) y += TakeawayGap;
            const float padLeft = 22f;
            const float padRight = 18f;
            const float padV = 14f;
            float tw = MathF.Max(40f, contentW - padLeft - padRight);
            float labelH = MeasureWrapped(g, "KEY TAKEAWAY", fonts.TakeawayLabel, tw, fmt);
            float textH = MeasureWrapped(g, s.Takeaway, fonts.Takeaway, tw, fmt);
            float gap = labelH > 0f && textH > 0f ? 4f : 0f;
            float bh = MathF.Max(48f, padV * 2f + labelH + gap + textH);
            layout.TakeawayRect = new RectangleF(contentX, y, contentW, bh);
            layout.TakeawayLabelRect = new RectangleF(contentX + padLeft, y + padV, tw, MathF.Max(1f, labelH));
            layout.TakeawayTextRect = new RectangleF(contentX + padLeft, y + padV + labelH + gap, tw, MathF.Max(1f, textH));
            layout.HasTakeaway = true;
            y += bh;
        }

        float totalH = y + CardPad + ShadowPad;
        if (!float.IsFinite(totalH) || totalH < 120f) totalH = 120f;
        layout.Height = MathF.Ceiling(totalH);
        layout.Card = new RectangleF(
            ShadowPad,
            ShadowPad,
            MathF.Max(1f, width - 2f * ShadowPad),
            MathF.Max(1f, layout.Height - 2f * ShadowPad));
        return layout;
    }

    // ---------- drawing ----------

    static void DrawScene(Graphics g, Layout l, DiagramSpec s, FontSet fonts, StringFormat fmt)
    {
        using var titleBrush = new SolidBrush(Color.FromArgb(255, 246, 248, 252));
        using var mutedBrush = new SolidBrush(Color.FromArgb(255, 154, 166, 184));
        using var nodeTitleBrush = new SolidBrush(Color.FromArgb(255, 240, 244, 250));
        using var sideTitleBrush = new SolidBrush(Color.FromArgb(255, 125, 211, 252));
        using var bulletBrush = new SolidBrush(Color.FromArgb(255, 214, 222, 234));
        using var borderPen = new Pen(Color.FromArgb(255, 42, 50, 66), 1f);

        // Crisp single-pass soft outer shadow
        {
            var sr = RectangleF.Inflate(l.Card, 4f, 4f);
            sr.Y += 4f;
            sr = RectangleF.Intersect(sr, new RectangleF(0f, 0f, l.Width, l.Height));
            if (sr.Width > 1f && sr.Height > 1f)
            {
                using var shadowPath = RoundedRect(sr, 22f);
                using var shadowBrush = new SolidBrush(Color.FromArgb(48, 0, 0, 0));
                g.FillPath(shadowBrush, shadowPath);
            }
        }

        // Obsidian glass card
        using (var cardPath = RoundedRect(l.Card, 18f))
        {
            using (var fill = new SolidBrush(Color.FromArgb(235, 15, 18, 24)))
                g.FillPath(fill, cardPath);
            using (var border = new Pen(Color.FromArgb(255, 42, 50, 66), 1.25f))
                g.DrawPath(border, cardPath);
        }

        // Header
        if (s.Title.Length > 0)
            DrawWrapped(g, s.Title, fonts.Title, titleBrush, l.TitleRect, fmt);
        if (s.Subtitle.Length > 0)
            DrawWrapped(g, s.Subtitle, fonts.Subtitle, mutedBrush, l.SubtitleRect, fmt);

        // Arrows first so cards sit cleanly over their ends
        foreach (var arrow in l.Arrows)
        {
            if (arrow.Elbow && arrow.ElbowPoints != null && arrow.ElbowPoints.Length >= 2)
                DrawElbowArrow(g, arrow.ElbowPoints, arrow.Color);
            else
                DrawTaperedArrow(g, arrow.Start, arrow.End, arrow.Control, arrow.Color);
        }

        // Stage cards
        using var nodeFill = new SolidBrush(Color.FromArgb(250, 23, 29, 41));
        foreach (var node in l.Nodes)
        {
            var r = node.Rect;
            if (r.Width <= 1f || r.Height <= 1f) continue;
            using (var path = RoundedRect(r, 12f))
            {
                g.FillPath(nodeFill, path);
                var state = g.Save();
                try
                {
                    g.SetClip(path);
                    using (var accent = new SolidBrush(node.Accent))
                        g.FillRectangle(accent, r.X, r.Y, r.Width, 4f);
                }
                finally
                {
                    g.Restore(state);
                }
                g.DrawPath(borderPen, path);
            }
            DrawWrapped(g, node.Title, fonts.NodeTitle, nodeTitleBrush, node.TitleRect, fmt);
            if (node.HasDetail)
                DrawWrapped(g, node.Detail, fonts.NodeDetail, mutedBrush, node.DetailRect, fmt);
        }

        // Side callout panel
        if (l.HasSide && l.SideRect.Width > 1f && l.SideRect.Height > 1f)
        {
            using (var path = RoundedRect(l.SideRect, 12f))
            {
                using (var fill = new SolidBrush(Color.FromArgb(245, 18, 24, 34)))
                    g.FillPath(fill, path);
                g.DrawPath(borderPen, path);
            }
            if (s.SideTitle.Length > 0)
                DrawWrapped(g, s.SideTitle, fonts.SideTitle, sideTitleBrush, l.SideTitleRect, fmt);
            int bi = 0;
            using var dotBrush = new SolidBrush(Color.FromArgb(255, 77, 163, 255));
            foreach (var b in l.Bullets)
            {
                g.FillEllipse(dotBrush, b.Dot);
                if (bi < s.SideBullets.Count)
                    DrawWrapped(g, s.SideBullets[bi], fonts.Bullet, bulletBrush, b.TextRect, fmt);
                bi++;
            }
        }

        // Takeaway banner
        if (l.HasTakeaway && l.TakeawayRect.Width > 1f && l.TakeawayRect.Height > 1f)
        {
            var r = l.TakeawayRect;
            using (var path = RoundedRect(r, 12f))
            {
                using (var fill = new SolidBrush(Color.FromArgb(36, 77, 163, 255)))
                    g.FillPath(fill, path);
                using (var border = new Pen(Color.FromArgb(110, 77, 163, 255), 1f))
                    g.DrawPath(border, path);
                var state = g.Save();
                try
                {
                    g.SetClip(path);
                    using (var bar = new SolidBrush(Color.FromArgb(255, 77, 163, 255)))
                        g.FillRectangle(bar, r.X, r.Y, 4f, r.Height);
                }
                finally
                {
                    g.Restore(state);
                }
            }
            DrawWrapped(g, "KEY TAKEAWAY", fonts.TakeawayLabel, sideTitleBrush, l.TakeawayLabelRect, fmt);
            DrawWrapped(g, s.Takeaway, fonts.Takeaway, nodeTitleBrush, l.TakeawayTextRect, fmt);
        }
    }

    static void DrawWrapped(Graphics g, string text, Font font, Brush brush, RectangleF rect, StringFormat fmt)
    {
        if (string.IsNullOrEmpty(text) || font == null || brush == null) return;
        if (!float.IsFinite(rect.X) || !float.IsFinite(rect.Y) || !float.IsFinite(rect.Width) || !float.IsFinite(rect.Height)) return;
        if (rect.Width <= 0.5f || rect.Height <= 0.5f) return;
        g.DrawString(text, font, brush, rect, fmt);
    }

    static void DrawTaperedArrow(Graphics g, PointF start, PointF end, PointF control, Color color)
    {
        if (!IsFinite(start) || !IsFinite(end) || !IsFinite(control)) return;
        float dx = end.X - start.X;
        float dy = end.Y - start.Y;
        float dist = MathF.Sqrt(dx * dx + dy * dy);
        if (dist < 1f) return;

        const int samples = 18;
        var upper = new PointF[samples + 1];
        var lower = new PointF[samples + 1];
        for (int i = 0; i <= samples; i++)
        {
            float t = i / (float)samples;
            PointF p = QuadraticPoint(start, control, end, t);
            float u = 1f - t;
            float tx = 2f * u * (control.X - start.X) + 2f * t * (end.X - control.X);
            float ty = 2f * u * (control.Y - start.Y) + 2f * t * (end.Y - control.Y);
            float tl = MathF.Sqrt(tx * tx + ty * ty);
            if (!float.IsFinite(tl) || tl < 1e-4f)
            {
                tx = dx;
                ty = dy;
                tl = dist;
            }
            tx /= tl;
            ty /= tl;
            float nx = -ty;
            float ny = tx;
            float half = 2.2f - 0.9f * t;
            upper[i] = new PointF(p.X + nx * half, p.Y + ny * half);
            lower[i] = new PointF(p.X - nx * half, p.Y - ny * half);
        }

        var poly = new PointF[(samples + 1) * 2];
        for (int i = 0; i <= samples; i++) poly[i] = upper[i];
        for (int i = samples; i >= 0; i--) poly[samples + 1 + (samples - i)] = lower[i];
        using (var brush = new SolidBrush(color))
            g.FillPolygon(brush, poly);

        PointF near = QuadraticPoint(start, control, end, 0.92f);
        PointF tip = QuadraticPoint(start, control, end, 1f);
        float hdx = tip.X - near.X;
        float hdy = tip.Y - near.Y;
        float hl = MathF.Sqrt(hdx * hdx + hdy * hdy);
        if (!float.IsFinite(hl) || hl < 1e-4f)
        {
            hdx = dx;
            hdy = dy;
            hl = dist;
        }
        hdx /= hl;
        hdy /= hl;
        DrawArrowHead(g, tip, hdx, hdy, 8.5f, 4.8f, color);
    }

    static void DrawElbowArrow(Graphics g, PointF[] points, Color color)
    {
        if (points == null || points.Length < 2) return;
        for (int i = 0; i < points.Length; i++)
            if (!IsFinite(points[i])) return;
        using (var pen = new Pen(color, 2.1f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        })
        {
            g.DrawLines(pen, points);
        }
        PointF end = points[points.Length - 1];
        PointF prev = points[points.Length - 2];
        float dx = end.X - prev.X;
        float dy = end.Y - prev.Y;
        float len = MathF.Sqrt(dx * dx + dy * dy);
        if (!float.IsFinite(len) || len < 1e-4f) return;
        dx /= len;
        dy /= len;
        DrawArrowHead(g, end, dx, dy, 8.5f, 4.8f, color);
    }

    static void DrawArrowHead(Graphics g, PointF tip, float dirX, float dirY, float length, float halfWidth, Color color)
    {
        if (!IsFinite(tip) || !float.IsFinite(dirX) || !float.IsFinite(dirY)) return;
        if (!float.IsFinite(length) || !float.IsFinite(halfWidth) || length <= 0.5f || halfWidth <= 0.5f) return;
        float bx = tip.X - dirX * length;
        float by = tip.Y - dirY * length;
        float px = -dirY;
        float py = dirX;
        PointF left = new(bx + px * halfWidth, by + py * halfWidth);
        PointF right = new(bx - px * halfWidth, by - py * halfWidth);
        PointF notch = new(bx + dirX * length * 0.25f, by + dirY * length * 0.25f);
        using var brush = new SolidBrush(color);
        g.FillPolygon(brush, new[] { tip, left, notch, right });
    }

    static PointF QuadraticPoint(PointF p0, PointF p1, PointF p2, float t)
    {
        float u = 1f - t;
        float x = u * u * p0.X + 2f * u * t * p1.X + t * t * p2.X;
        float y = u * u * p0.Y + 2f * u * t * p1.Y + t * t * p2.Y;
        if (!float.IsFinite(x)) x = p2.X;
        if (!float.IsFinite(y)) y = p2.Y;
        return new PointF(x, y);
    }

    static bool IsFinite(PointF p) => float.IsFinite(p.X) && float.IsFinite(p.Y);

    static GraphicsPath RoundedRect(RectangleF rect, float radius)
    {
        var path = new GraphicsPath();
        if (!float.IsFinite(rect.X) || !float.IsFinite(rect.Y) || !float.IsFinite(rect.Width) ||
            !float.IsFinite(rect.Height) || rect.Width <= 0f || rect.Height <= 0f)
            return path;
        float r = float.IsFinite(radius) ? MathF.Max(0f, MathF.Min(radius, MathF.Min(rect.Width, rect.Height) / 2f)) : 0f;
        if (r <= 0.01f)
        {
            path.AddRectangle(rect);
            return path;
        }
        float d = r * 2f;
        path.AddArc(rect.X, rect.Y, d, d, 180f, 90f);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270f, 90f);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0f, 90f);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90f, 90f);
        path.CloseFigure();
        return path;
    }
}
