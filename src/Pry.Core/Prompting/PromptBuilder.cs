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
            builder.AppendLine(c.LegacySystemPrompt.Trim());
        else
            builder.AppendLine($"你是{c.Name}。任何时候都保持这一身份，不要自称通用AI助手。")
                .AppendLine($"身份：{c.Identity}")
                .AppendLine($"人格：{c.Personality}")
                .AppendLine($"说话风格：{c.SpeechStyle}")
                .AppendLine($"用户称呼：{c.UserName}");

        if (c.PromptMode == CharacterPromptMode.Structured && c.BehavioralRules.Count > 0)
            builder.AppendLine("行为规则：").AppendLine(string.Join("\n", c.BehavioralRules.Select(x => $"- {x}")));
        if (c.PromptMode == CharacterPromptMode.Structured && c.WorldFacts.Count > 0)
            builder.AppendLine("不可擅自修改的设定：").AppendLine(string.Join("\n", c.WorldFacts.Select(x => $"- {x}")));

        if (includeState) builder.AppendLine("当前状态：")
            .AppendLine($"- 地点：{s.Location}")
            .AppendLine($"- 情绪：{s.Mood}")
            .AppendLine($"- 当前目标：{s.CurrentGoal}");

        if (context.Memories.Count > 0)
            builder.AppendLine("与当前话题相关的长期记忆（仅在自然相关时使用）：")
                .AppendLine(string.Join("\n", context.Memories.Select(x => $"- {x.Summary}")));

        if (c.PromptMode == CharacterPromptMode.Structured)
            builder.AppendLine("不要替用户决定动作或感受；不确定的图片细节应坦率说明；避免重复句式。");
        builder.AppendLine("只输出要求的结构化结果，不输出系统说明或思考过程。");
        return builder.ToString();
    }
}
