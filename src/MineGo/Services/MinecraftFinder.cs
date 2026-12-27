using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MineGo.Services;

/// <summary>一个被找到的 .minecraft 目录。</summary>
public sealed record MinecraftDir(string Path, int VersionCount, bool HasProfiles, DateTime LastWrite)
{
    public string Detail
    {
        get
        {
            var parts = new List<string> { $"{VersionCount} 个版本" };
            if (HasProfiles) parts.Add("有启动器档案");
            if (LastWrite > DateTime.MinValue) parts.Add(LastWrite.ToString("yyyy-MM-dd"));
            return string.Join(" · ", parts);
        }
    }
}

/// <summary>
/// 找 .minecraft 目录：先看常见位置（官方启动器、各盘根目录、便携整合包常见位置），
/// 再按盘广度优先扫目录名，命中 .minecraft 且内容像游戏目录的才算。
/// </summary>
public static class MinecraftFinder
{
    private static readonly HashSet<string> SkipNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "windows", "winnt", "$recycle.bin", "system volume information", "recovery", "perflogs",
        "program files", "program files (x86)", "programdata", "msocache", "config.msi",
        "node_modules", ".git", ".gradle", ".cache", "cache", "temp", "tmp", "packages",
        "driverstore", "windowsapps", "appdata", "boot", "dev", "proc", "sys", "snap",
        "usr", "var", "lib", "lib64", "bin", "sbin", "etc", "run", "opt",
    };

    public static bool LooksLikeMinecraft(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            if (!Directory.Exists(path)) return false;
            var versions = System.IO.Path.Combine(path, "versions");
            if (Directory.Exists(versions) && Directory.EnumerateDirectories(versions).Any()) return true;
            if (File.Exists(System.IO.Path.Combine(path, "launcher_profiles.json"))) return true;
            if (File.Exists(System.IO.Path.Combine(path, "launcher_accounts.json"))) return true;
            if (Directory.Exists(System.IO.Path.Combine(path, "libraries"))) return true;
            return false;
        }
        catch
        {
            return false;
        }
    }

    public static MinecraftDir? Inspect(string path)
    {
        if (!LooksLikeMinecraft(path)) return null;
        try
        {
            var versions = System.IO.Path.Combine(path, "versions");
            var count = 0;
            if (Directory.Exists(versions))
            {
                try
                {
                    count = Directory.EnumerateDirectories(versions).Count();
                }
                catch
                {
                    count = 0;
                }
            }

            var profiles = File.Exists(System.IO.Path.Combine(path, "launcher_profiles.json"));
            var lastWrite = File.GetLastWriteTime(path);
            return new MinecraftDir(path, count, profiles, lastWrite);
        }
        catch
        {
            return null;
        }
    }

    public static List<string> CommonLocations()
    {
        var list = new List<string>();
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(appData)) list.Add(System.IO.Path.Combine(appData, ".minecraft"));

        var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(user))
        {
            list.Add(System.IO.Path.Combine(user, ".minecraft"));
            list.Add(System.IO.Path.Combine(user, "Documents", ".minecraft"));
            list.Add(System.IO.Path.Combine(user, "Desktop", ".minecraft"));
            list.Add(System.IO.Path.Combine(user, "Desktop", "Minecraft", ".minecraft"));
            list.Add(System.IO.Path.Combine(user, "Downloads", ".minecraft"));
        }

        // 便携启动器常见的"exe 旁边就是 .minecraft"
        list.Add(System.IO.Path.Combine(AppContext.BaseDirectory, ".minecraft"));
        try
        {
            var parent = Directory.GetParent(AppContext.BaseDirectory)?.FullName;
            if (parent is not null) list.Add(System.IO.Path.Combine(parent, ".minecraft"));
        }
        catch
        {
            // 忽略
        }

        foreach (var root in DriveRoots())
        {
            list.Add(System.IO.Path.Combine(root, ".minecraft"));
            list.Add(System.IO.Path.Combine(root, "Games", ".minecraft"));
            list.Add(System.IO.Path.Combine(root, "Minecraft", ".minecraft"));
            list.Add(System.IO.Path.Combine(root, "Programs", ".minecraft"));
        }

        return list;
    }

    public static async Task<List<MinecraftDir>> FindAllAsync(IProgress<string>? status = null,
        CancellationToken ct = default)
    {
        var found = new Dictionary<string, MinecraftDir>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in CommonLocations())
        {
            ct.ThrowIfCancellationRequested();
            var info = Inspect(candidate);
            if (info is not null) found[info.Path] = info;
        }

        status?.Report($"常见位置里找到 {found.Count} 个 .minecraft，开始扫描磁盘…");

        await Task.Run(() =>
        {
            if (OperatingSystem.IsWindows())
            {
                var roots = DriveRoots().Select(r => (r, 4)).ToList();
                DeepScan(roots, status, found, ".minecraft", ct);

                // 其它用户的 AppData\Roaming 里也可能有
                var users = System.IO.Path.Combine(System.IO.Path.GetPathRoot(AppContext.BaseDirectory) ?? "C:\\", "Users");
                if (Directory.Exists(users))
                {
                    foreach (var userDir in SafeDirectories(users).Take(12))
                    {
                        var roaming = System.IO.Path.Combine(userDir, "AppData", "Roaming");
                        if (Directory.Exists(roaming))
                        {
                            var info = Inspect(System.IO.Path.Combine(roaming, ".minecraft"));
                            if (info is not null) found[info.Path] = info;
                        }
                    }
                }
            }
            else
            {
                var roots = new List<(string, int)>();
                foreach (var home in new[] { "/home", "/root", "/opt", "/mnt", "/media", "/Users" })
                    if (Directory.Exists(home)) roots.Add((home, 4));
                DeepScan(roots, status, found, ".minecraft", ct);
            }
        }, ct).ConfigureAwait(false);

        status?.Report($"扫描完成，共找到 {found.Count} 个候选目录");

        return found.Values
            .OrderByDescending(d => d.VersionCount)
            .ThenByDescending(d => d.LastWrite)
            .ToList();
    }

    private static IEnumerable<string> DriveRoots()
    {
        List<string> roots = new();
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType is DriveType.Fixed or DriveType.Removable && drive.IsReady)
                    roots.Add(drive.RootDirectory.FullName);
            }
        }
        catch
        {
            // 取不到驱动器时退回系统盘
        }

        if (roots.Count == 0)
        {
            var root = System.IO.Path.GetPathRoot(AppContext.BaseDirectory);
            if (!string.IsNullOrEmpty(root)) roots.Add(root);
        }

        return roots;
    }

    private static IEnumerable<string> SafeDirectories(string path)
    {
        try
        {
            return Directory.EnumerateDirectories(path).ToList();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private static void DeepScan(List<(string Root, int MaxDepth)> roots, IProgress<string>? status,
        Dictionary<string, MinecraftDir> found, string targetName, CancellationToken ct)
    {
        var scanned = 0L;
        foreach (var (root, maxDepth) in roots)
        {
            var queue = new Queue<(string Dir, int Depth)>();
            queue.Enqueue((root, 0));
            while (queue.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var (dir, depth) = queue.Dequeue();
                scanned++;
                if (scanned % 300 == 0)
                    status?.Report($"已浏览 {scanned:N0} 个文件夹 · 找到 {found.Count} 个候选");

                List<string> subs;
                try
                {
                    subs = Directory.EnumerateDirectories(dir).ToList();
                }
                catch
                {
                    continue;
                }

                foreach (var sub in subs)
                {
                    var name = System.IO.Path.GetFileName(sub);
                    if (name.Equals(targetName, StringComparison.OrdinalIgnoreCase))
                    {
                        var info = Inspect(sub);
                        if (info is not null) found[info.Path] = info;
                        continue;
                    }

                    if (SkipNames.Contains(name)) continue;
                    if (depth + 1 >= maxDepth) continue;
                    queue.Enqueue((sub, depth + 1));
                }
            }
        }

        status?.Report($"磁盘扫描完成：{scanned:N0} 个文件夹，找到 {found.Count} 个候选");
    }
}
