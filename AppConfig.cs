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
    public int StartDebounceMs { get; set; } = 1500;
    public int StopDebounceMs { get; set; } = 3500;
    public string PythonExecutable { get; set; } = "python";
    public string[] TargetProcessNames { get; set; } = new[]
    {
        "WeChat",
        "Weixin",
        "WeChatAppEx"
    };

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true
    };

    public static string ConfigPath => Path.Combine(AppContext.BaseDirectory, "config.json");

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
