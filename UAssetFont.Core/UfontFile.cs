using System.Buffers.Binary;

namespace UAssetFont.Core;

/// <summary>外置的 <c>.ufont</c> 字体数据：<c>int32 字体长度 + 字体字节 + 可选的 4 字节字形缓存计数</c>。</summary>
public sealed record UfontContents(byte[] FontData, bool HasGeometryCount);

/// <summary>
/// 读写 UE 把 <c>FFontFaceData</c> 外置成同名 <c>.ufont</c> 时用的容器（例如 KARDS）。
/// 字体本身仍然是 TTF / OTF / TTC，只是前面多了一个 4 字节长度字段。
/// </summary>
public static class UfontFile
{
    private const int HeaderSize = sizeof(int);

    public static bool TryParse(byte[] data, out UfontContents contents, out string? error)
    {
        contents = default!;
        error = null;

        if (data is null || data.Length < HeaderSize + 12)
        {
            error = "不是 .ufont 容器（文件太短）。";
            return false;
        }

        int length = BinaryPrimitives.ReadInt32LittleEndian(data);
        if (length <= 0 || HeaderSize + (long) length > data.Length)
        {
            error = "不是 .ufont 容器（长度字段无效）。";
            return false;
        }

        int trailing = data.Length - HeaderSize - length;
        if (trailing is > 0 and < sizeof(int))
        {
            error = ".ufont 尾部的字形缓存字段不完整。";
            return false;
        }

        ReadOnlySpan<byte> font = data.AsSpan(HeaderSize, length);
        if (!FontFileInspector.LooksLikeFont(font))
        {
            error = "不是 .ufont 容器（字体数据不是 TTF / OTF / TTC）。";
            return false;
        }

        contents = new UfontContents(font.ToArray(), trailing >= sizeof(int));
        return true;
    }

    public static bool LooksLikeUfont(ReadOnlySpan<byte> data)
    {
        if (data.Length < HeaderSize + 12)
            return false;

        int length = BinaryPrimitives.ReadInt32LittleEndian(data);
        if (length <= 0 || HeaderSize + (long) length > data.Length)
            return false;

        int trailing = data.Length - HeaderSize - length;
        if (trailing is > 0 and < sizeof(int))
            return false;

        return FontFileInspector.LooksLikeFont(data.Slice(HeaderSize, length));
    }

    /// <summary>把字体字节包回 .ufont。尾部缓存按原文件的布局保留或省略。</summary>
    public static byte[] Wrap(byte[] fontBytes, bool includeGeometryCount)
    {
        ArgumentNullException.ThrowIfNull(fontBytes);

        int extra = includeGeometryCount ? sizeof(int) : 0;
        byte[] output = new byte[HeaderSize + fontBytes.Length + extra];
        BinaryPrimitives.WriteInt32LittleEndian(output, fontBytes.Length);
        fontBytes.CopyTo(output, HeaderSize);
        // 尾部 4 字节保持 0：换字体后旧的预处理字形几何必须作废。
        return output;
    }

    public static byte[] Replace(UfontContents original, byte[] fontBytes) =>
        Wrap(fontBytes, original.HasGeometryCount);

    public static FontFileInfo Inspect(byte[] data)
    {
        if (!TryParse(data, out UfontContents contents, out string? error))
            throw new InvalidDataException(error ?? "不是有效的 .ufont 文件。");

        return FontFileInspector.Inspect(contents.FontData);
    }

    public static bool TryInspect(
        byte[] data,
        out UfontContents? contents,
        out FontFileInfo? info,
        out string? error)
    {
        contents = null;
        info = null;

        if (!TryParse(data, out UfontContents parsed, out error))
            return false;

        if (!FontFileInspector.TryInspect(parsed.FontData, out info, out error))
            return false;

        contents = parsed;
        return true;
    }
}
