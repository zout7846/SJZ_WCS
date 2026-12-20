using System.Text.Json;

namespace ScanGun;

/// <summary>扫码枪程序配置：WCS 地址、轮询间隔和扫码枪列表。</summary>
internal sealed class ScanGunConfig
{
    public string WcsBaseUrl { get; set; } = "http://192.168.210.213:8080";

    public int PollSeconds { get; set; } = 3;

    public List<ScannerConfig> Scanners { get; set; } = new();
}

/// <summary>单台扫码枪配置：绑定站群、串口参数和拆包方式。</summary>
internal sealed class ScannerConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];

    public string Name { get; set; } = "";

    public int StationGroup { get; set; } = 61;

    public string PortName { get; set; } = "";

    public int BaudRate { get; set; } = 9600;

    public string Parity { get; set; } = "None";

    public int DataBits { get; set; } = 8;

    public string StopBits { get; set; } = "One";

    /// <summary>Enter=按回车/换行拆包；None=按 80ms 空闲拆包。</summary>
    public string Suffix { get; set; } = "Enter";

    public bool Enabled { get; set; } = true;

    public ScannerConfig Clone()
    {
        return new ScannerConfig
        {
            Id = Id,
            Name = Name,
            StationGroup = StationGroup,
            PortName = PortName,
            BaudRate = BaudRate,
            Parity = Parity,
            DataBits = DataBits,
            StopBits = StopBits,
            Suffix = Suffix,
            Enabled = Enabled
        };
    }
}

/// <summary>scangun.json 读写：配置放在 exe 同目录，首次运行自动生成。</summary>
internal static class ConfigStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string ConfigPath => Path.Combine(AppContext.BaseDirectory, "scangun.json");

    public static ScanGunConfig Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                string json = File.ReadAllText(ConfigPath);
                ScanGunConfig? config = JsonSerializer.Deserialize<ScanGunConfig>(json, Options);
                if (config != null)
                {
                    return Normalize(config);
                }
            }
        }
        catch
        {
            // 配置损坏时按默认配置重新生成，避免程序无法启动。
        }

        ScanGunConfig fresh = new();
        Save(fresh);
        return fresh;
    }

    public static void Save(ScanGunConfig config)
    {
        File.WriteAllText(ConfigPath, JsonSerializer.Serialize(Normalize(config), Options));
    }

    private static ScanGunConfig Normalize(ScanGunConfig config)
    {
        config.Scanners ??= new List<ScannerConfig>();
        config.PollSeconds = Math.Clamp(config.PollSeconds, 1, 60);
        if (string.IsNullOrWhiteSpace(config.WcsBaseUrl))
        {
            config.WcsBaseUrl = "http://192.168.210.213:8080";
        }

        foreach (ScannerConfig scanner in config.Scanners)
        {
            if (string.IsNullOrWhiteSpace(scanner.Id))
            {
                scanner.Id = Guid.NewGuid().ToString("N")[..8];
            }
        }

        return config;
    }
}
