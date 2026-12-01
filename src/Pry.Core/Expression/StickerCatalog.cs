using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Pry.Core.Models;

namespace Pry.Core.Expression;

public sealed class StickerCatalog(string builtInManifestPath, string userDirectory)
{
    public const string CustomBuiltInIdPrefix = "builtin_custom_";
    public const string AutoBuiltInIdPrefix = "builtin_auto_";
    public const string DefaultBuiltInPackName = "普莱";
    public const string DefaultUserPackName = "我的表情";
    private const string CustomBuiltInManifestFileName = "builtin-custom.json";
    private const string UserPacksFileName = "packs.json";
    private static readonly string[] SupportedExtensions = [".png", ".jpg", ".jpeg", ".webp", ".gif"];
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly List<StickerDefinition> _stickers = [];
    private readonly HashSet<string> _customBuiltInIds = new(StringComparer.Ordinal);
    private readonly List<string> _userPacks = [];
    private string UserManifestPath => Path.Combine(userDirectory, "manifest.json");
    private string UserPacksPath => Path.Combine(userDirectory, UserPacksFileName);
    private string CustomBuiltInManifestPath => Path.Combine(BuiltInDirectory, CustomBuiltInManifestFileName);

    public string BuiltInDirectory => Path.GetFullPath(Path.GetDirectoryName(builtInManifestPath) ?? ".");
    public IReadOnlyList<StickerDefinition> Enabled => _stickers.Where(x => x.Enabled && File.Exists(x.FilePath)).ToArray();
    public IReadOnlyList<StickerDefinition> All => _stickers.ToArray();

    /// <summary>当前内置表情标签页列表（按角色名分组，默认「普莱」排在首位）。</summary>
    public IReadOnlyList<string> BuiltInPacks
    {
        get
        {
            var packs = _stickers
                .Where(x => x.Source == StickerSource.BuiltIn)
                .Select(x => NormalizePackName(x.Pack, StickerSource.BuiltIn))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (packs.Count == 0) return [DefaultBuiltInPackName];
            packs.Sort((a, b) =>
            {
                var aDefault = string.Equals(a, DefaultBuiltInPackName, StringComparison.OrdinalIgnoreCase);
                var bDefault = string.Equals(b, DefaultBuiltInPackName, StringComparison.OrdinalIgnoreCase);
                if (aDefault && !bDefault) return -1;
                if (!aDefault && bDefault) return 1;
                return StringComparer.CurrentCultureIgnoreCase.Compare(a, b);
            });
            return packs;
        }
    }

    /// <summary>用户自定义的表情标签页列表（按用户创建顺序）。</summary>
    public IReadOnlyList<string> UserPacks => _userPacks.Count > 0 ? _userPacks.ToArray() : [DefaultUserPackName];

    /// <summary>
    /// 角色可用内置表情白名单：严格匹配与角色名称一致的内置表情标签页，避免多角色串脸或使用用户自定义表情。
    /// </summary>
    public IReadOnlyList<StickerDefinition> EligibleForCharacter(CharacterDefinition? character)
    {
        var owner = character?.Name?.Trim();
        if (string.IsNullOrWhiteSpace(owner)) return [];
        return Enabled
            .Where(x => x.Source == StickerSource.BuiltIn &&
                        string.Equals(NormalizePackName(x.Pack, StickerSource.BuiltIn), owner, StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    public bool IsEditableBuiltIn(string id) =>
        !string.IsNullOrWhiteSpace(id) &&
        (id.StartsWith(CustomBuiltInIdPrefix, StringComparison.Ordinal) || _customBuiltInIds.Contains(id));

    public bool IsBuiltInDirectoryWritable()
    {
        try
        {
            Directory.CreateDirectory(BuiltInDirectory);
            var probe = Path.Combine(BuiltInDirectory, $".pry-write-probe-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        _stickers.Clear();
        _customBuiltInIds.Clear();
        _userPacks.Clear();
        var seenBuiltInFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (File.Exists(builtInManifestPath))
        {
            foreach (var item in await ReadManifestAsync(builtInManifestPath, StickerSource.BuiltIn, DefaultBuiltInPackName, cancellationToken))
            {
                if (!File.Exists(item.FilePath)) continue;
                if (!seenIds.Add(item.Id)) continue;
                seenBuiltInFiles.Add(Path.GetFullPath(item.FilePath));
                _stickers.Add(item);
            }
        }

        if (File.Exists(CustomBuiltInManifestPath))
        {
            foreach (var item in await ReadManifestAsync(CustomBuiltInManifestPath, StickerSource.BuiltIn, DefaultBuiltInPackName, cancellationToken))
            {
                if (!File.Exists(item.FilePath)) continue;
                if (!seenIds.Add(item.Id)) continue;
                seenBuiltInFiles.Add(Path.GetFullPath(item.FilePath));
                _customBuiltInIds.Add(item.Id);
                _stickers.Add(item);
            }
        }

        // Auto-discover any extra image files dropped directly into Resources/Stickers/ (pack = 普莱)
        // as well as per-character subdirectories Resources/Stickers/<角色名>/ (pack = <角色名>).
        if (Directory.Exists(BuiltInDirectory))
        {
            DiscoverDirectoryStickers(BuiltInDirectory, DefaultBuiltInPackName, seenBuiltInFiles, seenIds);

            foreach (var subDir in Directory.EnumerateDirectories(BuiltInDirectory)
                         .OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase))
            {
                var folderName = Path.GetFileName(subDir).Trim();
                if (string.IsNullOrWhiteSpace(folderName) || folderName.StartsWith('.')) continue;

                var subManifest = Path.Combine(subDir, "manifest.json");
                if (File.Exists(subManifest))
                {
                    foreach (var item in await ReadManifestAsync(subManifest, StickerSource.BuiltIn, folderName, cancellationToken))
                    {
                        if (!File.Exists(item.FilePath)) continue;
                        if (!seenIds.Add(item.Id)) continue;
                        seenBuiltInFiles.Add(Path.GetFullPath(item.FilePath));
                        _stickers.Add(item);
                    }
                }

                DiscoverDirectoryStickers(subDir, folderName, seenBuiltInFiles, seenIds, idPrefixScope: folderName + "/");
            }
        }

        Directory.CreateDirectory(userDirectory);
        if (File.Exists(UserPacksPath))
        {
            try
            {
                await using var stream = File.OpenRead(UserPacksPath);
                var loadedPacks = await JsonSerializer.DeserializeAsync<List<string>>(stream, JsonOptions, cancellationToken) ?? [];
                foreach (var p in loadedPacks)
                {
                    var clean = p?.Trim();
                    if (!string.IsNullOrWhiteSpace(clean) && !_userPacks.Contains(clean, StringComparer.OrdinalIgnoreCase))
                        _userPacks.Add(clean);
                }
            }
            catch { }
        }

        if (File.Exists(UserManifestPath))
        {
            foreach (var item in await ReadManifestAsync(UserManifestPath, StickerSource.User, DefaultUserPackName, cancellationToken))
            {
                _stickers.Add(item);
                var pack = NormalizePackName(item.Pack, StickerSource.User);
                if (!_userPacks.Contains(pack, StringComparer.OrdinalIgnoreCase))
                    _userPacks.Add(pack);
            }
        }

        if (_userPacks.Count == 0)
            _userPacks.Add(DefaultUserPackName);
    }

    private void DiscoverDirectoryStickers(string directory, string packName, HashSet<string> seenBuiltInFiles,
        HashSet<string> seenIds, string idPrefixScope = "")
    {
        var discovered = Directory.EnumerateFiles(directory)
            .Where(path => SupportedExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
            .OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase);
        foreach (var filePath in discovered)
        {
            var full = Path.GetFullPath(filePath);
            if (seenBuiltInFiles.Contains(full)) continue;
            var fileName = Path.GetFileName(full);
            var autoId = BuildDeterministicAutoId(idPrefixScope + fileName);
            if (!seenIds.Add(autoId)) continue;
            var displayName = Path.GetFileNameWithoutExtension(fileName).Trim();
            if (string.IsNullOrWhiteSpace(displayName)) displayName = "内置表情";
            seenBuiltInFiles.Add(full);
            _stickers.Add(new StickerDefinition
            {
                Id = autoId,
                Name = displayName,
                FilePath = full,
                Source = StickerSource.BuiltIn,
                Pack = packName,
                IsAnimated = IsAnimatedPath(full),
                Emotions = [displayName],
                Intensity = 0.5,
                Enabled = true,
                InteractionRole = "reaction",
                LikelyBackchannel = true
            });
        }
    }

    public StickerDefinition? Find(string? id) => id is null ? null : Enabled.FirstOrDefault(x => x.Id == id);

    public async Task<StickerDefinition> ImportAsync(string sourcePath, string name,
        IReadOnlyList<string> emotions, CancellationToken cancellationToken = default, string? pack = null,
        string? motionDescription = null)
    {
        var extension = Path.GetExtension(sourcePath).ToLowerInvariant();
        if (!SupportedExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("仅支持 PNG、JPEG、WebP 和 GIF 表情包。");
        Directory.CreateDirectory(userDirectory);
        var id = $"user_{Guid.NewGuid():N}";
        var target = Path.Combine(userDirectory, id + extension);
        await using (var input = File.OpenRead(sourcePath))
        await using (var output = File.Create(target))
            await input.CopyToAsync(output, cancellationToken);
        var cleanName = string.IsNullOrWhiteSpace(name) ? Path.GetFileNameWithoutExtension(sourcePath) : name.Trim();
        var cleanEmotions = emotions.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).Distinct().ToArray();
        var cleanPack = NormalizePackName(pack, StickerSource.User);
        if (EnsureUserPackRegistered(cleanPack))
            await SaveUserPacksAsync(cancellationToken);
        var sticker = new StickerDefinition
        {
            Id = id,
            Name = cleanName,
            FilePath = target,
            Source = StickerSource.User,
            Pack = cleanPack,
            MotionDescription = motionDescription?.Trim() ?? "",
            IsAnimated = IsAnimatedPath(target),
            Emotions = cleanEmotions,
            LikelyBackchannel = true
        };
        _stickers.Add(sticker);
        await SaveUsersAsync(cancellationToken);
        return sticker;
    }

    public async Task<StickerDefinition> ImportBuiltInAsync(string sourcePath, string name,
        IReadOnlyList<string> emotions, CancellationToken cancellationToken = default, string? pack = null,
        string? motionDescription = null)
    {
        var extension = Path.GetExtension(sourcePath).ToLowerInvariant();
        if (!SupportedExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("仅支持 PNG、JPEG、WebP 和 GIF 表情包。");
        Directory.CreateDirectory(BuiltInDirectory);
        var id = $"{CustomBuiltInIdPrefix}{Guid.NewGuid():N}";
        var target = Path.Combine(BuiltInDirectory, id + extension);
        await using (var input = File.OpenRead(sourcePath))
        await using (var output = File.Create(target))
            await input.CopyToAsync(output, cancellationToken);
        var cleanName = string.IsNullOrWhiteSpace(name) ? Path.GetFileNameWithoutExtension(sourcePath) : name.Trim();
        var cleanEmotions = emotions.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).Distinct().ToArray();
        if (cleanEmotions.Length == 0 && !string.IsNullOrWhiteSpace(cleanName)) cleanEmotions = [cleanName];
        var cleanPack = NormalizePackName(pack, StickerSource.BuiltIn);
        var sticker = new StickerDefinition
        {
            Id = id,
            Name = cleanName,
            FilePath = Path.GetFullPath(target),
            Source = StickerSource.BuiltIn,
            Pack = cleanPack,
            MotionDescription = motionDescription?.Trim() ?? "",
            IsAnimated = IsAnimatedPath(target),
            Emotions = cleanEmotions,
            Intensity = 0.5,
            Enabled = true,
            InteractionRole = "reaction",
            LikelyBackchannel = true
        };
        _stickers.Add(sticker);
        _customBuiltInIds.Add(id);
        await SaveCustomBuiltInsAsync(cancellationToken);
        return sticker;
    }

    public async Task RemoveUserAsync(string id, CancellationToken cancellationToken = default)
    {
        var sticker = _stickers.FirstOrDefault(x => x.Id == id && (x.Source == StickerSource.User || IsEditableBuiltIn(x.Id)));
        if (sticker is null) return;
        var wasCustomBuiltIn = sticker.Source == StickerSource.BuiltIn && _customBuiltInIds.Remove(sticker.Id);
        _stickers.Remove(sticker);
        if (File.Exists(sticker.FilePath)) File.Delete(sticker.FilePath);
        if (wasCustomBuiltIn) await SaveCustomBuiltInsAsync(cancellationToken);
        else await SaveUsersAsync(cancellationToken);
    }

    public async Task UpdateUserAsync(string id, string name, IReadOnlyList<string> emotions,
        string interactionRole = "reaction", bool likelyBackchannel = false,
        CancellationToken cancellationToken = default, string? pack = null, string? motionDescription = null)
    {
        var index = _stickers.FindIndex(x => x.Id == id && (x.Source == StickerSource.User || IsEditableBuiltIn(x.Id)));
        if (index < 0) return;
        var current = _stickers[index];
        var nextPack = string.IsNullOrWhiteSpace(pack)
            ? NormalizePackName(current.Pack, current.Source)
            : pack.Trim();
        if (current.Source == StickerSource.User && EnsureUserPackRegistered(nextPack))
            await SaveUserPacksAsync(cancellationToken);

        _stickers[index] = current with
        {
            Name = string.IsNullOrWhiteSpace(name) ? current.Name : name.Trim(),
            Pack = nextPack,
            MotionDescription = motionDescription is null ? current.MotionDescription : motionDescription.Trim(),
            Emotions = emotions.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).Distinct().ToArray(),
            InteractionRole = string.IsNullOrWhiteSpace(interactionRole) ? "reaction" : interactionRole,
            LikelyBackchannel = likelyBackchannel
        };
        if (_stickers[index].Source == StickerSource.BuiltIn) await SaveCustomBuiltInsAsync(cancellationToken);
        else await SaveUsersAsync(cancellationToken);
    }

    public async Task<string> CreateUserPackAsync(string name, CancellationToken cancellationToken = default)
    {
        var clean = ValidatePackName(name);
        if (BuiltInPacks.Contains(clean, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException($"标签页「{clean}」与内置角色表情页重名，请换一个名称。");
        if (_userPacks.Contains(clean, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException($"表情标签页「{clean}」已存在。");
        _userPacks.Add(clean);
        await SaveUserPacksAsync(cancellationToken);
        return clean;
    }

    public async Task<string> RenameUserPackAsync(string oldName, string newName, CancellationToken cancellationToken = default)
    {
        var source = oldName?.Trim() ?? "";
        var index = _userPacks.FindIndex(x => string.Equals(x, source, StringComparison.OrdinalIgnoreCase));
        if (index < 0) throw new KeyNotFoundException($"找不到自定义表情标签页「{source}」。");
        var clean = ValidatePackName(newName);
        if (BuiltInPacks.Contains(clean, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException($"标签页「{clean}」与内置角色表情页重名，请换一个名称。");
        var conflictIndex = _userPacks.FindIndex(x => string.Equals(x, clean, StringComparison.OrdinalIgnoreCase));
        if (conflictIndex >= 0 && conflictIndex != index)
            throw new InvalidOperationException($"表情标签页「{clean}」已存在。");

        var previous = _userPacks[index];
        _userPacks[index] = clean;
        var movedAny = false;
        for (var i = 0; i < _stickers.Count; i++)
        {
            if (_stickers[i].Source == StickerSource.User &&
                string.Equals(NormalizePackName(_stickers[i].Pack, StickerSource.User), previous, StringComparison.OrdinalIgnoreCase))
            {
                _stickers[i] = _stickers[i] with { Pack = clean };
                movedAny = true;
            }
        }
        await SaveUserPacksAsync(cancellationToken);
        if (movedAny) await SaveUsersAsync(cancellationToken);
        return clean;
    }

    public async Task<string> DeleteUserPackAsync(string name, CancellationToken cancellationToken = default)
    {
        var target = name?.Trim() ?? "";
        var index = _userPacks.FindIndex(x => string.Equals(x, target, StringComparison.OrdinalIgnoreCase));
        if (index < 0) throw new KeyNotFoundException($"找不到自定义表情标签页「{target}」。");
        if (_userPacks.Count <= 1)
            throw new InvalidOperationException("至少需要保留一个自定义表情标签页。");

        var removed = _userPacks[index];
        _userPacks.RemoveAt(index);
        var fallback = _userPacks[0];
        var movedAny = false;
        for (var i = 0; i < _stickers.Count; i++)
        {
            if (_stickers[i].Source == StickerSource.User &&
                string.Equals(NormalizePackName(_stickers[i].Pack, StickerSource.User), removed, StringComparison.OrdinalIgnoreCase))
            {
                _stickers[i] = _stickers[i] with { Pack = fallback };
                movedAny = true;
            }
        }
        await SaveUserPacksAsync(cancellationToken);
        if (movedAny) await SaveUsersAsync(cancellationToken);
        return fallback;
    }

    public static string NormalizePackName(string? pack, StickerSource source)
    {
        var trimmed = pack?.Trim();
        if (!string.IsNullOrWhiteSpace(trimmed)) return trimmed;
        return source == StickerSource.BuiltIn ? DefaultBuiltInPackName : DefaultUserPackName;
    }

    private static string ValidatePackName(string? name)
    {
        var clean = name?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(clean))
            throw new ArgumentException("标签页名称不能为空。", nameof(name));
        if (clean.Length > 40)
            throw new ArgumentException("标签页名称不能超过 40 个字符。", nameof(name));
        if (clean.Contains('/') || clean.Contains('\\'))
            throw new ArgumentException("标签页名称不能包含斜杠字符。", nameof(name));
        if (string.Equals(clean, "全部", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("「全部」是系统保留分类名，请使用其他名称。", nameof(name));
        return clean;
    }

    private bool EnsureUserPackRegistered(string packName)
    {
        if (_userPacks.Contains(packName, StringComparer.OrdinalIgnoreCase)) return false;
        _userPacks.Add(packName);
        return true;
    }

    private static string BuildDeterministicAutoId(string fileName)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(fileName.Trim().ToLowerInvariant()));
        return AutoBuiltInIdPrefix + Convert.ToHexString(hash.AsSpan(0, 6)).ToLowerInvariant();
    }

    private async Task SaveUserPacksAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(userDirectory);
        await using var stream = File.Create(UserPacksPath);
        await JsonSerializer.SerializeAsync(stream, _userPacks, JsonOptions, cancellationToken);
    }

    public static bool IsAnimatedPath(string? filePath) =>
        !string.IsNullOrWhiteSpace(filePath) &&
        Path.GetExtension(filePath).Equals(".gif", StringComparison.OrdinalIgnoreCase);

    private async Task SaveCustomBuiltInsAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(BuiltInDirectory);
        var entries = _stickers.Where(x => x.Source == StickerSource.BuiltIn && _customBuiltInIds.Contains(x.Id))
            .Select(x => new StickerManifestEntry
            {
                Id = x.Id,
                Name = x.Name,
                File = Path.GetFileName(x.FilePath),
                Pack = NormalizePackName(x.Pack, StickerSource.BuiltIn),
                MotionDescription = string.IsNullOrWhiteSpace(x.MotionDescription) ? null : x.MotionDescription.Trim(),
                Emotions = x.Emotions,
                Situations = x.Situations,
                AvoidWhen = x.AvoidWhen,
                Intensity = x.Intensity,
                Enabled = x.Enabled,
                InteractionRole = x.InteractionRole,
                LikelyBackchannel = x.LikelyBackchannel
            }).ToArray();
        await using var stream = File.Create(CustomBuiltInManifestPath);
        await JsonSerializer.SerializeAsync(stream, entries, JsonOptions, cancellationToken);
    }

    private async Task<IReadOnlyList<StickerDefinition>> ReadManifestAsync(string path, StickerSource source,
        string defaultPack, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        var entries = await JsonSerializer.DeserializeAsync<List<StickerManifestEntry>>(stream, JsonOptions, cancellationToken) ?? [];
        var baseDirectory = Path.GetDirectoryName(path)!;
        return entries.Select(x =>
        {
            var full = Path.GetFullPath(Path.Combine(baseDirectory, x.File));
            return new StickerDefinition
            {
                Id = x.Id,
                Name = x.Name,
                FilePath = full,
                Source = source,
                Pack = string.IsNullOrWhiteSpace(x.Pack) ? defaultPack : x.Pack.Trim(),
                MotionDescription = x.MotionDescription?.Trim() ?? "",
                IsAnimated = IsAnimatedPath(full),
                Emotions = x.Emotions,
                Situations = x.Situations,
                AvoidWhen = x.AvoidWhen,
                Intensity = Math.Clamp(x.Intensity, 0, 1),
                Enabled = x.Enabled,
                InteractionRole = x.InteractionRole,
                LikelyBackchannel = x.LikelyBackchannel
            };
        }).ToArray();
    }

    private async Task SaveUsersAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(userDirectory);
        var entries = _stickers.Where(x => x.Source == StickerSource.User).Select(x => new StickerManifestEntry
        {
            Id = x.Id,
            Name = x.Name,
            File = Path.GetFileName(x.FilePath),
            Pack = NormalizePackName(x.Pack, StickerSource.User),
            MotionDescription = string.IsNullOrWhiteSpace(x.MotionDescription) ? null : x.MotionDescription.Trim(),
            Emotions = x.Emotions,
            Situations = x.Situations,
            AvoidWhen = x.AvoidWhen,
            Intensity = x.Intensity,
            Enabled = x.Enabled,
            InteractionRole = x.InteractionRole,
            LikelyBackchannel = x.LikelyBackchannel
        }).ToArray();
        await using var stream = File.Create(UserManifestPath);
        await JsonSerializer.SerializeAsync(stream, entries, JsonOptions, cancellationToken);
    }

    private sealed record StickerManifestEntry
    {
        public required string Id { get; init; }
        public required string Name { get; init; }
        public required string File { get; init; }
        public string? Pack { get; init; }
        public string? MotionDescription { get; init; }
        public IReadOnlyList<string> Emotions { get; init; } = [];
        public IReadOnlyList<string> Situations { get; init; } = [];
        public IReadOnlyList<string> AvoidWhen { get; init; } = [];
        public double Intensity { get; init; } = 0.5;
        public bool Enabled { get; init; } = true;
        public string InteractionRole { get; init; } = "reaction";
        public bool LikelyBackchannel { get; init; }
    }
}
