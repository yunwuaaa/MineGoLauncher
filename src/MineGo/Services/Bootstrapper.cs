using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MineGo.Services;

/// <summary>首次启动 / 重新初始化后的结果。</summary>
public sealed record InitOutcome(
    string GameDir,
    bool GameDirCreated,
    string GameDirNote,
    List<MinecraftDir> MinecraftDirs,
    List<JavaRuntime> Javas,
    JavaRuntime? PickedJava,
    string JavaNote,
    bool JavaDeepScanned)
{
    public string Summary
    {
        get
        {
            var lines = new List<string> { "游戏目录", "  " + GameDirNote };
            if (MinecraftDirs.Count > 1)
                lines.Add($"  （另外还找到 {MinecraftDirs.Count - 1} 个 .minecraft，可在「设置」里换）");

            lines.Add("");
            lines.Add($"Java（{Javas.Count} 个）");
            if (Javas.Count == 0)
                lines.Add("  没有找到可用的 Java，请到设置页手动指定");
            else
                foreach (var java in Javas.Take(5))
                    lines.Add($"  Java {java.Major}  {java.Path}");

            if (PickedJava is not null) lines.Add("  → 已自动选用 " + PickedJava.Path);
            lines.Add("");
            lines.Add(JavaNote);
            return string.Join(Environment.NewLine, lines);
        }
    }
}

/// <summary>
/// 启动初始化：定位 .minecraft（没有就用默认位置新建）+ 收集 Java 列表并自动选一个。
/// 首次打开时全盘找，之后走缓存（缓存的路径失效才重新扫）。
/// </summary>
public static class Bootstrapper
{
    public static async Task<InitOutcome> RunAsync(AppConfig cfg, int requiredJava,
        IProgress<string>? status = null, CancellationToken ct = default, bool forceScan = false)
    {
        // ---------------------------------------------------------------- 1. 游戏目录
        var minecraftDirs = new List<MinecraftDir>();
        string gameDir;
        var created = false;
        string dirNote;

        var current = cfg.GameDir;
        if (!forceScan && MinecraftFinder.LooksLikeMinecraft(current))
        {
            gameDir = current;
            var info = MinecraftFinder.Inspect(current);
            if (info is not null)
            {
                minecraftDirs.Add(info);
                dirNote = $"沿用已有的目录 {current}（{info.Detail}）";
            }
            else
            {
                dirNote = $"沿用已有的目录 {current}";
            }
        }
        else
        {
            status?.Report("正在全盘查找 .minecraft 目录…");
            minecraftDirs = await MinecraftFinder.FindAllAsync(status, ct).ConfigureAwait(false);

            if (minecraftDirs.Count > 0)
            {
                var best = minecraftDirs[0];
                gameDir = best.Path;
                dirNote = $"自动定位到 {best.Path}（{best.Detail}）";
            }
            else
            {
                gameDir = AppConfig.DefaultGameDir();
                try
                {
                    Directory.CreateDirectory(gameDir);
                    created = true;
                }
                catch
                {
                    // 建不出来就算了，后面安装时会再试
                }

                dirNote = created
                    ? $"没有找到已有的 .minecraft，已新建 {gameDir}"
                    : $"没有找到已有的 .minecraft，默认位置不可写：{gameDir}";
            }
        }

        cfg.GameDir = gameDir;
        cfg.GameDirAuto = true;

        // ---------------------------------------------------------------- 2. Java
        status?.Report("正在快速检测 Java…");
        var javas = JavaFinder.Find();
        var deepScanned = false;
        string javaNote;

        var usable = javas.Any(j => j.Major >= requiredJava);
        var cached = LoadCachedJavas(cfg);
        javas = Merge(javas, cached);

        if (!usable && !forceScan)
        {
            status?.Report("快速检测没找到合适的 Java，开始全盘扫描…");
            var scanProgress = new Progress<JavaFinder.ScanProgress>(p =>
                status?.Report($"全盘扫描：已扫描 {p.Directories:N0} 个目录 · 找到 {p.Found} 个 Java"));
            var deep = await JavaFinder.DeepScanAsync(scanProgress, ct).ConfigureAwait(false);
            javas = Merge(javas, deep);
            deepScanned = deep.Count > 0;
            javaNote = deepScanned
                ? "全盘扫描找到了 Java，已按当前版本的 Java 要求自动选用"
                : "快速检测和全盘扫描都没找到 Java，请手动指定 java.exe";
        }
        else if (usable)
        {
            javaNote = "快速检测已找到满足要求的 Java";
        }
        else
        {
            javaNote = "没有找到满足当前版本要求的 Java";
        }

        javas = javas.OrderByDescending(j => j.Major).ToList();
        javas = DescribeTop(javas, 8);
        var picked = JavaFinder.Pick(javas, requiredJava);
        cfg.JavaCandidates = javas;
        if (picked is not null) cfg.JavaPath = picked.Path;

        status?.Report("初始化完成");
        cfg.FirstRunDone = true;
        cfg.Save();

        return new InitOutcome(gameDir, created, dirNote, minecraftDirs, javas, picked, javaNote, deepScanned);
    }

    /// <summary>给前若干个候选补上「是否含 jdk.unsupported」标记（并行探测，最多 8 个）。</summary>
    private static List<JavaRuntime> DescribeTop(List<JavaRuntime> list, int count)
    {
        var top = list.Take(count).ToList();
        var rest = list.Skip(count).ToList();
        if (top.Count == 0) return list;

        var results = new JavaRuntime[top.Count];
        Parallel.For(0, top.Count, i =>
        {
            var item = top[i];
            var complete = item.Major > 0 && item.Major < 9 ? true : JavaFinder.HasModule(item.Path);
            results[i] = item with { Complete = complete };
        });

        var result = results.ToList();
        result.AddRange(rest);
        return result.OrderByDescending(j => j.Major).ThenByDescending(j => j.Complete).ToList();
    }

    /// <summary>只保留仍然存在的缓存项。</summary>
    private static List<JavaRuntime> LoadCachedJavas(AppConfig cfg)
    {
        var list = new List<JavaRuntime>();
        foreach (var item in cfg.JavaCandidates ?? new List<JavaRuntime>())
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(item.Path) && File.Exists(item.Path))
                    list.Add(item);
            }
            catch
            {
                // 忽略坏路径
            }
        }

        return list;
    }

    private static List<JavaRuntime> Merge(IEnumerable<JavaRuntime> a, IEnumerable<JavaRuntime> b)
    {
        var map = new Dictionary<string, JavaRuntime>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in a.Concat(b))
        {
            var key = JavaFinder.Identity(item.Path);
            if (!map.TryGetValue(key, out var existing) || existing.Major < item.Major)
                map[key] = item;
        }

        return map.Values.ToList();
    }
}
