using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace MineGo.Services;

/// <summary>启动器配置（便携模式：config.json 与 exe 同目录）。</summary>
public sealed class AppConfig
{
    public string Username { get; set; } = "Steve";
    public int MemoryMb { get; set; } = 2048;
    public string GameDir { get; set; } = "";
    public string JavaPath { get; set; } = "";
    public string DownloadSource { get; set; } = "auto";
    public string LastVersion { get; set; } = "";
    public string ExtraJvm { get; set; } = "";
    public int Width { get; set; } = 854;
    public int Height { get; set; } = 480;
    public bool CustomResolution { get; set; }
    public bool DemoMode { get; set; }
    public string LastMcVersion { get; set; } = "";
    public string LastFabricLoader { get; set; } = "";
    public string LastForgeVersion { get; set; } = "";
    public double WindowWidth { get; set; }
    public double WindowHeight { get; set; }

    /// <summary>是否已经完成首次初始化（找 .minecraft + 找 Java）。</summary>
    public bool FirstRunDone { get; set; }

    /// <summary>游戏目录是否由程序自动定位（用户手动改过则为 false）。</summary>
    public bool GameDirAuto { get; set; } = true;

    /// <summary>已知的 Java 列表（缓存，下次启动先用它，路径失效才重新扫描）。</summary>
    public List<JavaRuntime> JavaCandidates { get; set; } = new();

    /// <summary>最近一次定位到 .minecraft 的说明，显示在设置页。</summary>
    public string GameDirNote { get; set; } = "";

    // ---------------------------------------------------------------- 个性化

    /// <summary>主题强调色：green / blue / purple / orange / pink / cyan。</summary>
    public string AccentName { get; set; } = "green";

    /// <summary>卡片是否带投影。</summary>
    public bool CardShadow { get; set; } = true;

    /// <summary>游戏异常退出时，是否自动用系统程序打开崩溃日志。</summary>
    public bool CrashOpenLog { get; set; } = true;

    /// <summary>背景风格：gradient（渐变）/ solid（纯色）/ soft（更亮的深灰）。</summary>
    public string BgStyle { get; set; } = "gradient";

    /// <summary>上次崩溃日志的完整路径（供「查看最近崩溃」用）。</summary>
    public string LastCrashLog { get; set; } = "";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string AppDir => AppContext.BaseDirectory;
    public static string ConfigPath => Path.Combine(AppDir, "config.json");
    public static string LogDir => Path.Combine(AppDir, "logs");

    public static string DefaultGameDir()
    {
        if (OperatingSystem.IsWindows())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft");
        if (OperatingSystem.IsMacOS())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Library", "Application Support", "minecraft");
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".minecraft");
    }

    public static AppConfig Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var cfg = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(ConfigPath));
                if (cfg is not null)
                {
                    if (string.IsNullOrWhiteSpace(cfg.GameDir)) cfg.GameDir = DefaultGameDir();
                    return cfg;
                }
            }
        }
        catch
        {
            // 配置损坏时回退默认值
        }

        return new AppConfig { GameDir = DefaultGameDir() };
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(AppDir);
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(this, JsonOptions));
        }
        catch
        {
            // 写配置失败不阻塞使用
        }
    }
}
