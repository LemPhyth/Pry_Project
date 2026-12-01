using Avalonia.Media.Imaging;
using SkiaSharp;

namespace Pry.App.Services;

/// <summary>
/// Pure geometry and transform math for interactive circular avatar cropping.
/// Keeps the source image completely covering the square crop viewport at all times.
/// </summary>
public static class AvatarCropTransform
{
    public const double MinZoom = 1.0;
    public const double MaxZoom = 4.0;

    public static double ClampZoom(double zoom) => Math.Clamp(zoom, MinZoom, MaxZoom);

    public static double BaseScale(int sourceWidth, int sourceHeight, double viewportSize)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0 || viewportSize <= 0) return 1.0;
        return viewportSize / Math.Min(sourceWidth, sourceHeight);
    }

    public static double Scale(int sourceWidth, int sourceHeight, double viewportSize, double zoom)
        => BaseScale(sourceWidth, sourceHeight, viewportSize) * ClampZoom(zoom);

    public static (double OffsetX, double OffsetY) ClampOffset(
        int sourceWidth,
        int sourceHeight,
        double viewportSize,
        double zoom,
        double offsetX,
        double offsetY)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0 || viewportSize <= 0) return (0, 0);
        var scale = Scale(sourceWidth, sourceHeight, viewportSize, zoom);
        var maxX = Math.Max(0.0, (sourceWidth * scale - viewportSize) / 2.0);
        var maxY = Math.Max(0.0, (sourceHeight * scale - viewportSize) / 2.0);
        return (Math.Clamp(offsetX, -maxX, maxX), Math.Clamp(offsetY, -maxY, maxY));
    }

    /// <summary>
    /// Computes the new pan offset when zooming around a point (anchorRelX, anchorRelY)
    /// measured relative to the viewport center, so the pixel under the cursor stays stationary.
    /// </summary>
    public static (double Zoom, double OffsetX, double OffsetY) ZoomAroundPoint(
        int sourceWidth,
        int sourceHeight,
        double viewportSize,
        double currentZoom,
        double newZoom,
        double offsetX,
        double offsetY,
        double anchorRelX = 0,
        double anchorRelY = 0)
    {
        var oldZ = ClampZoom(currentZoom);
        var nextZ = ClampZoom(newZoom);
        var ratio = nextZ / oldZ;
        var nextX = offsetX * ratio + anchorRelX * (1.0 - ratio);
        var nextY = offsetY * ratio + anchorRelY * (1.0 - ratio);
        var (clampedX, clampedY) = ClampOffset(sourceWidth, sourceHeight, viewportSize, nextZ, nextX, nextY);
        return (nextZ, clampedX, clampedY);
    }

    public static (double Left, double Top, double Width, double Height) ComputeDrawRect(
        int sourceWidth,
        int sourceHeight,
        double viewportSize,
        double zoom,
        double offsetX,
        double offsetY)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0 || viewportSize <= 0)
            return (0, 0, Math.Max(0, viewportSize), Math.Max(0, viewportSize));

        var scale = Scale(sourceWidth, sourceHeight, viewportSize, zoom);
        var (cx, cy) = ClampOffset(sourceWidth, sourceHeight, viewportSize, zoom, offsetX, offsetY);
        var w = sourceWidth * scale;
        var h = sourceHeight * scale;
        var left = (viewportSize - w) / 2.0 + cx;
        var top = (viewportSize - h) / 2.0 + cy;
        return (left, top, w, h);
    }

    public static (double X, double Y, double Size) ComputeSourceCropRect(
        int sourceWidth,
        int sourceHeight,
        double viewportSize,
        double zoom,
        double offsetX,
        double offsetY)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0 || viewportSize <= 0) return (0, 0, 0);
        var scale = Scale(sourceWidth, sourceHeight, viewportSize, zoom);
        var (left, top, _, _) = ComputeDrawRect(sourceWidth, sourceHeight, viewportSize, zoom, offsetX, offsetY);
        var minEdge = (double)Math.Min(sourceWidth, sourceHeight);
        var srcSize = Math.Clamp(viewportSize / scale, 1.0, minEdge);
        var srcX = Math.Clamp(-left / scale, 0.0, Math.Max(0.0, sourceWidth - srcSize));
        var srcY = Math.Clamp(-top / scale, 0.0, Math.Max(0.0, sourceHeight - srcSize));
        return (srcX, srcY, srcSize);
    }

    public static int ComputeOutputSize(double sourceCropSize, int minOutputPx = 256, int maxOutputPx = 1024)
    {
        var min = Math.Max(16, minOutputPx);
        var max = Math.Max(min, maxOutputPx);
        return Math.Clamp((int)Math.Round(sourceCropSize), min, max);
    }
}

public sealed record AvatarPreviewData(Bitmap Bitmap, int NaturalWidth, int NaturalHeight) : IDisposable
{
    public void Dispose() => Bitmap.Dispose();
}

/// <summary>
/// High-resolution lossless avatar decoder & cropper powered by SkiaSharp,
/// with full EXIF orientation normalization so rotated photos never appear sideways.
/// </summary>
public static class AvatarCropEngine
{
    public const int DefaultMinOutputPx = 256;
    public const int DefaultMaxOutputPx = 1024;
    public const int DefaultPreviewMaxEdgePx = 1200;

    public static SKBitmap? DecodeWithExifOrientation(byte[] sourceBytes)
    {
        if (sourceBytes is null || sourceBytes.Length == 0) return null;

        try
        {
            using var data = SKData.CreateCopy(sourceBytes);
            using var codec = SKCodec.Create(data);
            if (codec is null)
                return SKBitmap.Decode(sourceBytes);

            var rawInfo = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            var raw = new SKBitmap(rawInfo);
            var result = codec.GetPixels(rawInfo, raw.GetPixels());
            if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
            {
                raw.Dispose();
                return SKBitmap.Decode(sourceBytes);
            }

            if (codec.EncodedOrigin == SKEncodedOrigin.TopLeft)
                return raw;

            try
            {
                return ApplyOrientation(raw, codec.EncodedOrigin);
            }
            finally
            {
                raw.Dispose();
            }
        }
        catch
        {
            try { return SKBitmap.Decode(sourceBytes); }
            catch { return null; }
        }
    }

    public static AvatarPreviewData? LoadPreview(byte[] sourceBytes, int maxPreviewEdgePx = DefaultPreviewMaxEdgePx)
    {
        using var full = DecodeWithExifOrientation(sourceBytes);
        if (full is null || full.Width <= 0 || full.Height <= 0) return null;

        var naturalW = full.Width;
        var naturalH = full.Height;
        var maxEdge = Math.Max(naturalW, naturalH);

        SKBitmap previewBitmap = full;
        SKBitmap? scaled = null;
        try
        {
            if (maxPreviewEdgePx > 0 && maxEdge > maxPreviewEdgePx)
            {
                var scale = (double)maxPreviewEdgePx / maxEdge;
                var pw = Math.Max(1, (int)Math.Round(naturalW * scale));
                var ph = Math.Max(1, (int)Math.Round(naturalH * scale));
                scaled = full.Resize(new SKImageInfo(pw, ph, SKColorType.Bgra8888, SKAlphaType.Premul), SKFilterQuality.High);
                if (scaled is not null) previewBitmap = scaled;
            }

            using var image = SKImage.FromBitmap(previewBitmap);
            using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
            if (encoded is null) return null;

            using var ms = new MemoryStream(encoded.ToArray());
            return new AvatarPreviewData(new Bitmap(ms), naturalW, naturalH);
        }
        catch
        {
            return null;
        }
        finally
        {
            scaled?.Dispose();
        }
    }

    public static byte[]? CropToPng(
        byte[] sourceBytes,
        double viewportSize,
        double zoom,
        double offsetX,
        double offsetY,
        int minOutputPx = DefaultMinOutputPx,
        int maxOutputPx = DefaultMaxOutputPx)
    {
        using var source = DecodeWithExifOrientation(sourceBytes);
        if (source is null || source.Width <= 0 || source.Height <= 0) return null;

        var (srcX, srcY, srcSize) = AvatarCropTransform.ComputeSourceCropRect(
            source.Width, source.Height, viewportSize, zoom, offsetX, offsetY);
        if (srcSize <= 0) return null;

        var outSize = AvatarCropTransform.ComputeOutputSize(srcSize, minOutputPx, maxOutputPx);
        using var surface = SKSurface.Create(new SKImageInfo(outSize, outSize, SKColorType.Bgra8888, SKAlphaType.Premul));
        if (surface is null) return null;

        surface.Canvas.Clear(SKColors.Transparent);
        using var srcImage = SKImage.FromBitmap(source);
        using var paint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.High };
        var srcRect = new SKRect((float)srcX, (float)srcY, (float)(srcX + srcSize), (float)(srcY + srcSize));
        var dstRect = new SKRect(0, 0, outSize, outSize);
        surface.Canvas.DrawImage(srcImage, srcRect, dstRect, paint);

        using var snapshot = surface.Snapshot();
        using var encoded = snapshot.Encode(SKEncodedImageFormat.Png, 100);
        return encoded?.ToArray();
    }

    private static SKBitmap ApplyOrientation(SKBitmap source, SKEncodedOrigin origin)
    {
        var w = source.Width;
        var h = source.Height;
        var swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var dstW = swap ? h : w;
        var dstH = swap ? w : h;

        var oriented = new SKBitmap(new SKImageInfo(dstW, dstH, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(oriented);
        canvas.Clear(SKColors.Transparent);

        switch (origin)
        {
            case SKEncodedOrigin.TopRight:
                canvas.Translate(w, 0);
                canvas.Scale(-1, 1);
                break;
            case SKEncodedOrigin.BottomRight:
                canvas.Translate(w, h);
                canvas.RotateDegrees(180);
                break;
            case SKEncodedOrigin.BottomLeft:
                canvas.Translate(0, h);
                canvas.Scale(1, -1);
                break;
            case SKEncodedOrigin.LeftTop:
                canvas.RotateDegrees(90);
                canvas.Scale(1, -1);
                break;
            case SKEncodedOrigin.RightTop:
                canvas.Translate(h, 0);
                canvas.RotateDegrees(90);
                break;
            case SKEncodedOrigin.RightBottom:
                canvas.Translate(h, w);
                canvas.RotateDegrees(270);
                canvas.Scale(1, -1);
                break;
            case SKEncodedOrigin.LeftBottom:
                canvas.Translate(0, w);
                canvas.RotateDegrees(270);
                break;
        }

        canvas.DrawBitmap(source, 0, 0);
        return oriented;
    }
}
