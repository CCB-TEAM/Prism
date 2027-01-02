using System.Buffers.Binary;
using System.Text;

namespace UAssetFont.Core;

/// <summary>
/// 读取 TTF / OTF / TTC 的 SFNT 头部，拿到字体家族、字重与字形数。
/// 只在内存里解析表目录与 name / OS2 / head / maxp，不解字形、不需要任何外部库。
/// </summary>
public static class FontFileInspector
{
    private readonly record struct Table(int Offset, int Length);

    public static bool LooksLikeFont(ReadOnlySpan<byte> data) => TryReadHeader(data, out _, out _);

    public static FontFileInfo Inspect(byte[] data)
    {
        if (!TryInspect(data, out FontFileInfo? info, out string? error) || info is null)
        {
            throw new InvalidDataException(error ?? "这不是有效的 TTF / OTF 字体文件。");
        }

        return info;
    }

    public static bool TryInspect(byte[] data, out FontFileInfo? info, out string? error)
    {
        info = null;
        error = null;

        if (data is null || data.Length == 0)
        {
            error = "字体文件是空的。";
            return false;
        }

        if (!TryReadHeader(data, out _, out FontFileFormat format))
        {
            error = "不是有效的 TTF / OTF 字体文件（缺少 SFNT 文件头）。";
            return false;
        }

        if (!TryReadTables(data, out Dictionary<uint, Table> tables, out error))
            return false;

        string? family = null;
        string? subfamily = null;
        string? fullName = null;
        string? postScriptName = null;
        if (tables.TryGetValue(Tag("name"), out Table nameTable))
        {
            family = ReadName(data, nameTable, 1);
            subfamily = ReadName(data, nameTable, 2);
            fullName = ReadName(data, nameTable, 4);
            postScriptName = ReadName(data, nameTable, 6);
        }

        int weight = 400;
        bool bold = false;
        bool italic = false;
        if (tables.TryGetValue(Tag("OS/2"), out Table os2) && os2.Length >= 64)
        {
            weight = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(os2.Offset + 4));
            ushort selection = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(os2.Offset + 62));
            bold = (selection & 0x0020) != 0;
            italic = (selection & 0x0001) != 0;
        }

        if (tables.TryGetValue(Tag("head"), out Table head) && head.Length >= 46)
        {
            ushort macStyle = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(head.Offset + 44));
            bold |= (macStyle & 0x0001) != 0;
            italic |= (macStyle & 0x0002) != 0;
        }

        if (weight >= 600)
            bold = true;

        if (subfamily is not null)
        {
            bold |= subfamily.Contains("Bold", StringComparison.OrdinalIgnoreCase);
            italic |= subfamily.Contains("Italic", StringComparison.OrdinalIgnoreCase) ||
                      subfamily.Contains("Oblique", StringComparison.OrdinalIgnoreCase);
        }

        int glyphCount = 0;
        if (tables.TryGetValue(Tag("maxp"), out Table maxp) && maxp.Length >= 6)
        {
            glyphCount = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(maxp.Offset + 4));
        }

        info = new FontFileInfo(
            format,
            Clean(family),
            Clean(subfamily),
            Clean(fullName),
            Clean(postScriptName),
            glyphCount,
            weight,
            bold,
            italic,
            data.Length);
        return true;
    }

    public static FontFileInfo InspectFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path))
            throw new FileNotFoundException("找不到字体文件。", path);

        return Inspect(File.ReadAllBytes(path));
    }

    public static bool TryInspectFile(string path, out FontFileInfo? info, out string? error)
    {
        info = null;
        error = null;
        try
        {
            info = InspectFile(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 返回 <paramref name="text"/> 里字体 cmap 映射不到字形的字符，保持原顺序并去重。
    /// 解析不了 cmap 时按“全部缺失”处理：宁可提示缺字，也不要误报支持。
    /// </summary>
    public static IReadOnlyList<char> GetMissingCharacters(byte[] data, string text)
    {
        if (string.IsNullOrEmpty(text))
            return [];

        var required = new List<char>();
        var seen = new HashSet<char>();
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c))
                continue;
            if (seen.Add(c))
                required.Add(c);
        }

        if (required.Count == 0)
            return [];

        if (data is null ||
            !TryReadTables(data, out Dictionary<uint, Table> tables, out _) ||
            !tables.TryGetValue(Tag("cmap"), out Table cmap))
        {
            return required;
        }

        var missing = new List<char>();
        foreach (char c in required)
        {
            if (!CmapMapsCharacter(data, cmap, c))
                missing.Add(c);
        }

        return missing;
    }

    private static bool CmapMapsCharacter(byte[] data, Table cmap, int codePoint)
    {
        if (cmap.Length < 4 || cmap.Offset < 0 || cmap.Offset + cmap.Length > data.Length)
            return false;

        int start = cmap.Offset;
        int end = cmap.Offset + cmap.Length;
        int count = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(start + 2));
        for (int i = 0; i < count; i++)
        {
            int record = start + 4 + i * 8;
            if (record + 8 > end)
                break;

            int platform = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(record));
            int encoding = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(record + 2));
            uint relative = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(record + 4));
            if (relative > int.MaxValue)
                continue;

            int subtable = start + (int) relative;
            if (subtable < start || subtable + 2 > end)
                continue;

            if (!IsUnicodeCmap(platform, encoding))
                continue;

            int format = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(subtable));
            bool symbol = platform == 3 && encoding == 0;
            if (CmapSubtableMaps(data, subtable, format, codePoint, end) ||
                (symbol && codePoint <= 0xFF && CmapSubtableMaps(data, subtable, format, 0xF000 + codePoint, end)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsUnicodeCmap(int platform, int encoding) =>
        platform == 0 ||
        (platform == 3 && encoding is 1 or 10) ||
        (platform == 3 && encoding == 0) ||
        (platform == 1 && encoding == 0);

    private static bool CmapSubtableMaps(byte[] data, int offset, int format, int codePoint, int cmapEnd)
    {
        switch (format)
        {
            case 0:
                return codePoint is >= 0 and < 256 &&
                       offset + 6 + 256 <= cmapEnd &&
                       data[offset + 6 + codePoint] != 0;

            case 4:
                return CmapFormat4Maps(data, offset, codePoint, cmapEnd);

            case 6:
            {
                if (offset + 10 > cmapEnd)
                    return false;
                int first = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset + 6));
                int count = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset + 8));
                if (codePoint < first || codePoint >= first + count)
                    return false;
                int glyphOffset = offset + 10 + (codePoint - first) * 2;
                return glyphOffset + 2 <= cmapEnd &&
                       glyphOffset + 2 <= data.Length &&
                       BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(glyphOffset)) != 0;
            }

            case 12:
            case 13:
                return CmapFormat12Maps(data, offset, format, codePoint, cmapEnd);

            default:
                return false;
        }
    }

    private static bool CmapFormat4Maps(byte[] data, int offset, int codePoint, int cmapEnd)
    {
        if (codePoint is < 0 or > 0xFFFF || offset + 14 > cmapEnd)
            return false;

        int length = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset + 2));
        if (length < 14)
            return false;
        int tableEnd = Math.Min(offset + length, cmapEnd);
        if (tableEnd > data.Length)
            return false;

        int segmentCount = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset + 6)) / 2;
        if (segmentCount == 0)
            return false;

        int endCodes = offset + 14;
        int startCodes = endCodes + segmentCount * 2 + 2;
        int deltas = startCodes + segmentCount * 2;
        int rangeOffsets = deltas + segmentCount * 2;
        if (rangeOffsets + segmentCount * 2 > tableEnd)
            return false;

        int low = 0;
        int high = segmentCount - 1;
        while (low <= high)
        {
            int mid = (low + high) / 2;
            int segmentEnd = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(endCodes + mid * 2));
            if (codePoint > segmentEnd)
            {
                low = mid + 1;
                continue;
            }

            int segmentStart = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(startCodes + mid * 2));
            if (codePoint < segmentStart)
            {
                high = mid - 1;
                continue;
            }

            int delta = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(deltas + mid * 2));
            int rangeOffset = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(rangeOffsets + mid * 2));
            if (rangeOffset == 0)
                return ((codePoint + delta) & 0xFFFF) != 0;

            int glyphOffset = rangeOffsets + mid * 2 + rangeOffset + (codePoint - segmentStart) * 2;
            if (glyphOffset + 2 > tableEnd || glyphOffset + 2 > data.Length)
                return false;

            int glyph = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(glyphOffset));
            return glyph != 0 && ((glyph + delta) & 0xFFFF) != 0;
        }

        return false;
    }

    private static bool CmapFormat12Maps(byte[] data, int offset, int format, int codePoint, int cmapEnd)
    {
        if (codePoint < 0 || offset + 16 > cmapEnd)
            return false;

        uint length = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset + 4));
        if (length < 16 || length > int.MaxValue)
            return false;

        int tableEnd = Math.Min(offset + (int) length, cmapEnd);
        uint groupCount = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset + 12));
        if (groupCount > (uint) ((tableEnd - offset - 16) / 12))
            return false;

        uint target = (uint) codePoint;
        int low = 0;
        int high = (int) groupCount - 1;
        while (low <= high)
        {
            int mid = low + (high - low) / 2;
            int group = offset + 16 + mid * 12;
            uint groupStart = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(group));
            uint groupEnd = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(group + 4));
            if (target < groupStart)
            {
                high = mid - 1;
            }
            else if (target > groupEnd)
            {
                low = mid + 1;
            }
            else
            {
                uint startGlyph = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(group + 8));
                uint glyph = format == 13 ? startGlyph : startGlyph + (target - groupStart);
                return glyph != 0;
            }
        }

        return false;
    }

    private static bool TryReadTables(byte[] data, out Dictionary<uint, Table> tables, out string? error)
    {
        tables = [];
        error = null;

        if (data is null || data.Length == 0)
        {
            error = "字体文件是空的。";
            return false;
        }

        if (!TryReadHeader(data, out int sfntOffset, out _))
        {
            error = "不是有效的 TTF / OTF 字体文件（缺少 SFNT 文件头）。";
            return false;
        }

        if (sfntOffset + 12 > data.Length)
        {
            error = "字体文件被截断（表目录不完整）。";
            return false;
        }

        int tableCount = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(sfntOffset + 4));
        if (tableCount == 0 || tableCount > 4096 || sfntOffset + 12 + tableCount * 16 > data.Length)
        {
            error = "字体文件的表目录无效。";
            return false;
        }

        tables = new Dictionary<uint, Table>(tableCount);
        for (int i = 0; i < tableCount; i++)
        {
            int record = sfntOffset + 12 + i * 16;
            uint tag = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(record));
            uint offset = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(record + 8));
            uint length = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(record + 12));
            if (offset > int.MaxValue || length > int.MaxValue || (ulong) offset + length > (ulong) data.Length)
                continue;

            tables[tag] = new Table((int) offset, (int) length);
        }

        if (tables.Count == 0)
        {
            error = "字体文件里没有任何可读的表。";
            return false;
        }

        return true;
    }

    private static bool TryReadHeader(ReadOnlySpan<byte> data, out int sfntOffset, out FontFileFormat format)
    {
        sfntOffset = 0;
        format = FontFileFormat.Unknown;
        if (data.Length < 12)
            return false;

        uint tag = BinaryPrimitives.ReadUInt32BigEndian(data);
        switch (tag)
        {
            case 0x00010000:
            case 0x74727565: // "true"
                format = FontFileFormat.TrueType;
                return true;
            case 0x4F54544F: // "OTTO"
                format = FontFileFormat.OpenType;
                return true;
            case 0x74746366: // "ttcf"
                if (data.Length < 16)
                    return false;
                uint fontCount = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(8));
                if (fontCount == 0)
                    return false;
                uint firstOffset = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(12));
                if (firstOffset > int.MaxValue || firstOffset + 12 > data.Length)
                    return false;
                sfntOffset = (int) firstOffset;
                format = FontFileFormat.TrueTypeCollection;
                return true;
            default:
                return false;
        }
    }

    private static string? ReadName(byte[] data, Table table, int nameId)
    {
        if (table.Length < 6)
            return null;

        int start = table.Offset;
        int end = table.Offset + table.Length;
        int count = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(start + 2));
        int stringOffset = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(start + 4));
        int strings = start + stringOffset;
        if (count > 4096 || strings > end)
            return null;

        string? best = null;
        int bestScore = -1;
        for (int i = 0; i < count; i++)
        {
            int record = start + 6 + i * 12;
            if (record + 12 > end)
                break;

            int platform = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(record));
            int language = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(record + 4));
            int id = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(record + 6));
            int length = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(record + 8));
            int offset = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(record + 10));
            if (id != nameId || length == 0)
                continue;

            int valueStart = strings + offset;
            if (valueStart + length > end)
                continue;

            string value;
            try
            {
                ReadOnlySpan<byte> bytes = data.AsSpan(valueStart, length);
                if (platform == 3 || platform == 0)
                {
                    value = Encoding.BigEndianUnicode.GetString(bytes);
                }
                else if (platform == 1)
                {
                    value = Encoding.Latin1.GetString(bytes);
                }
                else
                {
                    continue;
                }
            }
            catch (ArgumentException)
            {
                continue;
            }

            value = value.TrimEnd('\0').Trim();
            if (value.Length == 0)
                continue;

            int score = platform switch
            {
                3 when language == 0x0409 => 5,
                3 => 4,
                0 => 3,
                1 when language == 0 => 2,
                1 => 1,
                _ => 0,
            };
            if (score > bestScore)
            {
                bestScore = score;
                best = value;
            }
        }

        return best;
    }

    private static uint Tag(string text) =>
        ((uint) text[0] << 24) | ((uint) text[1] << 16) | ((uint) text[2] << 8) | text[3];

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
