using Pry.App.Services;
using SkiaSharp;
using Xunit;

namespace Pry.App.Tests;

public sealed class AvatarCropEngineTests
{
    [Theory]
    [InlineData(1600, 900, 300, 1.0)]
    [InlineData(1600, 900, 300, 2.5)]
    [InlineData(900, 1600, 300, 1.0)]
    [InlineData(900, 1600, 300, 4.0)]
    [InlineData(600, 600, 300, 1.0)]
    [InlineData(600, 600, 300, 3.0)]
    public void ClampOffset_keeps_image_covering_entire_viewport_for_extreme_pan(
        int width, int height, double viewport, double zoom)
    {
        foreach (var (rawX, rawY) in new[] { (9999.0, 9999.0), (-9999.0, -9999.0), (9999.0, -9999.0), (-9999.0, 9999.0) })
        {
            var (left, top, drawW, drawH) = AvatarCropTransform.ComputeDrawRect(width, height, viewport, zoom, rawX, rawY);
            Assert.True(left <= 0.001, $"Left edge left empty gap: {left}");
            Assert.True(top <= 0.001, $"Top edge left empty gap: {top}");
            Assert.True(left + drawW >= viewport - 0.001, $"Right edge left empty gap: {left + drawW} < {viewport}");
            Assert.True(top + drawH >= viewport - 0.001, $"Bottom edge left empty gap: {top + drawH} < {viewport}");

            var (srcX, srcY, srcSize) = AvatarCropTransform.ComputeSourceCropRect(width, height, viewport, zoom, rawX, rawY);
            Assert.InRange(srcX, 0, width);
            Assert.InRange(srcY, 0, height);
            Assert.True(srcX + srcSize <= width + 0.001);
            Assert.True(srcY + srcSize <= height + 0.001);
        }
    }

    [Fact]
    public void ZoomAroundPoint_keeps_anchored_source_coordinate_stationary()
    {
        const int srcW = 1200;
        const int srcH = 800;
        const double viewport = 300.0;
        const double anchorX = 45.0;
        const double anchorY = -30.0;

        var z1 = 1.6;
        var ox1 = 12.0;
        var oy1 = -18.0;
        var scale1 = AvatarCropTransform.Scale(srcW, srcH, viewport, z1);
        var (l1, t1, _, _) = AvatarCropTransform.ComputeDrawRect(srcW, srcH, viewport, z1, ox1, oy1);
        var px = viewport / 2.0 + anchorX;
        var py = viewport / 2.0 + anchorY;
        var srcPointX1 = (px - l1) / scale1;
        var srcPointY1 = (py - t1) / scale1;

        var (z2, ox2, oy2) = AvatarCropTransform.ZoomAroundPoint(srcW, srcH, viewport, z1, 2.4, ox1, oy1, anchorX, anchorY);
        var scale2 = AvatarCropTransform.Scale(srcW, srcH, viewport, z2);
        var (l2, t2, _, _) = AvatarCropTransform.ComputeDrawRect(srcW, srcH, viewport, z2, ox2, oy2);
        var srcPointX2 = (px - l2) / scale2;
        var srcPointY2 = (py - t2) / scale2;

        Assert.Equal(2.4, z2, precision: 6);
        Assert.Equal(srcPointX1, srcPointX2, precision: 2);
        Assert.Equal(srcPointY1, srcPointY2, precision: 2);
    }

    [Theory]
    [InlineData(120, 256)]
    [InlineData(512, 512)]
    [InlineData(900, 900)]
    [InlineData(2400, 1024)]
    public void ComputeOutputSize_preserves_native_resolution_within_lossless_bounds(double cropSize, int expected)
    {
        Assert.Equal(expected, AvatarCropTransform.ComputeOutputSize(cropSize));
    }

    [Fact]
    public void CropToPng_extracts_exact_panned_and_zoomed_quadrant_losslessly()
    {
        var sourcePng = CreateFourQuadrantPng(600, 400);

        // 1. Default centered crop (600x400 -> 400x400 centered)
        var centered = AvatarCropEngine.CropToPng(sourcePng, viewportSize: 300, zoom: 1.0, offsetX: 0, offsetY: 0);
        Assert.NotNull(centered);
        using (var bmp = SKBitmap.Decode(centered))
        {
            Assert.NotNull(bmp);
            Assert.Equal(400, bmp.Width);
            Assert.Equal(400, bmp.Height);
            AssertColorClose(new SKColor(220, 40, 40), bmp.GetPixel(50, 50));      // Top-left: Red
            AssertColorClose(new SKColor(40, 200, 60), bmp.GetPixel(350, 50));     // Top-right: Green
            AssertColorClose(new SKColor(40, 90, 230), bmp.GetPixel(50, 350));     // Bottom-left: Blue
            AssertColorClose(new SKColor(240, 210, 30), bmp.GetPixel(350, 350));   // Bottom-right: Yellow
        }

        // 2. Zoom 2x + pan right/down (image dragged +999/+999 => top-left red quadrant fills viewport)
        var topLeft = AvatarCropEngine.CropToPng(sourcePng, viewportSize: 300, zoom: 2.0, offsetX: 999, offsetY: 999);
        Assert.NotNull(topLeft);
        using (var bmp = SKBitmap.Decode(topLeft))
        {
            Assert.NotNull(bmp);
            Assert.Equal(256, bmp.Width);
            Assert.Equal(256, bmp.Height);
            AssertColorClose(new SKColor(220, 40, 40), bmp.GetPixel(128, 128));
        }

        // 3. Zoom 2x + pan left/up (image dragged -999/-999 => bottom-right yellow quadrant fills viewport)
        var bottomRight = AvatarCropEngine.CropToPng(sourcePng, viewportSize: 300, zoom: 2.0, offsetX: -999, offsetY: -999);
        Assert.NotNull(bottomRight);
        using (var bmp = SKBitmap.Decode(bottomRight))
        {
            Assert.NotNull(bmp);
            Assert.Equal(256, bmp.Width);
            Assert.Equal(256, bmp.Height);
            AssertColorClose(new SKColor(240, 210, 30), bmp.GetPixel(128, 128));
        }
    }

    [Fact]
    public void CropToPng_preserves_transparent_pixels_for_png_avatars()
    {
        using var surface = SKSurface.Create(new SKImageInfo(320, 320, SKColorType.Bgra8888, SKAlphaType.Premul));
        surface.Canvas.Clear(SKColors.Transparent);
        using var paint = new SKPaint { Color = new SKColor(120, 80, 240, 255) };
        surface.Canvas.DrawCircle(160, 160, 80, paint);
        using var snap = surface.Snapshot();
        using var encoded = snap.Encode(SKEncodedImageFormat.Png, 100);
        var sourcePng = encoded.ToArray();

        var cropped = AvatarCropEngine.CropToPng(sourcePng, viewportSize: 300, zoom: 1.0, offsetX: 0, offsetY: 0);
        Assert.NotNull(cropped);
        using var bmp = SKBitmap.Decode(cropped);
        Assert.NotNull(bmp);
        Assert.Equal(320, bmp.Width);
        Assert.Equal(320, bmp.Height);
        Assert.Equal(0, bmp.GetPixel(4, 4).Alpha);
        Assert.Equal(255, bmp.GetPixel(160, 160).Alpha);
    }

    [Fact]
    public void Engine_returns_null_gracefully_for_empty_or_invalid_image_bytes()
    {
        Assert.Null(AvatarCropEngine.DecodeWithExifOrientation([]));
        Assert.Null(AvatarCropEngine.DecodeWithExifOrientation([0x01, 0x02, 0x03, 0x04]));
        Assert.Null(AvatarCropEngine.CropToPng([0x00, 0x11, 0x22], 300, 1.0, 0, 0));
    }

    private static byte[] CreateFourQuadrantPng(int width, int height)
    {
        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        var canvas = surface.Canvas;
        var halfW = width / 2f;
        var halfH = height / 2f;

        using var red = new SKPaint { Color = new SKColor(220, 40, 40) };
        using var green = new SKPaint { Color = new SKColor(40, 200, 60) };
        using var blue = new SKPaint { Color = new SKColor(40, 90, 230) };
        using var yellow = new SKPaint { Color = new SKColor(240, 210, 30) };

        canvas.DrawRect(new SKRect(0, 0, halfW, halfH), red);
        canvas.DrawRect(new SKRect(halfW, 0, width, halfH), green);
        canvas.DrawRect(new SKRect(0, halfH, halfW, height), blue);
        canvas.DrawRect(new SKRect(halfW, halfH, width, height), yellow);

        using var snap = surface.Snapshot();
        using var encoded = snap.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    private static void AssertColorClose(SKColor expected, SKColor actual)
    {
        Assert.InRange(Math.Abs(expected.Red - actual.Red), 0, 4);
        Assert.InRange(Math.Abs(expected.Green - actual.Green), 0, 4);
        Assert.InRange(Math.Abs(expected.Blue - actual.Blue), 0, 4);
    }
}
