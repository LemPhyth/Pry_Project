using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Pry.Contracts;

namespace Pry.App.DesktopPet;

/// <summary>
/// Pluggable visual stage contract for any desktop pet skin/character (built-in vector or user custom pack).
/// Decouples <see cref="DesktopPetWindow"/> from any specific pet appearance.
/// </summary>
public interface IDesktopPetStageControl
{
    Control VisualControl { get; }
    DesktopPetHitZone HitTestLocal(Point localPoint);
    void InvalidateVisual();
}

public sealed record DesktopPetDescriptor(
    string Id,
    string Name,
    string Description,
    string Author,
    bool IsBuiltIn,
    string? PackDirectory = null,
    string AccentHex = "#4B84E8");

public interface IDesktopPetProvider
{
    DesktopPetDescriptor Descriptor { get; }
    IDesktopPetStageControl CreateStageControl(DesktopPetMotionController motion);
}

public sealed record DesktopPetPackManifest
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Description { get; init; } = "用户自定义桌宠包";
    public string Author { get; init; } = "用户自定义";
    public string IdleImage { get; init; } = "idle.png";
    public string? ChatImage { get; init; }
    public string? ThinkingImage { get; init; }
    public string? PokeImage { get; init; }
    public string AccentColor { get; init; } = "#FCE14B";
    public bool ShowSendArrow { get; init; } = true;
}

/// <summary>
/// Registry discovering built-in desktop pets and user-authored custom pet packs under <c>&lt;DataDir&gt;/desktop-pets/</c>.
/// Each custom pack is a folder containing <c>pet.json</c> and PNG/WebP/JPEG/GIF sprite image(s).
/// </summary>
public sealed class DesktopPetRegistry
{
    public const string DefaultPetId = "pry.ribbon-star";
    public const string StarCharmPetId = "pry.star-charm";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static readonly HashSet<string> SupportedSpriteExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".webp", ".jpg", ".jpeg", ".gif"
    };

    private readonly List<IDesktopPetProvider> _builtIns = [];
    private readonly List<IDesktopPetProvider> _customPacks = [];
    private readonly string _customDirectory;

    public DesktopPetRegistry(string? customPacksDirectory = null)
    {
        _customDirectory = string.IsNullOrWhiteSpace(customPacksDirectory)
            ? ResolveDefaultCustomPetsDirectory()
            : customPacksDirectory;

        _builtIns.Add(new PryRibbonStarPetProvider());
        _builtIns.Add(new MinimalStarCharmPetProvider());
        ReloadCustomPacks();
    }

    public string CustomPacksDirectory => _customDirectory;

    public IReadOnlyList<DesktopPetDescriptor> GetAllDescriptors() =>
        _builtIns.Concat(_customPacks).Select(p => p.Descriptor).ToArray();

    public IDesktopPetProvider Resolve(string? petId)
    {
        if (!string.IsNullOrWhiteSpace(petId))
        {
            var match = _builtIns.Concat(_customPacks)
                .FirstOrDefault(p => string.Equals(p.Descriptor.Id, petId.Trim(), StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match;
        }
        return _builtIns[0];
    }

    public void RegisterProvider(IDesktopPetProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        _builtIns.RemoveAll(p => string.Equals(p.Descriptor.Id, provider.Descriptor.Id, StringComparison.OrdinalIgnoreCase));
        _builtIns.Add(provider);
    }

    public void ReloadCustomPacks()
    {
        _customPacks.Clear();
        if (!Directory.Exists(_customDirectory)) return;

        foreach (var dir in Directory.EnumerateDirectories(_customDirectory))
        {
            var manifestPath = Path.Combine(dir, "pet.json");
            if (!File.Exists(manifestPath)) continue;
            try
            {
                var json = File.ReadAllText(manifestPath);
                var manifest = JsonSerializer.Deserialize<DesktopPetPackManifest>(json, JsonOptions);
                if (manifest is null) continue;
                var idlePath = ResolvePackImagePath(dir, manifest.IdleImage);
                if (idlePath is null) continue;

                var id = string.IsNullOrWhiteSpace(manifest.Id)
                    ? $"custom.{SanitizeId(Path.GetFileName(dir))}"
                    : manifest.Id.Trim();
                if (_builtIns.Any(p => string.Equals(p.Descriptor.Id, id, StringComparison.OrdinalIgnoreCase)) ||
                    _customPacks.Any(p => string.Equals(p.Descriptor.Id, id, StringComparison.OrdinalIgnoreCase)))
                    continue;

                var name = string.IsNullOrWhiteSpace(manifest.Name) ? Path.GetFileName(dir) : manifest.Name.Trim();
                var descriptor = new DesktopPetDescriptor(
                    Id: id,
                    Name: name,
                    Description: string.IsNullOrWhiteSpace(manifest.Description) ? "用户自定义桌宠包" : manifest.Description.Trim(),
                    Author: string.IsNullOrWhiteSpace(manifest.Author) ? "用户自定义" : manifest.Author.Trim(),
                    IsBuiltIn: false,
                    PackDirectory: dir,
                    AccentHex: string.IsNullOrWhiteSpace(manifest.AccentColor) ? "#FCE14B" : manifest.AccentColor.Trim());

                _customPacks.Add(new CustomSpritePetProvider(
                    descriptor,
                    idlePath,
                    ResolvePackImagePath(dir, manifest.ChatImage),
                    ResolvePackImagePath(dir, manifest.ThinkingImage),
                    ResolvePackImagePath(dir, manifest.PokeImage),
                    manifest.ShowSendArrow));
            }
            catch
            {
                // Skip malformed custom pack cleanly without breaking built-in pets.
            }
        }
    }

    /// <summary>
    /// One-click user custom pet import: creates a self-contained pack folder under <see cref="CustomPacksDirectory"/>
    /// with <c>pet.json</c> and copied sprite image(s), then reloads the registry.
    /// </summary>
    public async Task<DesktopPetDescriptor> ImportCustomImagePackAsync(
        string idleImageSourcePath,
        string displayName,
        string? chatImageSourcePath = null,
        CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(idleImageSourcePath) || !File.Exists(idleImageSourcePath))
            throw new FileNotFoundException("找不到桌宠图片文件。", idleImageSourcePath);

        var idleExt = Path.GetExtension(idleImageSourcePath).ToLowerInvariant();
        if (!SupportedSpriteExtensions.Contains(idleExt))
            throw new InvalidDataException("自定义桌宠仅支持 PNG、WebP、JPEG 或 GIF 图片。");

        var cleanName = string.IsNullOrWhiteSpace(displayName)
            ? Path.GetFileNameWithoutExtension(idleImageSourcePath)
            : displayName.Trim();
        var slug = $"{SanitizeId(cleanName)}-{Guid.NewGuid().ToString("N")[..6]}";
        var packId = $"custom.{slug}";
        var packDir = Path.Combine(_customDirectory, slug);
        Directory.CreateDirectory(packDir);

        var idleFile = "idle" + idleExt;
        await CopyFileAsync(idleImageSourcePath, Path.Combine(packDir, idleFile), token);

        string? chatFile = null;
        if (!string.IsNullOrWhiteSpace(chatImageSourcePath) && File.Exists(chatImageSourcePath))
        {
            var chatExt = Path.GetExtension(chatImageSourcePath).ToLowerInvariant();
            if (SupportedSpriteExtensions.Contains(chatExt))
            {
                chatFile = "chat" + chatExt;
                await CopyFileAsync(chatImageSourcePath, Path.Combine(packDir, chatFile), token);
            }
        }

        var manifest = new DesktopPetPackManifest
        {
            Id = packId,
            Name = cleanName,
            Description = "用户导入的自定义图片桌宠（可在文件夹内替换 idle/chat/thinking/poke 图片）",
            Author = "用户自定义",
            IdleImage = idleFile,
            ChatImage = chatFile,
            ShowSendArrow = true
        };
        var manifestJson = JsonSerializer.Serialize(manifest, JsonOptions);
        await File.WriteAllTextAsync(Path.Combine(packDir, "pet.json"), manifestJson, token);

        ReloadCustomPacks();
        return Resolve(packId).Descriptor;
    }

    public bool DeleteCustomPack(string petId)
    {
        var pack = _customPacks.FirstOrDefault(p => string.Equals(p.Descriptor.Id, petId, StringComparison.OrdinalIgnoreCase));
        if (pack is null || pack.Descriptor.IsBuiltIn || string.IsNullOrWhiteSpace(pack.Descriptor.PackDirectory))
            return false;
        try
        {
            if (Directory.Exists(pack.Descriptor.PackDirectory))
                Directory.Delete(pack.Descriptor.PackDirectory, recursive: true);
        }
        catch
        {
            return false;
        }
        ReloadCustomPacks();
        return true;
    }

    public static string ResolveDefaultCustomPetsDirectory() =>
        Path.Combine(AppContext.BaseDirectory, "desktop-pets");

    private static string? ResolvePackImagePath(string packDir, string? relativeFile)
    {
        if (string.IsNullOrWhiteSpace(relativeFile)) return null;
        var fullPack = Path.GetFullPath(packDir);
        var packPrefix = fullPack.EndsWith(Path.DirectorySeparatorChar)
            ? fullPack
            : fullPack + Path.DirectorySeparatorChar;
        var combined = Path.GetFullPath(Path.Combine(fullPack, relativeFile.Trim()));
        if (!combined.StartsWith(packPrefix, StringComparison.OrdinalIgnoreCase)) return null;
        if (!File.Exists(combined)) return null;
        var ext = Path.GetExtension(combined);
        return SupportedSpriteExtensions.Contains(ext) ? combined : null;
    }

    private static string SanitizeId(string input)
    {
        var cleaned = Regex.Replace(input.ToLowerInvariant(), "[^a-z0-9_-]+", "-").Trim('-');
        return string.IsNullOrWhiteSpace(cleaned) ? "pet" : cleaned[..Math.Min(cleaned.Length, 32)];
    }

    private static async Task CopyFileAsync(string source, string destination, CancellationToken token)
    {
        await using var input = File.OpenRead(source);
        await using var output = File.Create(destination);
        await input.CopyToAsync(output, token);
    }

    private sealed class PryRibbonStarPetProvider : IDesktopPetProvider
    {
        public DesktopPetDescriptor Descriptor { get; } = new(
            Id: DefaultPetId,
            Name: "普莱 · 猫耳蝴蝶结",
            Description: "默认矢量桌宠：镂空猫耳、极简三角钴蓝蝴蝶结与硬质金色四角星发饰。",
            Author: "Pry 内置",
            IsBuiltIn: true,
            AccentHex: "#4B84E8");

        public IDesktopPetStageControl CreateStageControl(DesktopPetMotionController motion) =>
            new DesktopPetBowControl(motion);
    }

    private sealed class MinimalStarCharmPetProvider : IDesktopPetProvider
    {
        public DesktopPetDescriptor Descriptor { get; } = new(
            Id: StarCharmPetId,
            Name: "极简星芒挂饰",
            Description: "轻巧悬浮的粗线条四角星徽章与双小星环绕，适合极简桌面。",
            Author: "Pry 内置",
            IsBuiltIn: true,
            AccentHex: "#FCE14B");

        public IDesktopPetStageControl CreateStageControl(DesktopPetMotionController motion) =>
            new StarCharmPetControl(motion);
    }

    private sealed class CustomSpritePetProvider(
        DesktopPetDescriptor descriptor,
        string idlePath,
        string? chatPath,
        string? thinkingPath,
        string? pokePath,
        bool showSendArrow) : IDesktopPetProvider
    {
        public DesktopPetDescriptor Descriptor { get; } = descriptor;

        public IDesktopPetStageControl CreateStageControl(DesktopPetMotionController motion) =>
            new CustomSpritePetControl(motion, idlePath, chatPath, thinkingPath, pokePath, showSendArrow);
    }
}
