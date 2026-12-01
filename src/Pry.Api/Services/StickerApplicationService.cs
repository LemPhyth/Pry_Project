using System.Text.Json;
using Pry.Contracts;
using Pry.Core.Expression;
using Pry.Core.Models;

namespace Pry.Api.Services;

public sealed class StickerApplicationService(BackendRuntime runtime, ConversationSessionService sessions,
    MediaAssetStore media)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public IReadOnlyList<StickerResponse> List() => runtime.Stickers.All.Select(ToResponse).ToArray();

    public StickerPacksResponse ListPacks()
    {
        var all = runtime.Stickers.All;
        var builtIn = runtime.Stickers.BuiltInPacks
            .Select(pack => new StickerPackInfoResponse(pack, StickerSource.BuiltIn,
                all.Count(x => x.Source == StickerSource.BuiltIn && string.Equals(StickerCatalog.NormalizePackName(x.Pack, StickerSource.BuiltIn), pack, StringComparison.OrdinalIgnoreCase)),
                Editable: false))
            .ToArray();
        var user = runtime.Stickers.UserPacks
            .Select(pack => new StickerPackInfoResponse(pack, StickerSource.User,
                all.Count(x => x.Source == StickerSource.User && string.Equals(StickerCatalog.NormalizePackName(x.Pack, StickerSource.User), pack, StringComparison.OrdinalIgnoreCase)),
                Editable: true))
            .ToArray();
        return new StickerPacksResponse(builtIn, user);
    }

    public async Task<StickerPacksResponse> CreatePackAsync(CreateStickerPackRequest request, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            var name = ContractValidation.Required(request.Name, "name", 40);
            await sessions.ReconfigureAsync(async ct =>
            {
                try
                {
                    await runtime.Stickers.CreateUserPackAsync(name, ct);
                    await runtime.RefreshContentAsync(ct);
                }
                catch (ArgumentException ex) { throw new ApiValidationException("name", ex.Message); }
                catch (InvalidOperationException ex) { throw new ResourceConflictException("sticker_pack", name, ex.Message); }
            }, token);
            return ListPacks();
        }
        finally { _gate.Release(); }
    }

    public async Task<StickerPacksResponse> RenamePackAsync(string oldName, RenameStickerPackRequest request, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            var current = ContractValidation.Required(oldName, "name", 40);
            var target = ContractValidation.Required(request.Name, "name", 40);
            await sessions.ReconfigureAsync(async ct =>
            {
                try
                {
                    await runtime.Stickers.RenameUserPackAsync(current, target, ct);
                    await runtime.RefreshContentAsync(ct);
                }
                catch (KeyNotFoundException) { throw new ResourceNotFoundException("sticker_pack", current); }
                catch (ArgumentException ex) { throw new ApiValidationException("name", ex.Message); }
                catch (InvalidOperationException ex) { throw new ResourceConflictException("sticker_pack", target, ex.Message); }
            }, token);
            return ListPacks();
        }
        finally { _gate.Release(); }
    }

    public async Task<StickerPacksResponse> DeletePackAsync(string name, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            var current = ContractValidation.Required(name, "name", 40);
            await sessions.ReconfigureAsync(async ct =>
            {
                try
                {
                    await runtime.Stickers.DeleteUserPackAsync(current, ct);
                    await runtime.RefreshContentAsync(ct);
                }
                catch (KeyNotFoundException) { throw new ResourceNotFoundException("sticker_pack", current); }
                catch (InvalidOperationException ex) { throw new ApiValidationException("name", ex.Message); }
            }, token);
            return ListPacks();
        }
        finally { _gate.Release(); }
    }

    public BuiltInStickersInfoResponse GetBuiltInInfo()
    {
        var all = runtime.Stickers.All;
        var builtInCount = all.Count(x => x.Source == StickerSource.BuiltIn);
        var userCount = all.Count(x => x.Source == StickerSource.User);
        return new BuiltInStickersInfoResponse(
            runtime.Stickers.BuiltInDirectory,
            runtime.Stickers.IsBuiltInDirectoryWritable(),
            builtInCount,
            userCount,
            "默认普莱表情使用 EmoteLab 及其内置资源制作（非原创美术，禁止提取再分发或用于生成式 AI 训练）；发送表情时仅向模型传递文字标签，不发送图片。",
            "可直接点击「导入到内置」添加图片，或在内置表情目录下新建以角色名命名的子目录（如 角色名/）放入 PNG·GIF·WebP·JPG 图片后点击「重新扫描」，每个角色只会使用与自己同名的内置表情包。");
    }

    public StickerDefinition Get(string id) => runtime.Stickers.All.FirstOrDefault(x => x.Id == id)
        ?? throw new ResourceNotFoundException("sticker", id);

    public async Task<StickerResponse> ImportAsync(ImportStickerRequest request, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            var asset = await media.ResolveAsync(ContractValidation.Required(request.MediaId, "mediaId", 128), token);
            if (asset.Metadata.Kind != nameof(ChatAttachmentKind.Image)) throw new ApiValidationException("mediaId", "表情必须是图片资源");
            var pack = ValidateOptionalPack(request.Pack);
            var motion = ValidateOptionalMotionDescription(request.MotionDescription);
            StickerDefinition? sticker = null;
            await sessions.ReconfigureAsync(async ct =>
            {
                sticker = await runtime.Stickers.ImportAsync(asset.Path, ContractValidation.Required(request.Name, "name", 100),
                    CleanTags(request.Emotions), ct, pack, motion);
                await runtime.RefreshContentAsync(ct);
            }, token);
            if (sticker is null) throw new InvalidOperationException("表情导入未完成。");
            return ToResponse(Get(sticker.Id));
        }
        finally { _gate.Release(); }
    }

    public async Task<StickerResponse> ImportBuiltInAsync(ImportStickerRequest request, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            if (!runtime.Stickers.IsBuiltInDirectoryWritable())
                throw new ApiValidationException("directory", "软件内置表情目录当前无写入权限，请先将软件移到可写目录或导入为自定义表情。");
            var asset = await media.ResolveAsync(ContractValidation.Required(request.MediaId, "mediaId", 128), token);
            if (asset.Metadata.Kind != nameof(ChatAttachmentKind.Image)) throw new ApiValidationException("mediaId", "表情必须是图片资源");
            var pack = ValidateOptionalPack(request.Pack);
            var motion = ValidateOptionalMotionDescription(request.MotionDescription);
            StickerDefinition? sticker = null;
            await sessions.ReconfigureAsync(async ct =>
            {
                sticker = await runtime.Stickers.ImportBuiltInAsync(asset.Path, ContractValidation.Required(request.Name, "name", 100),
                    CleanTags(request.Emotions), ct, pack, motion);
                await runtime.RefreshContentAsync(ct);
            }, token);
            if (sticker is null) throw new InvalidOperationException("内置表情导入未完成。");
            return ToResponse(Get(sticker.Id));
        }
        finally { _gate.Release(); }
    }

    public async Task<DescribeStickerMotionResponse> DescribeMotionAsync(DescribeStickerMotionRequest request, CancellationToken token)
    {
        var asset = await media.ResolveAsync(ContractValidation.Required(request.StoryboardMediaId, "storyboardMediaId", 128), token);
        if (asset.Metadata.Kind != nameof(ChatAttachmentKind.Image))
            throw new ApiValidationException("storyboardMediaId", "关键帧连环画必须是图片资源");

        var components = await runtime.GetComponentsAsync(token);
        var raw = await components.Router.DescribeAnimatedStickerAsync(asset.Path, request.FileName, token);
        if (raw is null)
            throw new ApiValidationException("vision", "当前未启用支持视觉的模型，请手动填写动图连续画面与动作描述，或在模型设置中启用视觉模型后再试。");

        var fallbackName = string.IsNullOrWhiteSpace(request.FileName)
            ? "动图表情"
            : Path.GetFileNameWithoutExtension(request.FileName).Trim();
        return ParseMotionDescription(raw, string.IsNullOrWhiteSpace(fallbackName) ? "动图表情" : fallbackName);
    }

    public async Task<IReadOnlyList<StickerResponse>> ReloadAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            await sessions.ReconfigureAsync(async ct =>
            {
                await runtime.Stickers.LoadAsync(ct);
                await runtime.RefreshContentAsync(ct);
            }, token);
            return List();
        }
        finally { _gate.Release(); }
    }

    public async Task<StickerResponse> UpdateAsync(string id, UpdateStickerRequest request, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            var current = Get(id);
            if (current.Source != StickerSource.User && !runtime.Stickers.IsEditableBuiltIn(id))
                throw new ApiValidationException("id", "内置表情不可修改");
            var role = request.InteractionRole?.Trim();
            if (role is not ("reaction" or "backchannel" or "topic")) throw new ApiValidationException("interactionRole", "只支持 reaction、backchannel 或 topic");
            var pack = ValidateOptionalPack(request.Pack);
            var motion = request.MotionDescription is null ? null : ValidateOptionalMotionDescription(request.MotionDescription);
            await sessions.ReconfigureAsync(async ct =>
            {
                await runtime.Stickers.UpdateUserAsync(id, ContractValidation.Required(request.Name, "name", 100),
                    CleanTags(request.Emotions), role, request.LikelyBackchannel, ct, pack, motion);
                await runtime.RefreshContentAsync(ct);
            }, token);
            return ToResponse(Get(id));
        }
        finally { _gate.Release(); }
    }

    public async Task DeleteAsync(string id, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            var current = Get(id);
            if (current.Source != StickerSource.User && !runtime.Stickers.IsEditableBuiltIn(id))
                throw new ApiValidationException("id", "内置表情不可删除");
            await sessions.ReconfigureAsync(async ct =>
            {
                await runtime.Stickers.RemoveUserAsync(id, ct); await runtime.RefreshContentAsync(ct);
            }, token);
        }
        finally { _gate.Release(); }
    }

    public static StickerResponse ToResponse(StickerDefinition value) => new(value.Id, value.Name, value.Source,
        value.Emotions, value.Situations, value.AvoidWhen, value.Intensity, value.Enabled, value.InteractionRole,
        value.LikelyBackchannel, $"/api/v1/stickers/{value.Id}/content")
    {
        Pack = StickerCatalog.NormalizePackName(value.Pack, value.Source),
        MotionDescription = value.MotionDescription?.Trim() ?? "",
        IsAnimated = value.IsAnimated || StickerCatalog.IsAnimatedPath(value.FilePath)
    };

    private static string? ValidateOptionalMotionDescription(string? value)
    {
        if (value is null) return null;
        var clean = value.Trim();
        if (clean.Length > 300) throw new ApiValidationException("motionDescription", "动图画面描述不能超过 300 个字符");
        return clean;
    }

    private static DescribeStickerMotionResponse ParseMotionDescription(string raw, string fallbackName)
    {
        var text = raw.Trim();
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start >= 0 && end > start)
        {
            try
            {
                using var doc = JsonDocument.Parse(text[start..(end + 1)]);
                var root = doc.RootElement;
                var name = root.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String
                    ? nEl.GetString()?.Trim()
                    : null;
                var motion = root.TryGetProperty("motionDescription", out var mEl) && mEl.ValueKind == JsonValueKind.String
                    ? mEl.GetString()?.Trim()
                    : null;
                var emotions = new List<string>();
                if (root.TryGetProperty("emotions", out var eEl) && eEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in eEl.EnumerateArray())
                        if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                            emotions.Add(item.GetString()!.Trim());
                }
                if (!string.IsNullOrWhiteSpace(motion))
                {
                    var cleanName = string.IsNullOrWhiteSpace(name) ? fallbackName : name!;
                    if (cleanName.Length > 40) cleanName = cleanName[..40];
                    if (motion!.Length > 300) motion = motion[..300];
                    var cleanEmotions = emotions.Distinct(StringComparer.OrdinalIgnoreCase).Take(8).ToArray();
                    if (cleanEmotions.Length == 0) cleanEmotions = [cleanName];
                    return new DescribeStickerMotionResponse(cleanName, motion, cleanEmotions);
                }
            }
            catch { }
        }

        var salvaged = text.Replace("\r", " ").Replace("\n", " ").Trim();
        if (salvaged.Length > 300) salvaged = salvaged[..300];
        return new DescribeStickerMotionResponse(fallbackName, salvaged, [fallbackName]);
    }

    private static string? ValidateOptionalPack(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var clean = value.Trim();
        if (clean.Length > 40) throw new ApiValidationException("pack", "标签页名称不能超过 40 个字符");
        if (clean.Contains('/') || clean.Contains('\\')) throw new ApiValidationException("pack", "标签页名称不能包含斜杠字符");
        if (string.Equals(clean, "全部", StringComparison.OrdinalIgnoreCase)) throw new ApiValidationException("pack", "不能使用系统保留分类名「全部」");
        return clean;
    }

    private static IReadOnlyList<string> CleanTags(IEnumerable<string>? values) => (values ?? []).Select(x => x.Trim())
        .Where(x => x.Length > 0).Select(x => x.Length <= 100 ? x : throw new ApiValidationException("emotions", "单个标签不能超过 100 字符"))
        .Distinct(StringComparer.OrdinalIgnoreCase).Take(50).ToArray();
}
