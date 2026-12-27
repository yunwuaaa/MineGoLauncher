using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace MineGo.Services;

public sealed record ManifestVersion(string Id, string Type, string Url, string ReleaseTime);

public sealed record FabricLoaderInfo(string Version, bool Stable);

public sealed record ForgeBuild(string Version, string Type, int? Build);

public sealed record InstalledVersion(string Id, string Type, string Loader, bool HasJar,
    int ModCount, string BaseVersion, int RequiredJava)
{
    public string Detail => $"{BaseVersion} · 建议 Java {RequiredJava}";
    public string ModBadge => $"{ModCount} 个 mod";
    public bool HasMods => ModCount > 0;
    public bool IsModded => Loader != "原版";
}

/// <summary>版本完整性检查结果。</summary>
public sealed record VersionHealth(string VersionId, int MissingFiles, long MissingBytes, List<string> Samples)
{
    public bool Complete => MissingFiles == 0;
}

/// <summary>安装：原版、Fabric、Forge、资源文件、natives 解压、已安装版本扫描。</summary>
public sealed class Installer
{
    public const string AssetBase = "https://resources.download.minecraft.net";
    private static readonly JsonSerializerOptions PrettyJson = new() { WriteIndented = true };

    private readonly HttpDownloader _dl;
    private readonly InstallProgress _progress;
    private readonly Action<string> _log;

    public Installer(HttpDownloader downloader, InstallProgress progress, Action<string> log)
    {
        _dl = downloader;
        _progress = progress;
        _log = log;
    }

    public HttpDownloader Downloader => _dl;

    // ---------------------------------------------------------------- 版本清单
    public async Task<List<ManifestVersion>> GetManifestAsync(CancellationToken ct = default)
    {
        var node = await _dl.GetJsonAsync(HttpDownloader.OfficialManifest, ct).ConfigureAwait(false);
        var list = new List<ManifestVersion>();
        if (node?["versions"] is JsonArray versions)
        {
            foreach (var item in versions)
            {
                if (item is not JsonObject obj) continue;
                list.Add(new ManifestVersion(
                    obj["id"]?.GetValue<string>() ?? "",
                    obj["type"]?.GetValue<string>() ?? "release",
                    obj["url"]?.GetValue<string>() ?? "",
                    obj["releaseTime"]?.GetValue<string>() ?? ""));
            }
        }

        return list;
    }

    public static ManifestVersion FindEntry(IEnumerable<ManifestVersion> list, string id) =>
        list.FirstOrDefault(v => v.Id == id)
        ?? throw new InvalidOperationException($"版本清单中找不到 {id}");

    // ---------------------------------------------------------------- 原版
    public async Task<VersionMeta> InstallVanillaAsync(string gameDir, ManifestVersion entry,
        CancellationToken ct = default)
    {
        var versionDir = Path.Combine(gameDir, "versions", entry.Id);
        Directory.CreateDirectory(versionDir);
        var jsonPath = Path.Combine(versionDir, entry.Id + ".json");

        _progress.Reset($"获取版本信息 {entry.Id}", 0, 1);
        await _dl.DownloadFileAsync(new DownloadTask(entry.Url, jsonPath, Verify: false),
            _progress.AddBytes, ct).ConfigureAwait(false);
        _progress.FileDone();

        var ver = await VersionMeta.LoadAsync(gameDir, entry.Id).ConfigureAwait(false);
        _log($"版本 JSON 就绪：{entry.Id}（{ver.Type}）");

        var client = ver.ClientDownload;
        if (client is not null && !string.IsNullOrEmpty(client.Url))
        {
            _progress.Reset("下载客户端 jar", client.Size, 1);
            await _dl.DownloadFileAsync(
                new DownloadTask(client.Url, Path.Combine(versionDir, entry.Id + ".jar"),
                    client.Sha1, client.Size > 0 ? client.Size : null),
                _progress.AddBytes, ct).ConfigureAwait(false);
            _progress.FileDone();
        }
        else
        {
            _log("警告：该版本没有客户端下载信息，跳过 jar");
        }

        await EnsureLoggingAsync(gameDir, ver, ct).ConfigureAwait(false);
        await EnsureLibrariesAsync(gameDir, ver, ct).ConfigureAwait(false);
        await EnsureAssetsAsync(gameDir, ver, ct).ConfigureAwait(false);

        _log($"原版 {entry.Id} 安装完成");
        return ver;
    }

    private async Task EnsureLoggingAsync(string gameDir, VersionMeta ver, CancellationToken ct)
    {
        var file = ver.LoggingFile;
        if (file is null) return;
        var dest = Path.Combine(gameDir, "assets", "log_configs", file.Path);
        _progress.Reset("下载日志配置", file.Size, 1);
        await _dl.DownloadFileAsync(new DownloadTask(file.Url, dest, file.Sha1,
            file.Size > 0 ? file.Size : null), _progress.AddBytes, ct).ConfigureAwait(false);
        _progress.FileDone();
    }

    public async Task EnsureLibrariesAsync(string gameDir, VersionMeta ver, CancellationToken ct = default)
    {
        var tasks = new List<DownloadTask>();
        long total = 0;
        var missing = 0;

        foreach (var lib in ver.AllowedLibraries())
        {
            var (path, url, sha1, size) = VersionMeta.LibraryArtifact(lib);
            if (string.IsNullOrEmpty(path)) continue;
            if (string.IsNullOrEmpty(url))
            {
                missing++;
                continue;
            }

            var dest = Path.Combine(gameDir, "libraries", path.Replace('/', Path.DirectorySeparatorChar));
            tasks.Add(new DownloadTask(url!, dest, sha1, size > 0 ? size : null));
            total += size;
        }

        if (missing > 0) _log($"提示：{missing} 个库缺少下载地址，已跳过");
        _progress.Reset($"下载依赖库（{tasks.Count} 个文件）", total, tasks.Count);
        var errors = await _dl.DownloadManyAsync(tasks, _progress, ct).ConfigureAwait(false);
        if (errors.Count > 0)
            throw new InvalidOperationException($"有 {errors.Count} 个依赖库下载失败，例如：{errors[0]}");
    }

    public async Task EnsureAssetsAsync(string gameDir, VersionMeta ver, CancellationToken ct = default)
    {
        var indexInfo = ver.AssetIndex;
        if (indexInfo is null || indexInfo["url"] is null)
        {
            _log("该版本没有资源索引，跳过资源下载");
            return;
        }

        var assetsDir = Path.Combine(gameDir, "assets");
        var indexId = ver.AssetIndexId;
        var indexPath = Path.Combine(assetsDir, "indexes", indexId + ".json");
        var url = indexInfo["url"]!.GetValue<string>();
        var sha1 = indexInfo["sha1"]?.GetValue<string>();
        var size = indexInfo["size"]?.GetValue<long>() ?? 0;

        _progress.Reset("下载资源索引", size, 1);
        await _dl.DownloadFileAsync(new DownloadTask(url, indexPath, sha1, size > 0 ? size : null),
            _progress.AddBytes, ct).ConfigureAwait(false);
        _progress.FileDone();

        var index = JsonNode.Parse(await File.ReadAllTextAsync(indexPath, ct).ConfigureAwait(false))
                    ?? throw new InvalidDataException("资源索引无法解析");
        var objects = index["objects"] as JsonObject ?? new JsonObject();

        var tasks = new List<DownloadTask>();
        long total = 0;
        var objectsRoot = Path.Combine(assetsDir, "objects");

        foreach (var pair in objects)
        {
            if (pair.Value is not JsonObject obj) continue;
            var hash = obj["hash"]?.GetValue<string>();
            if (string.IsNullOrEmpty(hash)) continue;
            var dest = Path.Combine(objectsRoot, hash![..2], hash);
            if (File.Exists(dest)) continue;
            var objSize = obj["size"]?.GetValue<long>() ?? 0;
            tasks.Add(new DownloadTask($"{AssetBase}/{hash[..2]}/{hash}", dest, hash,
                objSize > 0 ? objSize : null));
            total += objSize;
        }

        _log($"资源文件：共 {objects.Count} 个，需要下载 {tasks.Count} 个");
        _progress.Reset($"下载资源文件（{tasks.Count} 个）", total, tasks.Count);
        var errors = await _dl.DownloadManyAsync(tasks, _progress, ct).ConfigureAwait(false);
        if (errors.Count > 0)
            throw new InvalidOperationException($"有 {errors.Count} 个资源文件下载失败，例如：{errors[0]}");

        var virtualAssets = index["virtual"]?.GetValue<bool>() == true;
        var mapToResources = index["map_to_resources"]?.GetValue<bool>() == true;
        if (virtualAssets || mapToResources)
            MaterializeVirtual(assetsDir, gameDir, indexId, objects, mapToResources);
    }

    private void MaterializeVirtual(string assetsDir, string gameDir, string indexId,
        JsonObject objects, bool mapToResources)
    {
        var target = mapToResources
            ? Path.Combine(gameDir, "resources")
            : Path.Combine(assetsDir, "virtual", indexId);
        _log($"整理老版本虚拟资源目录：{target}");

        foreach (var pair in objects)
        {
            if (pair.Value is not JsonObject obj) continue;
            var hash = obj["hash"]?.GetValue<string>();
            if (string.IsNullOrEmpty(hash)) continue;
            var src = Path.Combine(assetsDir, "objects", hash![..2], hash);
            var dest = Path.Combine(target, pair.Key.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(src) || File.Exists(dest)) continue;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(src, dest);
            }
            catch (IOException)
            {
                // 单个文件失败不影响整体
            }
        }
    }

    // ---------------------------------------------------------------- Fabric
    public async Task<List<FabricLoaderInfo>> GetFabricLoadersAsync(string mc, CancellationToken ct = default)
    {
        var node = await _dl.GetJsonAsync($"{HttpDownloader.OfficialFabricMeta}/{mc}", ct).ConfigureAwait(false);
        var list = new List<FabricLoaderInfo>();
        if (node is JsonArray arr)
        {
            foreach (var item in arr)
            {
                var version = item?["loader"]?["version"]?.GetValue<string>();
                if (string.IsNullOrEmpty(version)) continue;
                var stable = item?["loader"]?["stable"]?.GetValue<bool>() ?? true;
                list.Add(new FabricLoaderInfo(version!, stable));
            }
        }

        return list;
    }

    public async Task<string> InstallFabricAsync(string gameDir, string mc, string loader,
        IReadOnlyList<ManifestVersion> manifest, CancellationToken ct = default)
    {
        await InstallVanillaAsync(gameDir, FindEntry(manifest, mc), ct).ConfigureAwait(false);

        _progress.Reset("获取 Fabric 配置", 0, 1);
        var profileNode = await _dl.GetJsonAsync(
            $"{HttpDownloader.OfficialFabricMeta}/{mc}/{loader}/profile/json", ct).ConfigureAwait(false);
        _progress.FileDone();

        var profile = profileNode!.AsObject();
        var id = profile["id"]?.GetValue<string>() ?? $"fabric-loader-{loader}-{mc}";
        profile["id"] = id;

        var versionDir = Path.Combine(gameDir, "versions", id);
        Directory.CreateDirectory(versionDir);
        await File.WriteAllTextAsync(Path.Combine(versionDir, id + ".json"),
            profile.ToJsonString(PrettyJson), ct).ConfigureAwait(false);

        var meta = new VersionMeta
        {
            Id = id,
            JarId = mc,
            MainClass = profile["mainClass"]?.GetValue<string>() ?? "",
        };
        if (profile["libraries"] is JsonArray libraries)
            foreach (var item in libraries)
                if (item is JsonObject obj) meta.Libraries.Add(VersionMeta.ParseLib(obj));

        await EnsureLibrariesAsync(gameDir, meta, ct).ConfigureAwait(false);
        _log($"Fabric {loader}（MC {mc}）安装完成，版本名：{id}");
        return id;
    }

    // ---------------------------------------------------------------- Forge
    public async Task<List<ForgeBuild>> GetForgeBuildsAsync(string mc, CancellationToken ct = default)
    {
        try
        {
            var node = await _dl.GetJsonAsync($"https://bmclapi2.bangbang93.com/forge/minecraft/{mc}", ct)
                .ConfigureAwait(false);
            var list = new List<ForgeBuild>();
            if (node is JsonArray arr)
            {
                foreach (var item in arr)
                {
                    var version = item?["version"]?.GetValue<string>();
                    if (string.IsNullOrEmpty(version)) continue;
                    list.Add(new ForgeBuild(version!, item?["type"]?.GetValue<string>() ?? "",
                        item?["build"]?.GetValue<int>()));
                }
            }

            if (list.Count > 0) return list;
        }
        catch
        {
            // 镜像不可用则退回官方 promotions
        }

        var promo = await _dl.GetJsonAsync(
            "https://files.minecraftforge.net/net/minecraftforge/forge/promotions_slim.json", ct)
            .ConfigureAwait(false);
        var result = new List<ForgeBuild>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (promo?["promos"] is JsonObject promos)
        {
            foreach (var pair in promos)
            {
                if (!pair.Key.StartsWith(mc + "-", StringComparison.OrdinalIgnoreCase)) continue;
                var version = pair.Value?.GetValue<string>();
                if (string.IsNullOrEmpty(version) || !seen.Add(version!)) continue;
                result.Add(new ForgeBuild(version!, pair.Key[(mc.Length + 1)..], null));
            }
        }

        return result;
    }

    public async Task<string> InstallForgeAsync(string gameDir, string mc, string forge, string javaPath,
        IReadOnlyList<ManifestVersion> manifest, CancellationToken ct = default)
    {
        await InstallVanillaAsync(gameDir, FindEntry(manifest, mc), ct).ConfigureAwait(false);

        var baseId = $"{mc}-{forge}";
        var url = $"{HttpDownloader.OfficialForgeMaven}/{baseId}/forge-{baseId}-installer.jar";
        var installer = Path.Combine(gameDir, $".forge-installer-{baseId}.jar");

        _progress.Reset("下载 Forge 安装器", 0, 1);
        await _dl.DownloadFileAsync(new DownloadTask(url, installer, Verify: false),
            _progress.AddBytes, ct).ConfigureAwait(false);
        _progress.FileDone();

        var profilesPath = Path.Combine(gameDir, "launcher_profiles.json");
        if (!File.Exists(profilesPath))
        {
            await File.WriteAllTextAsync(profilesPath,
                "{\"profiles\":{},\"selectedProfile\":\"\",\"clientToken\":\"\",\"authenticationDatabase\":{},\"launcherVersion\":{\"name\":\"MineGo\",\"format\":21}}",
                ct).ConfigureAwait(false);
        }

        _progress.Reset("运行 Forge 安装器（可能需要几分钟）", 0, 1);
        _log($"执行：{javaPath} -jar {installer} --installClient {gameDir}");

        var psi = new ProcessStartInfo
        {
            FileName = javaPath,
            WorkingDirectory = gameDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-jar");
        psi.ArgumentList.Add(installer);
        psi.ArgumentList.Add("--installClient");
        psi.ArgumentList.Add(gameDir);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 Forge 安装器");
        proc.OutputDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data)) _log("  " + e.Data);
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data)) _log("  " + e.Data);
        };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        _progress.FileDone();

        try
        {
            File.Delete(installer);
        }
        catch
        {
            // 安装器可稍后再删
        }

        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"Forge 安装器返回错误码 {proc.ExitCode}，请查看上方日志");

        var target = Path.Combine(gameDir, "versions", baseId, baseId + ".json");
        if (!File.Exists(target))
            throw new InvalidOperationException($"安装器未生成 {baseId}.json，请查看日志");

        _log($"Forge {forge} 安装完成，版本名：{baseId}");
        return baseId;
    }

    // ---------------------------------------------------------------- natives
    public (string Dir, int Count) ExtractNatives(string gameDir, VersionMeta ver)
    {
        var nativesDir = Path.Combine(gameDir, "versions", ver.Id, "natives");
        Directory.CreateDirectory(nativesDir);
        var count = 0;

        foreach (var lib in ver.AllowedLibraries())
        {
            if (!VersionMeta.IsNativeLib(lib)) continue;
            var (path, _, _, _) = VersionMeta.LibraryArtifact(lib);
            if (string.IsNullOrEmpty(path)) continue;
            var jar = Path.Combine(gameDir, "libraries", path.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(jar))
            {
                _log($"警告：缺少本地库 {path}");
                continue;
            }

            try
            {
                using var zip = ZipFile.OpenRead(jar);
                foreach (var entry in zip.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name)) continue;
                    if (entry.FullName.StartsWith("META-INF/", StringComparison.OrdinalIgnoreCase)) continue;
                    var dest = Path.Combine(nativesDir, entry.Name);
                    entry.ExtractToFile(dest, true);
                    count++;
                }
            }
            catch (InvalidDataException)
            {
                _log($"警告：{jar} 不是有效压缩包");
            }
        }

        return (nativesDir, count);
    }

    // ---------------------------------------------------------------- 扫描与工具
    public static List<InstalledVersion> InstalledVersions(string gameDir)
    {
        var result = new List<InstalledVersion>();
        var versionsDir = Path.Combine(gameDir, "versions");
        if (!Directory.Exists(versionsDir)) return result;

        foreach (var dir in Directory.GetDirectories(versionsDir))
        {
            var id = Path.GetFileName(dir);
            var jsonPath = Path.Combine(dir, id + ".json");
            if (!File.Exists(jsonPath)) continue;

            try
            {
                var node = JsonNode.Parse(File.ReadAllText(jsonPath));
                var parent = node?["inheritsFrom"]?.GetValue<string>() ?? "";
                var low = id.ToLowerInvariant();
                var loader = "原版";
                if (parent.Contains("fabric", StringComparison.OrdinalIgnoreCase) || low.StartsWith("fabric"))
                    loader = "Fabric";
                else if (parent.Contains("forge", StringComparison.OrdinalIgnoreCase) || low.Contains("forge"))
                    loader = "Forge";
                else if (low.Contains("quilt"))
                    loader = "Quilt";

                    var modsDir = Path.Combine(dir, "mods");
                var modCount = Directory.Exists(modsDir)
                    ? Directory.GetFiles(modsDir, "*.jar").Length
                    : 0;
                var baseVersion = BaseMcVersion(gameDir, id);

                result.Add(new InstalledVersion(id,
                    node?["type"]?.GetValue<string>() ?? "release", loader,
                    File.Exists(Path.Combine(dir, id + ".jar")),
                    modCount, baseVersion, RequiredJava(baseVersion)));
            }
            catch
            {
                // 忽略损坏的版本 JSON
            }
        }

        return result.OrderBy(v => v.Id, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>检查版本文件是否齐全：客户端 jar、依赖库、资源索引与资源对象。</summary>
    public VersionHealth Verify(string gameDir, string versionId)
    {
        var meta = VersionMeta.LoadAsync(gameDir, versionId).GetAwaiter().GetResult();
        var samples = new List<string>();
        var missing = 0;
        long missingBytes = 0;

        void Add(string what, long size = 0)
        {
            missing++;
            missingBytes += size;
            if (samples.Count < 6) samples.Add(what);
        }

        var jarId = string.IsNullOrEmpty(meta.JarId) ? versionId : meta.JarId;
        var clientJar = Path.Combine(gameDir, "versions", jarId, jarId + ".jar");
        if (!File.Exists(clientJar)) Add($"{jarId}.jar（客户端）");

        foreach (var lib in meta.AllowedLibraries())
        {
            var (relative, _, _, size) = VersionMeta.LibraryArtifact(lib);
            if (string.IsNullOrEmpty(relative)) continue;
            var full = Path.Combine(gameDir, "libraries", relative.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(full)) Add(relative, size);
        }

        if (meta.AssetIndex is not null)
        {
            var indexPath = Path.Combine(gameDir, "assets", "indexes", meta.AssetIndexId + ".json");
            if (!File.Exists(indexPath))
            {
                Add($"assets/indexes/{meta.AssetIndexId}.json");
            }
            else
            {
                try
                {
                    var index = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(indexPath));
                    if (index?["objects"] is System.Text.Json.Nodes.JsonObject objects)
                    {
                        foreach (var pair in objects)
                        {
                            var hash = pair.Value?["hash"]?.GetValue<string>();
                            if (string.IsNullOrEmpty(hash)) continue;
                            var dest = Path.Combine(gameDir, "assets", "objects", hash![..2], hash);
                            if (!File.Exists(dest)) Add($"assets/{hash[..2]}/{hash}", pair.Value?["size"]?.GetValue<long>() ?? 0);
                        }
                    }
                }
                catch
                {
                    Add($"assets/indexes/{meta.AssetIndexId}.json（无法解析，将重新下载）");
                }
            }
        }

        return new VersionHealth(versionId, missing, missingBytes, samples);
    }

    /// <summary>补齐缺失文件：先补原版底包，再补加载器自己的库。</summary>
    public async Task RepairAsync(string gameDir, string versionId, CancellationToken ct = default)
    {
        var baseId = BaseMcVersion(gameDir, versionId);
        _log($"开始补齐 {versionId} 的缺失文件（底包 {baseId}）…");

        var manifest = await GetManifestAsync(ct).ConfigureAwait(false);
        var entry = manifest.FirstOrDefault(v => v.Id == baseId)
                    ?? throw new InvalidOperationException($"版本清单里找不到 {baseId}，无法自动补齐");

        await InstallVanillaAsync(gameDir, entry, ct).ConfigureAwait(false);

        if (!string.Equals(baseId, versionId, StringComparison.OrdinalIgnoreCase))
        {
            var merged = await VersionMeta.LoadAsync(gameDir, versionId).ConfigureAwait(false);
            await EnsureLibrariesAsync(gameDir, merged, ct).ConfigureAwait(false);
        }

        _log("补齐流程结束");
    }

    public static string BaseMcVersion(string gameDir, string versionId)
    {
        var current = versionId;
        for (var i = 0; i < 10; i++)
        {
            var path = Path.Combine(gameDir, "versions", current, current + ".json");
            if (!File.Exists(path)) return current;
            try
            {
                var node = JsonNode.Parse(File.ReadAllText(path));
                var parent = node?["inheritsFrom"]?.GetValue<string>();
                if (string.IsNullOrEmpty(parent)) return current;
                current = parent!;
            }
            catch
            {
                return current;
            }
        }

        return current;
    }

    public static int RequiredJava(string mcVersion)
    {
        var m = Regex.Match(mcVersion ?? "", @"^(\d+)\.(\d+)(?:\.(\d+))?");
        if (!m.Success) return 8;
        var patch = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 0;
        var tuple = (Major: int.Parse(m.Groups[1].Value), Minor: int.Parse(m.Groups[2].Value), Patch: patch);
        if (tuple.CompareTo((1, 20, 5)) >= 0) return 21;
        if (tuple.CompareTo((1, 18, 0)) >= 0) return 17;
        if (tuple.Major == 1 && tuple.Minor == 17) return 16;
        return 8;
    }
}
