using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace MineGo.Services;

public sealed class ArtifactInfo
{
    public string Path { get; set; } = "";
    public string Url { get; set; } = "";
    public string? Sha1 { get; set; }
    public long Size { get; set; }
}

public sealed class OsRule
{
    public string? Name { get; set; }
    public string? Arch { get; set; }
    public string? Version { get; set; }
}

public sealed class Rule
{
    public string Action { get; set; } = "allow";
    public OsRule? Os { get; set; }
    public Dictionary<string, bool>? Features { get; set; }
}

public sealed class LibEntry
{
    public string Name { get; set; } = "";
    public string? Url { get; set; }
    public ArtifactInfo? Artifact { get; set; }
    public Dictionary<string, ArtifactInfo>? Classifiers { get; set; }
    public List<Rule>? Rules { get; set; }
    public Dictionary<string, string>? Natives { get; set; }
}

/// <summary>合并后的版本信息（已处理 inheritsFrom）。</summary>
public sealed class VersionMeta
{
    public string Id { get; set; } = "";
    public string JarId { get; set; } = "";
    public string MainClass { get; set; } = "";
    public string Type { get; set; } = "release";
    public JsonObject Root { get; set; } = new();
    public List<LibEntry> Libraries { get; set; } = new();

    public JsonArray? JvmArgs => Root["arguments"]?["jvm"] as JsonArray;
    public JsonArray? GameArgs => Root["arguments"]?["game"] as JsonArray;
    public string? LegacyArgs => Root["minecraftArguments"]?.GetValue<string>();

    public JsonObject? AssetIndex => Root["assetIndex"] as JsonObject;
    public string AssetIndexId => AssetIndex?["id"]?.GetValue<string>() ?? Root["assets"]?.GetValue<string>() ?? "legacy";

    public ArtifactInfo? ClientDownload
    {
        get
        {
            if (Root["downloads"]?["client"] is not JsonObject c) return null;
            return VersionMeta.ParseArtifact(c);
        }
    }

    public ArtifactInfo? LoggingFile
    {
        get
        {
            if (Root["logging"]?["client"]?["file"] is not JsonObject f) return null;
            var info = VersionMeta.ParseArtifact(f);
            return string.IsNullOrEmpty(info.Path) ? null : info;
        }
    }

    public int JavaMajor => Root["javaVersion"]?["majorVersion"]?.GetValue<int>() ?? 8;

    public IEnumerable<LibEntry> AllowedLibraries(IDictionary<string, bool>? features = null) =>
        Libraries.Where(l => RulesAllow(l.Rules, features));

    // ---------------------------------------------------------------- 解析
    internal static ArtifactInfo ParseArtifact(JsonObject obj)
    {
        var info = new ArtifactInfo
        {
            Path = obj["path"]?.GetValue<string>() ?? "",
            Url = obj["url"]?.GetValue<string>() ?? "",
            Sha1 = obj["sha1"]?.GetValue<string>(),
        };
        if (obj["size"] is JsonNode sizeNode && long.TryParse(sizeNode.ToString(), out var size))
            info.Size = size;
        return info;
    }

    internal static LibEntry ParseLib(JsonObject obj)
    {
        var lib = new LibEntry
        {
            Name = obj["name"]?.GetValue<string>() ?? "",
            Url = obj["url"]?.GetValue<string>(),
        };

        if (obj["downloads"] is JsonObject dl)
        {
            if (dl["artifact"] is JsonObject art) lib.Artifact = ParseArtifact(art);
            if (dl["classifiers"] is JsonObject cls)
            {
                lib.Classifiers = new Dictionary<string, ArtifactInfo>();
                foreach (var kv in cls)
                    if (kv.Value is JsonObject item) lib.Classifiers[kv.Key] = ParseArtifact(item);
            }
        }

        if (obj["natives"] is JsonObject natives)
        {
            lib.Natives = new Dictionary<string, string>();
            foreach (var kv in natives)
                if (kv.Value is not null) lib.Natives[kv.Key] = kv.Value.ToString();
        }

        if (obj["rules"] is JsonArray rules)
        {
            lib.Rules = new List<Rule>();
            foreach (var ruleNode in rules)
            {
                if (ruleNode is not JsonObject ruleObj) continue;
                var rule = new Rule { Action = ruleObj["action"]?.GetValue<string>() ?? "allow" };
                if (ruleObj["os"] is JsonObject os)
                    rule.Os = new OsRule
                    {
                        Name = os["name"]?.GetValue<string>(),
                        Arch = os["arch"]?.GetValue<string>(),
                        Version = os["version"]?.GetValue<string>(),
                    };
                if (ruleObj["features"] is JsonObject features)
                {
                    rule.Features = new Dictionary<string, bool>();
                    foreach (var kv in features)
                        rule.Features[kv.Key] = kv.Value?.GetValue<bool>() ?? false;
                }
                lib.Rules.Add(rule);
            }
        }

        return lib;
    }

    // ---------------------------------------------------------------- 加载合并
    public static async Task<VersionMeta> LoadAsync(string gameDir, string versionId)
    {
        var (root, jarId) = await LoadMergedAsync(gameDir, versionId, 0).ConfigureAwait(false);
        var meta = new VersionMeta
        {
            Id = root["id"]?.GetValue<string>() ?? versionId,
            JarId = jarId,
            MainClass = root["mainClass"]?.GetValue<string>() ?? "",
            Type = root["type"]?.GetValue<string>() ?? "release",
            Root = root,
        };
        if (root["libraries"] is JsonArray arr)
            foreach (var item in arr)
                if (item is JsonObject obj) meta.Libraries.Add(ParseLib(obj));
        return meta;
    }

    private static async Task<(JsonObject Root, string JarId)> LoadMergedAsync(string gameDir, string versionId, int depth)
    {
        if (depth > 8) throw new InvalidDataException("版本继承层级过深，可能文件损坏");
        var path = Path.Combine(gameDir, "versions", versionId, versionId + ".json");
        if (!File.Exists(path)) throw new FileNotFoundException($"找不到版本文件：{path}");

        var child = JsonNode.Parse(await File.ReadAllTextAsync(path).ConfigureAwait(false))?.AsObject()
                    ?? throw new InvalidDataException($"版本 JSON 无法解析：{path}");
        var parentId = child["inheritsFrom"]?.GetValue<string>();
        if (string.IsNullOrEmpty(parentId)) return (child, versionId);

        var (parentRoot, parentJar) = await LoadMergedAsync(gameDir, parentId!, depth + 1).ConfigureAwait(false);
        var merged = Merge(parentRoot, child);
        var ownJar = Path.Combine(gameDir, "versions", versionId, versionId + ".jar");
        var jarId = File.Exists(ownJar) ? versionId : parentJar;
        return (merged, jarId);
    }

    private static JsonObject Merge(JsonObject parent, JsonObject child)
    {
        var output = parent.DeepClone().AsObject();

        foreach (var key in new[]
                 {
                     "mainClass", "assets", "assetIndex", "type", "javaVersion", "logging",
                     "downloads", "minecraftArguments", "releaseTime", "time", "minimumLauncherVersion",
                 })
        {
            if (child.TryGetPropertyValue(key, out var value) && value is not null)
                output[key] = value.DeepClone();
        }

        if (child["id"] is not null) output["id"] = child["id"]!.DeepClone();

        // libraries：父在前，子覆盖同名
        var libs = new List<JsonNode>();
        if (parent["libraries"] is JsonArray parentLibs)
            foreach (var item in parentLibs)
                if (item is not null) libs.Add(item.DeepClone());

        var index = new Dictionary<string, int>();
        for (var i = 0; i < libs.Count; i++) index[LibKey(libs[i])] = i;

        if (child["libraries"] is JsonArray childLibs)
        {
            foreach (var item in childLibs)
            {
                if (item is null) continue;
                var key = LibKey(item);
                var clone = item.DeepClone();
                if (index.TryGetValue(key, out var pos))
                {
                    libs[pos] = clone;
                }
                else
                {
                    index[key] = libs.Count;
                    libs.Add(clone);
                }
            }
        }

        var libArray = new JsonArray();
        foreach (var lib in libs) libArray.Add(lib);
        output["libraries"] = libArray;

        // arguments 合并
        if (parent["arguments"] is JsonObject || child["arguments"] is JsonObject)
        {
            var game = new JsonArray();
            var jvm = new JsonArray();
            foreach (var source in new[] { parent["arguments"] as JsonObject, child["arguments"] as JsonObject })
            {
                if (source is null) continue;
                if (source["game"] is JsonArray g)
                    foreach (var item in g) game.Add(item?.DeepClone());
                if (source["jvm"] is JsonArray j)
                    foreach (var item in j) jvm.Add(item?.DeepClone());
            }

            output["arguments"] = new JsonObject { ["game"] = game, ["jvm"] = jvm };
        }

        return output;
    }

    private static string LibKey(JsonNode node)
    {
        var name = node["name"]?.GetValue<string>() ?? "";
        var parts = name.Split('@')[0].Split(':');
        var key = string.Join(":", parts.Take(2));
        if (parts.Length > 3) key += ":" + parts[3];
        return key;
    }

    // ---------------------------------------------------------------- 规则
    public static string OsName()
    {
        if (OperatingSystem.IsWindows()) return "windows";
        if (OperatingSystem.IsMacOS()) return "osx";
        return "linux";
    }

    public static string OsArch()
    {
        return RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x86_64",
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "x86",
            _ => "x86_64",
        };
    }

    private static bool RuleMatches(Rule rule, IDictionary<string, bool>? features)
    {
        if (rule.Os is not null)
        {
            if (rule.Os.Name is not null && rule.Os.Name != OsName()) return false;
            if (rule.Os.Arch is not null && rule.Os.Arch != OsArch() && rule.Os.Arch != "x86") return false;
            if (rule.Os.Version is not null)
            {
                try
                {
                    if (!Regex.IsMatch(Environment.OSVersion.VersionString, rule.Os.Version)) return false;
                }
                catch (ArgumentException)
                {
                    // 忽略非法正则
                }
            }
        }

        if (rule.Features is not null)
        {
            foreach (var (key, want) in rule.Features)
            {
                var actual = features is not null && features.TryGetValue(key, out var v) && v;
                if (actual != want) return false;
            }
        }

        return true;
    }

    public static bool RulesAllow(List<Rule>? rules, IDictionary<string, bool>? features = null)
    {
        if (rules is null || rules.Count == 0) return true;
        var allowed = false;
        foreach (var rule in rules)
            if (RuleMatches(rule, features))
                allowed = rule.Action != "disallow";
        return allowed;
    }

    // ---------------------------------------------------------------- maven
    public static string MavenPath(string name)
    {
        var ext = "jar";
        var raw = name;
        var at = name.IndexOf('@');
        if (at >= 0)
        {
            raw = name[..at];
            ext = name[(at + 1)..];
        }

        var parts = raw.Split(':');
        if (parts.Length < 3) throw new InvalidDataException($"非法的库名称：{name}");
        var group = parts[0];
        var artifact = parts[1];
        var version = parts[2];
        var classifier = parts.Length > 3 ? parts[3] : null;
        var fileName = $"{artifact}-{version}{(classifier is null ? "" : "-" + classifier)}.{ext}";
        return string.Join("/", group.Split('.')) + $"/{artifact}/{version}/{fileName}";
    }

    public static bool IsNativeLib(LibEntry lib)
    {
        var parts = lib.Name.Split('@')[0].Split(':');
        if (parts.Length > 3 && parts[3].StartsWith("natives-"))
        {
            var platform = parts[3]["natives-".Length..];
            if (platform.StartsWith(OsName())) return true;
            if (OsName() == "osx" && platform.StartsWith("macos")) return true;
        }

        return lib.Natives is not null && lib.Natives.ContainsKey(OsName());
    }

    /// <summary>取库的 (maven 相对路径, 下载地址, sha1, 大小)。</summary>
    public static (string Path, string? Url, string? Sha1, long Size) LibraryArtifact(LibEntry lib)
    {
        var baseUrl = (lib.Url ?? "").TrimEnd('/');

        if (IsNativeLib(lib) && lib.Natives is not null && lib.Natives.TryGetValue(OsName(), out var classifier))
        {
            if (lib.Classifiers is not null && lib.Classifiers.TryGetValue(classifier, out var nativeArt))
                return (nativeArt.Path, nativeArt.Url, nativeArt.Sha1, nativeArt.Size);

            var nativePath = MavenPath(lib.Name + ":" + classifier);
            return (nativePath, string.IsNullOrEmpty(baseUrl) ? null : baseUrl + "/" + nativePath, null, 0);
        }

        if (lib.Artifact is not null && !string.IsNullOrEmpty(lib.Artifact.Url))
            return (lib.Artifact.Path, lib.Artifact.Url, lib.Artifact.Sha1, lib.Artifact.Size);

        var path = MavenPath(lib.Name);
        return (path, string.IsNullOrEmpty(baseUrl) ? null : baseUrl + "/" + path, null, 0);
    }

    // ---------------------------------------------------------------- 占位符
    private static string Substitute(string value, IDictionary<string, string> map) =>
        Regex.Replace(value, @"\$\{([^}]+)\}", m => map.TryGetValue(m.Groups[1].Value, out var v) ? v : "");

    private static List<string> FlattenArgs(JsonArray? args, IDictionary<string, bool>? features)
    {
        var result = new List<string>();
        if (args is null) return result;
        foreach (var node in args)
        {
            switch (node)
            {
                case JsonValue value when value.TryGetValue<string>(out var text):
                    result.Add(text);
                    break;
                case JsonObject obj:
                    var rules = new List<Rule>();
                    if (obj["rules"] is JsonArray ruleArray)
                        foreach (var ruleNode in ruleArray)
                        {
                            if (ruleNode is not JsonObject ruleObj) continue;
                            var rule = new Rule { Action = ruleObj["action"]?.GetValue<string>() ?? "allow" };
                            if (ruleObj["os"] is JsonObject os)
                                rule.Os = new OsRule
                                {
                                    Name = os["name"]?.GetValue<string>(),
                                    Arch = os["arch"]?.GetValue<string>(),
                                    Version = os["version"]?.GetValue<string>(),
                                };
                            if (ruleObj["features"] is JsonObject feats)
                            {
                                rule.Features = new Dictionary<string, bool>();
                                foreach (var kv in feats)
                                    rule.Features[kv.Key] = kv.Value?.GetValue<bool>() ?? false;
                            }
                            rules.Add(rule);
                        }

                    if (!RulesAllow(rules, features)) break;
                    if (obj["value"] is JsonArray values)
                        foreach (var v in values)
                            if (v is JsonValue jv && jv.TryGetValue<string>(out var sv))
                                result.Add(sv);
                    else if (obj["value"] is JsonValue single && single.TryGetValue<string>(out var s))
                        result.Add(s);
                    break;
            }
        }

        return result;
    }

    private static List<string> SplitLegacyArgs(string raw)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;
        foreach (var ch in raw)
        {
            if (ch == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }

            if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    result.Add(current.ToString());
                    current.Clear();
                }

                continue;
            }

            current.Append(ch);
        }

        if (current.Length > 0) result.Add(current.ToString());
        return result;
    }

    public static string OfflineUuid(string player)
    {
        var digest = MD5.HashData(Encoding.UTF8.GetBytes("OfflinePlayer:" + player));
        digest[6] = (byte)((digest[6] & 0x0F) | 0x30);
        digest[8] = (byte)((digest[8] & 0x3F) | 0x80);
        return new Guid(digest).ToString();
    }

    public static List<string> BuildGameArgs(VersionMeta ver, AppConfig cfg, string player,
        string gameDir, string assetsDir)
    {
        var features = new Dictionary<string, bool>
        {
            ["is_demo_user"] = cfg.DemoMode,
            ["has_custom_resolution"] = cfg.CustomResolution,
            ["has_quick_plays_support"] = false,
            ["is_quick_play_singleplayer"] = false,
            ["is_quick_play_multiplayer"] = false,
            ["is_quick_play_realms"] = false,
        };

        var map = new Dictionary<string, string>
        {
            ["auth_player_name"] = player,
            ["version_name"] = ver.Id,
            ["game_directory"] = gameDir,
            ["assets_root"] = assetsDir,
            ["game_assets"] = Path.Combine(assetsDir, "virtual", "legacy"),
            ["assets_index_name"] = ver.AssetIndexId,
            ["auth_uuid"] = OfflineUuid(player),
            ["auth_access_token"] = "0",
            ["auth_session"] = "0",
            ["clientid"] = "",
            ["auth_xuid"] = "",
            ["user_type"] = "legacy",
            ["version_type"] = ver.Type,
            ["user_properties"] = "{}",
            ["resolution_width"] = cfg.Width.ToString(),
            ["resolution_height"] = cfg.Height.ToString(),
            ["quickPlayPath"] = Path.Combine(gameDir, "logs", "quickPlayPath.json"),
            ["quickPlaySingleplayer"] = "",
            ["quickPlayMultiplayer"] = "",
            ["quickPlayRealms"] = "",
        };

        var raw = ver.GameArgs is not null
            ? FlattenArgs(ver.GameArgs, features)
            : SplitLegacyArgs(ver.LegacyArgs ?? "");

        return raw.Select(a => Substitute(a, map)).ToList();
    }

    public static List<string> BuildJvmArgs(VersionMeta ver, AppConfig cfg, string nativesDir,
        string classpath, string gameDir, string jarVersion)
    {
        var memory = Math.Max(512, cfg.MemoryMb);
        var result = new List<string> { $"-Xmx{memory}M", $"-Xms{Math.Max(512, memory / 2)}M" };

        if (!string.IsNullOrWhiteSpace(cfg.ExtraJvm))
            result.AddRange(SplitLegacyArgs(cfg.ExtraJvm));

        var logFile = ver.LoggingFile;
        var map = new Dictionary<string, string>
        {
            ["natives_directory"] = nativesDir,
            ["launcher_name"] = "MineGo",
            ["launcher_version"] = "1.0.0",
            ["classpath"] = classpath,
            ["classpath_separator"] = Path.PathSeparator.ToString(),
            ["library_directory"] = Path.Combine(gameDir, "libraries"),
            ["version_name"] = jarVersion,
            ["primary_jar"] = Path.Combine(gameDir, "versions", ver.Id, ver.Id + ".jar"),
            ["path"] = logFile is null ? "" : Path.Combine(gameDir, "assets", "log_configs", logFile.Path),
        };

        if (ver.JvmArgs is not null)
        {
            var args = FlattenArgs(ver.JvmArgs, null).Select(a => Substitute(a, map)).ToList();
            if (!args.Any(a => a.Contains("java.library.path", StringComparison.Ordinal)))
                result.Add("-Djava.library.path=" + nativesDir);
            result.AddRange(args);
            return result;
        }

        result.Add("-Djava.library.path=" + nativesDir);
        result.Add("-cp");
        result.Add(classpath);
        return result;
    }
}
