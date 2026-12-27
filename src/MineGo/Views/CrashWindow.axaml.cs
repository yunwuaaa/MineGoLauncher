using System;
using System.Diagnostics;
using System.IO;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace MineGo.Views;

/// <summary>游戏崩溃弹窗：给结论、给错误摘要、给日志文件入口。</summary>
public partial class CrashWindow : Window
{
    private string _logPath = "";
    private string _gameDir = "";

    public CrashWindow()
    {
        InitializeComponent();
        KeyDown += (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Escape) Close();
        };
    }

    public void Fill(string headline, string sub, string diagnosis, string errorText,
        string logPath, string gameDir)
    {
        HeadlineText.Text = headline;
        SubText.Text = sub;
        DiagnosisText.Text = diagnosis;
        ErrorText.Text = string.IsNullOrWhiteSpace(errorText) ? "（没有抓到错误行）" : errorText;
        _logPath = logPath;
        _gameDir = gameDir;

        PathText.Text = string.IsNullOrWhiteSpace(logPath)
            ? "日志文件写入失败，错误摘要已显示在上面。"
            : $"错误日志：{logPath}";

        HintText.Text = string.IsNullOrWhiteSpace(logPath)
            ? "可以把上面的内容截图发到社区求助。"
            : "日志已保存到桌面，可以直接发给别人看。";

        OpenLogButton.IsEnabled = !string.IsNullOrWhiteSpace(logPath);
    }

    private void OnOpenLog(object? sender, RoutedEventArgs e)
    {
        Services.CrashReporter.OpenFile(_logPath);
    }

    private void OnOpenGameDir(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (Directory.Exists(_gameDir))
                Process.Start(new ProcessStartInfo(_gameDir) { UseShellExecute = true });
        }
        catch
        {
            // 打不开就忽略
        }
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
