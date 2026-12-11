using System.Text.Json;

namespace YinyunClient;

/// <summary>客户端配置，放在 exe 同目录的 config.json，可随时改不用重新编译</summary>
public sealed class AppConfig
{
    /// <summary>窗口标题 / 应用名（换成你自己的名字即可）</summary>
    public string AppName { get; set; } = "音云音乐";

    /// <summary>NAS 上音云服务地址（新电脑首次运行生成的默认值，可改）</summary>
    public string ServerUrl { get; set; } = "http://192.168.1.100:9527";

    /// <summary>本地转发端口</summary>
    public int LocalPort { get; set; } = 18795;

    /// <summary>启动时最大化</summary>
    public bool StartMaximized { get; set; } = true;

    /// <summary>点窗口关闭按钮时最小化到系统托盘（不退出程序）</summary>
    public bool CloseToTray { get; set; } = true;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    public static AppConfig Load(string exeDir)
    {
        var path = Path.Combine(exeDir, "config.json");
        if (!File.Exists(path))
        {
            // 首次运行（新解压的电脑）自动生成默认配置，避免连错地址 / 每次都读默认值
            var fresh = new AppConfig();
            try { fresh.Save(exeDir); } catch { /* 目录只读时用内存默认值继续运行 */ }
            return fresh;
        }
        try
        {
            var cfg = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(path), JsonOpts) ?? new AppConfig();
            // 带宽度的地址去掉尾部斜杠
            cfg.ServerUrl = cfg.ServerUrl.TrimEnd('/');
            return cfg;
        }
        catch
        {
            return new AppConfig();
        }
    }

    /// <summary>保存配置到 exe 同目录的 config.json</summary>
    public void Save(string exeDir)
    {
        var path = Path.Combine(exeDir, "config.json");
        // 去掉地址尾部斜杠，保证格式统一
        ServerUrl = (ServerUrl ?? "").TrimEnd('/');
        File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOpts));
    }

    /// <summary>复制一份配置（设置窗口用，取消时不污染原配置）</summary>
    public AppConfig Clone() => new()
    {
        AppName = AppName,
        ServerUrl = ServerUrl,
        LocalPort = LocalPort,
        StartMaximized = StartMaximized,
        CloseToTray = CloseToTray,
    };
}
