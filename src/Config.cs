using System.Text.Json;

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
    public bool EnableGroqStt { get; set; } = false;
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

    static readonly object Gate = new();
    static FeatherConfig loaded;

    internal static string ConfigPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Lightning", "config.json");

    internal static FeatherConfig Current
    {
        get
        {
            lock (Gate)
            {
                if (loaded != null) return loaded;
                try
                {
                    if (File.Exists(ConfigPath))
                        loaded = JsonSerializer.Deserialize<FeatherConfig>(File.ReadAllText(ConfigPath)) ?? new FeatherConfig();
                    else
                        loaded = new FeatherConfig();
                }
                catch { loaded = new FeatherConfig(); }
                return loaded;
            }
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
        if (c.EchoVerify) SetIfMissing("FEATHER_ECHO_VERIFY", "1");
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
        if (c.EnableGroqStt) SetIfMissing("FEATHER_GROQ", "1");
        if (c.EnableEarlybird) SetIfMissing("FEATHER_EARLYBIRD", "1");
        if (c.ShowHudInCapture) SetIfMissing("FEATHER_CAPTURE_HUD", "1");
        if (c.EnableCdpBrowser) SetIfMissing("FEATHER_CDP", "1");
        if (c.EnableSwooplet) SetIfMissing("FEATHER_SWOOPLET", "1");
        if (c.SwoopletEagerPrewarm) SetIfMissing("FEATHER_SWOOPLET_WARM", "1");
        if (c.SwoopletRoute) SetIfMissing("FEATHER_SWOOPLET_ROUTE", "1");
        if (c.SwoopletCloseup) SetIfMissing("FEATHER_SWOOPLET_CLOSEUP", "1");
        if (c.SwoopletOnly) SetIfMissing("FEATHER_SWOOPLET_ONLY", "1");
        if (c.SnrMinRms > 0.001F) SetIfMissing("FEATHER_SNR_MIN_RMS", c.SnrMinRms.ToString("0.0000"));
    }

    internal static void Save(FeatherConfig cfg)
    {
        lock (Gate)
        {
            loaded = cfg ?? new FeatherConfig();
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
                File.WriteAllText(ConfigPath, JsonSerializer.Serialize(loaded, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { }
        }
    }
}
