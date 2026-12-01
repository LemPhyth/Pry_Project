using Pry.Core.Abstractions;
using Pry.Core.Models;

namespace Pry.Core.Inference;

public sealed class ModelRouter(IEnumerable<IChatModel> models, string activeModelId, string? visionModelId = null)
{
    private readonly Dictionary<string, IChatModel> _models = models.ToDictionary(x => x.Profile.Id);

    public IChatModel TextModel => _models.TryGetValue(activeModelId, out var model)
        ? model
        : throw new InvalidOperationException("未找到当前文字聊天模型配置。");

    public IChatModel? VisionModel => visionModelId is not null && _models.TryGetValue(visionModelId, out var model) && model.Profile.Capabilities.Vision
        ? model
        : null;

    public bool UsesVisionBridge => VisionModel is not null && VisionModel.Profile.Id != TextModel.Profile.Id;

    public IChatModel Select(bool needsVision)
    {
        if (!needsVision || UsesVisionBridge) return TextModel;
        if (TextModel.Profile.Capabilities.Vision) return TextModel;
        throw new InvalidOperationException("没有可用的图片理解模型。请在模型设置中选择视觉模型。");
    }

    public async Task<string?> DescribeImagesAsync(string userText, IReadOnlyList<string> imagePaths, CancellationToken cancellationToken)
    {
        if (!UsesVisionBridge || imagePaths.Count == 0) return null;
        var prompt = "你是图片理解模块。只客观描述图片中与用户消息相关的信息，不扮演角色，不回答用户，不编造不可见细节。输出简洁的中文描述，供另一个聊天模型继续对话。";
        var messages = new[] { new ChatMessage(0, "vision-bridge", ChatRole.User, string.IsNullOrWhiteSpace(userText) ? "请按顺序描述这些图片。" : userText, DateTimeOffset.UtcNow, imagePaths[0]) };
        var result = new System.Text.StringBuilder();
        await foreach (var token in VisionModel!.StreamAsync(prompt, messages, imagePaths, null, cancellationToken)) result.Append(token);
        return result.ToString().Trim();
    }

    public async Task<string?> DescribeAnimatedStickerAsync(string storyboardImagePath, string? fileName, CancellationToken cancellationToken)
    {
        var vision = VisionModel ?? (TextModel.Profile.Capabilities.Vision ? TextModel : null);
        if (vision is null || string.IsNullOrWhiteSpace(storyboardImagePath)) return null;
        var prompt = """
            你是动图表情分析助手。用户提供的图片是一张 GIF 动图按时间顺序截取的多帧连环画（从左到右标有 #1、#2、#3、#4，表示连续动作演变）。
            请不要把它当作单张静态图片来描述，而是重点概括整段动图的连续动作变化、画面走势与传达的情绪。
            只输出严格 JSON 对象，不要包含 Markdown 代码块或任何额外解释，字段如下：
            {"name":"2到8字简短中文名称","motionDescription":"20到55字中文，描述动图从开始到结束的连续动作与画面变化过程","emotions":["情绪或场景关键词1","关键词2","关键词3","关键词4"]}
            """;
        var hint = string.IsNullOrWhiteSpace(fileName)
            ? "请分析这张 GIF 动图关键帧连环画的连续动作变化与情绪。"
            : $"原文件名参考：{fileName}。请分析这张 GIF 动图关键帧连环画的连续动作变化与情绪。";
        var messages = new[] { new ChatMessage(0, "gif-sticker-analysis", ChatRole.User, hint, DateTimeOffset.UtcNow, storyboardImagePath) };
        var result = new System.Text.StringBuilder();
        await foreach (var chunk in vision.StreamAsync(prompt, messages, [storyboardImagePath],
                           new ChatRequestOptions(StructuredReplyPlan: false, MaxOutputTokens: 256, EnableThinking: false),
                           cancellationToken))
            result.Append(chunk);
        return result.ToString().Trim();
    }
}
