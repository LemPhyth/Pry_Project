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
    int? PreferredFrameIntervalMs => null;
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
    public int SchemaVersion { get; init; } = 1;
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Description { get; init; } = "用户自定义桌宠包";
    public string Author { get; init; } = "用户自定义";
    public string IdleImage { get; init; } = "idle.png";
    public string? ChatImage { get; init; }
    public string? ThinkingImage { get; init; }
    public string? PokeImage { get; init; }
    public Dictionary<string, DesktopPetAnimationSpec>? Animations { get; init; }
    public string AccentColor { get; init; } = "#FCE14B";
    public bool ShowSendArrow { get; init; } = true;
    public bool PixelArt { get; init; }
    public bool EnableProceduralMotion { get; init; } = true;
    public double RenderSize { get; init; } = 114.0;
    public double OffsetX { get; init; }
    public double OffsetY { get; init; }
    public bool FlipOnExpandRight { get; init; }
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
    private readonly List<IDesktopPetProvider> _bundledPacks = [];
    private readonly List<IDesktopPetProvider> _customPacks = [];
    private readonly string _customDirectory;
    private readonly string _bundledDirectory;

    public DesktopPetRegistry(string? customPacksDirectory = null, string? bundledPacksDirectory = null)
    {
        _customDirectory = string.IsNullOrWhiteSpace(customPacksDirectory)
            ? ResolveDefaultCustomPetsDirectory()
            : customPacksDirectory;
        _bundledDirectory = string.IsNullOrWhiteSpace(bundledPacksDirectory)
            ? ResolveDefaultBundledPetsDirectory()
            : bundledPacksDirectory;

        _builtIns.Add(new PryRibbonStarPetProvider());
        _builtIns.Add(new MinimalStarCharmPetProvider());
        ReloadCustomPacks();
    }

    public string CustomPacksDirectory => _customDirectory;
    public string BundledPacksDirectory => _bundledDirectory;

    public IReadOnlyList<DesktopPetDescriptor> GetAllDescriptors() =>
        _builtIns.Concat(_bundledPacks).Concat(_customPacks).Select(p => p.Descriptor).ToArray();

    public IDesktopPetProvider Resolve(string? petId)
    {
        if (!string.IsNullOrWhiteSpace(petId))
        {
            var match = _builtIns.Concat(_bundledPacks).Concat(_customPacks)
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
        _bundledPacks.Clear();
        _customPacks.Clear();
        LoadPacksFromDirectory(_bundledDirectory, _bundledPacks, isBuiltIn: true);
        LoadPacksFromDirectory(_customDirectory, _customPacks, isBuiltIn: false);
    }

    private void LoadPacksFromDirectory(string directory, List<IDesktopPetProvider> destination, bool isBuiltIn)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return;

        foreach (var dir in Directory.EnumerateDirectories(directory).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
        {
            var manifestPath = Path.Combine(dir, "pet.json");
            if (!File.Exists(manifestPath)) continue;
            try
            {
                var json = File.ReadAllText(manifestPath);
                var manifest = JsonSerializer.Deserialize<DesktopPetPackManifest>(json, JsonOptions);
                if (manifest is null) continue;
                var animations = BuildAnimationSpecs(dir, manifest);
                if (!animations.ContainsKey("idle")) continue;

                var id = string.IsNullOrWhiteSpace(manifest.Id)
                    ? $"{(isBuiltIn ? "builtin" : "custom")}.{SanitizeId(Path.GetFileName(dir))}"
                    : manifest.Id.Trim();
                if (_builtIns.Any(p => string.Equals(p.Descriptor.Id, id, StringComparison.OrdinalIgnoreCase)) ||
                    _bundledPacks.Any(p => string.Equals(p.Descriptor.Id, id, StringComparison.OrdinalIgnoreCase)) ||
                    _customPacks.Any(p => string.Equals(p.Descriptor.Id, id, StringComparison.OrdinalIgnoreCase)))
                    continue;

                var name = string.IsNullOrWhiteSpace(manifest.Name) ? Path.GetFileName(dir) : manifest.Name.Trim();
                var descriptor = new DesktopPetDescriptor(
                    Id: id,
                    Name: name,
                    Description: string.IsNullOrWhiteSpace(manifest.Description) ? "用户自定义桌宠包" : manifest.Description.Trim(),
                    Author: string.IsNullOrWhiteSpace(manifest.Author) ? "用户自定义" : manifest.Author.Trim(),
                    IsBuiltIn: isBuiltIn,
                    PackDirectory: dir,
                    AccentHex: string.IsNullOrWhiteSpace(manifest.AccentColor) ? "#FCE14B" : manifest.AccentColor.Trim());

                var renderOptions = new DesktopPetSpriteRenderOptions(
                    ShowSendArrow: manifest.ShowSendArrow,
                    PixelArt: manifest.PixelArt,
                    EnableProceduralMotion: manifest.EnableProceduralMotion,
                    RenderSize: Math.Clamp(manifest.RenderSize <= 0 ? 114.0 : manifest.RenderSize, 56.0, 148.0),
                    OffsetX: Math.Clamp(manifest.OffsetX, -48.0, 48.0),
                    OffsetY: Math.Clamp(manifest.OffsetY, -48.0, 48.0),
                    FlipOnExpandRight: manifest.FlipOnExpandRight);

                destination.Add(new CustomSpritePetProvider(descriptor, dir, animations, renderOptions));
            }
            catch
            {
                // Skip malformed pack cleanly without breaking built-in pets.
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

    /// <summary>
    /// Imports a full custom pet pack folder (either containing <c>pet.json</c> with multi-state/frame-by-frame animations,
    /// or a plain folder of PNG/WebP/GIF sequence frames for which a ready-to-edit <c>pet.json</c> is auto-generated).
    /// </summary>
    public async Task<DesktopPetDescriptor> ImportCustomPackFolderAsync(
        string sourceFolderPath,
        string? displayName = null,
        CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(sourceFolderPath) || !Directory.Exists(sourceFolderPath))
            throw new DirectoryNotFoundException($"找不到桌宠包文件夹：{sourceFolderPath}");

        var srcFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceFolderPath));
        var customRootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_customDirectory));
        if (string.Equals(srcFull, customRootFull, StringComparison.OrdinalIgnoreCase) ||
            customRootFull.StartsWith(srcFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("不能直接导入桌宠存放根目录或其上级目录。");

        var hasManifest = File.Exists(Path.Combine(srcFull, "pet.json"));
        var rootImages = Directory.EnumerateFiles(srcFull)
            .Where(DesktopPetSpriteLoader.IsSupportedImageExtension)
            .OrderBy(Path.GetFileName, Comparer<string?>.Create((a, b) => DesktopPetSpriteLoader.CompareNatural(a ?? "", b ?? "")))
            .ToArray();
        if (!hasManifest && rootImages.Length == 0)
            throw new InvalidDataException("该文件夹内既没有 pet.json，也没有可识别的 PNG / WebP / GIF / JPEG 帧图。");

        var folderName = Path.GetFileName(srcFull);
        var cleanName = string.IsNullOrWhiteSpace(displayName) ? folderName : displayName.Trim();
        var slug = $"{SanitizeId(cleanName)}-{Guid.NewGuid().ToString("N")[..6]}";
        var packId = $"custom.{slug}";
        var packDir = Path.Combine(_customDirectory, slug);
        Directory.CreateDirectory(packDir);

        try
        {
            await CopyDirectoryAsync(srcFull, packDir, token);

            var destManifestPath = Path.Combine(packDir, "pet.json");
            DesktopPetPackManifest manifest;
            if (File.Exists(destManifestPath))
            {
                var raw = await File.ReadAllTextAsync(destManifestPath, token);
                var parsed = JsonSerializer.Deserialize<DesktopPetPackManifest>(raw, JsonOptions)
                    ?? throw new InvalidDataException("pet.json 格式无法解析。");
                var desiredId = string.IsNullOrWhiteSpace(parsed.Id) ? packId : parsed.Id.Trim();
                if (_builtIns.Any(p => string.Equals(p.Descriptor.Id, desiredId, StringComparison.OrdinalIgnoreCase)) ||
                    _bundledPacks.Any(p => string.Equals(p.Descriptor.Id, desiredId, StringComparison.OrdinalIgnoreCase)) ||
                    _customPacks.Any(p => string.Equals(p.Descriptor.Id, desiredId, StringComparison.OrdinalIgnoreCase)))
                    desiredId = packId;
                manifest = parsed with
                {
                    Id = desiredId,
                    Name = string.IsNullOrWhiteSpace(parsed.Name) ? cleanName : parsed.Name.Trim()
                };
            }
            else if (rootImages.Length == 1)
            {
                manifest = new DesktopPetPackManifest
                {
                    SchemaVersion = 2,
                    Id = packId,
                    Name = cleanName,
                    Description = "用户导入的自定义图片/动图桌宠",
                    IdleImage = Path.GetFileName(rootImages[0])
                };
            }
            else
            {
                manifest = new DesktopPetPackManifest
                {
                    SchemaVersion = 2,
                    Id = packId,
                    Name = cleanName,
                    Description = $"用户导入的逐帧动画桌宠（{rootImages.Length} 帧）",
                    IdleImage = Path.GetFileName(rootImages[0]),
                    Animations = new Dictionary<string, DesktopPetAnimationSpec>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["idle"] = new DesktopPetAnimationSpec { Folder = ".", Fps = 10, Loop = true }
                    }
                };
            }

            if (!BuildAnimationSpecs(packDir, manifest).ContainsKey("idle"))
                throw new InvalidDataException("桌宠包缺少有效的 idle 待机图片或动画帧配置。");

            await File.WriteAllTextAsync(destManifestPath, JsonSerializer.Serialize(manifest, JsonOptions), token);
            ReloadCustomPacks();
            return Resolve(manifest.Id).Descriptor;
        }
        catch
        {
            try { if (Directory.Exists(packDir)) Directory.Delete(packDir, recursive: true); } catch { }
            throw;
        }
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

    public static string ResolveDefaultBundledPetsDirectory() =>
        Path.Combine(AppContext.BaseDirectory, "Resources", "DesktopPets");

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

    private static Dictionary<string, DesktopPetAnimationSpec> BuildAnimationSpecs(string packDir, DesktopPetPackManifest manifest)
    {
        var specs = new Dictionary<string, DesktopPetAnimationSpec>(StringComparer.OrdinalIgnoreCase);

        if (manifest.Animations is { Count: > 0 })
        {
            foreach (var (rawKey, spec) in manifest.Animations)
            {
                if (string.IsNullOrWhiteSpace(rawKey) || spec is null) continue;
                var key = rawKey.Trim().ToLowerInvariant();
                if (HasValidAnimationSource(packDir, spec))
                    specs[key] = spec;
            }
        }

        void TryAddLegacy(string key, string? relativeFile, bool loop)
        {
            if (specs.ContainsKey(key)) return;
            if (ResolvePackImagePath(packDir, relativeFile) is not null)
                specs[key] = new DesktopPetAnimationSpec { Image = relativeFile!.Trim(), Loop = loop };
        }

        TryAddLegacy("idle", manifest.IdleImage, loop: true);
        TryAddLegacy("chat", manifest.ChatImage, loop: true);
        TryAddLegacy("thinking", manifest.ThinkingImage, loop: true);
        TryAddLegacy("poke", manifest.PokeImage, loop: false);
        return specs;
    }

    private static bool HasValidAnimationSource(string packDir, DesktopPetAnimationSpec spec)
    {
        if (!string.IsNullOrWhiteSpace(spec.SpriteSheet))
        {
            var p = DesktopPetSpriteLoader.ResolveSafePath(packDir, spec.SpriteSheet, expectDirectory: false);
            return p is not null && DesktopPetSpriteLoader.IsSupportedImageExtension(p) && spec.FrameWidth > 0 && spec.FrameHeight > 0;
        }
        if (spec.Frames is { Count: > 0 })
        {
            return spec.Frames.Any(f =>
            {
                var p = DesktopPetSpriteLoader.ResolveSafePath(packDir, f, expectDirectory: false);
                return p is not null && DesktopPetSpriteLoader.IsSupportedImageExtension(p);
            });
        }
        if (!string.IsNullOrWhiteSpace(spec.Folder))
        {
            var folder = DesktopPetSpriteLoader.ResolveSafePath(packDir, spec.Folder, expectDirectory: true);
            return folder is not null && Directory.EnumerateFiles(folder).Any(DesktopPetSpriteLoader.IsSupportedImageExtension);
        }
        if (!string.IsNullOrWhiteSpace(spec.Image))
        {
            var p = DesktopPetSpriteLoader.ResolveSafePath(packDir, spec.Image, expectDirectory: false);
            return p is not null && DesktopPetSpriteLoader.IsSupportedImageExtension(p);
        }
        return false;
    }

    private static async Task CopyDirectoryAsync(string sourceDir, string destDir, CancellationToken token)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir))
            await CopyFileAsync(file, Path.Combine(destDir, Path.GetFileName(file)), token);
        foreach (var sub in Directory.EnumerateDirectories(sourceDir))
            await CopyDirectoryAsync(sub, Path.Combine(destDir, Path.GetFileName(sub)), token);
    }

    private sealed class CustomSpritePetProvider(
        DesktopPetDescriptor descriptor,
        string packDirectory,
        IReadOnlyDictionary<string, DesktopPetAnimationSpec> animations,
        DesktopPetSpriteRenderOptions renderOptions) : IDesktopPetProvider
    {
        public DesktopPetDescriptor Descriptor { get; } = descriptor;

        public IDesktopPetStageControl CreateStageControl(DesktopPetMotionController motion) =>
            new CustomSpritePetControl(motion, packDirectory, animations, renderOptions);
    }
}
