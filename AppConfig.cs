using System.Text.Json;

namespace WeChatCallRecorder;

public sealed class AppConfig
{
    public string OutputDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        "WeChatCallRecordings");

    public bool AutoStartOnBoot { get; set; } = true;
    public bool AutoTranscribe { get; set; } = true;
    public bool UseProcessLoopback { get; set; } = true;
    public bool ConvertToM4a { get; set; } = true;
    public bool KeepWavAfterConvert { get; set; } = false;
    public int StartDebounceMs { get; set; } = 2000;
    public int StopDebounceMs { get; set; } = 3500;
    public string PythonExecutable { get; set; } = "python";

    /// <summary>
    /// Built-in app profile IDs explicitly disabled by the user (all built-in apps are enabled by default).
    /// </summary>
    public List<string> DisabledAppIds { get; set; } = new();

    /// <summary>
    /// Optional extra user-defined process names (e.g., ["MyMeetingApp"]) to auto-record when they use the microphone.
    /// </summary>
    public List<string> CustomTargetProcessNames { get; set; } = new();

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true
    };

    public static string ConfigPath => Path.Combine(AppContext.BaseDirectory, "config.json");

    public bool IsAppEnabled(string appId)
        => !DisabledAppIds.Any(id => string.Equals(id, appId, StringComparison.OrdinalIgnoreCase));

    public void SetAppEnabled(string appId, bool enabled)
    {
        DisabledAppIds.RemoveAll(id => string.Equals(id, appId, StringComparison.OrdinalIgnoreCase));
        if (!enabled)
        {
            DisabledAppIds.Add(appId);
        }
    }

    public static AppConfig Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var json = File.ReadAllText(ConfigPath);
                var cfg = JsonSerializer.Deserialize<AppConfig>(json);
                if (cfg != null)
                {
                    if (string.IsNullOrWhiteSpace(cfg.OutputDirectory))
                    {
                        cfg.OutputDirectory = Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                            "WeChatCallRecordings");
                    }
                    cfg.DisabledAppIds ??= new List<string>();
                    cfg.CustomTargetProcessNames ??= new List<string>();
                    return cfg;
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"Failed to load config.json, using defaults: {ex.Message}");
        }

        var defaultCfg = new AppConfig();
        defaultCfg.Save();
        return defaultCfg;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(this, JsonOpts));
        }
        catch (Exception ex)
        {
            Logger.Warn($"Failed to save config.json: {ex.Message}");
        }
    }
}
