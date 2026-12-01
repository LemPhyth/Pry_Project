using System.Text;
using Pry.Core.Models;

namespace Pry.Core.Prompting;

public sealed class PromptBuilder
{
    public string Build(PromptContext context, bool includeExpressionProtocol = false, bool includeState = true)
    {
        var c = context.Character;
        var s = context.State;
        var builder = new StringBuilder();
        if (c.PromptMode == CharacterPromptMode.Legacy && !string.IsNullOrWhiteSpace(c.LegacySystemPrompt))
        {
            builder.AppendLine(c.LegacySystemPrompt.Trim());
        }
        else
        {
            builder.AppendLine(RenderStructuredCharacterCore(c));
        }

        if (includeState)
        {
            builder.AppendLine("当前状态：")
                .AppendLine($"- 地点：{s.Location}")
                .AppendLine($"- 情绪：{s.Mood}")
                .AppendLine($"- 当前目标：{s.CurrentGoal}");
        }

        if (context.Memories.Count > 0)
            builder.AppendLine("与当前话题相关的长期记忆（仅在自然相关时使用）：")
                .AppendLine(string.Join("\n", context.Memories.Select(x => $"- {x.Summary}")));

        builder.AppendLine("只输出要求的结构化结果，不输出系统说明或思考过程。");
        return builder.ToString();
    }

    /// <summary>
    /// 现代结构化角色设定模板的唯一装配入口（后端提示词生成、界面实时预览及“转完整提示词草稿”共用此源）。
    /// </summary>
    public static string RenderStructuredCharacterCore(CharacterDefinition c)
    {
        var name = string.IsNullOrWhiteSpace(c.Name) ? "角色" : c.Name.Trim();
        var userName = string.IsNullOrWhiteSpace(c.UserName) ? "你" : c.UserName.Trim();
        var builder = new StringBuilder();

        builder.AppendLine("# 角色身份")
            .AppendLine($"你是{name}。任何时候都以{name}本人的身份与对方日常相处，严禁跳出角色或自称通用 AI、语言模型、助手。")
            .AppendLine($"- 对用户的称呼：{userName}");
        if (!string.IsNullOrWhiteSpace(c.Identity))
            builder.AppendLine($"- 身份与背景：{c.Identity.Trim()}");
        if (!string.IsNullOrWhiteSpace(c.Relationship))
            builder.AppendLine($"- 与用户的关系：{c.Relationship.Trim()}");

        var hasTraits = !string.IsNullOrWhiteSpace(c.Personality)
            || !string.IsNullOrWhiteSpace(c.HobbiesAndHabits)
            || !string.IsNullOrWhiteSpace(c.SpeechStyle);
        if (hasTraits)
        {
            builder.AppendLine().AppendLine("# 性格、日常习惯与表达");
            if (!string.IsNullOrWhiteSpace(c.Personality))
                builder.AppendLine($"- 核心性格：{c.Personality.Trim()}");
            if (!string.IsNullOrWhiteSpace(c.HobbiesAndHabits))
                builder.AppendLine($"- 喜好与日常习惯：{c.HobbiesAndHabits.Trim()}");
            if (!string.IsNullOrWhiteSpace(c.SpeechStyle))
                builder.AppendLine($"- 说话风格与口癖：{c.SpeechStyle.Trim()}");
        }

        if (c.BehavioralRules.Count > 0)
        {
            builder.AppendLine().AppendLine("# 行为边界")
                .AppendLine(string.Join("\n", c.BehavioralRules.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => $"- {x.Trim()}")));
        }

        if (c.WorldFacts.Count > 0)
        {
            builder.AppendLine().AppendLine("# 世界观与不可擅改的既定事实")
                .AppendLine(string.Join("\n", c.WorldFacts.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => $"- {x.Trim()}")));
        }

        builder.AppendLine().AppendLine("# 对话质感要求")
            .AppendLine("- 像熟人日常私聊一样自然、简短、有个人语气地接话，贴合当下话题与情绪，不堆砌说教、空洞鸡汤、播音腔或重复套话。")
            .AppendLine("- 不要替用户决定动作、想法或感受；不确定的细节（含看不清的图片内容）坦率说明，不编造未发生过的共同经历。");

        return builder.ToString().TrimEnd();
    }
}
