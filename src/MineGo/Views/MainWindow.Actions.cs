using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using MineGo.Services;

namespace MineGo.Views;

/// <summary>各页面的交互逻辑（与 MainWindow.axaml.cs 共享字段）。</summary>
public partial class MainWindow
{
    // ================================================================ 启动页
    private void OnSearchChanged(object? sender, TextChangedEventArgs e) => ApplyFilters();

    private void OnVersionSearchChanged(object? sender, TextChangedEventArgs e) => ApplyFilters();

    private void OnLaunchVersionSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncing) return;
        if (LaunchVersionList?.SelectedItem is InstalledVersion v)
        {
            _selectedId = v.Id;
            _syncing = true;
            try
            {
                SetSelected(VersionListBox!, v.Id);
            }
            finally
            {
                _syncing = false;
            }

            UpdateSummary();
        }
    }

    private void OnVersionSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncing) return;
        if (VersionListBox?.SelectedItem is InstalledVersion v)
        {
            _selectedId = v.Id;
            _syncing = true;
            try
            {
                SetSelected(LaunchVersionList!, v.Id);
            }
            finally
            {
                _syncing = false;
            }

            UpdateSummary();
        }
    }

    private void OnLaunchVersionDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (!_game.IsRunning && !_busy) OnLaunchClick(sender, new RoutedEventArgs());
    }

    private void OnVersionDoubleTapped(object? sender, TappedEventArgs e)
    {
        Tabs.SelectedIndex = 0;
        OnLaunchClick(sender, new RoutedEventArgs());
    }

    private void OnGoVersions(object? sender, RoutedEventArgs e) => Tabs.SelectedIndex = 1;

    private void OnGoSettings(object? sender, RoutedEventArgs e) => Tabs.SelectedIndex = 3;

    private async void OnRefreshClick(object? sender, RoutedEventArgs e)
    {
        SaveConfigFromUi(quiet: true);
        RefreshVersions();
        await RefreshJavaUiAsync(autoSelect: false);
        AppendLog("已刷新版本与 Java 列表");
    }

    private void OnRecommendMemoryClick(object? sender, RoutedEventArgs e)
    {
        var mods = Current?.ModCount ?? 0;
        var memory = mods >= 10 ? 6144 : 4096;
        MemoryBox!.Value = memory;
        AppendLog($"按当前版本（{mods} 个 mod）推荐内存 {memory} MB");
        UpdateSummary();
    }

    private async void OnInstallClick(object? sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            AppendLog("正在执行其他任务，请稍候");
            return;
        }

        SaveConfigFromUi(quiet: true);
        var win = new InstallWindow(_cfg);
        await win.ShowDialog(this);
        RefreshVersions(win.InstalledVersionId);
        if (!string.IsNullOrEmpty(win.InstalledVersionId))
        {
            AppendLog($"新版本已就绪：{win.InstalledVersionId}");
            SetFooter($"已安装 {win.InstalledVersionId}", "可以在「启动」页启动它");
        }
    }

    // ================================================================ 启动
    private async void OnLaunchClick(object? sender, RoutedEventArgs e)
    {
        if (_game.IsRunning)
        {
            SetFooter("正在结束游戏进程…", "");
            _game.Kill();
            return;
        }

        if (_busy) return;
        if (Current is not InstalledVersion selected)
        {
            AppendLog("请先选择一个版本");
            return;
        }

        SaveConfigFromUi(quiet: true);

        JavaRuntime? java;
        try
        {
            java = await Task.Run(() => ResolveJava(selected));
        }
        catch (Exception ex)
        {
            AppendLog($"检测 Java 失败：{ex.Message}");
            return;
        }

        if (java is null)
        {
            AppendLog("找不到可用的 Java。请到「Java」页全盘扫描或手动指定。");
            SetFooter("缺少 Java 运行环境", "到「Java」页扫描或手动指定 java.exe", Avalonia.Media.Color.Parse("#E06C75"));
            Tabs.SelectedIndex = 2;
            return;
        }

        try
        {
            _busy = true;
            LaunchButton.IsEnabled = false;
            LaunchButton.Content = "检查文件…";
            SetFooter($"正在检查 {selected.Id} 的文件完整性…", "");
            AppendLog($"—— 准备启动 {selected.Id} ——");

            var health = await Task.Run(() => _installer.Verify(_cfg.GameDir, selected.Id));
            _healthCache[selected.Id] = health;
            UpdateSummary();

            if (health.Complete)
            {
                AppendLog("版本文件完整");
            }
            else
            {
                AppendLog($"检测到 {health.MissingFiles} 个文件缺失，共约 {FormatBytes(health.MissingBytes)}");
                foreach (var sample in health.Samples) AppendLog("  缺失：" + sample);

                var ok = await ConfirmWindow.AskAsync(this, "版本文件不完整",
                    $"版本 {selected.Id} 缺少 {health.MissingFiles} 个文件（约 {FormatBytes(health.MissingBytes)}）。\n" +
                    "例如：" + string.Join("、", health.Samples.Take(3)) + "\n\n" +
                    "是否从当前下载源自动补齐后再启动？",
                    "补齐并启动", "取消");
                if (!ok)
                {
                    SetFooter("已取消启动（文件不完整）", "可在「版本」页点「补齐缺失文件」", Avalonia.Media.Color.Parse("#E0A458"));
                    return;
                }

                LaunchButton.Content = "补齐文件…";
                await _installer.RepairAsync(_cfg.GameDir, selected.Id);
                var after = await Task.Run(() => _installer.Verify(_cfg.GameDir, selected.Id));
                _healthCache[selected.Id] = after;
                UpdateSummary();
                AppendLog(after.Complete ? "缺失文件已补齐" : $"仍有 {after.MissingFiles} 个文件缺失，先尝试启动");
            }

            LaunchButton.Content = "准备中…";
            SetFooter($"正在准备 {selected.Id}…", "");
            _progress.Reset("准备启动", 0, 0);

            var plan = await Task.Run(() =>
                LaunchBuilder.Build(_cfg.GameDir, selected.Id, _cfg, java.Path, _installer, AppendLog));

            AppendLog($"Java：{plan.JavaPath}");
            AppendLog($"命令：{LaunchBuilder.ToCommandLine(plan)}");

            _runningVersion = selected.Id;
            _runStartedAt = DateTime.Now;
            _game.Start(plan);
            _cfg.LastVersion = selected.Id;
            _cfg.Save();

            _progress.Reset("游戏运行中", 0, 0);
            LaunchButton.Content = "■   结束游戏";
            SetFooter($"{selected.Id} 运行中（{_cfg.Username}）", $"内存 {_cfg.MemoryMb} MB · Java {java.Major}");
        }
        catch (Exception ex)
        {
            AppendLog($"启动失败：{ex.Message}");
            SetFooter("启动失败，详见日志", "", Avalonia.Media.Color.Parse("#E06C75"));
            LaunchButton.Content = "▶   启动游戏";
        }
        finally
        {
            _busy = false;
            LaunchButton.IsEnabled = true;
            if (!_game.IsRunning) LaunchButton.Content = "▶   启动游戏";
        }
    }

    private JavaRuntime? ResolveJava(InstalledVersion version)
    {
        var required = version.RequiredJava;
        var current = JavaCombo?.SelectedItem as JavaItem;

        // 当前 Java 够用且是完整运行时：直接用
        if (current is not null && File.Exists(current.Path) && current.Runtime.Complete
            && (current.Major <= 0 || current.Major >= required))
            return current.Runtime;

        // 否则在已知列表里换一个完整的
        var candidates = _javaItems.Count > 0
            ? _javaItems.Select(i => i.Runtime).ToList()
            : JavaFinder.Find();
        var picked = JavaFinder.Pick(candidates, required);

        if (current is not null && File.Exists(current.Path) && !current.Runtime.Complete)
        {
            AppendLog($"注意：当前 Java 是精简运行时（缺少 jdk.unsupported），Forge 会启动失败。");
            if (picked is not null && picked.Complete)
                AppendLog($"      已临时改用 {picked.Path}（Java {picked.Major}）。");
        }

        if (picked is not null) return picked;
        if (current is not null && File.Exists(current.Path)) return current.Runtime;

        if (picked is null) return null;
        if (picked.Major > 0 && picked.Major < required)
            AppendLog($"提示：本机 Java {picked.Major} 低于该版本建议的 {required}");
        return picked;
    }

    // ================================================================ 版本页
    private void OnOpenVersionDirClick(object? sender, RoutedEventArgs e) => OpenVersionFolder("", "版本目录");

    private void OnOpenModsClick(object? sender, RoutedEventArgs e) => OpenVersionFolder("mods", "mods 目录");

    private void OnDetailOpenMods(object? sender, RoutedEventArgs e) => OpenVersionFolder("mods", "mods 目录");

    private void OpenVersionFolder(string sub, string label)
    {
        if (Current is not InstalledVersion v)
        {
            AppendLog("请先在列表里选择一个版本");
            return;
        }

        try
        {
            var dir = Path.Combine(_cfg.GameDir, "versions", v.Id);
            if (!string.IsNullOrEmpty(sub)) dir = Path.Combine(dir, sub);
            Directory.CreateDirectory(dir);
            OpenFolder(dir);
            AppendLog($"已打开 {v.Id} 的{label}：{dir}");
        }
        catch (Exception ex)
        {
            AppendLog($"打开目录失败：{ex.Message}");
        }
    }

    private void OnCopyCommandClick(object? sender, RoutedEventArgs e)
    {
        if (Current is not InstalledVersion v)
        {
            AppendLog("请先在列表里选择一个版本");
            return;
        }

        try
        {
            var javaPath = _java?.Path ?? (string.IsNullOrWhiteSpace(_cfg.JavaPath) ? "java" : _cfg.JavaPath);
            var plan = LaunchBuilder.Build(_cfg.GameDir, v.Id, _cfg, javaPath, _installer, _ => { });
            var text = LaunchBuilder.ToCommandLine(plan);
            _ = Clipboard?.SetTextAsync(text);
            AppendLog("启动命令已复制到剪贴板");
            SetFooter("启动命令已复制", "可粘到终端里手动运行");
        }
        catch (Exception ex)
        {
            AppendLog($"生成启动命令失败：{ex.Message}");
        }
    }

    private async void OnVerifyClick(object? sender, RoutedEventArgs e)
    {
        if (Current is not InstalledVersion v)
        {
            AppendLog("请先在列表里选择一个版本");
            return;
        }

        try
        {
            SetFooter($"正在检查 {v.Id}…", "");
            var health = await Task.Run(() => _installer.Verify(_cfg.GameDir, v.Id));
            _healthCache[v.Id] = health;
            UpdateSummary();

            if (health.Complete)
            {
                AppendLog($"{v.Id} 文件完整");
                SetFooter($"{v.Id} 文件完整", "");
            }
            else
            {
                AppendLog($"{v.Id} 缺少 {health.MissingFiles} 个文件（约 {FormatBytes(health.MissingBytes)}）");
                foreach (var sample in health.Samples) AppendLog("  缺失：" + sample);
                SetFooter($"{v.Id} 缺少 {health.MissingFiles} 个文件",
                    $"约 {FormatBytes(health.MissingBytes)}，可点「补齐缺失文件」");
            }
        }
        catch (Exception ex)
        {
            AppendLog($"检查失败：{ex.Message}");
        }
    }

    private async void OnRepairClick(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (Current is not InstalledVersion v)
        {
            AppendLog("请先在列表里选择一个版本");
            return;
        }

        try
        {
            var health = _healthCache.GetValueOrDefault(v.Id)
                         ?? await Task.Run(() => _installer.Verify(_cfg.GameDir, v.Id));
            _healthCache[v.Id] = health;

            if (health.Complete)
            {
                AppendLog($"{v.Id} 文件已经完整，不需要补齐");
                SetFooter($"{v.Id} 文件完整", "");
                return;
            }

            var ok = await ConfirmWindow.AskAsync(this, "补齐缺失文件",
                $"{v.Id} 缺少 {health.MissingFiles} 个文件（约 {FormatBytes(health.MissingBytes)}）。\n" +
                "只会下载缺失的部分，已有的文件不会重下。继续吗？",
                "开始补齐", "取消");
            if (!ok) return;

            _busy = true;
            SetFooter($"正在补齐 {v.Id}…", "");
            await _installer.RepairAsync(_cfg.GameDir, v.Id);
            var after = await Task.Run(() => _installer.Verify(_cfg.GameDir, v.Id));
            _healthCache[v.Id] = after;
            UpdateSummary();
            AppendLog(after.Complete ? $"{v.Id} 已补齐" : $"{v.Id} 仍有 {after.MissingFiles} 个文件缺失");
            SetFooter(after.Complete ? $"{v.Id} 已补齐" : $"{v.Id} 仍缺 {after.MissingFiles} 个文件", "");
        }
        catch (Exception ex)
        {
            AppendLog($"补齐失败：{ex.Message}");
        }
        finally
        {
            _busy = false;
        }
    }

    private async void OnDeleteVersionClick(object? sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            AppendLog("正在执行其他任务，稍后再试");
            return;
        }

        if (Current is not InstalledVersion v)
        {
            AppendLog("请先在列表里选择一个版本");
            return;
        }

        if (_game.IsRunning)
        {
            AppendLog("游戏正在运行，无法删除版本");
            return;
        }

        var dir = Path.Combine(_cfg.GameDir, "versions", v.Id);
        var ok = await ConfirmWindow.AskAsync(this, $"删除版本 {v.Id}",
            $"将删除 versions\\{v.Id} 整个目录，包括这个版本自己的 mods、配置和存档副本。\n" +
            "游戏目录其它位置（saves、libraries、assets）不受影响。\n\n确定删除吗？",
            "删除", "取消", danger: true);
        if (!ok) return;

        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            AppendLog($"已删除版本 {v.Id}");
            _healthCache.Remove(v.Id);
            _sizeCache.Remove(v.Id);
            _selectedId = null;
            RefreshVersions();
        }
        catch (Exception ex)
        {
            AppendLog($"删除失败：{ex.Message}（文件可能被占用）");
        }
    }

    private void OnOpenSavesDir(object? sender, RoutedEventArgs e)
    {
        try
        {
            var dir = Path.Combine(_cfg.GameDir, "saves");
            Directory.CreateDirectory(dir);
            OpenFolder(dir);
            AppendLog($"已打开存档目录：{dir}");
        }
        catch (Exception ex)
        {
            AppendLog($"打开存档目录失败：{ex.Message}");
        }
    }

    private void OnOpenAppDir(object? sender, RoutedEventArgs e)
    {
        try
        {
            OpenFolder(AppConfig.AppDir);
        }
        catch (Exception ex)
        {
            AppendLog($"打开程序目录失败：{ex.Message}");
        }
    }

    // ================================================================ Java 页
    private async Task RefreshJavaUiAsync(bool autoSelect)
    {
        if (_javaItems.Count == 0) JavaStatusLabel.Text = "正在检测 Java…";
        var quick = await Task.Run(JavaFinder.Find);

        var merged = new List<(JavaRuntime Runtime, string Source)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(JavaRuntime runtime, string source)
        {
            var key = JavaFinder.Identity(runtime.Path);
            if (!seen.Add(key)) return;
            merged.Add((runtime, source));
        }

        foreach (var java in quick) Add(java, "快速检测");
        foreach (var cached in _cfg.JavaCandidates ?? new List<JavaRuntime>())
        {
            try
            {
                if (File.Exists(cached.Path)) Add(cached, "已记录");
            }
            catch
            {
                // 忽略坏路径
            }
        }

        var ordered = merged.OrderByDescending(m => m.Runtime.Major).ToList();
        var incomplete = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var probe = ordered.Take(8).ToList();
        await Task.Run(() => Parallel.ForEach(probe, item =>
        {
            var runtime = item.Runtime;
            if (runtime.Major > 0 && runtime.Major < 9) return;
            if (JavaFinder.HasModule(runtime.Path)) return;
            lock (incomplete) incomplete.Add(JavaFinder.Identity(runtime.Path));
        }));

        _javaItems.Clear();
        foreach (var (runtime, source) in ordered)
        {
            var complete = !incomplete.Contains(JavaFinder.Identity(runtime.Path));
            _javaItems.Add(new JavaItem(runtime with { Complete = complete }, source));
        }

        JavaListBox!.ItemsSource = _javaItems;
        JavaCombo!.ItemsSource = _javaItems;
        JavaListCount.Text = $"共 {_javaItems.Count} 个";

        var required = Current?.RequiredJava ?? 17;

        // 先按配置里记住的路径找，再退到自动挑选
        JavaItem? pickItem = null;
        if (!string.IsNullOrWhiteSpace(_cfg.JavaPath))
            pickItem = _javaItems.FirstOrDefault(j => PathEquals(j.Path, _cfg.JavaPath));
        if (pickItem is null && autoSelect)
            pickItem = _javaItems.FirstOrDefault(j => PathEquals(j.Path, JavaFinder.Pick(_javaItems.Select(j => j.Runtime), required)?.Path ?? ""));
        pickItem ??= _javaItems.FirstOrDefault(j => j.Major >= required) ?? _javaItems.FirstOrDefault();

        ApplyJavaPick(pickItem);

        var majors = string.Join("、", _javaItems.Select(j => j.MajorLabel).Distinct());
        JavaStatusLabel.Text = _javaItems.Count == 0
            ? "没有找到任何 Java。点「全盘扫描」或「浏览…」手动指定；1.18 以上需要 Java 17，1.20.5 以上需要 Java 21。"
            : $"共 {_javaItems.Count} 个（{majors}）。" +
              (Current is null
                  ? $"还没有选择版本，默认按 Java {required} 判断。"
                  : $"当前版本 {Current.Id} 建议 Java {required}。" +
                    (pickItem is not null && pickItem.Major >= required ? "已满足要求。" : "可能偏低，建议换个更高的版本。"));

        JavaHintLabel.Text = _javaItems.Count == 0
            ? "没有任何可用的 Java，可以先到 adoptium.net 安装一个。"
            : "双击列表里的任意一项，即可切换为当前 Java。";

        UpdateSummary();
    }

    private void ApplyJavaPick(JavaItem? item)
    {
        if (item is null) return;
        _java = item.Runtime;
        JavaCombo.SelectedItem = item;
        _cfg.JavaPath = item.Path;
    }

    private void OnJavaComboChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (JavaCombo.SelectedItem is not JavaItem item) return;
        _java = item.Runtime;
        _cfg.JavaPath = item.Path;
        _cfg.Save();
        UpdateSummary();
    }

    private void OnJavaListDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (JavaListBox?.SelectedItem is not JavaItem item) return;
        ApplyJavaPick(item);
        AppendLog($"已切换 Java {item.Major}：{item.Path}");
        SetFooter($"当前 Java {item.Major}", item.Path);
        UpdateSummary();
        JavaStatusLabel.Text = $"已切换为 {item.MajorLabel}（{item.Path}）";
    }

    private async void OnDetectJavaClick(object? sender, RoutedEventArgs e)
    {
        SetFooter("正在快速检测 Java…", "");
        await RefreshJavaUiAsync(autoSelect: true);
        AppendLog($"快速检测完成：{_javaItems.Count} 个 Java");
        SetFooter($"快速检测完成：找到 {_javaItems.Count} 个 Java", "");
    }

    private async void OnDeepScanClick(object? sender, RoutedEventArgs e)
    {
        if (_scanCts is not null)
        {
            _scanCts.Cancel();
            return;
        }

        var cts = new CancellationTokenSource();
        _scanCts = cts;
        DeepScanButton!.Content = "停止扫描";
        JavaStatusLabel.Text = "全盘扫描中…";
        JavaHintLabel.Text = "正在遍历所有磁盘寻找 java.exe，通常 1–3 分钟，可随时点「停止扫描」。";
        AppendLog("开始全盘扫描 Java…");

        var lastReport = DateTime.MinValue;
        var progress = new Progress<JavaFinder.ScanProgress>(p =>
        {
            var now = DateTime.UtcNow;
            if ((now - lastReport).TotalMilliseconds < 350) return;
            lastReport = now;
            JavaStatusLabel.Text = $"已扫描 {p.Directories:N0} 个目录 · 找到 {p.Found} 个 java.exe";
        });

        try
        {
            var found = await JavaFinder.DeepScanAsync(progress, cts.Token);

            if (found.Count == 0)
            {
                JavaStatusLabel.Text = "全盘扫描结束：没有找到可用的 Java。请到 adoptium.net 安装后再点「快速检测」。";
                AppendLog("全盘扫描完成：未发现 Java");
                return;
            }

            AppendLog($"全盘扫描完成：找到 {found.Count} 个 Java");
            foreach (var runtime in found.Take(20)) AppendLog($"  Java {runtime.Major}   {runtime.Path}");

            foreach (var runtime in found)
            {
                if (_javaItems.Any(j => PathEquals(j.Path, runtime.Path))) continue;
                _javaItems.Add(new JavaItem(runtime, "全盘扫描"));
            }

            var ordered = _javaItems.OrderByDescending(j => j.Major).ToList();
            _javaItems.Clear();
            foreach (var item in ordered) _javaItems.Add(item);

            JavaListCount.Text = $"共 {_javaItems.Count} 个";

            var required = Current?.RequiredJava ?? 17;
            var best = JavaFinder.Pick(_javaItems.Select(j => j.Runtime), required);
            var pickItem = _javaItems.FirstOrDefault(j => PathEquals(j.Path, best?.Path ?? ""));
            ApplyJavaPick(pickItem);

            var majors = string.Join("、", _javaItems.Select(j => j.MajorLabel).Distinct());
            JavaStatusLabel.Text = $"全盘扫描完成：找到 {found.Count} 个 Java（{majors}）"
                                   + (pickItem is not null ? $"，已自动选用 Java {pickItem.Major}。" : "。");
            JavaHintLabel.Text = pickItem is null
                ? "可在下拉框里手动选一个。"
                : $"已选用 {pickItem.Path}；双击列表其它项可以切换。";

            AppendLog(pickItem is null ? "没有可自动选用的 Java" : $"已选用 Java {pickItem.Major}：{pickItem.Path}");
            UpdateSummary();
        }
        catch (OperationCanceledException)
        {
            JavaStatusLabel.Text = "全盘扫描已停止。";
            AppendLog("全盘扫描已停止");
        }
        catch (Exception ex)
        {
            JavaStatusLabel.Text = $"全盘扫描失败：{ex.Message}";
            AppendLog($"全盘扫描失败：{ex.Message}");
        }
        finally
        {
            _scanCts = null;
            cts.Dispose();
            DeepScanButton.Content = "全盘扫描";
        }
    }

    private async void OnBrowseJavaClick(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择 java.exe",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Java 可执行文件") { Patterns = new[] { "java.exe", "javaw.exe", "java" } },
            },
        });
        if (files.Count == 0) return;

        var path = files[0].TryGetLocalPath();
        if (string.IsNullOrEmpty(path)) return;

        var major = JavaFinder.DetectMajor(path) ?? 0;
        var item = _javaItems.FirstOrDefault(j => PathEquals(j.Path, path));
        if (item is null)
        {
            item = new JavaItem(new JavaRuntime(path, major), "手动指定");
            _javaItems.Insert(0, item);
            JavaListCount.Text = $"共 {_javaItems.Count} 个";
        }

        ApplyJavaPick(item);
        _cfg.Save();
        JavaStatusLabel.Text = $"已手动指定 Java {major}：{path}";
        AppendLog($"已指定 Java：{path}");
        SetFooter($"当前 Java {major}", path);
        UpdateSummary();
    }

    // ================================================================ 设置页
    private async void OnBrowseGameDirClick(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择 .minecraft 目录",
            AllowMultiple = false,
        });
        if (folders.Count == 0) return;

        var path = folders[0].TryGetLocalPath();
        if (string.IsNullOrEmpty(path)) return;

        GameDirBox!.Text = path;
        _cfg.GameDir = path;
        _cfg.GameDirAuto = false;
        _cfg.GameDirNote = "手动指定";
        _cfg.Save();
        GameDirNote.Text = "手动指定";
        AppendLog($"游戏目录已切换：{path}");
        RefreshVersions();
        UpdateSummary();
    }

    private async void OnAutoFindDirClick(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;

        try
        {
            _busy = true;
            SetFooter("正在全盘查找 .minecraft…", "");
            var status = new Progress<string>(text => GameDirNote!.Text = text);

            var dirs = await MinecraftFinder.FindAllAsync(status);

            if (dirs.Count == 0)
            {
                var fallback = AppConfig.DefaultGameDir();
                Directory.CreateDirectory(fallback);
                _cfg.GameDir = fallback;
                _cfg.GameDirAuto = true;
                _cfg.GameDirNote = $"没有找到已有的 .minecraft，使用默认位置 {fallback}";
                GameDirBox.Text = fallback;
                GameDirNote.Text = _cfg.GameDirNote;
                AppendLog("没有找到已有的 .minecraft，使用默认位置");
            }
            else
            {
                var best = dirs[0];
                _cfg.GameDir = best.Path;
                _cfg.GameDirAuto = true;
                _cfg.GameDirNote = $"自动定位到 {best.Path}（{best.Detail}）";
                GameDirBox.Text = best.Path;
                GameDirNote.Text = _cfg.GameDirNote;
                AppendLog($"找到 {dirs.Count} 个 .minecraft：");
                foreach (var dir in dirs.Take(10)) AppendLog($"  {dir.Path}（{dir.Detail}）");
                AppendLog($"已选用版本最多的那个：{best.Path}");
            }

            _cfg.Save();
            RefreshVersions();
            UpdateSummary();
            SetFooter(_cfg.GameDirNote, dirs.Count > 1 ? $"另外还找到 {dirs.Count - 1} 个，如需切换请手动浏览" : "");
        }
        catch (Exception ex)
        {
            AppendLog($"查找 .minecraft 失败：{ex.Message}");
        }
        finally
        {
            _busy = false;
        }
    }

    private void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        SaveConfigFromUi();
        RefreshVersions();
        AppendLog("设置已保存");
        SetFooter("设置已保存", "");
    }

    private async void OnResetClick(object? sender, RoutedEventArgs e)
    {
        var ok = await ConfirmWindow.AskAsync(this, "恢复默认设置",
            "会重置本地配置（玩家名、内存、分辨率、下载源、JVM 参数、窗口尺寸），但不会删除已安装的游戏版本和存档。继续吗？",
            "恢复默认", "取消", danger: true);
        if (!ok) return;

        _cfg.Username = "Steve";
        _cfg.MemoryMb = 2048;
        _cfg.Width = 854;
        _cfg.Height = 480;
        _cfg.CustomResolution = false;
        _cfg.DownloadSource = "auto";
        _cfg.ExtraJvm = "";
        _cfg.AccentName = "green";
        _cfg.CardShadow = true;
        _cfg.CrashOpenLog = true;
        _cfg.Save();
        ApplyConfigToUi();
        AppendLog("已恢复默认设置");
    }

    // ================================================================ 日志
    private void OnClearLogClick(object? sender, RoutedEventArgs e)
    {
        _logLines.Clear();
        AppendLog("日志已清空");
    }

    private async void OnCopyLogClick(object? sender, RoutedEventArgs e)
    {
        if (_logLines.Count == 0)
        {
            SetFooter("日志为空，没有可复制的内容", "");
            return;
        }

        try
        {
            await Clipboard!.SetTextAsync(string.Join(Environment.NewLine, _logLines));
            SetFooter($"已复制 {_logLines.Count} 行日志到剪贴板", "");
        }
        catch (Exception ex)
        {
            AppendLog($"复制日志失败：{ex.Message}");
        }
    }

    private async void OnSaveLogClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "保存日志",
                SuggestedFileName = $"MLC-{DateTime.Now:yyyyMMdd-HHmmss}.log",
                DefaultExtension = "log",
                FileTypeChoices = new[]
                {
                    new FilePickerFileType("日志文件") { Patterns = new[] { "*.log", "*.txt" } },
                },
            });
            if (file is null) return;

            await using var stream = await file.OpenWriteAsync();
            await using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            foreach (var line in _logLines) await writer.WriteLineAsync(line).ConfigureAwait(false);

            SetFooter("日志已保存", file.Name);
            AppendLog($"日志已保存到 {file.Name}");
        }
        catch (Exception ex)
        {
            AppendLog($"保存日志失败：{ex.Message}");
        }
    }
    // ================================================================ 导航与个性化
    private void OnTabChanged(object? sender, SelectionChangedEventArgs e)
    {
        // 设置页是延迟呈现的，切过去时再刷新色块选中态
        if (_cfg is null) return;
        if (Tabs.SelectedIndex == 3)
        {
            Dispatcher.UIThread.Post(() => RefreshAccentSwatches(_cfg.AccentName),
                DispatcherPriority.Loaded);
        }
    }

    private void OnGoLogs(object? sender, RoutedEventArgs e)
    {
        Tabs.SelectedIndex = 3;
        try
        {
            LogScroll?.ScrollToEnd();
        }
        catch
        {
            // 滚动失败不影响跳转
        }
    }

    private void OnAccentClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string name }) return;
        _cfg.AccentName = name;
        ApplyAccent(name);
        RefreshAccentSwatches(name);
        _cfg.Save();
    }

    /// <summary>按名字切换强调色：直接改资源里的画刷实例，界面会立即刷新。</summary>
    private void ApplyAccent(string name)
    {
        var (accent, dark, light) = name switch
        {
            "blue" => (Color.Parse("#4C9BE8"), Color.Parse("#3C85CC"), Color.Parse("#79B7F0")),
            "purple" => (Color.Parse("#9B8CFF"), Color.Parse("#7E70E0"), Color.Parse("#B8ADFF")),
            "orange" => (Color.Parse("#E8944C"), Color.Parse("#CC7B39"), Color.Parse("#F2AC6E")),
            "pink" => (Color.Parse("#E86C9C"), Color.Parse("#CC5884"), Color.Parse("#F08FB4")),
            "cyan" => (Color.Parse("#46C8D6"), Color.Parse("#34A7B4"), Color.Parse("#6ED5E0")),
            _ => (Color.Parse("#4CC38A"), Color.Parse("#3FAE7B"), Color.Parse("#63D69E")),
        };

        var res = Application.Current?.Resources;
        if (res is null) return;

        if (res["AccentBrush"] is SolidColorBrush accentBrush) accentBrush.Color = accent;
        if (res["AccentDarkBrush"] is SolidColorBrush darkBrush) darkBrush.Color = dark;

        // 启动按钮的渐变跟着换
        if (res["LaunchGrad"] is LinearGradientBrush grad && grad.GradientStops.Count >= 2)
        {
            grad.GradientStops[0].Color = light;
            grad.GradientStops[1].Color = dark;
        }

        // 选中行底色也跟着轻微染色
        if (res["SelRowBrush"] is SolidColorBrush sel)
            sel.Color = Color.FromArgb(255,
                (byte)(accent.R * 0.16 + 26), (byte)(accent.G * 0.16 + 26), (byte)(accent.B * 0.16 + 26));

        // Fluent 控件的强调色（单选 / 复选 / 焦点框）
        res["SystemAccentColor"] = accent;
        res["SystemAccentColorDark1"] = dark;
        res["SystemAccentColorLight1"] = light;
    }

    private void RefreshAccentSwatches(string name)
    {
        foreach (var button in this.GetVisualDescendants().OfType<Button>())
        {
            if (!button.Classes.Contains("swatch")) continue;
            var isActive = string.Equals(button.Tag as string, name, StringComparison.OrdinalIgnoreCase);
            button.Classes.Set("active", isActive);
        }
    }

    /// <summary>卡片投影开关。</summary>
    private void ApplyCardShadow(bool on)
    {
        var res = Application.Current?.Resources;
        if (res is null) return;
        res["CardShadow"] = on
            ? BoxShadows.Parse("0 3 10 0 #33000000")
            : BoxShadows.Parse("0 0 0 0 #00000000");
    }

    private void OnOpenLastCrash(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_cfg.LastCrashLog) || !File.Exists(_cfg.LastCrashLog))
        {
            SetFooter("还没有崩溃记录", "游戏崩溃后会在桌面生成日志文件");
            return;
        }

        CrashReporter.OpenFile(_cfg.LastCrashLog);
        SetFooter("已打开最近的崩溃日志", _cfg.LastCrashLog);
    }

    private void OnOpenJdkPage(object? sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://adoptium.net/temurin/releases/")
            {
                UseShellExecute = true,
            });
            SetFooter("已在浏览器打开 Adoptium 下载页", "选 Windows x64 的 .msi 安装即可");
        }
        catch (Exception ex)
        {
            AppendLog($"打开下载页失败：{ex.Message}");
        }
    }
}
