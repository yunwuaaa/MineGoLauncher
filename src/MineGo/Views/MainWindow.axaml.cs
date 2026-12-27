using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using MineGo.Services;

namespace MineGo.Views;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<string> _logLines = new();
    private readonly List<string> _pending = new();
    private readonly object _pendingGate = new();
    private readonly InstallProgress _progress = new();
    private readonly GameProcess _game = new();
    private readonly DispatcherTimer _timer;
    private readonly Dictionary<string, long> _sizeCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, VersionHealth> _healthCache = new(StringComparer.OrdinalIgnoreCase);

    private AppConfig _cfg;
    private HttpDownloader _downloader;
    private Installer _installer;
    private List<InstalledVersion> _allVersions = new();
    private readonly System.Collections.ObjectModel.ObservableCollection<JavaItem> _javaItems = new();
    private JavaRuntime? _java;
    private string? _selectedId;
    private CancellationTokenSource? _scanCts;
    private bool _busy;
    private bool _syncing;
    private string _runningVersion = "";
    private DateTime _runStartedAt;

    public MainWindow()
    {
        InitializeComponent();

        _cfg = AppConfig.Load();
        _downloader = new HttpDownloader(_cfg.DownloadSource) { Log = AppendLog };
        _installer = new Installer(_downloader, _progress, AppendLog);

        LogList.ItemsSource = _logLines;

        _game.Output += line =>
        {
            lock (_pendingGate) _pending.Add(line);
        };
        _game.Exited += code => Dispatcher.UIThread.Post(() =>
        {
            LaunchButton.Content = "▶   启动游戏";
            LaunchButton.IsEnabled = true;
            AppendLog($"[进程退出] 退出码 {code}");

            if (code == 0)
            {
                SetFooter("游戏已正常退出", "");
                return;
            }

            ShowCrashAsync(code);
        });

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _timer.Tick += (_, _) =>
        {
            FlushPending();
            UpdateProgress();
        };
        _timer.Start();

        Loaded += OnLoaded;
        Closing += (_, _) =>
        {
            try
            {
                _cfg.WindowWidth = Width;
                _cfg.WindowHeight = Height;
                SaveConfigFromUi(quiet: true);
            }
            catch
            {
                // 关闭时忽略配置保存错误
            }

            _scanCts?.Cancel();
            if (_game.IsRunning) _game.Kill();
        };
    }

    // ---------------------------------------------------------------- 初始化
    private async void OnLoaded(object? sender, EventArgs e)
    {
        if (_cfg.WindowWidth >= 1000 && _cfg.WindowHeight >= 700)
        {
            Width = _cfg.WindowWidth;
            Height = _cfg.WindowHeight;
        }

        ApplyConfigToUi();
        AppendLog("MineGo Launcher 1.0.0（C# / Avalonia · 离线模式）");

        await InitializeAsync();
    }

    private async Task InitializeAsync()
    {
        const int required = 17;

        if (!_cfg.FirstRunDone)
        {
            AppendLog("首次启动：正在查找 .minecraft 与 Java…");
            Bar.IsIndeterminate = true;
            SetFooter("首次启动，正在全盘查找 .minecraft 和 Java…",
                "找到已有的游戏目录会自动应用；找不到就在默认位置新建");

            var status = new Progress<string>(text => StageText.Text = text);

            InitOutcome outcome;
            try
            {
                outcome = await Bootstrapper.RunAsync(_cfg, required, status);
            }
            catch (Exception ex)
            {
                AppendLog($"初始化失败：{ex.Message}");
                SetFooter("初始化失败，可在设置页手动指定游戏目录与 Java", "");
                Bar.IsIndeterminate = false;
                return;
            }

            Bar.IsIndeterminate = false;
            Bar.Value = 1;
            StageText.Text = "初始化完成";

            AppendLog("—— 首次初始化结果 ——");
            AppendLog("游戏目录：" + outcome.GameDirNote);
            foreach (var dir in outcome.MinecraftDirs.Skip(1).Take(5))
                AppendLog($"  其它候选：{dir.Path}（{dir.Detail}）");
            AppendLog($"Java：找到 {outcome.Javas.Count} 个");
            foreach (var java in outcome.Javas.Take(8)) AppendLog($"  Java {java.Major}   {java.Path}");
            AppendLog(outcome.JavaNote);

            _cfg.GameDirNote = outcome.GameDirNote;
            ApplyConfigToUi();
            await RefreshJavaUiAsync(autoSelect: true);
            RefreshVersions();

            SetFooter($"初始化完成：{outcome.GameDirNote}", outcome.JavaNote);
            await ConfirmWindow.NotifyAsync(this, "初始化完成", outcome.Summary, "好的");
        }
        else
        {
            AppendLog("游戏目录：" + _cfg.GameDir);
            RefreshVersions();

            if (!MinecraftFinder.LooksLikeMinecraft(_cfg.GameDir))
            {
                AppendLog("上次的游戏目录已失效，重新自动查找…");
                var status = new Progress<string>(text => StageText.Text = text);
                var outcome = await Bootstrapper.RunAsync(_cfg, required, status);
                _cfg.GameDirNote = outcome.GameDirNote;
                ApplyConfigToUi();
                SetFooter(outcome.GameDirNote, outcome.JavaNote);
                RefreshVersions();
            }

            await RefreshJavaUiAsync(autoSelect: true);
        }
    }

    // ---------------------------------------------------------------- 配置
    private void ApplyConfigToUi()
    {
        UsernameBox!.Text = _cfg.Username;
        MemoryBox!.Value = _cfg.MemoryMb;
        SourceBox!.SelectedIndex = _cfg.DownloadSource switch
        {
            "bmclapi" => 1,
            "official" => 2,
            _ => 0,
        };
        CustomResBox!.IsChecked = _cfg.CustomResolution;
        WidthBox!.Text = _cfg.Width.ToString();
        HeightBox!.Text = _cfg.Height.ToString();
        GameDirBox!.Text = _cfg.GameDir;
        GameDirNote!.Text = string.IsNullOrEmpty(_cfg.GameDirNote)
            ? (_cfg.GameDirAuto ? "由程序自动定位" : "已手动指定")
            : _cfg.GameDirNote;
        JvmBox!.Text = _cfg.ExtraJvm;
        WindowSizeText!.Text = $"{Math.Round(Width)} × {Math.Round(Height)}";
        ApplyPersonalization();
        SumDir.Text = _cfg.GameDir;
        if (AboutPaths is not null)
            AboutPaths.Text = $"{AppConfig.AppDir}\n游戏目录  {_cfg.GameDir}";
    }

    private void SaveConfigFromUi(bool quiet = false)
    {
        var name = UsernameBox.Text?.Trim();
        _cfg.Username = string.IsNullOrWhiteSpace(name) ? "Steve" : name!;
        _cfg.MemoryMb = (int)(MemoryBox.Value ?? 2048);
        _cfg.DownloadSource = SourceBox.SelectedIndex switch
        {
            1 => "bmclapi",
            2 => "official",
            _ => "auto",
        };
        _cfg.CustomResolution = CustomResBox.IsChecked == true;
        _cfg.Width = int.TryParse(WidthBox.Text, out var w) && w >= 320 ? w : 854;
        _cfg.Height = int.TryParse(HeightBox.Text, out var h) && h >= 240 ? h : 480;
        _cfg.ExtraJvm = JvmBox.Text?.Trim() ?? "";
        if (JavaCombo?.SelectedItem is JavaItem item) _cfg.JavaPath = item.Path;
        if (ShadowToggle is not null) _cfg.CardShadow = ShadowToggle.IsChecked == true;
        if (CrashOpenToggle is not null) _cfg.CrashOpenLog = CrashOpenToggle.IsChecked == true;
        if (_selectedId is not null) _cfg.LastVersion = _selectedId;

        var dir = GameDirBox.Text?.Trim();
        if (!string.IsNullOrWhiteSpace(dir) && !string.Equals(dir, _cfg.GameDir, StringComparison.OrdinalIgnoreCase))
        {
            _cfg.GameDir = dir!;
            _cfg.GameDirAuto = false;
            _cfg.GameDirNote = "手动指定";
        }

        if (!quiet && !Regex.IsMatch(_cfg.Username, "^[A-Za-z0-9_]{3,16}$"))
            AppendLog("提示：离线玩家名建议 3–16 位字母、数字或下划线");

        _cfg.Save();
        RebuildServices();
        UpdateSummary();
    }

    /// <summary>把个性化配置应用到界面。</summary>
    private void ApplyPersonalization()
    {
        ApplyAccent(string.IsNullOrWhiteSpace(_cfg.AccentName) ? "green" : _cfg.AccentName);
        ApplyCardShadow(_cfg.CardShadow);
        RefreshAccentSwatches(_cfg.AccentName);

        if (ShadowToggle is not null) ShadowToggle.IsChecked = _cfg.CardShadow;
        if (CrashOpenToggle is not null) CrashOpenToggle.IsChecked = _cfg.CrashOpenLog;
        if (LastCrashButton is not null)
            LastCrashButton.Content = string.IsNullOrWhiteSpace(_cfg.LastCrashLog)
                ? "还没有崩溃记录"
                : "查看最近一次崩溃日志 ›";
    }

    private void RebuildServices()
    {
        if (_downloader.RequestedSource == _cfg.DownloadSource) return;
        _downloader = new HttpDownloader(_cfg.DownloadSource) { Log = AppendLog };
        _installer = new Installer(_downloader, _progress, AppendLog);
    }

    // ---------------------------------------------------------------- 版本列表
    private void RefreshVersions(string? preferId = null)
    {
        _allVersions = Installer.InstalledVersions(_cfg.GameDir);
        _sizeCache.Clear();
        _healthCache.Clear();

        if (preferId is not null) _selectedId = preferId;
        ApplyFilters();
    }

    private void ApplyFilters(string? preferId = null)
    {
        if (preferId is not null) _selectedId = preferId;

        var launchFilter = SearchBox?.Text?.Trim() ?? "";
        var versionFilter = VersionSearchBox?.Text?.Trim() ?? "";

        var launchList = Filter(launchFilter);
        var versionList = Filter(versionFilter);

        LaunchVersionList!.ItemsSource = launchList;
        VersionListBox!.ItemsSource = versionList;

        var nothing = _allVersions.Count == 0;

        LaunchEmptyState!.IsVisible = nothing || launchList.Count == 0;
        ConfigureEmpty(LaunchEmptyTitle, LaunchEmptyHint, nothing,
            "还没有可启动的版本",
            "到「版本」页安装一个原版、Fabric 或 Forge 版本，装好后会出现在这里。",
            $"没有找到包含「{launchFilter}」的版本，换个关键词试试。");

        VersionsEmptyState!.IsVisible = nothing || versionList.Count == 0;
        ConfigureEmpty(VersionsEmptyTitle, VersionsEmptyHint, nothing,
            "还没有安装任何版本",
            "点上面的「＋ 安装新版本」，选一个 Minecraft 版本开始下载。",
            $"没有找到包含「{versionFilter}」的版本，换个关键词试试。");

        VersionCountText.Text = nothing
            ? "0 个"
            : versionFilter.Length == 0
                ? $"共 {_allVersions.Count} 个"
                : $"{versionList.Count} / {_allVersions.Count} 个";

        if (LaunchCountBadge is not null)
            LaunchCountBadge.Text = $"{launchList.Count} 个";

        LaunchButton.IsEnabled = launchList.Count > 0;
        InstallSummary.Text = nothing
            ? "还没有安装版本，点右侧按钮挑一个原版或加载器版本开始下载。"
            : $"已安装 {_allVersions.Count} 个版本；新增版本会自动识别加载器与建议 Java。";

        var targetId = _selectedId ?? _cfg.LastVersion;
        var target = _allVersions.FirstOrDefault(v => v.Id == targetId)
                     ?? launchList.FirstOrDefault()
                     ?? _allVersions.FirstOrDefault();

        _selectedId = target?.Id;
        SyncSelection();
        UpdateSummary();
    }

    private static void ConfigureEmpty(TextBlock title, TextBlock hint, bool nothing,
        string emptyTitle, string emptyHint, string noMatchHint)
    {
        title.Text = nothing ? emptyTitle : "没有匹配的版本";
        hint.Text = nothing ? emptyHint : noMatchHint;
    }

    private List<InstalledVersion> Filter(string keyword) =>
        string.IsNullOrEmpty(keyword)
            ? _allVersions.ToList()
            : _allVersions.Where(v => v.Id.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                                      || v.Loader.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                                      || v.BaseVersion.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                .ToList();

    private void SyncSelection()
    {
        if (_selectedId is null) return;
        _syncing = true;
        try
        {
            SetSelected(LaunchVersionList!, _selectedId);
            SetSelected(VersionListBox!, _selectedId);
        }
        finally
        {
            _syncing = false;
        }
    }

    private static void SetSelected(ListBox box, string id)
    {
        var list = box.ItemsSource as IEnumerable<InstalledVersion>;
        if (list is null) return;
        var match = list.FirstOrDefault(v => v.Id == id);
        if (match is null || ReferenceEquals(box.SelectedItem, match)) return;
        box.SelectedItem = match;
    }

    private InstalledVersion? Current =>
        (VersionListBox?.SelectedItem as InstalledVersion)
        ?? (LaunchVersionList?.SelectedItem as InstalledVersion)
        ?? _allVersions.FirstOrDefault(v => v.Id == _selectedId)
        ?? _allVersions.FirstOrDefault();

    private void UpdateSummary()
    {
        var version = Current;

        SumVersion.Text = version?.Id ?? "未选择";
        SumPlayer.Text = string.IsNullOrWhiteSpace(UsernameBox.Text) ? "Steve" : UsernameBox.Text;

        var required = version?.RequiredJava ?? 17;
        var javaOk = _java is not null && (_java.Major <= 0 || _java.Major >= required);
        SumJava.Text = _java is null
            ? "未找到"
            : _java.Major <= 0
                ? "已指定"
                : $"Java {_java.Major}" + (javaOk ? "" : $"（需要 {required}）");

        JavaStatusText.Text = _java is null
            ? "Java：未找到"
            : _java.Major <= 0
                ? "Java：已指定"
                : _java.Major < required
                    ? $"Java {_java.Major}（偏低）"
                    : $"Java：{_java.Major}";
        JavaStatusText.Classes.Set("warn", _java is not null && _java.Major > 0 && _java.Major < required);
        JavaStatusText.Classes.Set("muted", _java is null || _java.Major <= 0 || _java.Major >= required);

        if (JavaDot is not null)
        {
            JavaDot.Fill = new SolidColorBrush(_java is null
                ? Color.Parse("#6B7280")
                : _java.Major > 0 && _java.Major < required
                    ? Color.Parse("#E0A458")
                    : Color.Parse("#4CC38A"));
        }

        var res = CustomResBox.IsChecked == true ? $"{_cfg.Width}×{_cfg.Height}" : "默认分辨率";
        SumMemory.Text = $"{(int)(MemoryBox.Value ?? 0)} MB · {res}";
        SumDir.Text = _cfg.GameDir;

        var health = version is null ? null : _healthCache.GetValueOrDefault(version.Id);
        SumHealth.Text = version is null
            ? "未选择"
            : health is null
                ? "未检查（启动时会自动校验）"
                : health.Complete
                    ? "完整"
                    : $"缺 {health.MissingFiles} 个文件";
        SumHealth.Foreground = health is null
            ? Res("MutedBrush", "#8F97A3")
            : health.Complete ? Res("AccentBrush", "#4CC38A") : Res("WarnBrush", "#E0A458");

        UpdateDetailCard(version, health);

        if (version is not null)
        {
            LaunchHint.Text = $"{version.Id} · 建议 Java {version.RequiredJava}" +
                              (version.HasMods ? $" · {version.ModCount} 个 mod" : "");
            FooterText.Text = $"已选择 {version.Id}（{version.Loader}）";
            FooterHint.Text = javaOk
                ? $"建议 Java {required} · 内存 {(int)(MemoryBox.Value ?? 0)} MB"
                : $"建议 Java {required} · 当前 Java 可能偏低，可在 Java 页更换";
            FooterHint.Classes.Set("warn", !javaOk);
            FooterHint.Classes.Set("muted", javaOk);
        }
        else
        {
            FooterText.Text = _allVersions.Count == 0 ? "还没有可启动的版本" : "没有匹配的版本";
            FooterHint.Text = "";
        }
    }

    private void UpdateDetailCard(InstalledVersion? version, VersionHealth? health)
    {
        if (DetailId is null) return;

        if (version is null)
        {
            DetailId.Text = "未选择";
            DetailLoader.Text = DetailBase.Text = DetailJava.Text = DetailMods.Text = DetailSize.Text = "—";
            DetailPath.Text = "";
            return;
        }

        DetailId.Text = version.Id;
        DetailLoader.Text = version.Loader;
        DetailBase.Text = version.BaseVersion;
        DetailJava.Text = $"Java {version.RequiredJava}";
        DetailMods.Text = version.HasMods ? $"{version.ModCount} 个" : "无（原版/纯加载器）";

        var dir = Path.Combine(_cfg.GameDir, "versions", version.Id);
        if (!_sizeCache.TryGetValue(version.Id, out var size))
        {
            size = DirectorySize(dir);
            _sizeCache[version.Id] = size;
        }

        DetailSize.Text = size > 0 ? FormatBytes(size) : "—";
        DetailPath.Text = dir;

        DetailHealth.Text = health is null
            ? "还没有检查过这个版本的文件完整性。点右上角「检查完整性」。"
            : health.Complete
                ? "文件完整，可以正常启动。"
                : $"缺少 {health.MissingFiles} 个文件（约 {FormatBytes(health.MissingBytes)}）："
                  + string.Join("、", health.Samples.Take(3));
    }

    private static long DirectorySize(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return 0;
            return Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)
                .Sum(f =>
                {
                    try
                    {
                        return new FileInfo(f).Length;
                    }
                    catch
                    {
                        return 0L;
                    }
                });
        }
        catch
        {
            return 0;
        }
    }

    private static IBrush Res(string key, string fallback)
    {
        if (Application.Current is { } app
            && app.TryFindResource(key, out var value)
            && value is IBrush brush)
            return brush;

        return new SolidColorBrush(Color.Parse(fallback));
    }

    // ---------------------------------------------------------------- 日志与进度
    private void AppendLog(string line)
    {
        if (Dispatcher.UIThread.CheckAccess()) AddLogCore(line);
        else Dispatcher.UIThread.Post(() => AddLogCore(line));
    }

    private void AddLogCore(string line)
    {
        var stamped = line.StartsWith("[进程退出]", StringComparison.Ordinal)
            ? line
            : $"[{DateTime.Now:HH:mm:ss}] {line}";
        _logLines.Add(stamped);
        while (_logLines.Count > 600) _logLines.RemoveAt(0);
        LogScroll.Offset = new Vector(0, LogScroll.Extent.Height);
    }

    private void FlushPending()
    {
        string[] batch;
        lock (_pendingGate)
        {
            if (_pending.Count == 0) return;
            var take = Math.Min(120, _pending.Count);
            batch = _pending.GetRange(0, take).ToArray();
            _pending.RemoveRange(0, take);
        }

        foreach (var line in batch) AddLogCore(line);
    }

    private void UpdateProgress()
    {
        _progress.Sample();
        Bar.Value = Math.Clamp(_progress.Ratio, 0, 1);

        if (string.IsNullOrEmpty(_progress.Stage))
        {
            StageText.Text = "就绪";
            return;
        }

        var parts = new List<string> { _progress.Stage };
        if (_progress.TotalFiles > 0) parts.Add($"{_progress.DoneFiles}/{_progress.TotalFiles} 个文件");
        if (_progress.TotalBytes > 0)
            parts.Add($"{FormatBytes(_progress.DoneBytes)} / {FormatBytes(_progress.TotalBytes)}");
        if (_progress.SpeedBytesPerSec > 32 * 1024)
            parts.Add(FormatBytes((long)_progress.SpeedBytesPerSec) + "/s");
        var eta = _progress.Eta;
        if (eta is not null) parts.Add("剩余 " + FormatEta(eta.Value));

        StageText.Text = string.Join("   ·   ", parts);
    }

    // ---------------------------------------------------------------- 崩溃
    /// <summary>游戏异常退出：写桌面日志 + 弹窗。</summary>
    private async void ShowCrashAsync(int exitCode)
    {
        var moduleMissing = _logLines.Any(l =>
            (l.Contains("FindException", StringComparison.OrdinalIgnoreCase)
             && l.Contains("not found", StringComparison.OrdinalIgnoreCase))
            || l.Contains("boot layer", StringComparison.OrdinalIgnoreCase));

        var errorLines = _logLines
            .Where(l => l.Contains("Exception", StringComparison.OrdinalIgnoreCase)
                        || l.Contains("ERROR", StringComparison.Ordinal)
                        || l.Contains("Caused by", StringComparison.OrdinalIgnoreCase)
                        || l.Contains("FATAL", StringComparison.OrdinalIgnoreCase))
            .TakeLast(12)
            .ToList();

        var versionId = string.IsNullOrWhiteSpace(_runningVersion) ? (Current?.Id ?? "未知版本") : _runningVersion;
        var diagnosis = CrashReporter.Diagnose(_logLines);

        AppendLog("—— 游戏异常退出，正在整理崩溃报告 ——");
        AppendLog($"诊断：{diagnosis.Replace("\n", " ")}");

        var logPath = "";
        try
        {
            var report = CrashReporter.BuildReport(versionId, _cfg, exitCode, _logLines, _cfg.JavaPath);
            logPath = CrashReporter.WriteToDesktop(report, versionId);
            if (!string.IsNullOrWhiteSpace(logPath) && File.Exists(logPath))
            {
                _cfg.LastCrashLog = logPath;
                _cfg.Save();
                AppendLog($"崩溃日志已保存：{logPath}");
            }
        }
        catch (Exception ex)
        {
            AppendLog($"写崩溃日志失败：{ex.Message}");
        }

        if (moduleMissing)
        {
            SetFooter($"游戏异常退出（退出码 {exitCode}）：当前 Java 缺少模块",
                "这个 Java 是精简运行时，Forge 需要完整 JDK；到「Java」页换一个试试",
                Color.Parse("#E06C75"));
            Tabs.SelectedIndex = 2;
        }
        else
        {
            var first = errorLines.FirstOrDefault();
            SetFooter($"游戏异常退出（退出码 {exitCode}）",
                first is null ? "已在桌面生成错误日志" : "最后一条错误：" + Trim(first, 100),
                Color.Parse("#E06C75"));
        }

        if (_cfg.CrashOpenLog && !string.IsNullOrWhiteSpace(logPath) && File.Exists(logPath))
            CrashReporter.OpenFile(logPath);

        try
        {
            var win = new CrashWindow();
            win.Fill(
                moduleMissing ? "游戏崩溃：Java 缺少模块" : "游戏异常退出",
                $"{versionId}    ·    退出码 {exitCode}"
                    + (_runStartedAt == default
                        ? ""
                        : $"    ·    运行 {FormatDuration(DateTime.Now - _runStartedAt)}"),
                diagnosis,
                string.Join(Environment.NewLine, errorLines),
                logPath,
                _cfg.GameDir);
            await win.ShowDialog(this);
        }
        catch (Exception ex)
        {
            AppendLog($"弹出崩溃窗口失败：{ex.Message}");
        }
    }

    private static string FormatDuration(TimeSpan span)
    {
        if (span.TotalMinutes < 1) return $"{Math.Max(1, (int)span.TotalSeconds)} 秒";
        if (span.TotalHours < 1) return $"{(int)span.TotalMinutes} 分钟";
        return $"{(int)span.TotalHours} 小时 {span.Minutes} 分";
    }

    private void SetFooter(string text, string hint, Color? dot = null)
    {
        FooterText.Text = text;
        FooterHint.Text = hint;

        if (FooterDot is not null)
            FooterDot.Fill = new SolidColorBrush(dot ?? Color.Parse("#4CC38A"));
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:F0} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024.0:F1} MB",
        _ => $"{bytes / 1024.0 / 1024.0 / 1024.0:F2} GB",
    };

    private static string FormatEta(TimeSpan eta)
    {
        if (eta.TotalSeconds < 1) return "不到 1 秒";
        if (eta.TotalMinutes < 1) return $"{eta.TotalSeconds:F0} 秒";
        if (eta.TotalHours < 1) return $"{(int)eta.TotalMinutes} 分 {eta.Seconds} 秒";
        return $"{(int)eta.TotalHours} 小时 {eta.Minutes} 分";
    }

    private static bool PathEquals(string a, string b)
    {
        try
        {
            return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch
        {
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static string Trim(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";

    private static void OpenFolder(string path)
    {
        var psi = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("explorer.exe", $"\"{path}\"")
            : OperatingSystem.IsMacOS()
                ? new ProcessStartInfo("open", path)
                : new ProcessStartInfo("xdg-open", path);
        Process.Start(psi);
    }
}
