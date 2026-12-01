using Pry.Core.Models;

namespace Pry.Core.Expression;

/// <summary>
/// 角色内置表情使用规则：
/// 1. 严格角色绑定——每个角色只能使用与自己名字匹配的内置表情包，绝不混用其他角色或用户自定义表情。
/// 2. 模型可通过可选 JSON 字段 <c>sticker</c> 主动选择表情；未显式指定时，仅在情绪信号明确或回应用户表情且未触发防刷屏冷却时补选。
/// </summary>
public static class CharacterStickerPolicy
{
    private static readonly (string[] Cues, string[] TargetTags)[] SemanticCueRules =
    [
        (["害羞", "脸红", "不好意思", "脸烫", "耳根红", "才不是呢", "别这样看我"], ["害羞", "脸红", "傲娇脸红", "心动"]),
        (["晚安", "快去睡", "好困", "犯困", "打哈欠", "呼呼大睡"], ["睡觉", "晚安", "犯困"]),
        (["好累", "累瘫", "电量不足", "低电量", "没精神", "精疲力竭"], ["低电量", "疲惫", "没精神", "累瘫"]),
        (["摸摸头", "乖乖", "拍拍头", "揉揉脑袋"], ["摸头", "摸摸头", "安慰", "宠溺"]),
        (["气呼呼", "气死", "火大", "生闷气", "讨厌死了", "别惹我", "凶巴巴"], ["愤怒", "生气", "气呼呼", "威胁2", "威胁1"]),
        (["呜呜", "委屈", "可怜巴巴", "好难过", "好伤心", "哭唧唧"], ["可怜", "委屈", "哭", "难过", "吹手帕"]),
        (["加油呀", "打气", "元气满满", "冲呀"], ["加油", "打气", "鼓励", "元气满满"]),
        (["太棒了", "满分", "真厉害", "干得漂亮", "10分"], ["10分", "满分", "点赞", "太棒了", "赞赏"]),
        (["0分", "不及格", "差评"], ["0分", "不及格", "点踩", "差评"]),
        (["眨眨眼", "wink", "俏皮", "小得意"], ["wink", "眨眼", "俏皮", "得意"]),
        (["无语", "翻白眼", "一言难尽", "服了你"], ["无语", "翻白眼", "无奈"]),
        (["吃瓜", "看戏"], ["吃瓜", "看戏"]),
        (["干杯", "碰杯", "敬你一杯"], ["干杯", "庆祝"]),
        (["撒花", "太好啦", "欢呼"], ["庆祝", "撒花", "欢呼"]),
        (["震惊", "大吃一惊", "瞳孔地震", "吓一跳"], ["震惊", "惊讶", "吃惊"]),
        (["瑟瑟发抖", "吓坏了", "好吓人"], ["害怕1", "害怕2", "害怕3", "害怕"]),
        (["惊慌", "手足无措", "糟糕啦"], ["惊慌", "手足无措", "糟糕"]),
        (["小本本", "记仇"], ["记录", "记笔记", "记仇", "小本本"]),
        (["喝茶", "端起茶杯"], ["茶", "喝茶", "淡定围观"]),
        (["好饿", "饿死", "求投喂", "给我吃点", "流口水", "嘴馋"], ["给我吃点", "饿了", "求投喂", "馋", "嘴馋"]),
        (["灵光一闪", "恍然大悟"], ["灵光一闪", "想到好点子", "有主意了"]),
        (["烧脑", "苦思冥想", "cpu冒烟"], ["烧脑思考", "思考", "琢磨", "烧脑"]),
        (["猫娘魔法", "施法", "变个魔法"], ["魔法", "施法", "猫娘魔法"]),
        (["好痛", "疼死了", "哎哟"], ["痛", "好痛", "受伤"]),
        (["发烧了", "感冒了"], ["生病", "发烧", "不舒服"]),
        (["闭嘴", "静音", "别吵啦"], ["静音", "闭嘴", "嘘"]),
        (["哈哈哈", "嘻嘻", "笑眯眯", "好开心"], ["笑", "开心", "微笑", "高兴"]),
        (["哼歌", "开心哼歌"], ["唱歌", "开心哼歌"]),
        (["送你礼物", "收下吧"], ["礼物", "送礼物"]),
        (["大脑宕机", "愣住了"], ["呆1", "呆2", "发呆", "愣住"]),
        (["星星眼", "满怀期待"], ["期待", "星星眼", "满怀期待"]),
        (["擦汗", "小丑竟是我"], ["汗", "小丑", "尴尬", "流汗"]),
        (["摸鱼", "玩手机"], ["玩手机", "摸鱼"]),
        (["探头", "冒泡"], ["出现", "冒泡", "探头"]),
    ];

    /// <summary>
    /// 生成紧凑的提示词规则片段（计入 OutputRules 预算），告诉模型该角色有哪些专属内置表情及克制使用原则。
    /// </summary>
    public static string BuildPromptGuidance(string characterName, IReadOnlyList<StickerDefinition> eligible)
    {
        if (eligible.Count == 0) return "";
        var owner = string.IsNullOrWhiteSpace(characterName) ? "当前角色" : characterName.Trim();
        var names = string.Join("、", eligible.Select(s => s.Name).Distinct(StringComparer.OrdinalIgnoreCase));
        return $"""

            - sticker（可选，默认省略或 null）：仅在语气或情绪鲜明、且不连续刷屏时附带 1 个属于「{owner}」自己的内置表情（填写下方名称之一，平淡回复省略即可，严禁编造或使用其他角色的表情）：
              可用表情：{names}
            """;
    }

    /// <summary>
    /// 严格在当前角色的可用内置表情白名单内解析模型显式返回的 sticker 字段；不在白名单一律丢弃为 null。
    /// </summary>
    public static string? ResolveExplicitSticker(string? requested, IReadOnlyList<StickerDefinition> eligible)
    {
        if (string.IsNullOrWhiteSpace(requested) || eligible.Count == 0) return null;
        var cleaned = CleanRequestedToken(requested);
        if (string.IsNullOrWhiteSpace(cleaned)) return null;

        var byId = eligible.FirstOrDefault(s => string.Equals(s.Id, cleaned, StringComparison.OrdinalIgnoreCase));
        if (byId is not null) return byId.Id;

        var byName = eligible.FirstOrDefault(s => string.Equals(s.Name.Trim(), cleaned, StringComparison.OrdinalIgnoreCase));
        if (byName is not null) return byName.Id;

        var byEmotion = eligible.FirstOrDefault(s =>
            s.Emotions.Any(e => string.Equals(e.Trim(), cleaned, StringComparison.OrdinalIgnoreCase)));
        return byEmotion?.Id;
    }

    /// <summary>
    /// 当模型未显式输出 sticker 字段时的规则兜底：
    /// - 严格防刷屏：非回应用户表情时，若最近 2 条助手消息里已有表情则跳过。
    /// - 严格防误触：普通中性短回复（如“收到。”、“好的，继续吧。”）不触发；仅在回复/动作含明确情绪信号或用户发来表情时挑选最契合的角色专属表情。
    /// </summary>
    public static string? TrySelectFallbackSticker(
        string prose,
        string spokenReply,
        bool userSentSticker,
        IReadOnlyList<string>? userStickerEmotions,
        IReadOnlyList<ChatMessage>? recentHistory,
        IReadOnlyList<StickerDefinition> eligible)
    {
        if (eligible.Count == 0) return null;

        var recentAssistant = recentHistory is null
            ? Array.Empty<ChatMessage>()
            : recentHistory.Where(m => m.Role == ChatRole.Assistant).TakeLast(2).ToArray();
        var lastAssistantStickerId = recentHistory?
            .LastOrDefault(m => m.Role == ChatRole.Assistant && !string.IsNullOrWhiteSpace(m.StickerId))?
            .StickerId;

        // 防刷屏：普通文字轮次里，如果前 2 条助手气泡刚发过表情，本轮不再自动补发表情。
        if (!userSentSticker && recentAssistant.Any(m => !string.IsNullOrWhiteSpace(m.StickerId)))
            return null;

        var replyText = spokenReply ?? "";
        var proseText = prose ?? "";

        var best = ScoreByText(replyText, proseText, eligible, lastAssistantStickerId, out var bestScore);
        if (best is not null && bestScore >= 4)
            return best.Id;

        // 若用户本轮发了表情，但模型回复文案本身较短未命中强关键词，则按用户表情情绪回敬一个契合的角色专属表情。
        if (userSentSticker && userStickerEmotions is { Count: > 0 })
        {
            var echoed = ScoreByUserStickerEmotions(userStickerEmotions, eligible, lastAssistantStickerId, out var echoScore);
            if (echoed is not null && echoScore >= 2)
                return echoed.Id;
        }

        return null;
    }

    private static StickerDefinition? ScoreByText(
        string spokenReply,
        string prose,
        IReadOnlyList<StickerDefinition> eligible,
        string? lastAssistantStickerId,
        out int bestScore)
    {
        StickerDefinition? best = null;
        bestScore = 0;

        // 预先收集所有命中的语义规则目标标签
        var boostedTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (cues, targetTags) in SemanticCueRules)
        {
            var matched = cues.Any(cue =>
                spokenReply.Contains(cue, StringComparison.OrdinalIgnoreCase) ||
                prose.Contains(cue, StringComparison.OrdinalIgnoreCase));
            if (!matched) continue;
            foreach (var tag in targetTags) boostedTags.Add(tag);
        }

        // Only fire automatic text fallback when a curated high-signal expressive cue matched,
        // avoiding spurious sticker appends on neutral informational/practical sentences.
        if (boostedTags.Count == 0) return null;

        foreach (var sticker in eligible)
        {
            var score = 0;
            var name = sticker.Name.Trim();
            if (boostedTags.Contains(name)) score += 5;
            else if (sticker.Emotions.Any(e => boostedTags.Contains(e.Trim()))) score += 4;
            if (score <= 0) continue;

            if (name.Length >= 2)
            {
                if (spokenReply.Contains(name, StringComparison.OrdinalIgnoreCase)) score += 3;
                else if (prose.Contains(name, StringComparison.OrdinalIgnoreCase)) score += 2;
            }

            foreach (var rawEmotion in sticker.Emotions)
            {
                var emotion = rawEmotion.Trim();
                if (emotion.Length < 2) continue;
                if (spokenReply.Contains(emotion, StringComparison.OrdinalIgnoreCase)) score += 2;
                else if (prose.Contains(emotion, StringComparison.OrdinalIgnoreCase)) score += 1;
            }

            if (!string.IsNullOrWhiteSpace(lastAssistantStickerId) &&
                string.Equals(sticker.Id, lastAssistantStickerId, StringComparison.OrdinalIgnoreCase))
            {
                score -= 2;
            }

            if (score > bestScore)
            {
                bestScore = score;
                best = sticker;
            }
        }

        return best;
    }

    private static StickerDefinition? ScoreByUserStickerEmotions(
        IReadOnlyList<string> userTags,
        IReadOnlyList<StickerDefinition> eligible,
        string? lastAssistantStickerId,
        out int bestScore)
    {
        StickerDefinition? best = null;
        bestScore = 0;
        foreach (var sticker in eligible)
        {
            var score = 0;
            foreach (var rawTag in userTags)
            {
                var tag = rawTag.Trim();
                if (tag.Length < 1) continue;
                if (string.Equals(sticker.Name.Trim(), tag, StringComparison.OrdinalIgnoreCase)) score += 3;
                if (sticker.Emotions.Any(e => string.Equals(e.Trim(), tag, StringComparison.OrdinalIgnoreCase))) score += 3;
                else if (tag.Length >= 2 && sticker.Emotions.Any(e => e.Contains(tag, StringComparison.OrdinalIgnoreCase))) score += 2;
            }

            if (score <= 0) continue;
            if (!string.IsNullOrWhiteSpace(lastAssistantStickerId) &&
                string.Equals(sticker.Id, lastAssistantStickerId, StringComparison.OrdinalIgnoreCase))
            {
                score -= 2;
            }

            if (score > bestScore)
            {
                bestScore = score;
                best = sticker;
            }
        }

        return best;
    }

    private static string CleanRequestedToken(string raw)
    {
        var value = raw.Trim();
        if (value.StartsWith('[') && value.EndsWith(']') && value.Length >= 2)
            value = value[1..^1].Trim();
        if (value.StartsWith('「') && value.EndsWith('」') && value.Length >= 2)
            value = value[1..^1].Trim();
        foreach (var prefix in new[] { "表情：", "表情:", "sticker:", "sticker：" })
        {
            if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                value = value[prefix.Length..].Trim();
                break;
            }
        }
        return value;
    }
}
