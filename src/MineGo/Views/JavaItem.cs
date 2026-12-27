using MineGo.Services;

namespace MineGo.Views;

/// <summary>给下拉框 / 列表用的 Java 展示项。</summary>
public sealed class JavaItem
{
    public JavaItem(JavaRuntime runtime, string source = "检测")
    {
        Runtime = runtime;
        Source = source;
    }

    public JavaRuntime Runtime { get; }
    public string Path => Runtime.Path;
    public int Major => Runtime.Major;
    public string Source { get; set; }

    public string MajorLabel => Major <= 0 ? "未知版本" : $"Java {Major}";
    public string SourceLabel => Source;

    /// <summary>缺少 jdk.unsupported 之类模块的精简运行时（Forge 会启动失败）。</summary>
    public bool Incomplete => !Runtime.Complete;
    public string HealthLabel => Incomplete ? "⚠ 精简运行时" : "";

    public override string ToString() => $"{MajorLabel} — {Path}";
}
