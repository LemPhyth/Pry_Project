using System.Text.RegularExpressions;
using Pry.Contracts;
using Pry.Core.Configuration;
using Pry.Core.Intelligence;
using Pry.Core.Memory;
using Pry.Core.Models;
using Pry.Core.Prompting;

namespace Pry.Api.Services;

public sealed partial class ConfigurationApplicationService(IConfiguration configuration, BackendRuntime runtime,
    ConversationSessionService sessions, MediaAssetStore media, MemoryDatabase database,
    CharacterLearningCleanup learning,
    MemoryEmbeddingService? embeddings = null, CharacterInteractionProfileService? interactionProfiles = null,
    CompanionOperationCoordinator? operations = null, Pry.Api.Narrative.NarrativeHost? narrative = null,
    Pry.Api.Narrative.ReplyEngineOptions? engine = null, LocalCredentialStore? credentials = null)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public IReadOnlyList<CharacterSummaryResponse> ListCharacters() => runtime.Characters.Select(ToSummary).ToArray();

    public CharacterResponse GetCharacter(string id) => ToResponse(FindCharacter(id));

    public async Task<CharacterResponse> CreateCharacterAsync(SaveCharacterRequest request, CancellationToken token)
    {
        var id = $"character-{Guid.NewGuid():N}";
        return await SaveCharacterAsync(id, request, creating: true, token);
    }

    public Task<CharacterResponse> UpdateCharacterAsync(string id, SaveCharacterRequest request, CancellationToken token)
    {
        ValidateId(id); _ = FindCharacter(id);
        return SaveCharacterAsync(id, request, creating: false, token);
    }

    public async Task<CharacterResponse> RestorePresetCharacterAsync(RestorePresetCharacterRequest? request, CancellationToken token)
    {
        using var operation = operations is null ? null : await operations.EnterForegroundAsync(token);
        await _gate.WaitAsync(token);
        try
        {
            var preset = await runtime.LoadBuiltInPresetCharacterAsync(token);
            var existing = runtime.Characters.FirstOrDefault(x => x.Id == preset.Id);
            var resetIfExists = request?.ResetIfExists == true;
            if (existing is not null && !resetIfExists) return ToResponse(existing);

            var overridePath = Path.Combine(CharacterDirectory, preset.Id + ".json");
            var legacyPath = Path.Combine(DataDirectory, "character.json");
            await sessions.ReconfigureAsync(async ct =>
            {
                if (File.Exists(overridePath)) File.Delete(overridePath);
                if (File.Exists(legacyPath))
                {
                    try
                    {
                        var legacy = await JsonConfiguration.LoadAsync<CharacterDefinition>(legacyPath, ct);
                        if (string.Equals(legacy.Id, preset.Id, StringComparison.Ordinal)) File.Delete(legacyPath);
                    }
                    catch { }
                }
                if (runtime.Preferences.DismissedBuiltInCharacterIds.Contains(preset.Id, StringComparer.Ordinal))
                {
                    var remaining = runtime.Preferences.DismissedBuiltInCharacterIds
                        .Where(x => !string.Equals(x, preset.Id, StringComparison.Ordinal))
                        .ToArray();
                    await JsonConfiguration.SaveAsync(PreferencesPath,
                        runtime.Preferences with { DismissedBuiltInCharacterIds = remaining }, ct);
                }
                await runtime.RefreshContentAsync(ct);
                if (engine?.IsNarrator == true && engine.ProposalVersion == 2 && narrative is not null)
                    await narrative.EnsureCharacterContinuityAsync(preset.Id, ct);
            }, token);
            return ToResponse(FindCharacter(preset.Id));
        }
        finally { _gate.Release(); }
    }

    public async Task DeleteCharacterAsync(string id, CancellationToken token)
    {
        using var operation = operations is null ? null : await operations.EnterForegroundAsync(token);
        await _gate.WaitAsync(token);
        try
        {
            ValidateId(id); _ = FindCharacter(id);
            var builtIn = await runtime.LoadBuiltInPresetCharacterAsync(token);
            var isBuiltIn = string.Equals(id, builtIn.Id, StringComparison.Ordinal);
            var path = Path.Combine(CharacterDirectory, id + ".json");
            var hasOverrideFile = File.Exists(path);
            if (!hasOverrideFile && !isBuiltIn)
                throw new ResourceConflictException("character", id, "找不到对应的角色卡文件。");
            // 学习状态故意不在这条 EXISTS 里：它一存在就永远存在，加进判定等于把角色卡变成删不掉。
            // 它的处理方式是跟着卡片一起清掉（下面 learning.PurgeAsync 那一步），不是拦住删除。
            if (await database.CharacterHasReferencesAsync(id, token))
                throw new ResourceConflictException("character", id, "角色卡仍被对话或长期记忆引用，请先删除相关数据。");

            var fallback = runtime.Characters.FirstOrDefault(x => x.Id != id)?.Id;
            if (fallback is null)
                throw new ResourceConflictException("character", id, "至少需要保留一张可用角色卡。");
            var backup = hasOverrideFile ? path + $".deleting-{Guid.NewGuid():N}" : null;
            var legacyPath = Path.Combine(DataDirectory, "character.json");
            string? legacyBackup = null;
            if (isBuiltIn && File.Exists(legacyPath))
            {
                try
                {
                    var legacy = await JsonConfiguration.LoadAsync<CharacterDefinition>(legacyPath, token);
                    if (string.Equals(legacy.Id, id, StringComparison.Ordinal))
                        legacyBackup = legacyPath + $".deleting-{Guid.NewGuid():N}";
                }
                catch { }
            }
            var interactionPath = interactionProfiles?.GetOverridePath(id);
            var interactionBackup = interactionPath is not null && File.Exists(interactionPath)
                ? interactionPath + $".deleting-{Guid.NewGuid():N}" : null;
            if (backup is not null) File.Move(path, backup);
            if (legacyBackup is not null) File.Move(legacyPath, legacyBackup);
            if (interactionBackup is not null) File.Move(interactionPath!, interactionBackup);
            try
            {
                // 学习状态跟着卡片走，且必须落在"卡片还能原样退回去"这一段里：这四条删除各自是一个
                // 事务，过了下面 Reconfigure 那条线，内存里的角色表就已经不含这张卡了——那时再失败，
                // catch 只能把 JSON 文件放回去，列表里却看不见她，删除变得无法重试，剩下的行也就永远
                // 没人能清（QA-P3STATE-03 记的正是这个终态：用户删过的角色，其关系与经验仍在库里）。
                await learning.PurgeAsync(id, token);
                await sessions.ReconfigureAsync(async ct =>
                {
                    var updatedPrefs = runtime.Preferences;
                    var prefsChanged = false;
                    if (updatedPrefs.SelectedCharacterId == id)
                    {
                        updatedPrefs = updatedPrefs with { SelectedCharacterId = fallback };
                        prefsChanged = true;
                    }
                    if (isBuiltIn && !updatedPrefs.DismissedBuiltInCharacterIds.Contains(id, StringComparer.Ordinal))
                    {
                        updatedPrefs = updatedPrefs with
                        {
                            DismissedBuiltInCharacterIds = [.. updatedPrefs.DismissedBuiltInCharacterIds, id]
                        };
                        prefsChanged = true;
                    }
                    if (prefsChanged)
                        await JsonConfiguration.SaveAsync(PreferencesPath, updatedPrefs, ct);
                    await runtime.RefreshContentAsync(ct);
                }, token);
                if (backup is not null && File.Exists(backup)) File.Delete(backup);
                if (legacyBackup is not null && File.Exists(legacyBackup)) File.Delete(legacyBackup);
                if (interactionBackup is not null && File.Exists(interactionBackup)) File.Delete(interactionBackup);
            }
            catch
            {
                if (backup is not null && File.Exists(backup) && !File.Exists(path)) File.Move(backup, path);
                if (legacyBackup is not null && File.Exists(legacyBackup) && !File.Exists(legacyPath)) File.Move(legacyBackup, legacyPath);
                if (interactionBackup is not null && File.Exists(interactionBackup) && !File.Exists(interactionPath!))
                    File.Move(interactionBackup, interactionPath!);
                throw;
            }
        }
        finally { _gate.Release(); }
    }

    public ClientPreferencesResponse GetPreferences() => ToResponse(runtime.Preferences);

    public async Task<EmbeddingStatusResponse> UpdateEmbeddingSelectionAsync(UpdateEmbeddingSettingsRequest request,
        CancellationToken token)
    {
        string? modelId = null;
        if (request.Enabled)
        {
            modelId = ContractValidation.Required(request.ModelId, "modelId", 128);
            var profile = runtime.ModelProfiles.FirstOrDefault(item => item.Id == modelId);
            if (profile is null || !profile.Capabilities.Embeddings || !runtime.IsModelAvailable(profile))
                throw new ApiValidationException("modelId", "模型不存在、文件不可用或不支持 Embedding");
        }
        await _gate.WaitAsync(token);
        try
        {
            var updated = runtime.Preferences with { ActiveEmbeddingModelId = modelId };
            await JsonConfiguration.SaveAsync(PreferencesPath, updated, token);
            await runtime.ApplyPreferencesSnapshotAsync(updated, token);
            return embeddings is null
                ? new EmbeddingStatusResponse(modelId is not null, modelId is null ? "disabled" : "idle", modelId, 0, 0, null, null, false)
                : await embeddings.GetStatusAsync(token);
        }
        finally { _gate.Release(); }
    }

    public IReadOnlyList<ModelProfileResponse> GetModels() => runtime.ModelProfiles.Select(profile =>
    {
        var tuning = runtime.Preferences.ModelTunings.TryGetValue(profile.Id, out var value) ? value : null;
        var effective = ApplyTuning(profile, tuning);
        var response = new ModelProfileResponse(profile.Id, profile.DisplayName, profile.Provider, profile.ModelName,
            profile.Capabilities, effective.ContextSize, effective.MaxOutputTokens, effective.Temperature,
            effective.GpuLayers, effective.ComputeDevice, effective.EnableThinking,
            profile.Id == runtime.ActiveTextModelId, profile.Id == runtime.ActiveVisionModelId,
            runtime.Preferences.CustomModels.Any(x => x.Id == profile.Id));
        var tags = runtime.Preferences.ModelTags.TryGetValue(profile.Id, out var userTags) ? userTags : profile.Tags;
        return response with
        {
            Source = ModelSource(profile), Available = runtime.IsModelAvailable(profile), Tags = tags,
            SelectedForEmbedding = profile.Id == runtime.ActiveEmbeddingModelId,
            HasApiKey = runtime.HasApiKey(profile)
        };
    }).ToArray();

    public async Task<ModelScanResponse> ScanModelsAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            var result = await runtime.ScanModelsAsync(token);
            return new ModelScanResponse(result.FoundCount, result.AddedCount, GetModels());
        }
        finally { _gate.Release(); }
    }

    public async Task<ModelProfileResponse> UpdateModelTagsAsync(string id, UpdateModelTagsRequest request,
        CancellationToken token)
    {
        ValidateId(id);
        _ = runtime.ModelProfiles.FirstOrDefault(x => x.Id == id) ?? throw new ResourceNotFoundException("model", id);
        var tags = NormalizeTags(request.Tags);
        await _gate.WaitAsync(token);
        try
        {
            var overrides = runtime.Preferences.ModelTags.ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
            overrides[id] = tags;
            var updated = runtime.Preferences with { ModelTags = overrides };
            await JsonConfiguration.SaveAsync(PreferencesPath, updated, token);
            await runtime.ApplyPreferencesSnapshotAsync(updated, token);
            return GetModels().Single(x => x.Id == id);
        }
        finally { _gate.Release(); }
    }

    public Task<ModelProfileResponse> CreateCustomModelAsync(SaveCustomModelRequest request, CancellationToken token) =>
        SaveCustomModelAsync($"custom-{Guid.NewGuid():N}", request, true, token);

    public Task<ModelProfileResponse> CreateNetworkModelAsync(SaveNetworkModelRequest request, CancellationToken token) =>
        SaveCustomModelAsync($"custom-{Guid.NewGuid():N}", ToCustomRequest(request), true, token);

    public Task<ModelProfileResponse> UpdateNetworkModelAsync(string id, SaveNetworkModelRequest request,
        CancellationToken token)
    {
        ValidateId(id);
        if (!runtime.Preferences.CustomModels.Any(x => x.Id == id && x.Provider == "openai-compatible"))
            throw new ResourceNotFoundException("network_model", id);
        return SaveCustomModelAsync(id, ToCustomRequest(request), false, token);
    }

    public async Task DeleteNetworkModelAsync(string id, CancellationToken token)
    {
        ValidateId(id);
        if (!runtime.Preferences.CustomModels.Any(x => x.Id == id && x.Provider == "openai-compatible"))
            throw new ResourceNotFoundException("network_model", id);
        await DeleteCustomModelAsync(id, token);
    }

    public Task<SpeechModelResponse> CreateSpeechModelAsync(SaveSpeechModelRequest request, CancellationToken token) =>
        SaveSpeechModelAsync($"speech-{Guid.NewGuid():N}", request, true, token);

    public Task<SpeechModelResponse> UpdateSpeechModelAsync(string id, SaveSpeechModelRequest request, CancellationToken token)
    {
        ValidateId(id);
        if (!runtime.Preferences.CustomSpeechModels.Any(x => x.Id == id))
            throw new ResourceNotFoundException("speech_model", id);
        return SaveSpeechModelAsync(id, request, false, token);
    }

    public async Task DeleteSpeechModelAsync(string id, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            ValidateId(id);
            if (!runtime.Preferences.CustomSpeechModels.Any(x => x.Id == id))
                throw new ResourceNotFoundException("speech_model", id);
            if (runtime.ActiveSpeechModelId == id)
                throw new ResourceConflictException("speech_model", id, "不能删除当前选中的语音模型，请先切换模型。");
            var updated = runtime.Preferences with
            {
                CustomSpeechModels = runtime.Preferences.CustomSpeechModels.Where(x => x.Id != id).ToArray()
            };
            await sessions.ReconfigureAsync(async ct =>
            {
                await JsonConfiguration.SaveAsync(PreferencesPath, updated, ct); await runtime.ReloadAsync(ct);
            }, token);
        }
        finally { _gate.Release(); }
    }

    public async Task<ModelProfileResponse> UpdateCustomModelAsync(string id, SaveCustomModelRequest request,
        CancellationToken token)
    {
        ValidateId(id);
        if (!runtime.Preferences.CustomModels.Any(x => x.Id == id)) throw new ResourceNotFoundException("custom_model", id);
        return await SaveCustomModelAsync(id, request, false, token);
    }

    public async Task DeleteCustomModelAsync(string id, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            if (!runtime.Preferences.CustomModels.Any(x => x.Id == id)) throw new ResourceNotFoundException("custom_model", id);
            if (id == runtime.ActiveTextModelId || id == runtime.ActiveVisionModelId || id == runtime.ActiveEmbeddingModelId)
                throw new ResourceConflictException("model", id, "不能删除当前选中的模型，请先切换或停用该模型。");
            var updated = runtime.Preferences with { CustomModels = runtime.Preferences.CustomModels.Where(x => x.Id != id).ToArray() };
            credentials?.Remove(id);
            await sessions.ReconfigureAsync(async ct =>
            {
                await JsonConfiguration.SaveAsync(PreferencesPath, updated, ct); await runtime.ReloadAsync(ct);
            }, token);
            if (embeddings is not null) await embeddings.ResetAsync();
        }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<ModelProfileResponse>> UpdateModelSelectionAsync(UpdateModelSelectionRequest request,
        CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            var updated = ApplyModelSelection(runtime.Preferences, request);
            await sessions.ReconfigureAsync(async ct =>
            {
                await JsonConfiguration.SaveAsync(PreferencesPath, updated, ct);
                await runtime.ReloadAsync(ct);
            }, token);
            if (embeddings is not null) await embeddings.ResetAsync();
            return GetModels();
        }
        finally { _gate.Release(); }
    }

    public async Task<ClientPreferencesResponse> UpdateAppearanceMediaAsync(UpdateAppearanceMediaRequest request,
        CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            var updated = await ApplyAppearanceAsync(runtime.Preferences, request, token);
            await sessions.ReconfigureAsync(async ct =>
            {
                await JsonConfiguration.SaveAsync(PreferencesPath, updated, ct);
                await runtime.RefreshContentAsync(ct);
            }, token);
            return ToResponse(runtime.Preferences);
        }
        finally { _gate.Release(); }
    }

    public string GetAppearancePath(string kind)
    {
        var path = kind switch { "background" => runtime.Preferences.Theme.BackgroundImagePath, "user-avatar" => runtime.Preferences.Theme.UserAvatarPath, _ => null };
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) throw new ResourceNotFoundException("appearance", kind);
        return path;
    }

    public async Task<ClientPreferencesResponse> UpdatePreferencesAsync(UpdateClientPreferencesRequest request,
        CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            var updated = await ApplyPreferencesAsync(runtime.Preferences, request, token);
            await sessions.ReconfigureAsync(async ct =>
            {
                await JsonConfiguration.SaveAsync(PreferencesPath, updated, ct);
                await runtime.RefreshContentAsync(ct);
            }, token);
            return ToResponse(runtime.Preferences);
        }
        finally { _gate.Release(); }
    }

    public async Task<SaveSettingsResponse> SaveSettingsAsync(SaveSettingsRequest request, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request.Preferences);
        ArgumentNullException.ThrowIfNull(request.Appearance);
        ArgumentNullException.ThrowIfNull(request.Models);
        await _gate.WaitAsync(token);
        try
        {
            var previous = runtime.Preferences;
            var updated = await ApplyPreferencesAsync(runtime.Preferences, request.Preferences, token);
            updated = await ApplyAppearanceAsync(updated, request.Appearance, token);
            updated = ApplyModelSelection(updated, request.Models);
            var reloadModels = RequiresModelReload(previous, updated);
            await sessions.ReconfigureAsync(async ct =>
            {
                await JsonConfiguration.SaveAsync(PreferencesPath, updated, ct);
                if (reloadModels) await runtime.ReloadAsync(ct);
                else await runtime.ApplyPreferencesSnapshotAsync(updated, ct);
            }, token);
            if (reloadModels && embeddings is not null) await embeddings.ResetAsync();
            return new SaveSettingsResponse(ToResponse(runtime.Preferences), GetModels())
            {
                RuntimeAction = reloadModels ? "models_reloaded" : "settings_applied"
            };
        }
        finally { _gate.Release(); }
    }

    public static bool RequiresModelReload(UserPreferences previous, UserPreferences updated) =>
        !string.Equals(previous.ActiveModelId, updated.ActiveModelId, StringComparison.Ordinal) ||
        !string.Equals(previous.ActiveVisionModelId, updated.ActiveVisionModelId, StringComparison.Ordinal) ||
        previous.EnableThinking != updated.EnableThinking ||
        previous.ModelTuning != updated.ModelTuning ||
        !DictionaryEqual(previous.ModelTunings, updated.ModelTunings) ||
        !previous.CustomModels.SequenceEqual(updated.CustomModels);

    private static bool DictionaryEqual<TKey, TValue>(IReadOnlyDictionary<TKey, TValue> left,
        IReadOnlyDictionary<TKey, TValue> right) where TKey : notnull =>
        left.Count == right.Count && left.All(item => right.TryGetValue(item.Key, out var value) &&
            EqualityComparer<TValue>.Default.Equals(item.Value, value));

    public async Task<ClientPreferencesResponse> SaveUserProfileAsync(SaveUserProfileRequest request,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request.Profile);
        await _gate.WaitAsync(token);
        try
        {
            var updated = await ApplyPreferencesAsync(runtime.Preferences,
                new UpdateClientPreferencesRequest(null, null, request.Profile, null, null, null, null), token);
            updated = await ApplyAppearanceAsync(updated,
                new UpdateAppearanceMediaRequest(null, false, request.AvatarMediaId, request.ClearAvatar,
                    null, request.AvatarDisplay), token);
            await sessions.ReconfigureAsync(async ct =>
            {
                await JsonConfiguration.SaveAsync(PreferencesPath, updated, ct);
                await runtime.RefreshContentAsync(ct);
            }, token);
            return ToResponse(runtime.Preferences);
        }
        finally { _gate.Release(); }
    }

    public string GetAvatarPath(string id)
    {
        var character = FindCharacter(id);
        if (string.IsNullOrWhiteSpace(character.AvatarPath) || !File.Exists(character.AvatarPath))
            throw new ResourceNotFoundException("character_avatar", id);
        return character.AvatarPath;
    }

    private async Task<CharacterResponse> SaveCharacterAsync(string id, SaveCharacterRequest request, bool creating,
        CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            ValidateId(id);
            var existing = creating ? null : FindCharacter(id);
            string? avatarPath = request.ClearAvatar ? null : NormalizePersistedAvatarPath(existing?.AvatarPath);
            if (request.AvatarMediaId is not null)
            {
                var asset = await media.ResolveAsync(request.AvatarMediaId, token);
                if (asset.Metadata.Kind != nameof(ChatAttachmentKind.Image)) throw new ApiValidationException("avatarMediaId", "头像必须是图片资源");
                avatarPath = asset.Path;
            }
            var character = new CharacterDefinition
            {
                Id = id,
                Name = ContractValidation.Required(request.Name, "name", 100),
                CardName = ContractValidation.Required(request.CardName, "cardName", 150),
                UserName = string.IsNullOrWhiteSpace(request.UserName) ? "你" : Limit(request.UserName, "userName", 100),
                Identity = Limit(request.Identity, "identity", 10_000),
                Relationship = Limit(request.Relationship, "relationship", 5_000),
                Personality = Limit(request.Personality, "personality", 10_000),
                HobbiesAndHabits = Limit(request.HobbiesAndHabits, "hobbiesAndHabits", 5_000),
                SpeechStyle = Limit(request.SpeechStyle, "speechStyle", 5_000),
                BehavioralRules = CleanLines(request.BehavioralRules, "behavioralRules"),
                WorldFacts = CleanLines(request.WorldFacts, "worldFacts"), InitialState = request.InitialState ?? new RuntimeState(),
                Greeting = string.IsNullOrWhiteSpace(request.Greeting) ? "你好。" : Limit(request.Greeting, "greeting", 2_000),
                PromptMode = request.PromptMode,
                LegacySystemPrompt = Limit(request.LegacySystemPrompt, "legacySystemPrompt", 30_000),
                LegacyPresetDialogues = CleanPresetDialogues(request.LegacyPresetDialogues),
                AvatarPath = avatarPath, AvatarDisplay = ValidateDisplay(request.AvatarDisplay ?? existing?.AvatarDisplay ?? new ImageDisplayPreferences())
            };
            try { JsonConfiguration.Validate(character); }
            catch (InvalidDataException ex) { throw new ApiValidationException("character", ex.Message); }
            await sessions.ReconfigureAsync(async ct =>
            {
                await JsonConfiguration.SaveAsync(Path.Combine(CharacterDirectory, id + ".json"), character, ct);
                await runtime.RefreshContentAsync(ct);
                if (engine?.IsNarrator == true && engine.ProposalVersion == 2 && narrative is not null)
                    await narrative.EnsureCharacterContinuityAsync(id, ct);
            }, token);
            return ToResponse(FindCharacter(id));
        }
        finally { _gate.Release(); }
    }

    private string? NormalizePersistedAvatarPath(string? avatarPath)
    {
        if (string.IsNullOrWhiteSpace(avatarPath) || !Path.IsPathRooted(avatarPath)) return avatarPath;
        var resourceRoot = Path.GetFullPath(runtime.ResourceDirectory);
        var full = Path.GetFullPath(avatarPath);
        return full.StartsWith(resourceRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            ? Path.GetRelativePath(resourceRoot, full).Replace('\\', '/')
            : avatarPath;
    }

    private CharacterDefinition FindCharacter(string id)
    {
        ValidateId(id);
        return runtime.Characters.FirstOrDefault(x => x.Id == id) ?? throw new ResourceNotFoundException("character", id);
    }

    private CharacterSummaryResponse ToSummary(CharacterDefinition value) => new(value.Id, value.Name, value.CardName,
        string.IsNullOrWhiteSpace(value.AvatarPath) ? null : $"/api/v1/characters/{value.Id}/avatar",
        value.Id == runtime.Preferences.SelectedCharacterId) { PromptMode = value.PromptMode };
    private static CharacterResponse ToResponse(CharacterDefinition value) => new(value.SchemaVersion, value.Id, value.Name,
        value.CardName, value.UserName, value.Identity, value.Personality, value.SpeechStyle, value.BehavioralRules,
        value.WorldFacts, value.InitialState, value.Greeting, value.PromptMode, value.LegacySystemPrompt,
        string.IsNullOrWhiteSpace(value.AvatarPath) ? null : $"/api/v1/characters/{value.Id}/avatar", value.AvatarDisplay)
    {
        Relationship = value.Relationship,
        HobbiesAndHabits = value.HobbiesAndHabits,
        LegacyPresetDialogues = value.LegacyPresetDialogues
    };

    private static IReadOnlyList<CharacterPresetDialogue> CleanPresetDialogues(IReadOnlyList<CharacterPresetDialogue>? values)
    {
        if (values is null || values.Count == 0) return [];
        var result = new List<CharacterPresetDialogue>(Math.Min(values.Count, 12));
        foreach (var item in values)
        {
            if (item is null) continue;
            var user = (item.User ?? "").Trim();
            var assistant = (item.Assistant ?? "").Trim();
            if (user.Length == 0 && assistant.Length == 0) continue;
            if (user.Length > 4000) throw new ApiValidationException("legacyPresetDialogues.user", "单条预设 User 对话不能超过 4000 字符");
            if (assistant.Length > 4000) throw new ApiValidationException("legacyPresetDialogues.assistant", "单条预设 Assistant 对话不能超过 4000 字符");
            result.Add(new CharacterPresetDialogue(user, assistant));
            if (result.Count >= 12) break;
        }
        return result;
    }

    private static ClientPreferencesResponse ToResponse(UserPreferences value) => new(value.SelectedCharacterId,
        value.ActiveConversationId, value.ActiveModelId, value.ActiveVisionModelId, value.ActiveSpeechModelId,
        value.UserProfile, value.DesktopPet, value.Shortcuts, value.TurnTakingOverride,
        new ClientThemePreferences(value.Theme.ThemeMode, value.Theme.AccentColor, value.Theme.UseGlassEffects,
            value.Theme.LiveSidebarResize, value.Theme.BackgroundDimOpacity, value.Theme.BackgroundImageOpacity,
            value.Theme.BackgroundBlurMode, value.Theme.BackgroundBlurRadius, value.Theme.AvatarSize,
            value.Theme.BubbleFontSize, value.Theme.BubbleMaxWidth, value.Theme.BubbleSpacing)
        {
            MainWindowLayoutMode = value.Theme.MainWindowLayoutMode,
            ChatComposerStyle = value.Theme.ChatComposerStyle,
            ShowComposerStatusHint = value.Theme.ShowComposerStatusHint
        },
        string.IsNullOrWhiteSpace(value.Theme.BackgroundImagePath) ? null : "/api/v1/appearance/background",
        string.IsNullOrWhiteSpace(value.Theme.UserAvatarPath) ? null : "/api/v1/appearance/user-avatar")
    {
        ActiveEmbeddingModelId = value.ActiveEmbeddingModelId,
        ExplicitExpressionFeedback = value.ExplicitExpressionFeedback
    };

    private static ThemePreferences ApplyTheme(ThemePreferences current, ClientThemePreferences value) => current with
    {
        ThemeMode = value.ThemeMode, AccentColor = value.AccentColor, UseGlassEffects = value.UseGlassEffects,
        MainWindowLayoutMode = value.MainWindowLayoutMode,
        ChatComposerStyle = value.ChatComposerStyle,
        ShowComposerStatusHint = value.ShowComposerStatusHint,
        LiveSidebarResize = value.LiveSidebarResize, BackgroundDimOpacity = value.BackgroundDimOpacity,
        BackgroundImageOpacity = value.BackgroundImageOpacity, BackgroundBlurMode = value.BackgroundBlurMode,
        BackgroundBlurRadius = value.BackgroundBlurRadius, AvatarSize = value.AvatarSize,
        BubbleFontSize = value.BubbleFontSize, BubbleMaxWidth = value.BubbleMaxWidth, BubbleSpacing = value.BubbleSpacing
    };

    private async Task<UserPreferences> ApplyPreferencesAsync(UserPreferences current,
        UpdateClientPreferencesRequest request, CancellationToken token)
    {
        if (request.SelectedCharacterId is not null) _ = FindCharacter(request.SelectedCharacterId);
        if (request.ActiveConversationId is not null &&
            await database.GetConversationAsync(request.ActiveConversationId, token) is null)
            throw new ResourceNotFoundException("conversation", request.ActiveConversationId);
        var profile = request.UserProfile is null ? current.UserProfile : new UserProfilePreferences
        {
            DisplayName = ContractValidation.Required(request.UserProfile.DisplayName, "userProfile.displayName", 100),
            Signature = Limit(request.UserProfile.Signature, "userProfile.signature", 500)
        };
        var updated = current with
        {
            SelectedCharacterId = request.SelectedCharacterId ?? current.SelectedCharacterId,
            ActiveConversationId = request.ActiveConversationId ?? current.ActiveConversationId,
            UserProfile = profile, DesktopPet = request.DesktopPet ?? current.DesktopPet,
            Shortcuts = request.Shortcuts ?? current.Shortcuts,
            TurnTakingOverride = request.TurnTaking ?? current.TurnTakingOverride,
            Theme = request.Theme is null ? current.Theme : ApplyTheme(current.Theme, request.Theme),
            // 高级（调试）开关：缺席即"这一轮没谈到它"，照旧保留上一次的值，不让其它设置页顺手关掉它。
            ExplicitExpressionFeedback = request.ExplicitExpressionFeedback ?? current.ExplicitExpressionFeedback
        };
        ValidatePreferences(updated);
        return updated;
    }

    private async Task<UserPreferences> ApplyAppearanceAsync(UserPreferences current,
        UpdateAppearanceMediaRequest request, CancellationToken token)
    {
        var theme = current.Theme;
        var backgroundPath = request.ClearBackground ? null : theme.BackgroundImagePath;
        var avatarPath = request.ClearUserAvatar ? null : theme.UserAvatarPath;
        if (request.BackgroundMediaId is not null)
            backgroundPath = await ResolveImagePathAsync(request.BackgroundMediaId, "backgroundMediaId", token);
        if (request.UserAvatarMediaId is not null)
            avatarPath = await ResolveImagePathAsync(request.UserAvatarMediaId, "userAvatarMediaId", token);
        var backgroundDisplays = theme.BackgroundDisplays.ToDictionary(x => x.Key, x => x.Value,
            StringComparer.OrdinalIgnoreCase);
        var avatarDisplays = theme.UserAvatarDisplays.ToDictionary(x => x.Key, x => x.Value,
            StringComparer.OrdinalIgnoreCase);
        if (backgroundPath is not null && request.BackgroundDisplay is not null)
            backgroundDisplays[backgroundPath] = ValidateDisplay(request.BackgroundDisplay);
        if (avatarPath is not null && request.UserAvatarDisplay is not null)
            avatarDisplays[avatarPath] = ValidateDisplay(request.UserAvatarDisplay);
        return current with
        {
            Theme = theme with
            {
                BackgroundImagePath = backgroundPath, UserAvatarPath = avatarPath,
                BackgroundHistory = theme.BackgroundHistory.Append(backgroundPath)
                    .Where(x => !string.IsNullOrWhiteSpace(x)).Cast<string>()
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                UserAvatarHistory = theme.UserAvatarHistory.Append(avatarPath)
                    .Where(x => !string.IsNullOrWhiteSpace(x)).Cast<string>()
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                BackgroundDisplays = backgroundDisplays, UserAvatarDisplays = avatarDisplays
            }
        };
    }

    private UserPreferences ApplyModelSelection(UserPreferences current, UpdateModelSelectionRequest request)
    {
        var profiles = runtime.ModelProfiles.ToDictionary(x => x.Id, StringComparer.Ordinal);
        if (!profiles.TryGetValue(request.ActiveModelId, out var text) || !text.Capabilities.Text ||
            (current.DiscoveredModels.Any(x => x.Id == text.Id) && !runtime.IsModelAvailable(text)))
            throw new ApiValidationException("activeModelId", "文字模型不存在、文件不可用或不支持文字输入");
        if (request.ActiveVisionModelId is { } visionId &&
            (!profiles.TryGetValue(visionId, out var vision) || !vision.Capabilities.Vision ||
             (current.DiscoveredModels.Any(x => x.Id == vision.Id) && !runtime.IsModelAvailable(vision))))
            throw new ApiValidationException("activeVisionModelId", "视觉模型不存在、文件不可用或不支持图片输入");
        if (request.ActiveSpeechModelId is { } speechId && !runtime.SpeechProfiles.Any(x => x.Id == speechId))
            throw new ApiValidationException("activeSpeechModelId", "语音模型不存在");
        var tunings = (request.ModelTunings ?? current.ModelTunings)
            .ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
        foreach (var item in tunings)
        {
            if (!profiles.ContainsKey(item.Key))
                throw new ApiValidationException("modelTunings", $"模型 {item.Key} 不存在");
            ValidateTuning(item.Value);
        }
        return current with
        {
            ActiveModelId = request.ActiveModelId, ActiveVisionModelId = request.ActiveVisionModelId,
            ActiveSpeechModelId = request.ActiveSpeechModelId, ModelTunings = tunings
        };
    }

    private static void ValidatePreferences(UserPreferences value)
    {
        var theme = value.Theme;
        if (theme.ThemeMode is not ("system" or "light" or "dark")) throw new ApiValidationException("theme.themeMode", "只支持 system、light 或 dark");
        if (theme.MainWindowLayoutMode is not (MainWindowLayoutModes.Messenger or MainWindowLayoutModes.Card))
            throw new ApiValidationException("theme.mainWindowLayoutMode", "只支持 messenger 或 card");
        if (theme.ChatComposerStyle is not (ChatComposerStyles.Edge or ChatComposerStyles.Capsule))
            throw new ApiValidationException("theme.chatComposerStyle", "只支持 edge 或 capsule");
        if (!HexColor().IsMatch(theme.AccentColor)) throw new ApiValidationException("theme.accentColor", "必须是 #RRGGBB 颜色");
        Range(theme.BackgroundDimOpacity, 0, 1, "theme.backgroundDimOpacity"); Range(theme.BackgroundImageOpacity, 0, 1, "theme.backgroundImageOpacity");
        Range(theme.BackgroundBlurRadius, 0, 100, "theme.backgroundBlurRadius"); Range(theme.AvatarSize, 28, 76, "theme.avatarSize");
        Range(theme.BubbleFontSize, 11, 24, "theme.bubbleFontSize"); Range(theme.BubbleMaxWidth, 280, 900, "theme.bubbleMaxWidth");
        Range(theme.BubbleSpacing, 0, 40, "theme.bubbleSpacing");
        Range(value.DesktopPet.Scale, .25, 4, "desktopPet.scale");
        if (value.DesktopPet.ExpandDirection is not (null or "left" or "right"))
            throw new ApiValidationException("desktopPet.expandDirection", "只支持 left 或 right");
        if (value.DesktopPet.PetId is { Length: > 128 })
            throw new ApiValidationException("desktopPet.petId", "桌宠标识不能超过 128 字符");
        ValidateShortcuts(value.Shortcuts);
        if (value.TurnTakingOverride is { } turn) ValidateTurnTaking(turn);
    }

    private static void ValidateTurnTaking(TurnTakingSettings value)
    {
        if (value.DebounceMs is < 0 or > 30_000 || value.MaxPendingMs is < 200 or > 60_000 ||
            value.ListeningSignalDelayMs is < 0 or > 60_000)
            throw new ApiValidationException("turnTaking", "回合等待参数超出范围");
        // 频率 0 是"消息照常落库、永不成轮"，界面上不会有任何解释（契约 §6 DEV-08）。越界值不该被读成这个意思，
        // 所以在边界拒绝掉，而不是让一个 NaN 或 1.5 悄悄变成一次静默。
        if (!double.IsFinite(value.ReplyFrequency) || value.ReplyFrequency is < 0 or > 1)
            throw new ApiValidationException("turnTaking.replyFrequency", "回复频率必须是 0 到 1 之间的有限数值");
        if (value.MinReplyMessages is < 1 or > 20 || value.MaxReplyMessages is < 1 or > 20 ||
            value.MaxReplyMessages < value.MinReplyMessages)
            throw new ApiValidationException("turnTaking.replyMessages", "回复消息数量范围无效");
        if (value.MaxMessageCharacters is < 20 or > 10_000)
            throw new ApiValidationException("turnTaking.maxMessageCharacters", "单条消息字符数必须在 20 到 10000 之间");
        if (value.TypingStyle is null || !double.IsFinite(value.TypingStyle.Speed) ||
            !double.IsFinite(value.TypingStyle.Burstiness) || value.TypingStyle.Speed is < .1 or > 10 ||
            value.TypingStyle.Burstiness is < 0 or > 5 ||
            value.TypingStyle.MinDelayMs is < 0 or > 60_000 || value.TypingStyle.MaxDelayMs is < 0 or > 60_000 ||
            value.TypingStyle.MaxDelayMs < value.TypingStyle.MinDelayMs)
            throw new ApiValidationException("turnTaking.typingStyle", "打字节奏参数无效");
        _ = Limit(value.StyleInstruction, "turnTaking.styleInstruction", 5_000);
    }

    private static void ValidateShortcuts(ShortcutSettings value)
    {
        var gestures = new[] { value.Send, value.SendImmediately, value.NewLine, value.CancelReply,
            value.NewConversation, value.OpenStickers, value.OpenCharacterEditor };
        var normalized = gestures.Select(NormalizeShortcut).ToArray();
        if (normalized.Distinct(StringComparer.OrdinalIgnoreCase).Count() != normalized.Length)
            throw new ApiValidationException("shortcuts", "快捷键不能重复");
    }

    private static string NormalizeShortcut(string value)
    {
        var gesture = ContractValidation.Required(value, "shortcuts", 100);
        var parts = gesture.Split('+', StringSplitOptions.TrimEntries);
        if (parts.Length == 0 || parts.Any(string.IsNullOrWhiteSpace))
            throw new ApiValidationException("shortcuts", "快捷键格式无法识别");
        var modifiers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in parts[..^1])
        {
            var modifier = part.ToLowerInvariant() switch
            {
                "ctrl" or "control" => "Ctrl", "shift" => "Shift", "alt" => "Alt",
                "meta" or "win" => "Win", _ => throw new ApiValidationException("shortcuts", "快捷键格式无法识别")
            };
            if (!modifiers.Add(modifier)) throw new ApiValidationException("shortcuts", "快捷键修饰键不能重复");
        }
        if (!Regex.IsMatch(parts[^1], "^[A-Za-z][A-Za-z0-9]*$", RegexOptions.CultureInvariant))
            throw new ApiValidationException("shortcuts", "快捷键格式无法识别");
        var ordered = new[] { "Ctrl", "Shift", "Alt", "Win" }.Where(modifiers.Contains).Append(parts[^1]);
        return string.Join('+', ordered);
    }

    private static ModelProfile ApplyTuning(ModelProfile profile, ModelTuningPreferences? value) => value is null ? profile : profile with
    {
        ContextSize = value.ContextSize ?? profile.ContextSize, MaxOutputTokens = value.MaxOutputTokens ?? profile.MaxOutputTokens,
        Temperature = value.Temperature ?? profile.Temperature, GpuLayers = value.GpuLayers ?? profile.GpuLayers,
        ComputeDevice = value.ComputeDevice ?? profile.ComputeDevice, EnableThinking = value.EnableThinking ?? profile.EnableThinking
    };

    private static void ValidateTuning(ModelTuningPreferences value)
    {
        if (value.ContextSize is < 256 or > 1_000_000) throw new ApiValidationException("modelTunings.contextSize", "必须在 256 到 1000000 之间");
        if (value.MaxOutputTokens is < 1 or > 100_000) throw new ApiValidationException("modelTunings.maxOutputTokens", "必须在 1 到 100000 之间");
        // AUD-01：配置保存时即校验联合预算不等式——若这一档上下文与最大输出的组合即使按规则归一化后
        // 也留不出正的输入预算（输出保留 + 安全余量吃满窗口），在边界就拒绝，而不是等到装配才必然失败。
        if (value.ContextSize is { } ctx && value.MaxOutputTokens is { } maxOut &&
            !ContextBudget.TryNormalizeWindow(ctx, maxOut, out _, out _, out _))
            throw new ApiValidationException("modelTunings.maxOutputTokens",
                $"上下文窗口不足以在保留输出与安全余量后仍为输入留出至少 {ContextBudget.MinimumInputTokens} token");
        if (value.Temperature is { } temperature) Range(temperature, 0, 2, "modelTunings.temperature");
        if (value.GpuLayers is < 0 or > 10_000) throw new ApiValidationException("modelTunings.gpuLayers", "必须在 0 到 10000 之间");
        if (value.ComputeDevice is { Length: > 200 }) throw new ApiValidationException("modelTunings.computeDevice", "长度不能超过 200");
    }

    private static ImageDisplayPreferences ValidateDisplay(ImageDisplayPreferences value)
    {
        Range(value.FocusX, 0, 1, "avatarDisplay.focusX"); Range(value.FocusY, 0, 1, "avatarDisplay.focusY"); Range(value.Zoom, 1, 10, "avatarDisplay.zoom"); return value;
    }
    private static IReadOnlyList<string> CleanLines(IEnumerable<string>? values, string field) => (values ?? [])
        .Select(x => x.Trim()).Where(x => x.Length > 0).Select(x => Limit(x, field, 2_000)).Distinct().Take(100).ToArray();
    private static string Limit(string? value, string field, int max) { value ??= ""; if (value.Length > max) throw new ApiValidationException(field, $"长度不能超过 {max}"); return value.Trim(); }
    private static void Range(double value, double min, double max, string field) { if (double.IsNaN(value) || value < min || value > max) throw new ApiValidationException(field, $"必须在 {min} 到 {max} 之间"); }
    private static void ValidateId(string id) { if (!SafeId().IsMatch(id)) throw new ApiValidationException("id", "ID 格式不正确"); }

    private async Task<string> ResolveImagePathAsync(string mediaId, string field, CancellationToken token)
    {
        var asset = await media.ResolveAsync(ContractValidation.Required(mediaId, field, 128), token);
        if (asset.Metadata.Kind != nameof(ChatAttachmentKind.Image)) throw new ApiValidationException(field, "必须引用图片资源");
        return asset.Path;
    }

    private async Task<ModelProfileResponse> SaveCustomModelAsync(string id, SaveCustomModelRequest request,
        bool creating, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            var existing = creating ? null : runtime.Preferences.CustomModels.FirstOrDefault(x => x.Id == id)
                ?? throw new ResourceNotFoundException("custom_model", id);
            var provider = request.Provider?.Trim();
            if (provider is not ("local-llama" or "openai-compatible")) throw new ApiValidationException("provider", "只支持 local-llama 或 openai-compatible");
            var requestedUrl = string.IsNullOrWhiteSpace(request.BaseUrl) && existing?.Provider == provider
                ? existing.BaseUrl : request.BaseUrl;
            var baseUrl = ValidateModelUrl(requestedUrl, provider);
            string? modelPath = null, mmprojPath = null;
            if (provider == "local-llama")
            {
                modelPath = ValidateGguf(request.LocalModelPath ?? (existing?.Provider == provider ? existing.ModelPath : null), "localModelPath", required: true);
                mmprojPath = ValidateGguf(request.LocalMmprojPath ?? (existing?.Provider == provider ? existing.MmprojPath : null), "localMmprojPath", required: false);
            }
            var capabilities = ValidateCapabilities(request.Capabilities);
            if (provider == "local-llama" && capabilities.Vision && string.IsNullOrWhiteSpace(mmprojPath))
                throw new ApiValidationException("localMmprojPath", "本地视觉模型必须配置可用的 mmproj GGUF 文件");
            var tuning = new ModelTuningPreferences { ContextSize = request.ContextSize, MaxOutputTokens = request.MaxOutputTokens,
                Temperature = request.Temperature, GpuLayers = request.GpuLayers, ComputeDevice = request.ComputeDevice,
                EnableThinking = request.EnableThinking };
            ValidateTuning(tuning);
            var profile = new ModelProfile
            {
                Id = id, DisplayName = ContractValidation.Required(request.DisplayName, "displayName", 150),
                Provider = provider, ModelName = ContractValidation.Required(request.ModelName, "modelName", 200),
                BaseUrl = baseUrl, ModelPath = modelPath, MmprojPath = mmprojPath, Capabilities = capabilities,
                ContextSize = request.ContextSize, MaxOutputTokens = request.MaxOutputTokens, Temperature = request.Temperature,
                GpuLayers = request.GpuLayers, ComputeDevice = Limit(request.ComputeDevice, "computeDevice", 200),
                EnableThinking = request.EnableThinking,
                Tags = NormalizeTags(request.Tags ?? existing?.Tags ??
                    (provider == "openai-compatible" ? ["network", "openai-compatible"] : ["local", "gguf", "custom"]))
            };
            var models = runtime.Preferences.CustomModels.Where(x => x.Id != id).Append(profile).ToArray();
            var updated = runtime.Preferences with { CustomModels = models };
            if (provider == "openai-compatible" && credentials is not null)
            {
                if (request.ClearApiKey) credentials.Remove(id);
                else if (!string.IsNullOrWhiteSpace(request.ApiKey))
                {
                    if (request.ApiKey.Trim().Length > 512)
                        throw new ApiValidationException("apiKey", "API 密钥长度不能超过 512");
                    credentials.SetApiKey(id, request.ApiKey.Trim());
                }
            }
            await sessions.ReconfigureAsync(async ct =>
            {
                await JsonConfiguration.SaveAsync(PreferencesPath, updated, ct); await runtime.ReloadAsync(ct);
            }, token);
            if (embeddings is not null) await embeddings.ResetAsync();
            return GetModels().Single(x => x.Id == id);
        }
        finally { _gate.Release(); }
    }

    private static SaveCustomModelRequest ToCustomRequest(SaveNetworkModelRequest request) => new(
        request.DisplayName, "openai-compatible", request.ModelName, request.BaseUrl, null, null,
        request.Capabilities, request.ContextSize, request.MaxOutputTokens, request.Temperature,
        request.GpuLayers, request.ComputeDevice, request.EnableThinking)
    {
        Tags = request.Tags, ApiKey = request.ApiKey, ClearApiKey = request.ClearApiKey
    };

    private async Task<SpeechModelResponse> SaveSpeechModelAsync(string id, SaveSpeechModelRequest request,
        bool creating, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            ValidateId(id);
            var existing = creating ? null : runtime.Preferences.CustomSpeechModels.FirstOrDefault(x => x.Id == id)
                ?? throw new ResourceNotFoundException("speech_model", id);
            var provider = request.Provider?.Trim();
            if (provider is not ("sherpa-onnx" or "openai-compatible"))
                throw new ApiValidationException("provider", "只支持 sherpa-onnx 或 openai-compatible");
            if (request.SampleRate is < 8000 or > 192000)
                throw new ApiValidationException("sampleRate", "必须在 8000 到 192000 之间");
            string modelPath = ""; var baseUrl = "";
            if (provider == "sherpa-onnx")
            {
                var directory = (request.LocalModelDirectory ?? (existing?.Provider == provider ? existing.ModelPath : null))?.Trim();
                if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathRooted(directory) || !Directory.Exists(directory)
                    || !File.Exists(Path.Combine(directory, "model.int8.onnx")) || !File.Exists(Path.Combine(directory, "tokens.txt")))
                    throw new ApiValidationException("localModelDirectory", "必须选择包含 model.int8.onnx 和 tokens.txt 的绝对目录");
                modelPath = Path.GetFullPath(directory);
            }
            else baseUrl = ValidateModelUrl(string.IsNullOrWhiteSpace(request.BaseUrl) && existing?.Provider == provider
                ? existing.BaseUrl : request.BaseUrl, provider);
            var profile = new SpeechModelProfile
            {
                Id = id, DisplayName = ContractValidation.Required(request.DisplayName, "displayName", 150),
                Provider = provider, ModelName = ContractValidation.Required(request.ModelName, "modelName", 200),
                ModelPath = modelPath, BaseUrl = baseUrl,
                Language = string.IsNullOrWhiteSpace(request.Language) ? "zh" : Limit(request.Language, "language", 30),
                SampleRate = request.SampleRate
            };
            var updated = runtime.Preferences with
            {
                CustomSpeechModels = runtime.Preferences.CustomSpeechModels.Where(x => x.Id != id).Append(profile).ToArray()
            };
            await sessions.ReconfigureAsync(async ct =>
            {
                await JsonConfiguration.SaveAsync(PreferencesPath, updated, ct); await runtime.ReloadAsync(ct);
            }, token);
            var saved = runtime.SpeechProfiles.Single(x => x.Id == id);
            return new SpeechModelResponse(saved.Id, saved.DisplayName, saved.Provider, saved.ModelName,
                saved.Language, saved.SampleRate, runtime.ActiveSpeechModelId == saved.Id,
                saved.Provider != "sherpa-onnx" || Directory.Exists(saved.ModelPath), true);
        }
        finally { _gate.Release(); }
    }

    private static string ValidateModelUrl(string value, string provider)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.UserInfo.Length > 0 || uri.Scheme is not ("http" or "https"))
            throw new ApiValidationException("baseUrl", "必须是不含凭据的 HTTP(S) 绝对地址");
        // local-llama 这一档由后端进程自己拉起 llama.cpp、只绑回环；放过远程地址就是让"本地"变成一个
        // 装饰性标签，而旧规则只按 provider==openai-compatible 判 HTTPS，所以 http://192.168.x.x 全程无门。
        if (provider == "local-llama" && !uri.IsLoopback)
            throw new ApiValidationException("baseUrl", "本地模型必须配置回环地址，例如 http://127.0.0.1:8080/v1");
        if (provider == "openai-compatible" && uri.Scheme != "https" && !uri.IsLoopback)
            throw new ApiValidationException("baseUrl", "远程模型必须使用 HTTPS，回环地址可使用 HTTP");
        return uri.ToString().TrimEnd('/');
    }

    private static string? ValidateGguf(string? value, string field, bool required)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            if (required) throw new ApiValidationException(field, "必须选择 GGUF 文件");
            return null;
        }
        if (!Path.IsPathRooted(value) || Path.GetExtension(value) != ".gguf" || !File.Exists(value))
            throw new ApiValidationException(field, "必须是已存在的绝对 .gguf 文件路径");
        using var stream = File.OpenRead(value); var header = new byte[4];
        if (stream.Read(header) != 4 || System.Text.Encoding.ASCII.GetString(header) != "GGUF")
            throw new ApiValidationException(field, "文件头不是有效的 GGUF");
        return Path.GetFullPath(value);
    }

    private string ModelSource(ModelProfile profile)
    {
        if (runtime.Preferences.DiscoveredModels.Any(x => x.Id == profile.Id)) return "local";
        if (runtime.Preferences.CustomModels.Any(x => x.Id == profile.Id))
            return profile.Provider == "openai-compatible" ? "network" : "custom-local";
        return "built-in";
    }

    private static IReadOnlyList<string> NormalizeTags(IEnumerable<string>? values)
    {
        var tags = (values ?? []).Select(x => x?.Trim() ?? "").Where(x => x.Length > 0)
            .Select(x => x.ToLowerInvariant()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (tags.Length > 20) throw new ApiValidationException("tags", "标签数量不能超过 20 个");
        if (tags.Any(x => x.Length > 32 || x.Any(char.IsControl)))
            throw new ApiValidationException("tags", "单个标签长度不能超过 32，且不能包含控制字符");
        return tags;
    }

    private static ModelCapabilities ValidateCapabilities(ModelCapabilities? value)
    {
        if (value is null) throw new ApiValidationException("capabilities", "必须声明模型能力");
        if (!value.Text && !value.Vision && !value.Embeddings && !value.ImageGeneration && !value.ToolCalling)
            throw new ApiValidationException("capabilities", "至少需要声明一种模型能力");
        if (value.Vision && !value.Text)
            throw new ApiValidationException("capabilities.vision", "视觉对话模型必须同时支持文本输入");
        return value;
    }

    private string DataDirectory => RuntimeDescriptorService.ResolveDataDirectory(configuration);
    private string CharacterDirectory => Path.Combine(DataDirectory, "characters");
    private string PreferencesPath => Path.Combine(DataDirectory, "preferences.json");
    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_-]{0,127}$")] private static partial Regex SafeId();
    [GeneratedRegex("^#[0-9A-Fa-f]{6}$")] private static partial Regex HexColor();
}
