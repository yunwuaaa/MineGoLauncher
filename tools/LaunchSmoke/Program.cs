using System;
using System.Diagnostics;
using System.Threading.Tasks;
using MineGo.Services;

internal static class Program
{
    // 用无界面方式验证：命令行拼装是否正确（能跑到 Setting user / LWJGL 即说明 classpath 与参数可用）。
    private static async Task<int> Main(string[] args)
    {
        var gameDir = args.Length > 1 ? args[1] : "/tmp/mclite-test";
        var versionId = args.Length > 0 ? args[0] : "1.20.1";
        var javaPath = Environment.GetEnvironmentVariable("SMOKE_JAVA") ?? "/home/user/jre17/bin/java";

        Console.WriteLine($"[smoke] 版本={versionId} 目录={gameDir} java={javaPath}");

        var cfg = new AppConfig
        {
            Username = "TestPlayer",
            MemoryMb = 1024,
            GameDir = gameDir,
            Width = 854,
            Height = 480,
            CustomResolution = false,
        };

        var progress = new InstallProgress();
        var downloader = new HttpDownloader("auto");
        var installer = new Installer(downloader, progress, line => Console.WriteLine("[build] " + line));

        if (versionId == "repair")
        {
            var target = args.Length > 1 ? args[1] : "/tmp/mclite-test";
            var id = args.Length > 2 ? args[2] : "1.20.1";
            var before = installer.Verify(target, id);
            Console.WriteLine($"[repair] 修复前缺失={before.MissingFiles}");
            await installer.RepairAsync(target, id);
            var after = installer.Verify(target, id);
            Console.WriteLine($"[repair] 修复后缺失={after.MissingFiles} 完整={after.Complete}");
            return after.Complete ? 0 : 1;
        }

        if (versionId == "verify")
        {
            var target = args.Length > 1 ? args[1] : "/tmp/mclite-test";
            var id = args.Length > 2 ? args[2] : "1.20.1";
            var health = installer.Verify(target, id);
            Console.WriteLine($"[verify] {id} 缺失={health.MissingFiles} 字节={health.MissingBytes} 完整={health.Complete}");
            foreach (var s in health.Samples) Console.WriteLine("  sample: " + s);
            return health.Complete ? 0 : 1;
        }

        LaunchPlan plan;
        try
        {
            plan = LaunchBuilder.Build(gameDir, versionId, cfg, javaPath, installer,
                line => Console.WriteLine("[build] " + line));
        }
        catch (Exception ex)
        {
            Console.WriteLine("[smoke] 构建失败: " + ex);
            return 2;
        }

        Console.WriteLine($"[smoke] 参数数量={plan.Arguments.Count} 主类={plan.Meta.MainClass}");
        Console.WriteLine("[smoke] 命令: " + LaunchBuilder.ToCommandLine(plan));

        var psi = new ProcessStartInfo
        {
            FileName = plan.JavaPath,
            WorkingDirectory = plan.WorkDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        foreach (var arg in plan.Arguments) psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi);
        if (proc is null)
        {
            Console.WriteLine("[smoke] 无法启动进程");
            return 3;
        }

        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null) Console.WriteLine(e.Data);
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null) Console.WriteLine("STDERR " + e.Data);
        };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        var waitMs = int.TryParse(Environment.GetEnvironmentVariable("SMOKE_WAIT_MS"), out var w) ? w : 25000;
        var finished = await Task.WhenAny(proc.WaitForExitAsync(), Task.Delay(waitMs)).ConfigureAwait(false);
        var exitedNaturally = finished != null && proc.HasExited;
        if (!proc.HasExited)
        {
            Console.WriteLine("[smoke] 到时未退出，结束进程（无显示环境下正常）");
            try
            {
                proc.Kill(true);
            }
            catch
            {
                // 忽略
            }
        }

        await Task.Delay(800).ConfigureAwait(false);
        Console.WriteLine($"[smoke] 退出码={(exitedNaturally ? proc.ExitCode.ToString() : "killed")}");
        return 0;
    }
}
