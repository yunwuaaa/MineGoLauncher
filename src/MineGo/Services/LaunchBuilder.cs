using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace MineGo.Services;

public sealed record LaunchPlan(string VersionId, string JavaPath, string WorkDir, List<string> Arguments,
    VersionMeta Meta, string NativesDir);

/// <summary>拼装 java 命令行：jvm 参数 + 主类 + 游戏参数。</summary>
public static class LaunchBuilder
{
    public static LaunchPlan Build(string gameDir, string versionId, AppConfig cfg, string javaPath,
        Installer installer, Action<string>? log = null)
    {
        var meta = VersionMeta.LoadAsync(gameDir, versionId).GetAwaiter().GetResult();
        var jarId = string.IsNullOrEmpty(meta.JarId) ? Installer.BaseMcVersion(gameDir, versionId) : meta.JarId;
        if (string.IsNullOrEmpty(meta.MainClass))
            throw new InvalidOperationException($"版本 {versionId} 缺少主类信息");

        var (nativesDir, nativeCount) = installer.ExtractNatives(gameDir, meta);
        log?.Invoke($"natives：解压 {nativeCount} 个文件 → {nativesDir}");

        var classpathEntries = BuildClasspathEntries(gameDir, meta, jarId);
        var classpath = string.Join(Path.PathSeparator, classpathEntries);
        log?.Invoke($"classpath：{classpathEntries.Count} 个条目（主 jar = {jarId}.jar）");

        var args = new List<string>();
        args.AddRange(VersionMeta.BuildJvmArgs(meta, cfg, nativesDir, classpath, gameDir, jarId));
        args.Add(meta.MainClass);
        args.AddRange(VersionMeta.BuildGameArgs(meta, cfg, cfg.Username, gameDir,
            Path.Combine(gameDir, "assets")));

        return new LaunchPlan(versionId, javaPath, gameDir, args, meta, nativesDir);
    }

    public static List<string> BuildClasspathEntries(string gameDir, VersionMeta meta, string jarId)
    {
        var entries = new List<string>();
        var libRoot = Path.Combine(gameDir, "libraries");

        foreach (var lib in meta.AllowedLibraries())
        {
            string? relative = null;
            if (lib.Artifact is not null && !string.IsNullOrEmpty(lib.Artifact.Path))
                relative = lib.Artifact.Path;
            else if (!VersionMeta.IsNativeLib(lib))
                relative = VersionMeta.MavenPath(lib.Name);

            if (string.IsNullOrEmpty(relative)) continue;
            if (relative.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;

            var full = Path.Combine(libRoot, relative.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(full)) entries.Add(full);
        }

        var clientJar = Path.Combine(gameDir, "versions", jarId, jarId + ".jar");
        if (File.Exists(clientJar)) entries.Add(clientJar);

        return entries;
    }

    /// <summary>把命令行写成一行可复制的文本，便于用户自查或反馈问题。</summary>
    public static string ToCommandLine(LaunchPlan plan)
    {
        var parts = new List<string> { Quote(plan.JavaPath) };
        parts.AddRange(plan.Arguments.Select(Quote));
        return string.Join(" ", parts);

        static string Quote(string s) => s.Contains(' ') ? '"' + s + '"' : s;
    }
}

/// <summary>游戏进程封装：重定向输出并逐行回调。</summary>
public sealed class GameProcess
{
    private readonly object _gate = new();
    private System.Diagnostics.Process? _process;
    private readonly List<string> _tail = new();

    public event Action<string>? Output;
    public event Action<int>? Exited;

    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                try
                {
                    return _process is not null && !_process.HasExited;
                }
                catch
                {
                    return false;
                }
            }
        }
    }

    public IReadOnlyList<string> Tail
    {
        get
        {
            lock (_gate) return _tail.ToList();
        }
    }

    public void Start(LaunchPlan plan)
    {
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = plan.JavaPath,
            WorkingDirectory = plan.WorkDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        foreach (var arg in plan.Arguments) psi.ArgumentList.Add(arg);

        var proc = new System.Diagnostics.Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.OutputDataReceived += (_, e) => Emit(e.Data);
        proc.ErrorDataReceived += (_, e) => Emit(e.Data);
        proc.Exited += (_, _) =>
        {
            var code = -1;
            try
            {
                code = proc.ExitCode;
            }
            catch
            {
                // 进程句柄已释放
            }

            Emit($"[进程退出] 退出码 {code}");
            Exited?.Invoke(code);
        };

        lock (_gate) _process = proc;
        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
    }

    public void Kill()
    {
        lock (_gate)
        {
            try
            {
                if (_process is not null && !_process.HasExited) _process.Kill(true);
            }
            catch
            {
                // 已退出
            }
        }
    }

    private void Emit(string? line)
    {
        if (line is null) return;
        lock (_gate)
        {
            _tail.Add(line);
            if (_tail.Count > 500) _tail.RemoveRange(0, _tail.Count - 500);
        }

        Output?.Invoke(line);
    }
}
