using System.Buffers.Binary;
using UAssetAPI;
using UAssetAPI.CustomVersions;
using UAssetAPI.ExportTypes;
using UAssetAPI.PropertyTypes.Objects;
using UAssetAPI.UnrealTypes;
using UAssetAPI.Unversioned;

namespace UAssetFont.Core;

/// <summary>
/// 替换 UFontFace 资产里内嵌的字体文件（TTF / OTF / TTC）。
///
/// UFontFace 的字体数据不在常规属性区，而是跟在导出属性之后的尾部数据里：
/// <c>[bool bCooked]</c>（UE5.0 起）→ <c>bool bSaveInlineData</c> → 字体字节数组 →
/// （新版）预处理的字形几何。替换时只重写这一段，属性与导出表结构保持不动，
/// 旧的预处理几何一并清空，让引擎按新字体重新生成。
/// </summary>
public static class FontFacePatcher
{
    /// <summary>FUE5MainStreamObjectVersion.AddedCookedBoolFontFaceAssets 的序号。</summary>
    private const int AddedCookedBoolFontFaceAssetsVersion = 11;

    private const string ExportClassName = "FontFace";

    public static FontFaceInfo Inspect(string uassetPath, string? usmapPath = null)
    {
        var (asset, export) = Load(uassetPath, usmapPath);
        return Describe(asset, export);
    }

    /// <summary>把新的字体文件写进 UFontFace，返回重建后的 .uasset / .uexp。</summary>
    public static FontFaceReplacement Replace(string uassetPath, byte[] fontBytes, string? usmapPath = null)
    {
        ArgumentNullException.ThrowIfNull(fontBytes);

        FontFileInfo newFont = FontFileInspector.Inspect(fontBytes);
        var (asset, export) = Load(uassetPath, usmapPath);
        FontFaceInfo before = Describe(asset, export);
        if (before.Problem is not null)
            throw new InvalidOperationException(before.Problem);

        if (!TryParseExtras(asset, export.Extras, out FontFaceExtras extras, out string? error))
            throw new InvalidOperationException(error ?? "UFontFace 的尾部数据无法解析。");

        if (!extras.HasInlineData)
        {
            throw new InvalidOperationException(
                "这个 FontFace 资产没有内嵌字体数据（字体来自外部 .ttf/.otf 文件），请到浏览页直接选中那个字体文件加入替换。");
        }

        export.Extras = BuildExtras(
            extras.HasCookedFlag,
            extras.IsCooked,
            fontBytes,
            extras.HasGeometryFlag);

        var (uasset, uexp) = WriteAsset(asset);
        FontFaceInfo after = before with
        {
            HasInlineData = true,
            EmbeddedBytes = fontBytes.Length,
            EmbeddedFont = newFont,
            Hint = null,
        };

        return new FontFaceReplacement(uasset, uexp, before, after, newFont);
    }

    /// <summary>UFontFace 尾部数据的布局（bCooked / bSaveInlineData / 字体数据）。</summary>
    public sealed record FontFaceExtras(
        bool HasCookedFlag,
        bool IsCooked,
        bool HasInlineData,
        byte[]? FontData,
        bool HasGeometryFlag);

    /// <summary>解析 UFontFace 的尾部数据；版本判断与 CUE4Parse 的 UFontFace 读取一致。</summary>
    public static bool TryParseExtras(
        UAsset asset,
        byte[]? extras,
        out FontFaceExtras result,
        out string? error)
    {
        result = default!;
        error = null;

        if (extras is null || extras.Length == 0)
        {
            error = "UFontFace 的尾部数据为空。";
            return false;
        }

        bool hasCookedFlag = UsesCookedBool(asset);
        bool hasGeometryFlag = UsesPreprocessedGeometry(asset);
        int position = 0;

        bool isCooked = true;
        if (hasCookedFlag)
        {
            if (position + 4 > extras.Length)
            {
                error = "UFontFace 的尾部数据太短（缺少 bCooked）。";
                return false;
            }

            isCooked = ReadBool(extras.AsSpan(position), out bool ok, "bCooked", out error);
            if (!ok)
                return false;
            position += 4;
        }

        if (position + 4 > extras.Length)
        {
            error = "UFontFace 的尾部数据太短（缺少 bSaveInlineData）。";
            return false;
        }

        bool saveInline = ReadBool(extras.AsSpan(position), out bool inlineOk, "bSaveInlineData", out error);
        if (!inlineOk)
            return false;
        position += 4;
        byte[]? fontData = null;
        if (saveInline)
        {
            if (position + 4 > extras.Length)
            {
                error = "UFontFace 的字体长度字段缺失。";
                return false;
            }

            int length = BinaryPrimitives.ReadInt32LittleEndian(extras.AsSpan(position));
            position += 4;
            if (length < 0 || position + length > extras.Length)
            {
                error = $"UFontFace 的字体数据长度异常（{length} 字节）。";
                return false;
            }

            fontData = extras.AsSpan(position, length).ToArray();
            position += length;
        }

        // position 之后是（可能存在的）预处理字形几何；替换时会整段丢弃并写 0 个。
        result = new FontFaceExtras(hasCookedFlag, isCooked, saveInline, fontData, hasGeometryFlag);
        return true;
    }

    /// <summary>按原资产的版本布局重新拼尾部数据。</summary>
    public static byte[] BuildExtras(
        bool hasCookedFlag,
        bool isCooked,
        byte[] fontData,
        bool hasGeometryFlag)
    {
        ArgumentNullException.ThrowIfNull(fontData);

        using var stream = new MemoryStream(fontData.Length + 16);
        using var writer = new BinaryWriter(stream);
        if (hasCookedFlag)
            writer.Write(isCooked ? 1 : 0);
        writer.Write(1);
        writer.Write(fontData.Length);
        writer.Write(fontData);
        if (hasGeometryFlag)
            writer.Write(0);
        writer.Flush();
        return stream.ToArray();
    }

    /// <summary>UE 的布尔值在 FArchive 里是 4 字节 int32，不是 1 字节。</summary>
    private static bool ReadBool(ReadOnlySpan<byte> bytes, out bool ok, string name, out string? error)
    {
        int value = BinaryPrimitives.ReadInt32LittleEndian(bytes);
        if (value is 0 or 1)
        {
            ok = true;
            error = null;
            return value == 1;
        }

        ok = false;
        error = $"UFontFace 的 {name} 字段不是有效布尔值（{value}）。";
        return false;
    }

    private static FontFaceInfo Describe(UAsset asset, NormalExport export)
    {
        string exportType = export.GetExportClassType()?.ToString() ?? ExportClassName;
        string? sourceFilename = GetText(export, "SourceFilename");
        string? loadingPolicy = GetText(export, "LoadingPolicy");
        string? hinting = GetText(export, "Hinting");

        if (!TryParseExtras(asset, export.Extras, out FontFaceExtras extras, out string? error))
        {
            return new FontFaceInfo(
                exportType,
                HasInlineData: false,
                IsCooked: false,
                EmbeddedBytes: 0,
                EmbeddedFont: null,
                sourceFilename,
                loadingPolicy,
                hinting,
                Problem: error);
        }

        byte[]? data = extras.FontData;
        int bytes = data?.Length ?? 0;
        FontFileInfo? embedded = null;
        string? fontError = null;
        if (data is { Length: > 0 })
        {
            if (!FontFileInspector.TryInspect(data, out embedded, out fontError))
                embedded = null;
        }

        string? problem = null;
        if (!extras.HasInlineData)
        {
            problem = "这个 FontFace 资产没有内嵌字体数据（字体来自外部 .ttf/.otf 文件），请到浏览页直接选中那个字体文件加入替换。";
        }
        else if (bytes == 0)
        {
            problem = "这个 FontFace 资产的内嵌字体数据是空的。";
        }

        return new FontFaceInfo(
            exportType,
            extras.HasInlineData,
            extras.IsCooked,
            bytes,
            embedded,
            sourceFilename,
            loadingPolicy,
            // 字体数据存在但认不出格式（少见）时仍然允许替换，只把原因放进提示。
            embedded is null && fontError is not null && bytes > 0 ? $"原字体无法识别：{fontError}" : hinting,
            problem);
    }

    private static (UAsset Asset, NormalExport Export) Load(string uassetPath, string? usmapPath)
    {
        var full = Path.GetFullPath(uassetPath);
        if (!File.Exists(full))
            throw new FileNotFoundException("找不到 .uasset。", full);

        var mappings = string.IsNullOrWhiteSpace(usmapPath) ? null : new Usmap(Path.GetFullPath(usmapPath));
        UAsset asset;
        try
        {
            asset = new UAsset(full, EngineVersion.VER_UE5_6, mappings);
        }
        catch (Exception ex) when (mappings is null &&
                                   (ex.Message.Contains("mapping", StringComparison.OrdinalIgnoreCase) ||
                                    ex.Message.Contains("unversioned", StringComparison.OrdinalIgnoreCase) ||
                                    ex is NullReferenceException))
        {
            throw new InvalidOperationException(
                "字体资产加载失败。它可能使用 unversioned 属性，需要先在设置页选择映射文件（.usmap）再重试。" +
                Environment.NewLine + ex.Message, ex);
        }

        Export? fontExport = asset.Exports
            .FirstOrDefault(candidate =>
                string.Equals(candidate.GetExportClassType()?.ToString(), ExportClassName, StringComparison.Ordinal));

        if (fontExport is null)
        {
            if (asset.HasUnversionedProperties && mappings is null)
            {
                throw new InvalidOperationException(
                    "字体资产用的是 unversioned 属性，需要先在设置页选择映射文件（.usmap）才能解析并替换。");
            }

            throw new InvalidOperationException(
                "这个文件不是 UFontFace 导出。请选字体引用的 FontFace 资产，或直接选包里的 .ttf / .otf 文件。");
        }

        if (fontExport is not NormalExport normalExport)
        {
            if (asset.HasUnversionedProperties && mappings is null)
            {
                throw new InvalidOperationException(
                    "字体资产用的是 unversioned 属性，需要先在设置页选择映射文件（.usmap）才能解析并替换。");
            }

            throw new InvalidOperationException("UFontFace 资产解析失败（属性表无法读取）。");
        }

        return (asset, normalExport);
    }

    private static bool UsesCookedBool(UAsset asset)
    {
        int version = asset.GetCustomVersion("FUE5MainStreamObjectVersion");
        if (version >= 0)
            return version >= AddedCookedBoolFontFaceAssetsVersion;

        // 与 CUE4Parse 一致：没有该自定义版本时按引擎代际兜底，UE5 起都带 bCooked。
        return asset.ObjectVersionUE5 >= ObjectVersionUE5.INITIAL_VERSION;
    }

    private static bool UsesPreprocessedGeometry(UAsset asset)
    {
        int version = (int) asset.GetCustomVersion<FFortniteMainBranchObjectVersion>();
        if (version >= 0)
        {
            return version >= (int) FFortniteMainBranchObjectVersion.AddedPreprocessedFontGeometry;
        }

        // 与 CUE4Parse 的兜底一致：该字段是 UE5.7 才加进 FFontFaceData 的。
        return asset.GetEngineVersion() >= EngineVersion.VER_UE5_7;
    }

    private static string? GetText(NormalExport export, string name)
    {
        foreach (var property in export.Data)
        {
            if (!string.Equals(property.Name.ToString(), name, StringComparison.Ordinal))
                continue;

            switch (property)
            {
                case StrPropertyData text when !string.IsNullOrWhiteSpace(text.Value?.ToString()):
                    return text.Value!.ToString();
                case EnumPropertyData { Value: not null } enumValue:
                    return enumValue.Value.ToString();
                case BytePropertyData { ByteType: BytePropertyType.FName, EnumValue: not null } byteName:
                    return byteName.EnumValue.ToString();
                case BytePropertyData { ByteType: BytePropertyType.Byte } byteValue:
                    Type enumType = name == "Hinting" ? typeof(EFontHintingText) : typeof(EFontLoadingPolicyText);
                    return Enum.GetName(enumType, byteValue.Value);
            }
        }

        return null;
    }

    private static (byte[] Uasset, byte[] Uexp) WriteAsset(UAsset asset)
    {
        var temp = Path.Combine(Path.GetTempPath(), "prism-fontface", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            string path = Path.Combine(temp, "patched.uasset");
            asset.Write(path);
            string uexpPath = Path.ChangeExtension(path, ".uexp");
            if (!File.Exists(path) || !File.Exists(uexpPath))
                throw new IOException("UAssetAPI 没有写出 .uasset/.uexp。");

            return (File.ReadAllBytes(path), File.ReadAllBytes(uexpPath));
        }
        finally
        {
            try
            {
                Directory.Delete(temp, true);
            }
            catch
            {
                // 临时目录残留不影响结果
            }
        }
    }

    // 只用于把字节值映射成可读名字。
    private enum EFontLoadingPolicyText
    {
        LazyLoad,
        Stream,
        Inline,
    }

    private enum EFontHintingText
    {
        Default,
        Auto,
        AutoLight,
        Monochrome,
        None,
    }
}
