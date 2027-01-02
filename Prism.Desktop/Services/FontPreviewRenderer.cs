using SkiaSharp;

namespace Prism.Desktop.Services;

/// <summary>
/// 把字体文件按固定示例文字栅格化成 PNG。
///
/// 不把字体装进 Avalonia 的字体系统：Avalonia 的 <c>FontFamily</c> 需要预先注册资源，
/// 运行时加载任意字体并回收都不方便。这里直接用 Skia 从内存建 <c>SKTypeface</c>，
/// 画到小画布上再交给预览栏的图片控件显示，桌面与 Android 共用同一套代码。
/// </summary>
public static class FontPreviewRenderer
{
    private const float Padding = 24f;
    private const float FontSize = 64f;
    private const float MinWidth = 560f;
    private const float Scale = 2f;

    /// <summary>
    /// 渲染字体预览。失败时返回 false 并给出原因，不会抛出。
    /// </summary>
    public static bool TryRenderPng(byte[] fontData, string sampleText, out byte[] png, out string? error)
    {
        png = [];
        error = null;
        if (fontData is null || fontData.Length == 0)
        {
            error = "字体数据为空。";
            return false;
        }

        try
        {
            using var fontStream = new MemoryStream(fontData, writable: false);
            using SKTypeface? typeface = SKTypeface.FromStream(fontStream);
            if (typeface is null)
            {
                error = "无法从字体数据创建字形。";
                return false;
            }

            string[] lines = (sampleText ?? string.Empty)
                .Replace("\r\n", "\n", StringComparison.Ordinal)
                .Replace('\r', '\n')
                .Split('\n');
            if (lines.Length == 0)
                lines = [string.Empty];

            using var font = new SKFont(typeface, FontSize);
            using var paint = new SKPaint
            {
                IsAntialias = true,
                Color = new SKColor(0x33, 0x32, 0x2E),
            };

            float maxWidth = 0f;
            foreach (string line in lines)
            {
                maxWidth = Math.Max(maxWidth, font.MeasureText(line, paint));
            }

            SKFontMetrics metrics = font.Metrics;
            float ascent = float.IsFinite(metrics.Ascent) && metrics.Ascent < 0 ? metrics.Ascent : -FontSize * 0.8f;
            float descent = float.IsFinite(metrics.Descent) && metrics.Descent > 0 ? metrics.Descent : FontSize * 0.2f;
            float lineHeight = Math.Clamp((descent - ascent) * 1.18f, FontSize * 1.15f, FontSize * 2f);

            float logicalWidth = Math.Max(MinWidth, maxWidth + Padding * 2);
            float logicalHeight = lineHeight * lines.Length + Padding * 2;
            int width = Math.Max(1, (int) Math.Ceiling(logicalWidth * Scale));
            int height = Math.Max(1, (int) Math.Ceiling(logicalHeight * Scale));

            using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(SKColors.White);
            canvas.Scale(Scale);

            for (int i = 0; i < lines.Length; i++)
            {
                float baseline = Padding - ascent + i * lineHeight;
                canvas.DrawText(lines[i], Padding, baseline, font, paint);
            }

            canvas.Flush();
            using SKImage image = SKImage.FromBitmap(bitmap);
            using SKData? encoded = image.Encode(SKEncodedImageFormat.Png, 100);
            if (encoded is null || encoded.Size == 0)
            {
                error = "无法编码字体预览图片。";
                return false;
            }

            png = encoded.ToArray();
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}
