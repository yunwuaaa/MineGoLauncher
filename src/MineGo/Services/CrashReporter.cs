using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

namespace MineGo.Services;

/// <summary>游戏异常退出时，把现场信息整理成一份可读的错误日志。</summary>
public static class CrashReporter
{
    /// <summary>组装报告正文：环境 + 诊断 + 日志尾部。</summary>
    public static string BuildReport(string versionId, AppConfig cfg, int exitCode,
        IReadOnlyList<string> logLines, string? javaPath)
    {
        var sb = new StringBuilder();
        sb.AppendLine("================ MLC 崩溃报告 ================");
        sb.AppendLine($"时间        {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"版本        {versionId}");
        sb.AppendLine($"退出码      {exitCode}");
        sb.AppendLine($"玩家名      {cfg.Username}");
        sb.AppendLine($"内存        {cfg.MemoryMb} MB");
        sb.AppendLine($"Java        {javaPath ?? "（未记录）"}");
        sb.AppendLine($"游戏目录    {cfg.GameDir}");
        sb.AppendLine($"程序目录    {AppConfig.AppDir}");
        sb.AppendLine($"系统        {Environment.OSVersion}  {(Environment.Is64BitOperatingSystem ? "x64" : "x86")}");
        sb.AppendLine();

        var diagnosis = Diagnose(logLines);
        sb.AppendLine("---------------- 诊断建议 ----------------");
        sb.AppendLine(diagnosis);
        sb.AppendLine();

        sb.AppendLine("---------------- 错误摘要 ----------------");
        var errors = logLines
            .Where(l => l.Contains("Exception", StringComparison.OrdinalIgnoreCase)
                        || l.Contains("ERROR", StringComparison.Ordinal)
                        || l.Contains("Caused by", StringComparison.OrdinalIgnoreCase)
                        || l.Contains("FATAL", StringComparison.OrdinalIgnoreCase))
            .TakeLast(18)
            .ToList();
        if (errors.Count == 0) sb.AppendLine("（日志里没有抓到大写 ERROR / Exception，可直接看下面的完整尾部）");
        foreach (var line in errors) sb.AppendLine(line);
        sb.AppendLine();

        sb.AppendLine("---------------- 日志尾部 200 行 ----------------");
        foreach (var line in logLines.TakeLast(200)) sb.AppendLine(line);
        sb.AppendLine();
        sb.AppendLine("================ 报告结束 ================");
        return sb.ToString();
    }

    /// <summary>按日志内容给出人话结论。</summary>
    public static string Diagnose(IReadOnlyList<string> lines)
    {
        bool Has(string text) => lines.Any(l => l.Contains(text, StringComparison.OrdinalIgnoreCase));

        if (Has("Module jdk.unsupported not found") || Has("boot layer"))
            return "当前 Java 是精简运行时，缺少 jdk.unsupported 等模块，Forge / Fabric 无法启动。\n"
                 + "解决：到「Java」页换一个完整 JDK（官方启动器 %APPDATA%\\.minecraft\\runtime 下的即可）。";

        if (Has("OutOfMemoryError"))
            return "内存不足。到「设置」页把最大内存调大（例如 4096 MB 或更高），并关掉其它吃内存的程序。";

        if (Has("UnsupportedClassVersionError") || Has("class file version"))
            return "Java 版本不匹配：这个版本需要更高/更低的 Java。到「Java」页按版本对照表切换。";

        if (Has("java.lang.NoClassDefFoundError") || Has("ClassNotFoundException"))
            return "缺少依赖库文件。到「版本」页选中该版本，点「检查完整性」→「补齐缺失文件」。";

        if (Has("DuplicateModsFoundException") || Has("Duplicate mods"))
            return "mods 文件夹里有重复的 mod（同一 mod 放了多个版本），删掉旧的那个再启动。";

        if (Has("Mixin") && Has("apply"))
            return "某个 mod 的 Mixin 注入失败，通常是 mod 与游戏版本 / 加载器版本不匹配。逐个禁用 mod 定位。";

        if (Has("Pixel format not accelerated") || Has("OpenGL") || Has("GLFW error"))
            return "显卡驱动或 OpenGL 出问题。更新显卡驱动；笔记本可尝试在设置里改用默认分辨率。";

        if (Has("Could not find or load main class") || Has("ClassNotFoundException net.minecraft"))
            return "客户端主 jar 缺失或损坏。到「版本」页点「补齐缺失文件」。";

        if (Has("AccessDeniedException") || Has("拒绝访问"))
            return "文件被占用或没有权限。关掉游戏与其它启动器，或把游戏目录换到非系统盘。";

        if (Has("Failed to download") || Has("SocketTimeout") || Has("UnknownHost"))
            return "网络问题：下载/校验阶段连不上服务器。到「设置」页换下载源（BMCLAPI 镜像）后重试。";

        return "没有匹配到常见错误特征。可以看下面的日志尾部，或把这份报告发到社区求助。";
    }

    /// <summary>写到桌面（桌面不存在时退回程序目录），返回完整路径。</summary>
    public static string WriteToDesktop(string content, string versionId)
    {
        var safeVersion = string.Concat(versionId.Where(c => !Path.GetInvalidFileNameChars().Contains(c)));
        if (safeVersion.Length > 24) safeVersion = safeVersion[..24];
        var name = $"MLC-崩溃日志-{DateTime.Now:yyyyMMdd-HHmmss}{(safeVersion.Length > 0 ? "-" + safeVersion : "")}.txt";

        var dir = DesktopDir();
        try
        {
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, name);
            File.WriteAllText(path, content, new UTF8Encoding(true));
            return path;
        }
        catch
        {
            // 桌面写不进去（权限 / OneDrive 重定向异常）时退回程序目录
            var fallback = Path.Combine(AppConfig.AppDir, name);
            try
            {
                File.WriteAllText(fallback, content, new UTF8Encoding(true));
            }
            catch
            {
                // 彻底失败就返回空，调用方会退化为只在弹窗里显示
            }

            return fallback;
        }
    }

    /// <summary>桌面目录；拿不到时退回程序目录。</summary>
    public static string DesktopDir()
    {
        try
        {
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (string.IsNullOrWhiteSpace(desktop))
                desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
            if (!string.IsNullOrWhiteSpace(desktop) && Directory.Exists(desktop))
                return desktop;
            if (!string.IsNullOrWhiteSpace(desktop))
                return desktop;
        }
        catch
        {
            // 忽略，走兜底
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var guess = Path.Combine(home, "Desktop");
        return Directory.Exists(guess) ? guess : AppConfig.AppDir;
    }

    /// <summary>用系统默认程序打开文件。</summary>
    public static void OpenFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        try
        {
            if (OperatingSystem.IsWindows())
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            else if (OperatingSystem.IsMacOS())
                Process.Start("open", new[] { path });
            else
                Process.Start("xdg-open", new[] { path });
        }
        catch
        {
            // 没有默认程序时静默失败，路径仍显示在弹窗里
        }
    }
}
