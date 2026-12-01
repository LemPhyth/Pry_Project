using System.Collections.Concurrent;
using Avalonia.Media.Imaging;
using Pry.Client;
using SkiaSharp;

namespace Pry.App.Services;

/// <summary>
/// Bounded single-flight in-memory async cache with LRU eviction and explicit invalidation.
/// </summary>
public sealed class BoundedAsyncCache<TValue> where TValue : class
{
    private readonly Func<string, CancellationToken, Task<TValue?>> _loader;
    private readonly int _capacity;
    private readonly ConcurrentDictionary<string, CacheEntry> _entries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task<TValue?>> _inflight = new(StringComparer.Ordinal);
    private long _clock;

    public BoundedAsyncCache(Func<string, CancellationToken, Task<TValue?>> loader, int capacity = 128)
    {
        _loader = loader;
        _capacity = Math.Max(16, capacity);
    }

    public bool TryGet(string? key, out TValue? value)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            value = null;
            return false;
        }
        if (_entries.TryGetValue(key, out var entry))
        {
            entry.LastUsed = Interlocked.Increment(ref _clock);
            value = entry.Value;
            return true;
        }
        value = null;
        return false;
    }

    public Task<TValue?> GetAsync(string? key, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(key)) return Task.FromResult<TValue?>(null);
        if (TryGet(key, out var cached)) return Task.FromResult(cached);
        return _inflight.GetOrAdd(key, k => FetchAndStoreAsync(k, token));
    }

    public void Invalidate(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        _entries.TryRemove(key, out _);
    }

    public void InvalidatePrefix(string? prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix)) return;
        foreach (var existing in _entries.Keys)
            if (existing.StartsWith(prefix, StringComparison.Ordinal))
                _entries.TryRemove(existing, out _);
    }

    public void Clear() => _entries.Clear();

    public int Count => _entries.Count;

    private async Task<TValue?> FetchAndStoreAsync(string key, CancellationToken token)
    {
        try
        {
            var value = await _loader(key, token).ConfigureAwait(false);
            if (value is null) return null;
            _entries[key] = new CacheEntry(value, Interlocked.Increment(ref _clock));
            TrimIfNeeded();
            return value;
        }
        catch
        {
            return null;
        }
        finally
        {
            _inflight.TryRemove(key, out _);
        }
    }

    private void TrimIfNeeded()
    {
        if (_entries.Count <= _capacity) return;
        var toRemove = _entries.Count - _capacity + (_capacity / 8);
        foreach (var pair in _entries.OrderBy(item => item.Value.LastUsed).Take(toRemove))
            _entries.TryRemove(pair.Key, out _);
    }

    private sealed class CacheEntry(TValue value, long lastUsed)
    {
        public TValue Value { get; } = value;
        public long LastUsed { get; set; } = lastUsed;
    }
}

/// <summary>
/// Bounded in-memory bitmap cache wrapping <see cref="BoundedAsyncCache{TValue}"/>.
/// Keeps avatars, stickers, and chat photos instant across room switches and incremental refreshes.
/// </summary>
public sealed class UiBitmapCache
{
    private readonly PryBackendClient _api;
    private readonly BoundedAsyncCache<Bitmap> _cache;
    private readonly BoundedAsyncCache<DecodedImageAsset> _mediaCache;
    private readonly BoundedAsyncCache<Bitmap> _blurredCache;

    public UiBitmapCache(PryBackendClient api, int capacity = 128)
    {
        _api = api;
        _mediaCache = new BoundedAsyncCache<DecodedImageAsset>(async (url, token) =>
        {
            var downloaded = await api.DownloadAsync(url, token).ConfigureAwait(false);
            if (downloaded.Bytes.Length == 0) return null;
            return await Task.Run(() => DecodedImageAsset.Decode(downloaded.Bytes), token).ConfigureAwait(false);
        }, Math.Min(capacity, 96));

        _cache = new BoundedAsyncCache<Bitmap>(async (url, token) =>
        {
            if (_mediaCache.TryGet(url, out var existingMedia) && existingMedia is not null)
                return existingMedia.StaticFrame;
            var downloaded = await api.DownloadAsync(url, token).ConfigureAwait(false);
            if (downloaded.Bytes.Length == 0) return null;
            using var stream = new MemoryStream(downloaded.Bytes, writable: false);
            return new Bitmap(stream);
        }, capacity);

        _blurredCache = new BoundedAsyncCache<Bitmap>(async (key, token) =>
        {
            var sep = key.LastIndexOf("@@blur:", StringComparison.Ordinal);
            if (sep <= 0) return null;
            var url = key[..sep];
            if (!int.TryParse(key[(sep + 7)..], out var blurRadius)) blurRadius = 0;
            var downloaded = await _api.DownloadAsync(url, token).ConfigureAwait(false);
            if (downloaded.Bytes.Length == 0) return null;
            return await Task.Run(() => RenderPreBlurredWallpaper(downloaded.Bytes, blurRadius), token).ConfigureAwait(false);
        }, capacity: 16);
    }

    public bool TryGet(string? relativeUrl, out Bitmap? bitmap)
    {
        if (_mediaCache.TryGet(relativeUrl, out var media) && media is not null)
        {
            bitmap = media.StaticFrame;
            return true;
        }
        return _cache.TryGet(relativeUrl, out bitmap);
    }

    public Task<Bitmap?> GetAsync(string? relativeUrl, CancellationToken token = default) => _cache.GetAsync(relativeUrl, token);

    public bool TryGetMedia(string? relativeUrl, out DecodedImageAsset? media) => _mediaCache.TryGet(relativeUrl, out media);
    public Task<DecodedImageAsset?> GetMediaAsync(string? relativeUrl, CancellationToken token = default) => _mediaCache.GetAsync(relativeUrl, token);

    /// <summary>
    /// Pre-downscales and pre-blurs a chat wallpaper ONCE off the UI thread using SkiaSharp so
    /// <c>AppBackgroundImage</c> never runs an expensive live fullscreen <c>BlurEffect</c> during scrolling/typing.
    /// </summary>
    public Task<Bitmap?> GetBlurredBackgroundAsync(string? relativeUrl, double blurRadius, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(relativeUrl)) return Task.FromResult<Bitmap?>(null);
        var rounded = (int)Math.Clamp(Math.Round(blurRadius), 0, 64);
        return _blurredCache.GetAsync($"{relativeUrl}@@blur:{rounded}", token);
    }

    public void Invalidate(string? relativeUrl)
    {
        _cache.Invalidate(relativeUrl);
        _mediaCache.Invalidate(relativeUrl);
        if (!string.IsNullOrWhiteSpace(relativeUrl))
            _blurredCache.InvalidatePrefix($"{relativeUrl}@@blur:");
    }

    public void Clear()
    {
        _cache.Clear();
        _mediaCache.Clear();
        _blurredCache.Clear();
    }

    public int Count => Math.Max(_cache.Count, _mediaCache.Count);

    public static Bitmap? RenderPreBlurredWallpaper(byte[] imageBytes, int blurRadiusPx, int maxEdgePx = 1600)
    {
        var pngBytes = RenderPreBlurredWallpaperPng(imageBytes, blurRadiusPx, maxEdgePx);
        if (pngBytes is null || pngBytes.Length == 0) return null;
        using var ms = new MemoryStream(pngBytes, writable: false);
        return new Bitmap(ms);
    }

    public static byte[]? RenderPreBlurredWallpaperPng(byte[] imageBytes, int blurRadiusPx, int maxEdgePx = 1600)
    {
        using var decoded = SKBitmap.Decode(imageBytes);
        if (decoded is null || decoded.Width <= 0 || decoded.Height <= 0) return null;

        var scale = Math.Min(1.0, maxEdgePx / (double)Math.Max(decoded.Width, decoded.Height));
        var targetW = Math.Max(1, (int)Math.Round(decoded.Width * scale));
        var targetH = Math.Max(1, (int)Math.Round(decoded.Height * scale));

        using var surface = SKSurface.Create(new SKImageInfo(targetW, targetH, SKColorType.Bgra8888, SKAlphaType.Premul));
        if (surface is null) return null;
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);

        using var paint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.Medium };
        if (blurRadiusPx > 0)
        {
            // Match Avalonia BlurEffect visual softness cleanly without dark transparent edge bleed.
            var sigma = (float)Math.Clamp(blurRadiusPx * 0.58 * scale, 0.5, 42.0);
            paint.ImageFilter = SKImageFilter.CreateBlur(sigma, sigma, SKShaderTileMode.Clamp);
        }

        using var image = SKImage.FromBitmap(decoded);
        canvas.DrawImage(image, new SKRect(0, 0, targetW, targetH), paint);

        using var snapshot = surface.Snapshot();
        using var encoded = snapshot.Encode(SKEncodedImageFormat.Png, 90);
        return encoded?.ToArray();
    }
}
