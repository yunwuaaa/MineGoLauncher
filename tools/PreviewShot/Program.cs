using System;
using System.IO;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MineGo;
using MineGo.Views;

internal static class Program
{
    private static void Main(string[] args)
    {
        var outDir = args.Length > 0 ? args[0] : "/tmp/shots";
        Directory.CreateDirectory(outDir);

        AppBuilder.Configure<App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .WithInterFont()
            .SetupWithoutStarting();

        var main = new MainWindow { Width = 1160, Height = 840 };
        main.Show();
        Pump(4500);

        var tabs = main.GetVisualDescendants().OfType<TabControl>().FirstOrDefault();
        var names = new[] { "launch.png", "versions.png", "java.png", "settings.png" };

        for (var i = 0; i < names.Length; i++)
        {
            if (tabs is not null)
            {
                tabs.SelectedIndex = i;
                Pump(900);
            }

            var frame = main.CaptureRenderedFrame();
            if (frame is null)
            {
                Console.WriteLine($"frame null at {names[i]}");
                continue;
            }

            frame.Save(Path.Combine(outDir, names[i]));
            Console.WriteLine($"saved {names[i]} {frame.PixelSize}");
        }

        Dispatcher.UIThread.RunJobs();
        main.Close();

        var install = new InstallWindow { Width = 760, Height = 640 };
        install.Show();
        Pump(6000);
        var installFrame = install.CaptureRenderedFrame();
        if (installFrame is null) Console.WriteLine("install frame null");
        else
        {
            installFrame.Save(Path.Combine(outDir, "install.png"));
            Console.WriteLine("saved install.png " + installFrame.PixelSize);
        }

        Dispatcher.UIThread.RunJobs();
        install.Close();

        // 崩溃弹窗
        var crash = new CrashWindow { Width = 620, Height = 480 };
        crash.Show();
        Pump(400);
        crash.Fill(
            "游戏崩溃：Java 缺少模块",
            "1.20.1-Forge_47.4.28    ·    退出码 1    ·    运行 18 秒",
            "当前 Java 是精简运行时，缺少 jdk.unsupported 等模块，Forge / Fabric 无法启动。" + Environment.NewLine
            + "解决：到「Java」页换一个完整 JDK（官方启动器 %APPDATA%\\.minecraft\\runtime 下的即可）。",
            "Error occurred during initialization of boot layer" + Environment.NewLine
            + "java.lang.module.FindException: Module jdk.unsupported not found," + Environment.NewLine
            + "required by cpw.mods.securejarhandler",
            @"C:\Users\S\Desktop\MLC-崩溃日志-20261227-193037-1.20.1-Forge.txt",
            @"C:\Users\S\Desktop\.minecraft");
        Pump(700);
        var crashFrame = crash.CaptureRenderedFrame();
        if (crashFrame is null) Console.WriteLine("crash frame null");
        else
        {
            crashFrame.Save(Path.Combine(outDir, "crash.png"));
            Console.WriteLine("saved crash.png " + crashFrame.PixelSize);
        }

        Dispatcher.UIThread.RunJobs();
        crash.Close();
        Console.WriteLine("done");
    }

    private static void Pump(int milliseconds)
    {
        var until = Environment.TickCount64 + milliseconds;
        while (Environment.TickCount64 < until)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(30);
        }

        Dispatcher.UIThread.RunJobs();
    }
}
