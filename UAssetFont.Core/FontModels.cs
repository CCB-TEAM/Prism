namespace UAssetFont.Core;

public enum FontFileFormat
{
    Unknown,
    TrueType,
    OpenType,
    TrueTypeCollection,
}

/// <summary>TTF / OTF / TTC 文件本身的信息（字体家族、字形数等）。</summary>
public sealed record FontFileInfo(
    FontFileFormat Format,
    string? Family,
    string? Subfamily,
    string? FullName,
    string? PostScriptName,
    int GlyphCount,
    int WeightClass,
    bool IsBold,
    bool IsItalic,
    int ByteLength)
{
    public string FormatText => Format switch
    {
        FontFileFormat.TrueType => "TTF",
        FontFileFormat.OpenType => "OTF",
        FontFileFormat.TrueTypeCollection => "TTC",
        _ => "字体",
    };

    public string DisplayName
    {
        get
        {
            string? name = string.IsNullOrWhiteSpace(Family) ? FullName : Family;
            if (string.IsNullOrWhiteSpace(name))
                name = PostScriptName;
            if (string.IsNullOrWhiteSpace(name))
                name = "未知字体";

            return string.IsNullOrWhiteSpace(Subfamily) || name.Contains(Subfamily, StringComparison.OrdinalIgnoreCase)
                ? name
                : $"{name} {Subfamily}";
        }
    }

    public string StyleText
    {
        get
        {
            if (IsBold && IsItalic) return "粗斜体";
            if (IsBold) return "粗体";
            if (IsItalic) return "斜体";
            return "常规";
        }
    }
}

/// <summary>一个 UFontFace 资产的现状。</summary>
public sealed record FontFaceInfo(
    string ExportType,
    bool HasInlineData,
    bool IsCooked,
    int EmbeddedBytes,
    FontFileInfo? EmbeddedFont,
    string? SourceFilename,
    string? LoadingPolicy,
    string? Hint,
    string? Problem)
{
    public bool CanReplace => Problem is null;

    public string FormatText => EmbeddedFont?.FormatText ?? (HasInlineData ? "字体数据" : "无内嵌");

    public string DisplayName => EmbeddedFont?.DisplayName ?? "内嵌字体";
}

public sealed record FontFaceReplacement(
    byte[] Uasset,
    byte[] Uexp,
    FontFaceInfo Before,
    FontFaceInfo After,
    FontFileInfo NewFont);
