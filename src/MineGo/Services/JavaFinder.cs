using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace MineGo.Services;

public sealed record JavaRuntime(string Path, int Major, bool Complete = true)
{
    public string Display => Complete ? $"{Path}   (Java {Major})" : $"{Path}   (Java {Major} · 精简运行时)";
}

/// <summary>Java 探测：注册表、常见安装目录、官方启动器自带运行时、PATH。</summary>
public static class JavaFinder
{
    public static List<JavaRuntime> Find()
    {
        var candidates = new List<string>();
        var javaHome = Environment.GetEnvironmentVariable("JAVA_HOME");
        if (!string.IsNullOrWhiteSpace(javaHome))
            candidates.Add(Path.Combine(javaHome, "bin", OperatingSystem.IsWindows() ? "java.exe" : "java"));

        candidates.AddRange(OperatingSystem.IsWindows() ? WindowsCandidates() : UnixCandidates());

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<JavaRuntime>();
        foreach (var raw in candidates)
        {
            var path = Normalize(raw);
            if (string.IsNullOrWhiteSpace(path)) continue;
            string full;
            try
            {
                full = Path.GetFullPath(path);
            }
            catch
            {
                continue;
            }

            if (!File.Exists(full)) continue;
            var real = RealPath(full);
            if (!seen.Add(real)) continue;
            var major = DetectMajor(full);
            if (major is null) continue;
            result.Add(new JavaRuntime(full, major.Value));
        }

        return result.OrderByDescending(j => j.Major).ToList();
    }

    public static JavaRuntime? Pick(IEnumerable<JavaRuntime> list, int required)
    {
        var all = list.OrderByDescending(j => j.Major).ToList();
        if (all.Count == 0) return null;

        // 优先选包含 jdk.unsupported 的完整运行时：Forge 的 BootstrapLauncher 需要它，
        // 一些整合包自带的精简 JRE（jlink 裁过）会报 Module jdk.unsupported not found。
        var healthy = all.Where(j => j.Complete).ToList();
        var pool = healthy.Count > 0 ? healthy : all;

        var ok = pool.Where(j => j.Major >= required).OrderBy(j => j.Major).ToList();
        return ok.Count > 0 ? ok[0] : pool[0];
    }

    /// <summary>
    /// 检查运行时是否含有指定模块（默认 jdk.unsupported）。
    /// Java 8 不支持 --list-modules，直接视为完整；探测失败也保守地视为完整。
    /// </summary>
    public static bool HasModule(string javaPath, string module = "jdk.unsupported")
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = Normalize(javaPath),
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("--list-modules");

            using var proc = Process.Start(psi);
            if (proc is null) return true;

            var output = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(8000))
            {
                try
                {
                    proc.Kill(true);
                }
                catch
                {
                    // 忽略
                }

                return true;
            }

            if (proc.ExitCode != 0) return true;
            return output.Contains(module, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return true;
        }
    }

    /// <summary>返回带完整性标记的运行时（Major 未知时也照常标记）。</summary>
    public static JavaRuntime Describe(string path)
    {
        var major = DetectMajor(path) ?? 0;
        var complete = major > 0 && major < 9 ? true : HasModule(path);
        return new JavaRuntime(path, major, complete);
    }

    /// <summary>用于去重的规范路径（解析符号链接、统一大小写规则）。</summary>
    public static string Identity(string path)
    {
        try
        {
            return RealPath(Path.GetFullPath(path));
        }
        catch
        {
            return path;
        }
    }

    /// <summary>逐段解析符号链接，用于 /usr/bin/java、/usr/lib/jvm/default-java 这类软链去重。</summary>
    private static string RealPath(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var root = Path.GetPathRoot(full) ?? Path.DirectorySeparatorChar.ToString();
            var segments = full[root.Length..].Split(Path.DirectorySeparatorChar,
                StringSplitOptions.RemoveEmptyEntries);
            var current = root;
            foreach (var segment in segments)
            {
                current = Path.Combine(current, segment);
                FileSystemInfo info = Directory.Exists(current)
                    ? new DirectoryInfo(current)
                    : new FileInfo(current);
                var target = info.ResolveLinkTarget(returnFinalTarget: true);
                if (target is not null) current = Path.GetFullPath(target.FullName);
            }

            return current;
        }
        catch
        {
            return path;
        }
    }

    private static string Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return path;
        if (OperatingSystem.IsWindows() && path.EndsWith("javaw.exe", StringComparison.OrdinalIgnoreCase))
            return path[..^"javaw.exe".Length] + "java.exe";
        return path;
    }

    /// <summary>运行 -XshowSettings:properties 读主版本号。</summary>
    public static int? DetectMajor(string javaPath)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = Normalize(javaPath),
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-XshowSettings:properties");
            psi.ArgumentList.Add("-version");

            using var proc = Process.Start(psi);
            if (proc is null) return null;
            var stderr = proc.StandardError.ReadToEnd();
            var stdout = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(15000)) proc.Kill(true);
            return ParseMajor(stderr + "\n" + stdout);
        }
        catch
        {
            return null;
        }
    }

    private static int? ParseMajor(string text)
    {
        var m = Regex.Match(text, @"java\.specification\.version\s*=\s*""?(?:1\.)?(\d+)");
        if (m.Success) return int.Parse(m.Groups[1].Value);
        m = Regex.Match(text, @"version\s+""(?:1\.)?(\d+)");
        if (m.Success) return int.Parse(m.Groups[1].Value);
        return null;
    }

    // ---------------------------------------------------------------- Windows
    private static IEnumerable<string> WindowsCandidates()
    {
        var list = new List<string>();

        var javaHome = Environment.GetEnvironmentVariable("JAVA_HOME");
        if (!string.IsNullOrWhiteSpace(javaHome))
            list.Add(Path.Combine(javaHome, "bin", "java.exe"));

        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathVar.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var exe = Path.Combine(dir.Trim(), "java.exe");
            if (File.Exists(exe)) list.Add(exe);
        }

        if (OperatingSystem.IsWindows()) list.AddRange(RegistryCandidates());

        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"),
        };
        var vendors = new[]
        {
            "Java", "Eclipse Adoptium", "Eclipse Foundation", "AdoptOpenJDK", "BellSoft",
            "Zulu", "Microsoft", "Amazon Corretto", "Semeru", "JetBrains", "Temurin",
            "GraalVM",
        };

        foreach (var root in roots.Where(r => !string.IsNullOrWhiteSpace(r) && Directory.Exists(r)))
        {
            foreach (var vendor in vendors)
            {
                var baseDir = Path.Combine(root, vendor);
                if (!Directory.Exists(baseDir)) continue;
                list.AddRange(SafeGlob(baseDir, "*/bin/java.exe"));
                list.AddRange(SafeGlob(baseDir, "*/*/bin/java.exe"));
                list.AddRange(SafeGlob(baseDir, "bin/java.exe"));
            }
        }

        // 官方启动器自带运行时
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var runtimeRoots = new[]
        {
            Path.Combine(appData, ".minecraft", "runtime"),
            Path.Combine(localAppData, "Packages", "Microsoft.4297127D64EC6_8wekyb3d8bbwe",
                "LocalCache", "Local", "runtime"),
        };
        foreach (var root in runtimeRoots.Where(Directory.Exists))
        {
            list.AddRange(SafeGlob(root, "*/*/*/bin/javaw.exe"));
            list.AddRange(SafeGlob(root, "*/*/bin/javaw.exe"));
        }

        return list;
    }

    [SupportedOSPlatform("windows")]
    private static IEnumerable<string> RegistryCandidates()
    {
        var list = new List<string>();
        if (!OperatingSystem.IsWindows()) return list;

        var subKeys = new[]
        {
            @"SOFTWARE\JavaSoft\Java Development Kit",
            @"SOFTWARE\JavaSoft\Java Runtime Environment",
            @"SOFTWARE\JavaSoft\JDK",
            @"SOFTWARE\JavaSoft\JRE",
            @"SOFTWARE\Eclipse Adoptium\JDK",
            @"SOFTWARE\Eclipse Adoptium\JRE",
            @"SOFTWARE\Eclipse Foundation\JDK",
            @"SOFTWARE\Microsoft\JDK",
            @"SOFTWARE\Azul Systems\Zulu",
            @"SOFTWARE\BellSoft\LibericaJDK",
            @"SOFTWARE\Amazon Corretto",
            @"SOFTWARE\Semeru\JDK",
        };

        foreach (var view in new[] { Microsoft.Win32.RegistryView.Registry64, Microsoft.Win32.RegistryView.Registry32 })
        {
            foreach (var sub in subKeys)
            {
                try
                {
                    using var baseKey = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, view);
                    using var key = baseKey.OpenSubKey(sub);
                    if (key is null) continue;
                    foreach (var name in key.GetSubKeyNames())
                    {
                        using var versionKey = key.OpenSubKey(name);
                        var home = versionKey?.GetValue("JavaHome") as string;
                        if (!string.IsNullOrWhiteSpace(home))
                            list.Add(Path.Combine(home, "bin", "java.exe"));
                    }
                }
                catch
                {
                    // 访问注册表失败则跳过
                }
            }
        }

        return list;
    }

    // ---------------------------------------------------------------- macOS / Linux
    private static IEnumerable<string> UnixCandidates()
    {
        var list = new List<string>();
        var javaHome = Environment.GetEnvironmentVariable("JAVA_HOME");
        if (!string.IsNullOrWhiteSpace(javaHome)) list.Add(Path.Combine(javaHome, "bin", "java"));

        var which = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in which.Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            var exe = Path.Combine(dir, "java");
            if (File.Exists(exe)) list.Add(exe);
        }

        foreach (var baseDir in new[] { "/usr/lib/jvm", "/usr/java", "/opt/java", "/opt", "/Library/Java/JavaVirtualMachines" })
        {
            if (!Directory.Exists(baseDir)) continue;
            list.AddRange(SafeGlob(baseDir, "*/bin/java"));
            list.AddRange(SafeGlob(baseDir, "*/*/bin/java"));
            list.AddRange(SafeGlob(baseDir, "*/Contents/Home/bin/java"));
        }

        return list;
    }

    /// <summary>逐段展开的简易 glob，支持 * 通配，返回存在的文件。</summary>
    private static IEnumerable<string> SafeGlob(string root, string pattern)
    {
        IEnumerable<string> current = new[] { root };
        foreach (var segment in pattern.Split('/'))
        {
            var next = new List<string>();
            foreach (var dir in current)
            {
                try
                {
                    if (segment.Contains('*') || segment.Contains('?'))
                    {
                        if (Directory.Exists(dir)) next.AddRange(Directory.GetFileSystemEntries(dir, segment));
                    }
                    else
                    {
                        var candidate = Path.Combine(dir, segment);
                        if (File.Exists(candidate) || Directory.Exists(candidate)) next.Add(candidate);
                    }
                }
                catch
                {
                    // 无权限目录直接跳过
                }
            }

            current = next;
            if (!current.Any()) break;
        }

        return current.Where(File.Exists).ToList();
    }

    // ---------------------------------------------------------------- 全盘扫描
    public sealed record ScanProgress(string CurrentDir, int Directories, int Found);

    private const int MaxScanDepth = 12;

    private static readonly HashSet<string> SkipDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "$recycle.bin", "system volume information", "windows", "winsxs", "servicing",
        "assembly", "installer", "recovery", "perflogs", "config.msi", "msocache",
        "package cache", "node_modules", ".git", ".svn", ".hg", ".gradle", ".idea",
        "temp", "tmp", "cache",
    };

    /// <summary>全盘（所有固定磁盘 + 可移动磁盘）寻找 java.exe，逐个读出主版本号。</summary>
    public static async Task<List<JavaRuntime>> DeepScanAsync(IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default)
    {
        var candidates = await Task.Run(() => ScanFileSystem(progress, ct), ct).ConfigureAwait(false);
        return await Task.Run(() => ResolveVersions(candidates, ct), ct).ConfigureAwait(false);
    }

    private static List<string> ScanFileSystem(IProgress<ScanProgress>? progress, CancellationToken ct)
    {
        var hits = new List<string>();
        var scanned = 0;
        var queue = new Queue<(string Dir, int Depth, int MaxDepth)>();

        foreach (var (root, maxDepth) in ScanRoots()) queue.Enqueue((root, 0, maxDepth));

        while (queue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (dir, depth, maxDepth) = queue.Dequeue();
            scanned++;

            try
            {
                foreach (var file in Directory.EnumerateFiles(dir,
                             OperatingSystem.IsWindows() ? "java*.exe" : "java*"))
                {
                    var name = Path.GetFileName(file);
                    var ok = OperatingSystem.IsWindows()
                        ? name.Equals("java.exe", StringComparison.OrdinalIgnoreCase)
                          || name.Equals("javaw.exe", StringComparison.OrdinalIgnoreCase)
                        : name.Equals("java", StringComparison.Ordinal);
                    if (ok) hits.Add(file);
                }

                if (depth < maxDepth)
                {
                    foreach (var sub in Directory.EnumerateDirectories(dir))
                        if (!ShouldSkipDirectory(sub)) queue.Enqueue((sub, depth + 1, maxDepth));
                }
            }
            catch (UnauthorizedAccessException)
            {
                // 无权限目录跳过
            }
            catch (IOException)
            {
                // 设备忙、路径过长等情况跳过
            }
            catch (System.Security.SecurityException)
            {
                // 安全策略阻止
            }

            if (scanned % 150 == 0) progress?.Report(new ScanProgress(dir, scanned, hits.Count));
        }

        progress?.Report(new ScanProgress("扫描完成", scanned, hits.Count));
        return hits;
    }

    private static List<JavaRuntime> ResolveVersions(List<string> candidates, CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unique = new List<string>();

        foreach (var raw in candidates)
        {
            string full;
            try
            {
                full = Path.GetFullPath(Normalize(raw));
            }
            catch
            {
                continue;
            }

            if (!File.Exists(full)) continue;
            if (!seen.Add(RealPath(full))) continue;
            unique.Add(full);
        }

        var result = new List<JavaRuntime>();
        foreach (var path in unique)
        {
            ct.ThrowIfCancellationRequested();
            var major = DetectMajor(path);
            if (major is null) continue;
            result.Add(new JavaRuntime(path, major.Value));
        }

        return result
            .OrderByDescending(j => j.Major)
            .ThenBy(j => j.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static IEnumerable<(string Root, int MaxDepth)> ScanRoots()
    {
        if (OperatingSystem.IsWindows())
        {
            var roots = new List<(string Root, int MaxDepth)>();
            try
            {
                foreach (var drive in DriveInfo.GetDrives())
                {
                    if (!drive.IsReady) continue;
                    if (drive.DriveType is DriveType.Fixed or DriveType.Removable)
                        roots.Add((drive.RootDirectory.FullName, MaxScanDepth));
                }
            }
            catch
            {
                // 枚举驱动器失败则退回系统盘
            }

            if (roots.Count == 0)
                roots.Add((Path.GetPathRoot(AppContext.BaseDirectory) ?? "C:\\", MaxScanDepth));

            return roots;
        }

        // macOS / Linux 只扫常规安装位置，并限制深度，避免遍历 /proc、/sys 这类虚拟文件系统
        return new (string Root, int MaxDepth)[]
        {
            ("/opt", 6), ("/usr/local", 6), ("/usr/lib/jvm", 4), ("/usr/share/java", 4),
            ("/home", 4), ("/root", 4), ("/Library/Java", 6), ("/Applications", 6),
        }.Where(r => Directory.Exists(r.Root));
    }

    private static bool ShouldSkipDirectory(string path)
    {
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var name = Path.GetFileName(trimmed);

        if (OperatingSystem.IsWindows())
        {
            if (string.IsNullOrEmpty(name)) return false;
            if (name.Length == 2 && name[1] == ':') return false;   // 盘符根
            return SkipDirectoryNames.Contains(name);
        }

        return name is "proc" or "sys" or "dev" or "run" or "snap"
               || SkipDirectoryNames.Contains(name);
    }
}
