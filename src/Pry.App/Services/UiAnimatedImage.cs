using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SkiaSharp;

namespace Pry.App.Services;

/// <summary>
/// Headless-testable decoded frame payload (raw BGRA8888 premultiplied pixels + frame duration).
/// </summary>
public sealed record DecodedAnimatedFrameRaw(int Width, int Height, int DurationMs, byte[] BgraPixels, bool HasVisiblePixels);

/// <summary>
/// Decoded image asset supporting both single-frame static images (PNG/JPEG/static WebP)
/// and multi-frame animated GIF/WebP clips with full frame compositing.
/// </summary>
public sealed class DecodedImageAsset : IDisposable
{
    public const int DefaultMaxAnimatedEdgePx = 280;
    public const int DefaultMaxFrames = 180;

    public DecodedImageAsset(IReadOnlyList<Bitmap> frames, IReadOnlyList<int> frameDurationsMs, int representativeFrameIndex = 0)
    {
        if (frames.Count == 0) throw new ArgumentException("At least one frame is required.", nameof(frames));
        Frames = frames;
        FrameDurationsMs = frameDurationsMs;
        RepresentativeFrameIndex = Math.Clamp(representativeFrameIndex, 0, frames.Count - 1);
    }

    public IReadOnlyList<Bitmap> Frames { get; }
    public IReadOnlyList<int> FrameDurationsMs { get; }
    public int RepresentativeFrameIndex { get; }
    public int FrameCount => Frames.Count;
    public bool IsAnimated => Frames.Count > 1;
    public Bitmap StaticFrame => Frames[RepresentativeFrameIndex];

    public void Dispose()
    {
        foreach (var frame in Frames)
            try { frame.Dispose(); } catch { }
    }

    public static bool HasAnimatedContainerHeader(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 6 &&
            bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' &&
            bytes[3] == (byte)'8' && (bytes[4] == (byte)'7' || bytes[4] == (byte)'9') && bytes[5] == (byte)'a')
            return true;
        if (bytes.Length >= 12 &&
            bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F' &&
            bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
            return true;
        return false;
    }

    /// <summary>
    /// Decodes a multi-frame GIF/WebP into composited BGRA8888 raw frames (headless testable without Avalonia).
    /// Returns empty when the image has only 1 frame or cannot be decoded as multi-frame animation.
    /// </summary>
    public static IReadOnlyList<DecodedAnimatedFrameRaw> DecodeAnimatedRaw(
        byte[] bytes,
        int maxEdgePx = DefaultMaxAnimatedEdgePx,
        int maxFrames = DefaultMaxFrames)
    {
        if (bytes is null || bytes.Length == 0 || !HasAnimatedContainerHeader(bytes)) return [];
        try
        {
            using var data = SKData.CreateCopy(bytes);
            using var codec = SKCodec.Create(data);
            if (codec is null || codec.FrameCount <= 1) return [];

            var srcW = codec.Info.Width;
            var srcH = codec.Info.Height;
            if (srcW <= 0 || srcH <= 0) return [];

            var decodeInfo = new SKImageInfo(srcW, srcH, SKColorType.Bgra8888, SKAlphaType.Premul);
            var scale = maxEdgePx > 0 ? Math.Min(1.0, maxEdgePx / (double)Math.Max(srcW, srcH)) : 1.0;
            var dstW = Math.Max(1, (int)Math.Round(srcW * scale));
            var dstH = Math.Max(1, (int)Math.Round(srcH * scale));
            var needsScale = dstW != srcW || dstH != srcH;
            var dstInfo = new SKImageInfo(dstW, dstH, SKColorType.Bgra8888, SKAlphaType.Premul);

            var frameInfos = codec.FrameInfo;
            var limit = Math.Min(codec.FrameCount, Math.Max(2, maxFrames));
            var composited = new List<SKBitmap>(limit);
            var results = new List<DecodedAnimatedFrameRaw>(limit);

            try
            {
                using var scalePaint = needsScale
                    ? new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.Medium }
                    : null;

                for (var i = 0; i < limit; i++)
                {
                    var fi = i < frameInfos.Length ? frameInfos[i] : default;
                    var frameBmp = new SKBitmap(decodeInfo);
                    var options = new SKCodecOptions(i);

                    if (fi.RequiredFrame >= 0 && fi.RequiredFrame < composited.Count)
                    {
                        composited[fi.RequiredFrame].CopyTo(frameBmp);
                        options = new SKCodecOptions(i, fi.RequiredFrame);
                    }
                    else
                    {
                        frameBmp.Erase(SKColors.Transparent);
                    }

                    var status = codec.GetPixels(decodeInfo, frameBmp.GetPixels(), options);
                    if (status is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
                    {
                        frameBmp.Dispose();
                        continue;
                    }

                    composited.Add(frameBmp);
                    var durationMs = fi.Duration <= 10 ? 80 : Math.Clamp(fi.Duration, 20, 5000);

                    if (needsScale)
                    {
                        using var scaled = new SKBitmap(dstInfo);
                        using (var canvas = new SKCanvas(scaled))
                        {
                            canvas.Clear(SKColors.Transparent);
                            canvas.DrawBitmap(frameBmp, new SKRect(0, 0, dstW, dstH), scalePaint);
                        }
                        results.Add(CopyRawFrame(scaled, durationMs));
                    }
                    else
                    {
                        results.Add(CopyRawFrame(frameBmp, durationMs));
                    }
                }
            }
            finally
            {
                foreach (var bmp in composited) bmp.Dispose();
            }

            return results;
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    /// Decodes raw image bytes into a <see cref="DecodedImageAsset"/>. Multi-frame GIF/WebP files yield
    /// full animated frames; static images use Avalonia's native single-frame <see cref="Bitmap"/>.
    /// </summary>
    public static DecodedImageAsset? Decode(
        byte[] bytes,
        int maxAnimatedEdgePx = DefaultMaxAnimatedEdgePx,
        int maxFrames = DefaultMaxFrames)
    {
        if (bytes is null || bytes.Length == 0) return null;

        if (HasAnimatedContainerHeader(bytes))
        {
            var rawFrames = DecodeAnimatedRaw(bytes, maxAnimatedEdgePx, maxFrames);
            if (rawFrames.Count > 1)
            {
                var bitmaps = new List<Bitmap>(rawFrames.Count);
                var durations = new List<int>(rawFrames.Count);
                var repIndex = 0;
                var foundVisible = false;
                try
                {
                    for (var i = 0; i < rawFrames.Count; i++)
                    {
                        var rf = rawFrames[i];
                        bitmaps.Add(CreateAvaloniaBitmap(rf));
                        durations.Add(rf.DurationMs);
                        if (!foundVisible && rf.HasVisiblePixels)
                        {
                            repIndex = i;
                            foundVisible = true;
                        }
                    }
                    return new DecodedImageAsset(bitmaps, durations, repIndex);
                }
                catch
                {
                    foreach (var b in bitmaps)
                        try { b.Dispose(); } catch { }
                }
            }
        }

        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            var single = new Bitmap(ms);
            return new DecodedImageAsset([single], [100], 0);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Renders up to 4 time-ordered keyframes of an animated GIF/WebP side-by-side into a single labeled
    /// storyboard PNG strip so a vision model can understand the continuous motion rather than a single still frame.
    /// </summary>
    public static byte[]? RenderGifStoryboardPng(byte[] bytes, int tileEdgePx = 224)
    {
        var rawFrames = DecodeAnimatedRaw(bytes, maxEdgePx: tileEdgePx, maxFrames: DefaultMaxFrames);
        if (rawFrames.Count == 0) return null;

        // Filter out completely transparent lead-in frames if visible frames exist so storyboard shows actual motion.
        var candidateIndices = new List<int>(rawFrames.Count);
        for (var i = 0; i < rawFrames.Count; i++)
            if (rawFrames[i].HasVisiblePixels) candidateIndices.Add(i);
        if (candidateIndices.Count == 0)
            for (var i = 0; i < rawFrames.Count; i++) candidateIndices.Add(i);

        var targetCount = Math.Min(4, candidateIndices.Count);
        var picked = new List<DecodedAnimatedFrameRaw>(targetCount);
        if (targetCount == 1)
        {
            picked.Add(rawFrames[candidateIndices[0]]);
        }
        else
        {
            for (var s = 0; s < targetCount; s++)
            {
                var pos = (int)Math.Round(s * (candidateIndices.Count - 1) / (double)(targetCount - 1));
                picked.Add(rawFrames[candidateIndices[pos]]);
            }
        }

        var cellSize = Math.Clamp(tileEdgePx, 96, 320);
        var pad = 10;
        var headerH = 26;
        var totalW = pad + picked.Count * (cellSize + pad);
        var totalH = pad + headerH + cellSize + pad;

        using var surface = SKSurface.Create(new SKImageInfo(totalW, totalH, SKColorType.Bgra8888, SKAlphaType.Premul));
        if (surface is null) return null;
        var canvas = surface.Canvas;
        canvas.Clear(new SKColor(28, 30, 38, 255));

        using var cellBg = new SKPaint { Color = new SKColor(42, 45, 58, 255), IsAntialias = true };
        using var borderPaint = new SKPaint { Color = new SKColor(124, 92, 232, 255), Style = SKPaintStyle.Stroke, StrokeWidth = 2, IsAntialias = true };
        using var textPaint = new SKPaint { Color = SKColors.White, IsAntialias = true, TextSize = 15, FakeBoldText = true };
        using var imgPaint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.Medium };

        for (var i = 0; i < picked.Count; i++)
        {
            var frame = picked[i];
            var x = pad + i * (cellSize + pad);
            var y = pad + headerH;

            canvas.DrawText($"#{i + 1}/{picked.Count}", x + 6, pad + 18, textPaint);
            canvas.DrawRoundRect(new SKRect(x, y, x + cellSize, y + cellSize), 10, 10, cellBg);

            using var bmp = CreateSkBitmapFromRaw(frame);
            var fitScale = Math.Min((cellSize - 8) / (double)Math.Max(1, frame.Width), (cellSize - 8) / (double)Math.Max(1, frame.Height));
            var drawW = (float)(frame.Width * fitScale);
            var drawH = (float)(frame.Height * fitScale);
            var drawX = x + (cellSize - drawW) / 2f;
            var drawY = y + (cellSize - drawH) / 2f;
            canvas.DrawBitmap(bmp, new SKRect(drawX, drawY, drawX + drawW, drawY + drawH), imgPaint);
            canvas.DrawRoundRect(new SKRect(x, y, x + cellSize, y + cellSize), 10, 10, borderPaint);
        }

        using var snap = surface.Snapshot();
        using var encoded = snap.Encode(SKEncodedImageFormat.Png, 90);
        return encoded?.ToArray();
    }

    private static DecodedAnimatedFrameRaw CopyRawFrame(SKBitmap bitmap, int durationMs)
    {
        var byteCount = bitmap.Width * bitmap.Height * 4;
        var buffer = new byte[byteCount];
        var srcPtr = bitmap.GetPixels();
        var rowBytes = bitmap.RowBytes;
        var expectedStride = bitmap.Width * 4;
        if (rowBytes == expectedStride)
        {
            Marshal.Copy(srcPtr, buffer, 0, byteCount);
        }
        else
        {
            for (var y = 0; y < bitmap.Height; y++)
                Marshal.Copy(IntPtr.Add(srcPtr, y * rowBytes), buffer, y * expectedStride, expectedStride);
        }

        // Sample alpha channel sparsely to detect blank/transparent lead-in frames quickly.
        var hasVisible = false;
        var step = Math.Max(4, (byteCount / 4096) * 4);
        for (var i = 3; i < byteCount; i += step)
        {
            if (buffer[i] > 16) { hasVisible = true; break; }
        }
        return new DecodedAnimatedFrameRaw(bitmap.Width, bitmap.Height, durationMs, buffer, hasVisible);
    }

    private static SKBitmap CreateSkBitmapFromRaw(DecodedAnimatedFrameRaw frame)
    {
        var bmp = new SKBitmap(new SKImageInfo(frame.Width, frame.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        var dstPtr = bmp.GetPixels();
        var rowBytes = bmp.RowBytes;
        var stride = frame.Width * 4;
        if (rowBytes == stride)
        {
            Marshal.Copy(frame.BgraPixels, 0, dstPtr, frame.BgraPixels.Length);
        }
        else
        {
            for (var y = 0; y < frame.Height; y++)
                Marshal.Copy(frame.BgraPixels, y * stride, IntPtr.Add(dstPtr, y * rowBytes), stride);
        }
        return bmp;
    }

    private static Bitmap CreateAvaloniaBitmap(DecodedAnimatedFrameRaw frame)
    {
        var handle = GCHandle.Alloc(frame.BgraPixels, GCHandleType.Pinned);
        try
        {
            return new Bitmap(
                PixelFormat.Bgra8888,
                AlphaFormat.Premul,
                handle.AddrOfPinnedObject(),
                new PixelSize(frame.Width, frame.Height),
                new Vector(96, 96),
                frame.Width * 4);
        }
        finally
        {
            handle.Free();
        }
    }
}

/// <summary>
/// Single shared UI-thread clock driving all visible animated GIF/WebP <see cref="Image"/> controls across
/// the main chat window, sticker picker, sticker manager, and desktop pet.
/// Zero idle CPU when no animated images are attached &amp; visible; automatically cleans up detached controls.
/// </summary>
public static class AnimatedImagePlayer
{
    private sealed class BindingState
    {
        public required WeakReference<Image> Target { get; init; }
        public required DecodedImageAsset Asset { get; init; }
        public int FrameIndex { get; set; }
        public double ElapsedMs { get; set; }
        public bool IsAttached { get; set; }
        public EventHandler<VisualTreeAttachmentEventArgs>? AttachedHandler { get; set; }
        public EventHandler<VisualTreeAttachmentEventArgs>? DetachedHandler { get; set; }
    }

    private static readonly List<BindingState> Active = [];
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static DispatcherTimer? _timer;
    private static double _lastTickMs;

    public static void Bind(Image target, DecodedImageAsset? asset)
    {
        ArgumentNullException.ThrowIfNull(target);
        Unbind(target);

        if (asset is null)
        {
            target.Source = null;
            return;
        }

        if (!asset.IsAnimated)
        {
            target.Source = asset.StaticFrame;
            return;
        }

        var state = new BindingState
        {
            Target = new WeakReference<Image>(target),
            Asset = asset,
            FrameIndex = 0,
            ElapsedMs = 0,
            IsAttached = target.IsAttachedToVisualTree()
        };

        state.AttachedHandler = (_, _) =>
        {
            state.IsAttached = true;
            EnsureTimerRunning();
        };
        state.DetachedHandler = (_, _) =>
        {
            state.IsAttached = false;
            MaybeStopTimer();
        };
        target.AttachedToVisualTree += state.AttachedHandler;
        target.DetachedFromVisualTree += state.DetachedHandler;

        target.Source = asset.Frames[0];
        Active.Add(state);
        EnsureTimerRunning();
    }

    public static void Unbind(Image target)
    {
        for (var i = Active.Count - 1; i >= 0; i--)
        {
            var entry = Active[i];
            if (!entry.Target.TryGetTarget(out var img))
            {
                Active.RemoveAt(i);
                continue;
            }
            if (!ReferenceEquals(img, target)) continue;
            if (entry.AttachedHandler is not null) img.AttachedToVisualTree -= entry.AttachedHandler;
            if (entry.DetachedHandler is not null) img.DetachedFromVisualTree -= entry.DetachedHandler;
            Active.RemoveAt(i);
        }
        MaybeStopTimer();
    }

    private static void EnsureTimerRunning()
    {
        if (_timer is null)
        {
            _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(25) };
            _timer.Tick += OnTick;
        }
        if (!_timer.IsEnabled)
        {
            _lastTickMs = Clock.Elapsed.TotalMilliseconds;
            _timer.Start();
        }
    }

    private static void MaybeStopTimer()
    {
        if (_timer is null || !_timer.IsEnabled) return;
        for (var i = 0; i < Active.Count; i++)
        {
            if (Active[i].IsAttached && Active[i].Target.TryGetTarget(out _))
                return;
        }
        _timer.Stop();
    }

    private static void OnTick(object? sender, EventArgs e)
    {
        var nowMs = Clock.Elapsed.TotalMilliseconds;
        var dtMs = Math.Clamp(nowMs - _lastTickMs, 1.0, 200.0);
        _lastTickMs = nowMs;

        var anyRunning = false;
        for (var i = Active.Count - 1; i >= 0; i--)
        {
            var entry = Active[i];
            if (!entry.Target.TryGetTarget(out var img))
            {
                Active.RemoveAt(i);
                continue;
            }
            if (!entry.IsAttached || !img.IsAttachedToVisualTree())
            {
                entry.IsAttached = false;
                continue;
            }
            anyRunning = true;
            if (!img.IsEffectivelyVisible) continue;

            entry.ElapsedMs += dtMs;
            var durations = entry.Asset.FrameDurationsMs;
            var frameCount = entry.Asset.Frames.Count;
            var currentDuration = durations[entry.FrameIndex];
            if (entry.ElapsedMs >= currentDuration)
            {
                var advanced = 0;
                while (entry.ElapsedMs >= durations[entry.FrameIndex] && advanced < 6)
                {
                    entry.ElapsedMs -= durations[entry.FrameIndex];
                    entry.FrameIndex = (entry.FrameIndex + 1) % frameCount;
                    advanced++;
                }
                if (entry.ElapsedMs >= durations[entry.FrameIndex]) entry.ElapsedMs = 0;
                img.Source = entry.Asset.Frames[entry.FrameIndex];
            }
        }

        if (!anyRunning && _timer is not null)
            _timer.Stop();
    }
}
