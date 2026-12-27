using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using MineGo.Services;

namespace MineGo.Views;

public partial class InstallWindow : Window
{
    private readonly AppConfig _cfg;
    private readonly ObservableCollection<string> _logLines = new();
    private readonly List<string> _pending = new();
    private readonly object _pendingGate = new();
    private readonly InstallProgress _progress = new();
    private readonly DispatcherTimer _timer;
    private readonly CancellationTokenSource _cts = new();

    private readonly HttpDownloader _downloader;
    private readonly Installer _installer;

    private List<ManifestVersion> _manifest = new();
    private string _fabricFor = "";
    private string _forgeFor = "";
    private bool _manifestLoaded;
    private bool _busy;

    public string InstalledVersionId { get; private set; } = "";

    public InstallWindow() : this(AppConfig.Load())
    {
    }

    public InstallWindow(AppConfig cfg)
    {
        InitializeComponent();

        _cfg = cfg;
        _downloader = new HttpDownloader(cfg.DownloadSource) { Log = AppendLog };
        _installer = new Installer(_downloader, _progress, AppendLog);
        LogList.ItemsSource = _logLines;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _timer.Tick += (_, _) =>
        {
            FlushPending();
            UpdateProgress();
        };
        _timer.Start();

        Loaded += async (_, _) =>
        {
            SourceText.Text = _downloader.RequestedSource switch
            {
                "bmclapi" => "下载源：BMCLAPI 镜像",
                "official" => "下载源：官方",
                _ => "下载源：自动测速",
            };
            AppendLog($"游戏目录：{_cfg.GameDir}");
            await LoadManifestAsync();
        };

        Closing += (_, e) =>
        {
            if (_busy) e.Cancel = true;
        };
    }

    // ---------------------------------------------------------------- 清单
    private async Task LoadManifestAsync()
    {
        if (_manifestLoaded) return;
        try
        {
            AppendLog("正在获取 Minecraft 版本清单…");
            _manifest = await _installer.GetManifestAsync(_cts.Token);
            _manifestLoaded = _manifest.Count > 0;

            var releases = new List<ManifestVersion>();
            foreach (var v in _manifest)
                if (v.Type == "release") releases.Add(v);

            McBox.ItemsSource = releases;
            if (releases.Count > 0) McBox.SelectedIndex = 0;
            AppendLog($"清单就绪：共 {_manifest.Count} 个版本（正式版 {releases.Count} 个）");
            TipText.Text = "首次安装原版约需下载 400–500 MB，国内网络建议使用镜像源。";
        }
        catch (Exception ex)
        {
            AppendLog($"获取版本清单失败：{ex.Message}");
            TipText.Text = "版本清单获取失败，请检查网络后点「刷新清单」重试。";
        }
    }

    private string CurrentMc() => (McBox.SelectedItem as ManifestVersion)?.Id ?? "";

    private async void OnRefreshManifestClick(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _manifestLoaded = false;
        _fabricFor = "";
        _forgeFor = "";
        await LoadManifestAsync();
    }

    private async void OnMcChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_manifestLoaded) return;
        UpdateExistingHint();
        await EnsureLoaderListAsync();
    }

    private void UpdateExistingHint()
    {
        var mc = CurrentMc();
        if (string.IsNullOrEmpty(mc) || TipText is null) return;

        var installed = Installer.InstalledVersions(_cfg.GameDir);
        var sameMc = installed.Where(v => v.BaseVersion == mc).ToList();
        TipText.Text = sameMc.Count > 0
            ? $"本机已有基于 {mc} 的 {sameMc.Count} 个版本（{string.Join("、", sameMc.Take(3).Select(v => v.Id))}），重复安装只会补全缺失文件。"
            : "首次安装原版约需下载 400–500 MB，国内网络建议使用镜像源。";
    }

    private async void OnLoaderChanged(object? sender, RoutedEventArgs e)
    {
        if (FabricPanel is null || ForgePanel is null) return;

        FabricPanel.IsVisible = FabricRadio.IsChecked == true;
        ForgePanel.IsVisible = ForgeRadio.IsChecked == true;

        OptionHint.Text = ForgeRadio.IsChecked == true
            ? "Forge 安装会用官方安装器执行一次安装流程，需要本机有 Java 8 及以上，耗时可能几分钟。"
            : FabricRadio.IsChecked == true
                ? "Fabric 是轻量加载器，安装快，适合绝大多数模组。"
                : "原版：只安装官方客户端，不加任何加载器。";

        await EnsureLoaderListAsync();
    }

    private async Task EnsureLoaderListAsync()
    {
        var mc = CurrentMc();
        if (string.IsNullOrEmpty(mc)) return;

        if (FabricRadio.IsChecked == true && _fabricFor != mc)
        {
            FabricBox.ItemsSource = null;
            AppendLog($"获取 Fabric Loader 列表（MC {mc}）…");
            try
            {
                var loaders = await _installer.GetFabricLoadersAsync(mc, _cts.Token);
                FabricBox.ItemsSource = loaders;
                if (loaders.Count > 0) FabricBox.SelectedIndex = 0;
                _fabricFor = mc;
                AppendLog($"Fabric：{loaders.Count} 个 Loader 可选");
            }
            catch (Exception ex)
            {
                AppendLog($"获取 Fabric 列表失败：{ex.Message}");
            }
        }

        if (ForgeRadio.IsChecked == true && _forgeFor != mc)
        {
            ForgeBox.ItemsSource = null;
            AppendLog($"获取 Forge 版本列表（MC {mc}）…");
            try
            {
                var builds = await _installer.GetForgeBuildsAsync(mc, _cts.Token);
                ForgeBox.ItemsSource = builds;
                if (builds.Count > 0) ForgeBox.SelectedIndex = 0;
                _forgeFor = mc;
                AppendLog(builds.Count == 0
                    ? "没有找到该版本的 Forge 构建，可以换一个 MC 版本试试"
                    : $"Forge：{builds.Count} 个版本可选");
            }
            catch (Exception ex)
            {
                AppendLog($"获取 Forge 列表失败：{ex.Message}");
            }
        }
    }

    // ---------------------------------------------------------------- 安装
    private async void OnInstallClick(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;

        var mc = CurrentMc();
        if (string.IsNullOrEmpty(mc))
        {
            AppendLog("请先选择 Minecraft 版本（清单可能还在加载）");
            return;
        }

        var mode = ForgeRadio.IsChecked == true ? "forge"
            : FabricRadio.IsChecked == true ? "fabric"
            : "vanilla";

        var loaderVersion = "";
        if (mode == "fabric")
        {
            loaderVersion = (FabricBox.SelectedItem as FabricLoaderInfo)?.Version ?? "";
            if (string.IsNullOrEmpty(loaderVersion))
            {
                AppendLog("Fabric Loader 列表还没加载好，请稍等或点「刷新清单」");
                return;
            }
        }
        else if (mode == "forge")
        {
            loaderVersion = (ForgeBox.SelectedItem as ForgeBuild)?.Version ?? "";
            if (string.IsNullOrEmpty(loaderVersion))
            {
                AppendLog("Forge 版本列表还没加载好，请稍等");
                return;
            }
        }

        string? javaPath = null;
        if (mode == "forge")
        {
            var runtimes = await Task.Run(JavaFinder.Find);
            var picked = JavaFinder.Pick(runtimes, 8);
            if (picked is null)
            {
                AppendLog("安装 Forge 需要本机有 Java（8 及以上），但没检测到可用 Java");
                return;
            }

            javaPath = picked.Path;
            AppendLog($"Forge 安装器使用 Java {picked.Major}：{javaPath}");
        }

        var expectedId = mode switch
        {
            "fabric" => $"fabric-loader-{loaderVersion}-{mc}",
            "forge" => $"{mc}-{loaderVersion}",
            _ => mc,
        };
        if (Directory.Exists(Path.Combine(_cfg.GameDir, "versions", expectedId)))
            AppendLog($"目标版本 {expectedId} 已存在，本次只会补全缺失文件");

        _busy = true;
        InstallButton.IsEnabled = false;
        CloseButton.IsEnabled = false;
        InstallButton.Content = "安装中…";
        StageText.Text = "开始安装…";

        try
        {
            _progress.Reset("准备安装", 0, 0);
            string id;
            if (mode == "fabric")
            {
                id = await _installer.InstallFabricAsync(_cfg.GameDir, mc, loaderVersion, _manifest, _cts.Token);
            }
            else if (mode == "forge")
            {
                id = await _installer.InstallForgeAsync(_cfg.GameDir, mc, loaderVersion, javaPath!, _manifest,
                    _cts.Token);
            }
            else
            {
                await _installer.InstallVanillaAsync(_cfg.GameDir, Installer.FindEntry(_manifest, mc), _cts.Token);
                id = mc;
            }

            InstalledVersionId = id;
            AppendLog($"安装完成：{id}");
            StageText.Text = "安装完成";
            TipText.Text = $"版本 {id} 已就绪，关闭本窗口即可在版本列表中启动它。";
            CloseButton.Content = "关闭";
        }
        catch (OperationCanceledException)
        {
            AppendLog("安装已取消");
        }
        catch (Exception ex)
        {
            AppendLog($"安装失败：{ex.Message}");
            StageText.Text = "安装失败";
        }
        finally
        {
            _busy = false;
            InstallButton.IsEnabled = true;
            InstallButton.Content = "开始安装";
            CloseButton.IsEnabled = true;
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            AppendLog("安装还在进行，完成后即可关闭");
            return;
        }

        _cts.Cancel();
        Close();
    }

    // ---------------------------------------------------------------- 日志与进度
    private void AppendLog(string line)
    {
        if (Dispatcher.UIThread.CheckAccess()) AddLogCore(line);
        else Dispatcher.UIThread.Post(() => AddLogCore(line));
    }

    private void AddLogCore(string line)
    {
        _logLines.Add($"[{DateTime.Now:HH:mm:ss}] {line}");
        while (_logLines.Count > 800) _logLines.RemoveAt(0);
        LogScroll.Offset = new Vector(0, LogScroll.Extent.Height);
    }

    private void FlushPending()
    {
        string[] batch;
        lock (_pendingGate)
        {
            if (_pending.Count == 0) return;
            var take = Math.Min(150, _pending.Count);
            batch = _pending.GetRange(0, take).ToArray();
            _pending.RemoveRange(0, take);
        }

        foreach (var line in batch) AddLogCore(line);
    }

    private void UpdateProgress()
    {
        _progress.Sample();
        Bar.Value = Math.Clamp(_progress.Ratio, 0, 1);
        if (string.IsNullOrEmpty(_progress.Stage)) return;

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

    private static string FormatEta(TimeSpan eta)
    {
        if (eta.TotalSeconds < 1) return "不到 1 秒";
        if (eta.TotalMinutes < 1) return $"{eta.TotalSeconds:F0} 秒";
        if (eta.TotalHours < 1) return $"{(int)eta.TotalMinutes} 分 {eta.Seconds} 秒";
        return $"{(int)eta.TotalHours} 小时 {eta.Minutes} 分";
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:F0} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024.0:F1} MB",
        _ => $"{bytes / 1024.0 / 1024.0 / 1024.0:F2} GB",
    };
}
