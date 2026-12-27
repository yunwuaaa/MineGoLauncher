using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace MineGo.Services;

/// <summary>下载任务：地址、落盘路径、SHA1、大小。</summary>
public sealed record DownloadTask(string Url, string Dest, string? Sha1 = null, long? Size = null, bool Verify = true);

/// <summary>安装进度：按阶段 + 字节/文件计数，线程安全。</summary>
public sealed class InstallProgress
{
    private long _doneBytes;
    private int _doneFiles;

    public volatile string Stage = "";
    public long TotalBytes;
    public int TotalFiles;

    private long _sampleBytes;
    private DateTime _sampleAt = DateTime.UtcNow;

    public long DoneBytes => Interlocked.Read(ref _doneBytes);
    public int DoneFiles => Volatile.Read(ref _doneFiles);

    /// <summary>平滑后的下载速度（字节/秒），由 Sample() 定期刷新。</summary>
    public double SpeedBytesPerSec { get; private set; }

    public void Reset(string stage, long totalBytes = 0, int totalFiles = 0)
    {
        Stage = stage;
        TotalBytes = totalBytes;
        TotalFiles = totalFiles;
        Interlocked.Exchange(ref _doneBytes, 0);
        Interlocked.Exchange(ref _doneFiles, 0);
        _sampleBytes = 0;
        _sampleAt = DateTime.UtcNow;
        SpeedBytesPerSec = 0;
    }

    /// <summary>定时采样一次，更新速度估计。</summary>
    public void Sample()
    {
        var now = DateTime.UtcNow;
        var seconds = (now - _sampleAt).TotalSeconds;
        if (seconds < 0.2) return;

        var bytes = DoneBytes;
        var instant = Math.Max(0, bytes - _sampleBytes) / seconds;
        SpeedBytesPerSec = SpeedBytesPerSec <= 1 ? instant : SpeedBytesPerSec * 0.55 + instant * 0.45;
        _sampleBytes = bytes;
        _sampleAt = now;
    }

    /// <summary>按当前速度估算剩余时间，速度太低或总量未知时返回 null。</summary>
    public TimeSpan? Eta
    {
        get
        {
            if (TotalBytes <= 0 || SpeedBytesPerSec < 32 * 1024) return null;
            var remain = TotalBytes - DoneBytes;
            if (remain <= 0) return TimeSpan.Zero;
            return TimeSpan.FromSeconds(remain / SpeedBytesPerSec);
        }
    }

    public void AddBytes(long n) => Interlocked.Add(ref _doneBytes, n);
    public void FileDone() => Interlocked.Increment(ref _doneFiles);

    public double Ratio
    {
        get
        {
            if (TotalBytes > 0) return Math.Clamp(DoneBytes / (double)TotalBytes, 0, 1);
            if (TotalFiles > 0) return Math.Clamp(DoneFiles / (double)TotalFiles, 0, 1);
            return 0;
        }
    }
}

/// <summary>
/// 下载器：官方/镜像双源、启动时测速选源、镜像异常自动切换、SHA1 校验、并发下载。
/// </summary>
public sealed class HttpDownloader
{
    public const int Workers = 16;
    private const int RetryTimes = 3;
    private const int FailThreshold = 6;
    private static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(45);

    private static readonly (string Official, string Mirror)[] MirrorRules =
    {
        ("https://launchermeta.mojang.com", "https://bmclapi2.bangbang93.com"),
        ("https://piston-meta.mojang.com", "https://bmclapi2.bangbang93.com"),
        ("https://piston-data.mojang.com", "https://bmclapi2.bangbang93.com"),
        ("https://launcher.mojang.com", "https://bmclapi2.bangbang93.com"),
        ("https://resources.download.minecraft.net", "https://bmclapi2.bangbang93.com/assets"),
        ("https://libraries.minecraft.net", "https://bmclapi2.bangbang93.com/maven"),
        ("https://files.minecraftforge.net/maven", "https://bmclapi2.bangbang93.com/maven"),
        ("https://maven.minecraftforge.net", "https://bmclapi2.bangbang93.com/maven"),
        ("https://maven.fabricmc.net", "https://bmclapi2.bangbang93.com/maven"),
        ("https://meta.fabricmc.net", "https://bmclapi2.bangbang93.com/fabric-meta"),
    };

    public const string OfficialManifest = "https://launchermeta.mojang.com/mc/game/version_manifest_v2.json";
    public const string OfficialFabricMeta = "https://meta.fabricmc.net/v2/versions/loader";
    public const string OfficialForgeMaven = "https://maven.minecraftforge.net/net/minecraftforge/forge";

    private static readonly HttpClient Client = CreateClient();
    private readonly ConcurrentDictionary<string, (int Count, DateTime Ts)> _hostFail = new();
    private readonly SemaphoreSlim _probeLock = new(1, 1);
    private string? _resolved;

    public HttpDownloader(string requestedSource)
    {
        RequestedSource = requestedSource;
        _resolved = requestedSource == "auto" ? null : requestedSource;
    }

    public string RequestedSource { get; }
    public Action<string>? Log { get; set; }

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            MaxConnectionsPerServer = 32,
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(120) };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "MineGo/1.0 (Avalonia launcher)");
        return client;
    }

    public static string Mirror(string url)
    {
        foreach (var (official, mirror) in MirrorRules)
        {
            if (url.StartsWith(official, StringComparison.OrdinalIgnoreCase))
                return mirror + url[official.Length..];
        }
        return url;
    }

    private static string HostOf(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri)) return uri.Host;
        return url;
    }

    /// <summary>auto 模式下测量两个源速度，取快的。</summary>
    public async Task<string> ResolveSourceAsync()
    {
        if (_resolved is not null) return _resolved;
        await _probeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_resolved is not null) return _resolved;

            var best = "mirror";
            var bestTime = TimeSpan.MaxValue;
            foreach (var (name, url) in new[]
                     {
                         ("mirror", Mirror(OfficialManifest)),
                         ("official", OfficialManifest),
                     })
            {
                var started = DateTime.UtcNow;
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                    using var resp = await Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                        .ConfigureAwait(false);
                    await using var stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
                    var buffer = new byte[8192];
                    await stream.ReadAsync(buffer, cts.Token).ConfigureAwait(false);
                    var cost = DateTime.UtcNow - started;
                    if (cost < bestTime)
                    {
                        bestTime = cost;
                        best = name;
                    }
                }
                catch
                {
                    // 该源不可用，跳过
                }
            }

            _resolved = best;
            Log?.Invoke($"自动测速：选用{(best == "mirror" ? "国内镜像" : "官方源")}（{bestTime.TotalSeconds:F2}s）");
            return _resolved;
        }
        finally
        {
            _probeLock.Release();
        }
    }

    public async Task<List<string>> CandidateUrlsAsync(string url)
    {
        var source = await ResolveSourceAsync().ConfigureAwait(false);
        var mirrored = Mirror(url);
        if (source != "mirror" || mirrored == url) return new List<string> { url };
        if (IsCooling(mirrored)) return new List<string> { url };
        return new List<string> { mirrored, url };
    }

    private bool IsCooling(string url)
    {
        var host = HostOf(url);
        if (!_hostFail.TryGetValue(host, out var entry)) return false;
        return entry.Count >= FailThreshold && DateTime.UtcNow - entry.Ts < Cooldown;
    }

    private void MarkFail(string url)
    {
        var host = HostOf(url);
        _hostFail.AddOrUpdate(host,
            _ => (1, DateTime.UtcNow),
            (_, old) => (old.Count + 1, DateTime.UtcNow));
    }

    public async Task<JsonNode> GetJsonAsync(string url, CancellationToken ct = default)
    {
        Exception? last = null;
        for (var attempt = 0; attempt < RetryTimes; attempt++)
        {
            foreach (var candidate in await CandidateUrlsAsync(url).ConfigureAwait(false))
            {
                try
                {
                    using var resp = await Client.GetAsync(candidate, ct).ConfigureAwait(false);
                    resp.EnsureSuccessStatusCode();
                    var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    return JsonNode.Parse(text) ?? throw new InvalidDataException("空的 JSON 响应");
                }
                catch (Exception ex)
                {
                    last = ex;
                    if (candidate != url) MarkFail(candidate);
                    Log?.Invoke($"获取失败（{candidate}）：{ex.Message}");
                }
            }
            await Task.Delay(600 * (attempt + 1), ct).ConfigureAwait(false);
        }
        throw new InvalidOperationException($"无法获取 JSON：{url}（{last?.Message}）");
    }

    public async Task<string> GetTextAsync(string url, CancellationToken ct = default)
    {
        foreach (var candidate in await CandidateUrlsAsync(url).ConfigureAwait(false))
        {
            try
            {
                using var resp = await Client.GetAsync(candidate, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                return await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                if (candidate != url) MarkFail(candidate);
            }
        }
        throw new InvalidOperationException($"无法获取文本：{url}");
    }

    public async Task<string> DownloadFileAsync(DownloadTask task, Action<long>? onBytes = null,
        CancellationToken ct = default)
    {
        var dest = task.Dest;
        var dir = Path.GetDirectoryName(Path.GetFullPath(dest));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        if (File.Exists(dest))
        {
            var sizeOk = task.Size is null || new FileInfo(dest).Length == task.Size;
            if (sizeOk)
            {
                if (!task.Verify || task.Sha1 is null || await Sha1OfAsync(dest, ct).ConfigureAwait(false) == task.Sha1.ToLowerInvariant())
                {
                    onBytes?.Invoke(new FileInfo(dest).Length);
                    return "skip";
                }
            }
        }

        Exception? last = null;
        for (var attempt = 0; attempt < RetryTimes; attempt++)
        {
            foreach (var candidate in await CandidateUrlsAsync(task.Url).ConfigureAwait(false))
            {
                var tmp = dest + ".part";
                long got = 0;
                try
                {
                    using var resp = await Client.GetAsync(candidate, HttpCompletionOption.ResponseHeadersRead, ct)
                        .ConfigureAwait(false);
                    resp.EnsureSuccessStatusCode();
                    await using (var input = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                    await using (var output = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
                    {
                        var buffer = new byte[65536];
                        int read;
                        while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                        {
                            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                            got += read;
                            onBytes?.Invoke(read);
                        }
                    }

                    if (task.Size is not null && new FileInfo(tmp).Length != task.Size)
                        throw new InvalidDataException("文件大小不符");
                    if (task.Verify && task.Sha1 is not null &&
                        await Sha1OfAsync(tmp, ct).ConfigureAwait(false) != task.Sha1.ToLowerInvariant())
                        throw new InvalidDataException("SHA1 校验失败");

                    File.Move(tmp, dest, true);
                    return "ok";
                }
                catch (Exception ex)
                {
                    last = ex;
                    if (candidate != task.Url) MarkFail(candidate);
                    if (got > 0) onBytes?.Invoke(-got);
                    try
                    {
                        if (File.Exists(tmp)) File.Delete(tmp);
                    }
                    catch
                    {
                        // 忽略清理失败
                    }
                    if (ct.IsCancellationRequested) break;
                }
            }

            if (ct.IsCancellationRequested) break;
            await Task.Delay(800 * (attempt + 1), ct).ConfigureAwait(false);
        }

        throw new InvalidOperationException($"下载失败：{task.Url}（{last?.Message}）");
    }

    public async Task<List<string>> DownloadManyAsync(IEnumerable<DownloadTask> tasks, InstallProgress progress,
        CancellationToken ct = default)
    {
        var errors = new ConcurrentBag<string>();
        var gate = new SemaphoreSlim(Workers, Workers);
        var list = tasks.ToList();

        var jobs = list.Select(async task =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await DownloadFileAsync(task, progress.AddBytes, ct).ConfigureAwait(false);
                progress.FileDone();
            }
            catch (Exception ex)
            {
                errors.Add(ex.Message);
                progress.FileDone();
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(jobs).ConfigureAwait(false);
        gate.Dispose();
        return errors.ToList();
    }

    private static async Task<string> Sha1OfAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
        var hash = await SHA1.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
