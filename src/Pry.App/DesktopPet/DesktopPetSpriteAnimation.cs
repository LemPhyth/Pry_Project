using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;

namespace Pry.App.DesktopPet;

/// <summary>
/// Declarative animation clip specification inside <c>pet.json</c>.
/// Supports three authoring modes:
/// 1) Single image or animated GIF/WebP (<see cref="Image"/>);
/// 2) Explicit frame sequence (<see cref="Frames"/>) or auto-sorted subfolder (<see cref="Folder"/>);
/// 3) Horizontal or grid sprite sheet (<see cref="SpriteSheet"/> + <see cref="FrameWidth"/> / <see cref="FrameHeight"/>).
/// </summary>
public sealed record DesktopPetAnimationSpec
{
    public string? Image { get; init; }
    public IReadOnlyList<string>? Frames { get; init; }
    public string? Folder { get; init; }
    public string? SpriteSheet { get; init; }
    public int FrameWidth { get; init; }
    public int FrameHeight { get; init; }
    public int? FrameCount { get; init; }
    public int? Columns { get; init; }
    public double Fps { get; init; } = 8.0;
    public bool Loop { get; init; } = true;
}

public sealed record DesktopPetSpriteRenderOptions(
    bool ShowSendArrow = true,
    bool PixelArt = false,
    bool EnableProceduralMotion = true,
    double RenderSize = 114.0,
    double OffsetX = 0.0,
    double OffsetY = 0.0,
    bool FlipOnExpandRight = false);

/// <summary>Pure-C# frame timeline evaluator (headless testable without Avalonia platform initialization).</summary>
public sealed class DesktopPetSpriteClipTimeline
{
    public DesktopPetSpriteClipTimeline(IReadOnlyList<double> frameDurationsSeconds, bool loop)
    {
        if (frameDurationsSeconds is null || frameDurationsSeconds.Count == 0)
            throw new ArgumentException("Animation clip must contain at least one frame.", nameof(frameDurationsSeconds));

        var normalized = new double[frameDurationsSeconds.Count];
        var total = 0.0;
        var minDuration = double.MaxValue;
        for (var i = 0; i < frameDurationsSeconds.Count; i++)
        {
            var d = frameDurationsSeconds[i];
            if (double.IsNaN(d) || double.IsInfinity(d) || d < 0.016) d = 0.1;
            normalized[i] = d;
            total += d;
            if (d < minDuration) minDuration = d;
        }

        FrameDurationsSeconds = normalized;
        Loop = loop;
        TotalDurationSeconds = total;
        RecommendedIntervalMs = normalized.Length <= 1
            ? null
            : Math.Clamp((int)Math.Round(minDuration * 500.0), 16, 45);
    }

    public IReadOnlyList<double> FrameDurationsSeconds { get; }
    public bool Loop { get; }
    public double TotalDurationSeconds { get; }
    public int FrameCount => FrameDurationsSeconds.Count;
    public int? RecommendedIntervalMs { get; }

    public int GetFrameIndex(double elapsedSeconds)
    {
        if (FrameDurationsSeconds.Count <= 1) return 0;
        if (elapsedSeconds <= 0 || double.IsNaN(elapsedSeconds)) return 0;

        double t;
        if (Loop)
        {
            t = elapsedSeconds % TotalDurationSeconds;
            if (t < 0) t += TotalDurationSeconds;
        }
        else
        {
            if (elapsedSeconds >= TotalDurationSeconds) return FrameDurationsSeconds.Count - 1;
            t = elapsedSeconds;
        }

        var cursor = 0.0;
        for (var i = 0; i < FrameDurationsSeconds.Count; i++)
        {
            cursor += FrameDurationsSeconds[i];
            if (t < cursor) return i;
        }
        return FrameDurationsSeconds.Count - 1;
    }
}

public sealed record DecodedSpriteFrame(int Width, int Height, double DurationSeconds, byte[] BgraPixels);

public sealed class DesktopPetSpriteClip : IDisposable
{
    public DesktopPetSpriteClip(IReadOnlyList<Bitmap> frames, DesktopPetSpriteClipTimeline timeline)
    {
        Frames = frames;
        Timeline = timeline;
    }

    public IReadOnlyList<Bitmap> Frames { get; }
    public DesktopPetSpriteClipTimeline Timeline { get; }

    public Bitmap? GetFrame(double clipElapsedSeconds) =>
        Frames.Count == 0 ? null : Frames[Timeline.GetFrameIndex(clipElapsedSeconds)];

    public void Dispose()
    {
        foreach (var frame in Frames)
        {
            try { frame.Dispose(); } catch { }
        }
    }
}

/// <summary>
/// Cross-format sprite decoder for custom desktop pets:
/// supports static images, multi-frame animated GIF/WebP (via SkiaSharp <see cref="SKCodec"/> with full disposal compositing),
/// PNG/WebP frame sequences, auto-discovered folders (natural numeric sort), and grid/strip sprite sheets.
/// </summary>
public static class DesktopPetSpriteLoader
{
    private const int MaxDecodedFramesPerClip = 240;

    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".webp", ".jpg", ".jpeg", ".gif"
    };

    private static readonly Regex NaturalTokenPattern = new(@"(\d+|\D+)", RegexOptions.Compiled);

    public static bool IsSupportedImageExtension(string? path) =>
        !string.IsNullOrWhiteSpace(path) && SupportedExtensions.Contains(Path.GetExtension(path));

    /// <summary>Natural numeric filename comparator so <c>frame_2.png</c> sorts before <c>frame_10.png</c>.</summary>
    public static int CompareNatural(string left, string right)
    {
        var lMatches = NaturalTokenPattern.Matches(left);
        var rMatches = NaturalTokenPattern.Matches(right);
        var count = Math.Min(lMatches.Count, rMatches.Count);
        for (var i = 0; i < count; i++)
        {
            var lt = lMatches[i].Value;
            var rt = rMatches[i].Value;
            if (long.TryParse(lt, NumberStyles.None, CultureInfo.InvariantCulture, out var ln) &&
                long.TryParse(rt, NumberStyles.None, CultureInfo.InvariantCulture, out var rn))
            {
                if (ln != rn) return ln.CompareTo(rn);
                if (lt.Length != rt.Length) return lt.Length.CompareTo(rt.Length);
            }
            else
            {
                var cmp = StringComparer.OrdinalIgnoreCase.Compare(lt, rt);
                if (cmp != 0) return cmp;
            }
        }
        return lMatches.Count.CompareTo(rMatches.Count);
    }

    /// <summary>
    /// Decodes a <see cref="DesktopPetAnimationSpec"/> into pure raw BGRA8888 frames (headless testable).
    /// Returns an empty list if files are missing, invalid, or outside <paramref name="packDir"/>.
    /// </summary>
    public static IReadOnlyList<DecodedSpriteFrame> DecodeSpecRaw(string packDir, DesktopPetAnimationSpec spec)
    {
        if (string.IsNullOrWhiteSpace(packDir) || spec is null) return [];
        var fps = Math.Clamp(spec.Fps <= 0 || double.IsNaN(spec.Fps) ? 8.0 : spec.Fps, 0.5, 60.0);
        var defaultFrameDuration = 1.0 / fps;

        // Mode 1: Sprite Sheet (strip or grid)
        if (!string.IsNullOrWhiteSpace(spec.SpriteSheet))
        {
            var sheetPath = ResolveSafePath(packDir, spec.SpriteSheet, expectDirectory: false);
            if (sheetPath is null || !IsSupportedImageExtension(sheetPath)) return [];
            return DecodeSpriteSheetRaw(sheetPath, spec.FrameWidth, spec.FrameHeight, spec.FrameCount, spec.Columns, defaultFrameDuration);
        }

        // Mode 2: Explicit frame list
        if (spec.Frames is { Count: > 0 })
        {
            var frames = new List<DecodedSpriteFrame>(Math.Min(spec.Frames.Count, MaxDecodedFramesPerClip));
            foreach (var rel in spec.Frames)
            {
                if (frames.Count >= MaxDecodedFramesPerClip) break;
                var full = ResolveSafePath(packDir, rel, expectDirectory: false);
                if (full is null || !IsSupportedImageExtension(full)) continue;
                var decoded = DecodeSingleStaticRaw(full, defaultFrameDuration);
                if (decoded is not null) frames.Add(decoded);
            }
            return frames;
        }

        // Mode 3: Auto-sorted folder of frames
        if (!string.IsNullOrWhiteSpace(spec.Folder))
        {
            var folderPath = ResolveSafePath(packDir, spec.Folder, expectDirectory: true);
            if (folderPath is null) return [];
            var files = Directory.EnumerateFiles(folderPath)
                .Where(IsSupportedImageExtension)
                .OrderBy(Path.GetFileName, Comparer<string?>.Create((a, b) => CompareNatural(a ?? "", b ?? "")))
                .Take(MaxDecodedFramesPerClip)
                .ToArray();
            if (files.Length == 1)
                return DecodeImageFileRaw(files[0], defaultFrameDuration);

            var frames = new List<DecodedSpriteFrame>(files.Length);
            foreach (var file in files)
            {
                var decoded = DecodeSingleStaticRaw(file, defaultFrameDuration);
                if (decoded is not null) frames.Add(decoded);
            }
            return frames;
        }

        // Mode 4: Single image OR animated GIF/WebP
        if (!string.IsNullOrWhiteSpace(spec.Image))
        {
            var imgPath = ResolveSafePath(packDir, spec.Image, expectDirectory: false);
            if (imgPath is null || !IsSupportedImageExtension(imgPath)) return [];
            return DecodeImageFileRaw(imgPath, defaultFrameDuration);
        }

        return [];
    }

    /// <summary>Loads a <see cref="DesktopPetSpriteClip"/> with Avalonia <see cref="Bitmap"/> frames ready to draw.</summary>
    public static DesktopPetSpriteClip? LoadClip(string packDir, DesktopPetAnimationSpec spec)
    {
        var rawFrames = DecodeSpecRaw(packDir, spec);
        if (rawFrames.Count == 0) return null;

        var bitmaps = new List<Bitmap>(rawFrames.Count);
        var durations = new List<double>(rawFrames.Count);
        try
        {
            foreach (var frame in rawFrames)
            {
                bitmaps.Add(CreateAvaloniaBitmap(frame));
                durations.Add(frame.DurationSeconds);
            }
            return new DesktopPetSpriteClip(bitmaps, new DesktopPetSpriteClipTimeline(durations, spec.Loop));
        }
        catch
        {
            foreach (var b in bitmaps)
                try { b.Dispose(); } catch { }
            return null;
        }
    }

    public static IReadOnlyList<DecodedSpriteFrame> DecodeImageFileRaw(string filePath, double fallbackDurationSeconds = 0.1)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return [];
        try
        {
            using var stream = File.OpenRead(filePath);
            using var codec = SKCodec.Create(stream);
            if (codec is null) return [];

            var frameCount = codec.FrameCount;
            if (frameCount <= 1)
            {
                var single = DecodeSingleStaticRaw(filePath, fallbackDurationSeconds);
                return single is null ? [] : [single];
            }

            var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            if (info.Width <= 0 || info.Height <= 0) return [];

            var frameInfos = codec.FrameInfo;
            var limit = Math.Min(frameCount, MaxDecodedFramesPerClip);
            var composited = new List<SKBitmap>(limit);
            var results = new List<DecodedSpriteFrame>(limit);

            try
            {
                for (var i = 0; i < limit; i++)
                {
                    var fi = i < frameInfos.Length ? frameInfos[i] : default;
                    var frameBmp = new SKBitmap(info);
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

                    var status = codec.GetPixels(info, frameBmp.GetPixels(), options);
                    if (status is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
                    {
                        frameBmp.Dispose();
                        continue;
                    }

                    composited.Add(frameBmp);
                    var durationMs = fi.Duration <= 10 ? (int)Math.Round(fallbackDurationSeconds * 1000.0) : fi.Duration;
                    var durationSec = Math.Max(0.02, durationMs / 1000.0);
                    results.Add(CopyToRawFrame(frameBmp, durationSec));
                }
            }
            finally
            {
                foreach (var b in composited) b.Dispose();
            }

            return results;
        }
        catch
        {
            return [];
        }
    }

    public static IReadOnlyList<DecodedSpriteFrame> DecodeSpriteSheetRaw(
        string filePath,
        int frameWidth,
        int frameHeight,
        int? requestedFrameCount,
        int? requestedColumns,
        double frameDurationSeconds)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath) || frameWidth <= 0 || frameHeight <= 0)
            return [];
        try
        {
            using var decoded = SKBitmap.Decode(filePath);
            if (decoded is null || decoded.Width < frameWidth || decoded.Height < frameHeight) return [];

            var cols = requestedColumns is > 0
                ? Math.Min(requestedColumns.Value, Math.Max(1, decoded.Width / frameWidth))
                : Math.Max(1, decoded.Width / frameWidth);
            var rows = Math.Max(1, decoded.Height / frameHeight);
            var maxCells = cols * rows;
            var count = requestedFrameCount is > 0 ? Math.Min(requestedFrameCount.Value, maxCells) : maxCells;
            count = Math.Min(count, MaxDecodedFramesPerClip);

            var cellInfo = new SKImageInfo(frameWidth, frameHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
            var frames = new List<DecodedSpriteFrame>(count);
            for (var i = 0; i < count; i++)
            {
                var col = i % cols;
                var row = i / cols;
                var srcRect = new SKRect(col * frameWidth, row * frameHeight, (col + 1) * frameWidth, (row + 1) * frameHeight);
                using var cell = new SKBitmap(cellInfo);
                using var canvas = new SKCanvas(cell);
                canvas.Clear(SKColors.Transparent);
                canvas.DrawBitmap(decoded, srcRect, new SKRect(0, 0, frameWidth, frameHeight));
                frames.Add(CopyToRawFrame(cell, frameDurationSeconds));
            }
            return frames;
        }
        catch
        {
            return [];
        }
    }

    private static DecodedSpriteFrame? DecodeSingleStaticRaw(string filePath, double durationSeconds)
    {
        try
        {
            using var raw = SKBitmap.Decode(filePath);
            if (raw is null || raw.Width <= 0 || raw.Height <= 0) return null;

            var info = new SKImageInfo(raw.Width, raw.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var converted = new SKBitmap(info);
            using (var canvas = new SKCanvas(converted))
            {
                canvas.Clear(SKColors.Transparent);
                canvas.DrawBitmap(raw, 0, 0);
            }
            return CopyToRawFrame(converted, durationSeconds);
        }
        catch
        {
            return null;
        }
    }

    private static DecodedSpriteFrame CopyToRawFrame(SKBitmap bitmap, double durationSeconds)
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
        return new DecodedSpriteFrame(bitmap.Width, bitmap.Height, durationSeconds, buffer);
    }

    private static Bitmap CreateAvaloniaBitmap(DecodedSpriteFrame frame)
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

    public static string? ResolveSafePath(string packDir, string? relativePath, bool expectDirectory)
    {
        if (string.IsNullOrWhiteSpace(packDir) || string.IsNullOrWhiteSpace(relativePath)) return null;
        var fullPack = Path.TrimEndingDirectorySeparator(Path.GetFullPath(packDir));
        var trimmed = relativePath.Trim();
        var combined = trimmed == "."
            ? fullPack
            : Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(fullPack, trimmed)));

        var withinPack = string.Equals(combined, fullPack, StringComparison.OrdinalIgnoreCase)
            || combined.StartsWith(fullPack + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        if (!withinPack) return null;

        return expectDirectory
            ? (Directory.Exists(combined) ? combined : null)
            : (File.Exists(combined) ? combined : null);
    }
}
