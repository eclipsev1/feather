using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lightning;

/// <summary>
/// Unified typed settings stored at %LOCALAPPDATA%\Lightning\config.json.
/// Environment variables (FEATHER_*) remain supported as explicit overrides.
/// </summary>
internal sealed class FeatherConfig
{
    public string Backend { get; set; } = "";
    public string CodexModel { get; set; } = "";
    public string CodexEffort { get; set; } = "low";
    public string WebSearchMode { get; set; } = "cached";
    public bool EnableDxgi { get; set; } = true;
    public bool EnableSemanticGate { get; set; } = true;
    public bool EnableEchoMonitor { get; set; } = true;
    public bool PrewarmOllama { get; set; } = false;
    public bool PrewarmDexter { get; set; } = false;
    public bool EnableEchoVision { get; set; } = false;
    public bool EchoEagerPrewarm { get; set; } = false;
    public bool EchoVerify { get; set; } = false;
    public bool EchoPlan { get; set; } = false;
    public bool EchoRefine { get; set; } = false;
    public bool EchoOnly { get; set; } = false;
    public bool DisableLocalWhisper { get; set; } = false;
    public bool PreferOpenRouter { get; set; } = false;
    public bool PreferFireworks { get; set; } = false;
    public bool EnableEarlybird { get; set; } = false;
    public bool ShowHudInCapture { get; set; } = false;
    public bool EnableCdpBrowser { get; set; } = false;
    public bool EnableSwooplet { get; set; } = false;
    public bool SwoopletEagerPrewarm { get; set; } = false;
    public bool SwoopletRoute { get; set; } = false;
    public bool SwoopletCloseup { get; set; } = false;
    public bool SwoopletOnly { get; set; } = false;
    public float SnrMinRms { get; set; } = 0F;
    public string SnaprecPath { get; set; } = "";
    public bool EnableStreamerMode { get; set; } = false;
    public int StreamerModePort { get; set; } = 17845;
    public bool MaskAiScreenshots { get; set; } = false;
    public bool StreamerPixelate { get; set; } = false;
    public int ResponseCardX { get; set; } = -1;
    public int ResponseCardY { get; set; } = -1;
    public int ResponseCardW { get; set; } = 0;
    public int ResponseCardH { get; set; } = 0;
    public bool ResponseCardLocked { get; set; } = false;
    public bool DryRunMode { get; set; } = false;

    const long MaxConfigBytes = 1024 * 1024;

    static readonly object Gate = new();
    static readonly string CachedConfigPath = BuildConfigPath();

    static string BuildConfigPath()
    {
        string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(root)) root = AppContext.BaseDirectory;
        return Path.Combine(root, "Lightning", "config.json");
    }
    static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };
    static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };
    static FeatherConfig loaded;

    internal static string ConfigPath => CachedConfigPath;

    internal static FeatherConfig Current
    {
        get
        {
            FeatherConfig cached = Volatile.Read(ref loaded);
            if (cached != null) return cached;
            lock (Gate)
            {
                if (loaded != null) return loaded;
                FeatherConfig cfg = TryLoad(ConfigPath, out var primary) ? primary
                    : TryLoad(ConfigPath + ".bak", out var backup) ? backup
                    : new FeatherConfig();
                Sanitize(cfg);
                Volatile.Write(ref loaded, cfg);
                return cfg;
            }
        }
    }

    static void Sanitize(FeatherConfig cfg)
    {
        if (cfg == null) return;
        if (!float.IsFinite(cfg.SnrMinRms) || cfg.SnrMinRms < 0F) cfg.SnrMinRms = 0F;
        cfg.Backend = ClampString(cfg.Backend, 256);
        cfg.CodexModel = ClampString(cfg.CodexModel, 256);
        cfg.CodexEffort = ClampString(cfg.CodexEffort, 64);
        cfg.WebSearchMode = ClampString(cfg.WebSearchMode, 64);
        cfg.SnaprecPath = ClampString(cfg.SnaprecPath, 4096);
        if (cfg.StreamerModePort < 1024 || cfg.StreamerModePort > 65535) cfg.StreamerModePort = 17845;
        if (cfg.ResponseCardX == -1 || cfg.ResponseCardY == -1)
        {
            cfg.ResponseCardX = -1;
            cfg.ResponseCardY = -1;
        }
        else
        {
            cfg.ResponseCardX = Math.Clamp(cfg.ResponseCardX, -100000, 100000);
            cfg.ResponseCardY = Math.Clamp(cfg.ResponseCardY, -100000, 100000);
        }
        if (cfg.ResponseCardW < 0) cfg.ResponseCardW = 0;
        else if (cfg.ResponseCardW > 0) cfg.ResponseCardW = Math.Clamp(cfg.ResponseCardW, 220, 1600);
        if (cfg.ResponseCardH < 0) cfg.ResponseCardH = 0;
        else if (cfg.ResponseCardH > 0) cfg.ResponseCardH = Math.Clamp(cfg.ResponseCardH, 48, 720);
    }

    static string ClampString(string value, int max)
    {
        if (string.IsNullOrEmpty(value)) return "";
        if (value.Length <= max) return value;
        int cut = max;
        if (cut > 0 && char.IsHighSurrogate(value[cut - 1])) cut--;
        return value[..cut];
    }

    static bool TryLoad(string path, out FeatherConfig cfg)
    {
        cfg = null;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxConfigBytes || (info.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            string raw = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(raw)) return false;
            cfg = JsonSerializer.Deserialize<FeatherConfig>(raw, ReadOptions);
            if (cfg == null) return false;
            Sanitize(cfg);
            return true;
        }
        catch (Exception ex)
        {
            Program.Log("config load failed (" + Path.GetFileName(path) + "): " + ex.Message);
            cfg = null;
            return false;
        }
    }

    internal static void ApplyEnvDefaults()
    {
        var c = Current;
        static void SetIfMissing(string key, string val)
        {
            if (!string.IsNullOrWhiteSpace(val) && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(key)))
                Environment.SetEnvironmentVariable(key, val);
        }
        SetIfMissing("FEATHER_BACKEND", c.Backend);
        SetIfMissing("FEATHER_CODEX_MODEL", c.CodexModel);
        SetIfMissing("FEATHER_CODEX_EFFORT", c.CodexEffort);
        SetIfMissing("FEATHER_CODEX_WEB_SEARCH", c.WebSearchMode);
        if (!c.EnableDxgi) SetIfMissing("FEATHER_DXGI", "0");
        if (!c.EnableSemanticGate) SetIfMissing("FEATHER_SEMANTIC_GATE", "0");
        if (!c.EnableEchoMonitor) SetIfMissing("FEATHER_ECHO_MONITOR", "0");
        if (c.PrewarmOllama) SetIfMissing("FEATHER_PREWARM_OLLAMA", "1");
        if (c.PrewarmDexter) SetIfMissing("FEATHER_PREWARM_DEXTER", "1");
        if (c.EnableEchoVision) SetIfMissing("FEATHER_ECHO", "1");
        if (c.EchoEagerPrewarm) SetIfMissing("FEATHER_ECHO_WARM", "1");
        SetIfMissing("FEATHER_ECHO_VERIFY", c.EchoVerify ? "1" : "0");
        if (c.EchoPlan) SetIfMissing("FEATHER_ECHO_PLAN", "1");
        if (c.EchoRefine) SetIfMissing("FEATHER_ECHO_REFINE", "1");
        if (c.EchoOnly)
        {
            SetIfMissing("FEATHER_ECHO_ONLY", "1");
            SetIfMissing("FEATHER_LOCAL_WHISPER", "0");
        }
        if (c.DisableLocalWhisper) SetIfMissing("FEATHER_LOCAL_WHISPER", "0");
        if (c.PreferOpenRouter) SetIfMissing("FEATHER_PREFER_OPENROUTER", "1");
        if (c.PreferFireworks) SetIfMissing("FEATHER_PREFER_FIREWORKS", "1");
        if (c.EnableEarlybird) SetIfMissing("FEATHER_EARLYBIRD", "1");
        if (c.ShowHudInCapture) SetIfMissing("FEATHER_CAPTURE_HUD", "1");
        if (c.EnableCdpBrowser) SetIfMissing("FEATHER_CDP", "1");
        if (c.EnableSwooplet) SetIfMissing("FEATHER_SWOOPLET", "1");
        if (c.SwoopletEagerPrewarm) SetIfMissing("FEATHER_SWOOPLET_WARM", "1");
        if (c.SwoopletRoute) SetIfMissing("FEATHER_SWOOPLET_ROUTE", "1");
        if (c.SwoopletCloseup) SetIfMissing("FEATHER_SWOOPLET_CLOSEUP", "1");
        if (c.SwoopletOnly) SetIfMissing("FEATHER_SWOOPLET_ONLY", "1");
        if (float.IsFinite(c.SnrMinRms) && c.SnrMinRms > 0.001F)
            SetIfMissing("FEATHER_SNR_MIN_RMS", c.SnrMinRms.ToString("0.0000", CultureInfo.InvariantCulture));
        if (c.EnableStreamerMode) SetIfMissing("FEATHER_STREAMER_MODE", "1");
        SetIfMissing("FEATHER_STREAMER_PORT", c.StreamerModePort.ToString(CultureInfo.InvariantCulture));
        if (c.MaskAiScreenshots) SetIfMissing("FEATHER_MASK_AI_SCREENSHOTS", "1");
        if (c.StreamerPixelate) SetIfMissing("FEATHER_STREAMER_PIXELATE", "1");
        if (c.DryRunMode) SetIfMissing("FEATHER_DRY_RUN", "1");
    }

    internal static void Save(FeatherConfig cfg)
    {
        lock (Gate)
        {
            var snapshot = Clone(cfg ?? new FeatherConfig());
            Sanitize(snapshot);
            Volatile.Write(ref loaded, snapshot);
            string path = ConfigPath;
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            string backup = path + ".bak";
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                string json = JsonSerializer.Serialize(snapshot, WriteOptions);
                WriteTextDurable(temp, json);
                RemoveReparsePointIfPresent(path);
                RemoveReparsePointIfPresent(backup);
                // Keep the backup at the last known-good config; never overwrite it with corrupt data.
                if (File.Exists(path) && IsLoadable(path))
                {
                    try { File.Copy(path, backup, overwrite: true); } catch { }
                }
                bool moved = false;
                for (int attempt = 0; attempt < 4 && !moved; attempt++)
                {
                    try { File.Move(temp, path, overwrite: true); moved = true; }
                    catch (IOException) { if (attempt == 3) break; Thread.Sleep(15); }
                    catch (UnauthorizedAccessException) { if (attempt == 3) break; Thread.Sleep(15); }
                }
                if (!moved) File.Copy(temp, path, overwrite: true);
            }
            catch (Exception ex) { Program.Log("config save failed: " + ex.Message); }
            finally { try { if (File.Exists(temp)) File.Delete(temp); } catch { } }
        }
    }

    static FeatherConfig Clone(FeatherConfig cfg) => (FeatherConfig)cfg.MemberwiseClone();

    static bool IsLoadable(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxConfigBytes || (info.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            string raw = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(raw)) return false;
            return JsonSerializer.Deserialize<FeatherConfig>(raw, ReadOptions) != null;
        }
        catch { return false; }
    }

    static void RemoveReparsePointIfPresent(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) File.Delete(path);
        }
        catch { }
    }

    static void WriteTextDurable(string path, string text)
    {
        byte[] bytes = new UTF8Encoding(false).GetBytes(text);
        using var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, FileOptions.None);
        fs.Write(bytes, 0, bytes.Length);
        fs.Flush(flushToDisk: true);
    }
}
