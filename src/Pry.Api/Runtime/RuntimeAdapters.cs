using System.Collections.Concurrent;
using Pry.Api.Capabilities;
using Pry.Api.Services;
using Pry.Core.Abstractions;
using Pry.Core.Inference;
using Pry.Core.Intelligence;
using Pry.Core.Memory;
using Pry.Core.Models;
using Pry.Core.Runtime;
using Pry.Core.TurnTaking;

namespace Pry.Api.Runtime;

/// <summary>
/// Runtime 持久化端口的宿主实现。Runtime 侧不出现任何 SQL 或 SQLite 类型；
/// 所有条件写入都委托给 <see cref="MemoryDatabase"/> 的 runtime 部分。
/// </summary>
public sealed class DatabaseRuntimeStore(MemoryDatabase database, MemoryScope? memoryScope = null,
    Pry.Api.Narrative.NarrativeHost? narrativeHost = null) : IRuntimeStore
{
    private readonly ConcurrentDictionary<string, Func<DeliveryPermission, RuntimePlannedMessage, CancellationToken, Task<long?>>> _proactive = new();

    public void RegisterProactive(string id,
        Func<DeliveryPermission, RuntimePlannedMessage, CancellationToken, Task<long?>> commit) => _proactive[id] = commit;

    public void RemoveProactive(string id) => _proactive.TryRemove(id, out _);
    public Task<RuntimePersistenceState?> LoadStateAsync(string conversationId, CancellationToken token) =>
        database.LoadRuntimeStateAsync(conversationId, token);

    public Task SaveStateAsync(string conversationId, RuntimePersistenceState state, CancellationToken token) =>
        database.SaveRuntimeStateAsync(conversationId, state, token);

    public Task<long> ReadEpochAsync(string conversationId, CancellationToken token) =>
        database.ReadRuntimeEpochAsync(conversationId, token);

    public Task<long> BumpEpochAsync(string conversationId, CancellationToken token) =>
        database.BumpRuntimeEpochAsync(conversationId, token);

    public async Task<long> AppendUserInputAsync(string conversationId, RuntimeUserInput input, CancellationToken token)
    {
        var image = input.SafeAttachments.FirstOrDefault(x => x.IsImage);
        return await database.AddMessageAsync(conversationId, ChatRole.User, input.Text, image?.Reference, token,
            input.StickerId, MessageSources.UserInput);
    }

    public Task<DeliveryPermission> RequestDeliveryAsync(string conversationId, TurnIdentity turn, long fenceEpoch,
        IReadOnlyList<RuntimePlannedMessage> messages, string source, string? commitToken, CancellationToken token) =>
        database.RequestRuntimeDeliveryAsync(conversationId, turn, fenceEpoch, messages.Count, source, commitToken,
            messages, token);

    public Task<DeliveryPermission> PrepareResponseAsync(string conversationId, TurnIdentity turn, long fenceEpoch,
        ResponsePlan plan, CancellationToken token)
    {
        if (plan.Narrative is not null)
            return (narrativeHost ?? throw new InvalidOperationException("Narrator host is missing."))
                .PrepareAsync(conversationId, turn, fenceEpoch, plan, memoryScope!, token);
        if (plan.IsSilent)
            return Task.FromResult(new DeliveryPermission(true, turn, 0, conversationId, fenceEpoch, plan.Source, plan.CommitToken));
        return database.RequestRuntimeDeliveryAsync(conversationId, turn, fenceEpoch, plan.Messages.Count,
            plan.Source, plan.CommitToken, plan.Messages, token, memoryScope, plan.InputMessageIds, plan.MemoryRevision);
    }

    public Task<long?> CommitBubbleAsync(DeliveryPermission permission, int sequence, RuntimePlannedMessage message,
        CancellationToken token) => permission.Source == MessageSources.Proactive
        ? permission.CommitToken is { } id && _proactive.TryGetValue(id, out var commit)
            ? commit(permission, message, token) : Task.FromResult<long?>(null)
        : narrativeHost is not null && permission.CommitToken?.StartsWith("commit-", StringComparison.Ordinal) == true
            ? narrativeHost.DeliverAsync(permission, sequence, message, token)
            : database.CommitRuntimeBubbleAsync(permission, sequence, message, token);

    public async Task AbandonPlanAsync(DeliveryPermission permission, int fromSequence, CancellationToken token)
    {
        await database.AbandonRuntimePlanAsync(permission, fromSequence, token);
        if (narrativeHost is not null && permission.CommitToken?.StartsWith("commit-", StringComparison.Ordinal) == true)
            await narrativeHost.AbandonAsync(permission.CommitToken, fromSequence, token);
    }

    public Task<IReadOnlyList<long>> SweepStalePlansAsync(CancellationToken token) =>
        database.SweepStaleRuntimePlansAsync(token);
}

public sealed class DeferredReplyComposer(Func<TurnRequest, CancellationToken, Task<ResponsePlan>> compose,
    Func<string, TurnIdentity, Task>? complete = null) : IReplyComposer
{
    public Task<ResponsePlan> ComposeAsync(TurnRequest request, CancellationToken token) => compose(request, token);
    public Task CompleteAsync(string conversationId, TurnIdentity turn) => complete?.Invoke(conversationId, turn) ?? Task.CompletedTask;
}

/// <summary>
/// 生成端口：复用现有 ReplyPlanner（Prompt 组装、模型选择、结构化解析都在那一侧）。
/// Runtime 交出的是 Turn 的事实与建议，拿回的是 ResponsePlan，不关心模型怎么调。
/// </summary>
public sealed class ReplyPlannerComposer(ReplyPlanner planner, TurnTakingSettings settings,
    IMemoryRepository? memory = null, MemoryScope? memoryScope = null) : IReplyComposer
{
    public async Task<ResponsePlan> ComposeAsync(TurnRequest request, CancellationToken token)
    {
        var revision = memory is not null && memoryScope is not null
            ? (long?)await memory.RevisionAsync(memoryScope, token) : null;
        var parts = new List<string>();
        foreach (var input in request.Inputs.Select(x => x.Input).Where(x => x is not null))
        {
            if (!string.IsNullOrWhiteSpace(input!.Text)) parts.Add(input.Text);
            else if (!string.IsNullOrWhiteSpace(input.StickerId)) parts.Add($"[用户发送表情：{input.StickerId}]");
            foreach (var attachment in input.SafeAttachments.Where(x => !x.IsImage))
                parts.Add(await AttachmentTextExtractor.ExtractForPromptAsync(ToChatAttachment(attachment), token));
        }
        var combined = string.Join("\n", parts);
        var planned = await planner.PlanAsync(request.ConversationId, combined, request.ImageReferences, settings, token,
            request.Advice?.PromptBlock);
        var messages = planned.Select(x => new RuntimePlannedMessage(x.Sequence, x.Content, x.StickerId)).ToArray();
        if (messages.Length == 0) return ResponsePlan.Nothing("empty_model_output");
        return new ResponsePlan(request.Advice?.Intent ?? ResponseIntent.ContinueTopic, messages,
            Source: MessageSources.ModelReply)
        {
            MemoryRevision = revision,
            InputMessageIds = request.Inputs.Where(x => x.ExistingMessageId.HasValue)
                .Select(x => x.ExistingMessageId!.Value).Distinct().ToArray()
        };
    }

    internal static ChatAttachment ToChatAttachment(RuntimeAttachment attachment) =>
        new(attachment.Reference, attachment.Kind switch
        {
            RuntimeAttachmentKind.Image => ChatAttachmentKind.Image,
            RuntimeAttachmentKind.Text => ChatAttachmentKind.Text,
            RuntimeAttachmentKind.Csv => ChatAttachmentKind.Csv,
            _ => ChatAttachmentKind.Docx
        }, attachment.Name);
}

/// <summary>复用 Core 的插话分类器，把它的结论翻译成 Runtime 的中断强度。</summary>
public sealed class StickerInterruptClassifier(InterruptClassifier classifier) : IInterruptClassifier
{
    public InterruptAssessment Classify(RuntimeUserInput input, RuntimeObservedState observed)
    {
        var kind = classifier.Classify(new UserInputPart(input.Text, input.StickerId,
            input.SafeAttachments.Select(ReplyPlannerComposer.ToChatAttachment).ToArray()));
        return kind switch
        {
            InterruptKind.Backchannel => new InterruptAssessment(InterruptStrength.Backchannel, "backchannel"),
            InterruptKind.HardInterrupt => new InterruptAssessment(InterruptStrength.Hard, "hard_signal"),
            _ => new InterruptAssessment(InterruptStrength.Soft, "soft")
        };
    }
}

/// <summary>
/// 输出通道：把 Runtime 的事件映射成客户端已经在消费的那几个 SSE 事件与负载形状。
/// 普通回复、主动消息与倾听提示都走这里，不存在第二条发送路径。
/// </summary>
public sealed class ConversationRuntimeEventSink(ConversationEventLog events, ILogger logger,
    Func<ConversationRuntime?>? runtimeAccessor = null,
    // 能力执行通道（RT-007）。允许缺省是刻意的：没接的宿主保持接之前那份"按不可用返回"的行为，
    // 发行链路一定会注入（Program.cs 注册了它）。谁把这一处接线悄悄摘掉，
    // CapabilitySeamWiringTests 的源码门会红——理由和 CharacterIntelligenceSeamTests 那条一样：
    // 接线只在这一处发生，没有任何一条行为断言能替它守着。
    CapabilityDispatcher? capabilities = null) : IRuntimeOutputSink
{
    /// <summary>目标 Runtime 阶段到旧 TurnState 名的投影，保持客户端兼容。</summary>
    public static string ToLegacyTurnState(RuntimePhase phase) => phase switch
    {
        RuntimePhase.Planning => "ModelThinking",
        RuntimePhase.Delivering => "AgentSending",
        RuntimePhase.CollectingInput or RuntimePhase.WaitingForTurn => "UserPending",
        _ => "Idle"
    };

    public void PublishPhase(RuntimePhase phase) =>
        events.Publish("turn.state", new { state = ToLegacyTurnState(phase) });

    public Task MessageDeliveredAsync(string conversationId, long messageId, RuntimePlannedMessage message,
        string source, CancellationToken token)
    {
        events.Publish("message.created", new
        {
            messageId, role = "Assistant",
            type = (message.IsSticker ? ReplyMessageType.Sticker : ReplyMessageType.Text).ToString(),
            text = message.Text, content = message.Text, message.StickerId, source
        });
        return Task.CompletedTask;
    }

    public Task TypingIndicatorAsync(string conversationId, bool active, CancellationToken token) =>
        Task.CompletedTask;

    public Task PhaseChangedAsync(string conversationId, RuntimePhase phase, RuntimePhase previous,
        CancellationToken token)
    {
        PublishPhase(phase);
        return Task.CompletedTask;
    }

    public Task TurnTransitionAsync(string conversationId, TurnIdentity turn, RuntimeTurnOutcome outcome,
        string reason, CancellationToken token)
    {
        logger.LogDebug("Turn {TurnId}.g{Generation} 结束：{Outcome}（{Reason}）", turn.TurnId, turn.GenerationId,
            outcome, reason);
        events.Publish("turn.outcome", new
        {
            turnId = turn.TurnId, generationId = turn.GenerationId, outcome = outcome.ToString(), reason,
            currentTurnId = runtimeAccessor?.Invoke()?.Snapshot().ActiveTurn?.TurnId
        });
        // 只有实际交付过的轮次补发 turn.completed：取消与失败已分别由 turn.cancelled / turn.failed 表达，
        // 沉默、推迟或被围栏淘汰的轮次没有结束任何界面在等的东西，重复下发终态会把它们误显示成一次回复完成。
        if (outcome is RuntimeTurnOutcome.Completed or RuntimeTurnOutcome.PartiallyDelivered)
            events.Publish("turn.completed", new
            {
                turnId = turn.TurnId, generationId = turn.GenerationId, outcome = outcome.ToString(), reason
            });
        return Task.CompletedTask;
    }

    public async Task CapabilityRequestedAsync(string conversationId, CapabilityRequest request,
        CancellationToken token)
    {
        // 无论走哪条路，最后都必须回执。等待能力的那一轮不会自己醒：不回执它就永远停在
        // capability_pending，界面上一个字都不出——这条不变量在接了真分发器之后依然要成立。
        var result = await RunAsync(conversationId, request, token);
        if (runtimeAccessor?.Invoke() is not { } runtime) return;
        await runtime.AcceptAsync(RuntimeEvent.Capability(TimeProvider.System.GetUtcNow(), result), token);
    }

    /// <summary>
    /// 没接执行通道时逐字保持接入前的那份不可用回执。<see cref="OperationCanceledException"/> 原样上抛：
    /// 调用方令牌是那一轮的令牌，取消到哪一层都还得是取消（效果队列会安静地收下它）。
    /// </summary>
    private async Task<CapabilityResult> RunAsync(string conversationId, CapabilityRequest request,
        CancellationToken token)
    {
        if (capabilities is null)
        {
            logger.LogInformation("Capability {CapabilityId} 尚未接入，按不可用返回", request.CapabilityId);
            return new CapabilityResult(request.CapabilityId, request.RequestedBy, false, null,
                "capability_unavailable");
        }
        return await capabilities.DispatchAsync(conversationId, request, token);
    }

    public Task FailureAsync(string conversationId, TurnIdentity turn, string errorCode, CancellationToken token)
    {
        var message = errorCode switch
        {
            "context_overflow" => "本轮输入或必需上下文超出上限，请缩短输入或调整模型上下文设置。",
            "provider_auth" => "API凭据无法通过认证，请更新本机凭据配置后再发送。",
            "provider_rate_limited" => "模型服务暂时限流，请稍后手动重试。",
            "provider_unavailable" => "模型服务暂时不可用，请检查网络或稍后重试。",
            "provider_timeout" or "narrator_timeout" => "模型响应超时；请先检查本轮历史和状态，再决定是否重试。",
            "narrator_invalid_output" or "provider_invalid_response" => "模型返回的格式未通过校验，本轮没有作为角色回复发送。",
            "api_background_disabled" => "尚未允许后台API调用，请在主动话题设置中明确授权。",
            "api_background_limit" => "本模型今日后台API尝试预算已耗尽。",
            "api_call_permission_changed" => "后台API许可已经改变，旧结果已失效。",
            "api_acceptance_limit" => "本轮隔离测试的API调用上限已到达。",
            "api_call_purpose_unknown" => "调用用途未获支持，已在发送前阻止。",
            _ => "这轮回复未完成，请查看错误编号及当前模型配置。"
        };
        var retryable = errorCode is "provider_rate_limited" or "provider_unavailable" or "provider_timeout" or "narrator_timeout";
        events.Publish("turn.failed", new { conversationId, turnId = turn.TurnId, generationId = turn.GenerationId,
            currentTurnId = runtimeAccessor?.Invoke()?.Snapshot().ActiveTurn?.TurnId,
            code = errorCode, message, retryable, traceId = $"turn-{turn.TurnId}-g{turn.GenerationId}" });
        return Task.CompletedTask;
    }
}
