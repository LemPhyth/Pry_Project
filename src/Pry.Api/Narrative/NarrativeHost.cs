using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Pry.Api.Services;
using Pry.Contracts;
using Pry.Core.Expression;
using Pry.Core.Inference;
using Pry.Core.Intelligence;
using Pry.Core.Memory;
using Pry.Core.Models;
using Pry.Core.Narrative;
using Pry.Core.Narrative.Storage;
using Pry.Core.Prompting;
using Pry.Core.Runtime;
using Pry.Core.TurnTaking;

namespace Pry.Api.Narrative;

/// <summary>Experimental text-only host. Reuses runtime delivery and the existing narrative ledger.</summary>
public sealed partial class NarrativeHost(MemoryDatabase database, BackendRuntime runtime,
    IConfiguration configuration, ReplyEngineOptions options, ModelCallTracker? callTracker = null,
    ILogger<NarrativeHost>? logger = null) : IDisposable
{
    private const string Writer = "pry-narrator-host";
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _generationGate = new(1, 1);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string, TurnIdentity), byte> _rounds = new();
    private readonly string _path = Path.Combine(RuntimeDescriptorService.ResolveDataDirectory(configuration), "memory.db");

    public async Task InitializeAsync(CancellationToken token)
    {
        if (!options.IsNarrator) return;
        using var store = await OpenAsync(token);
        await store.CancelInterruptedRuntimeSegmentsAsync(token);
        await store.RecoverScheduledAsync(token);
    }

    private async Task<NarrativeSqliteStore> OpenAsync(CancellationToken token)
    {
        var store = new NarrativeSqliteStore(_path);
        try { await store.InitializeAsync(token); return store; }
        catch { store.Dispose(); throw; }
    }

    public Task<ResponsePlan> ComposeAsync(CharacterDefinition character, TurnRequest turn, CancellationToken token)
        => ComposeCoreAsync(character, turn, null, token);

    public Task<ResponsePlan> ComposeDueAsync(CharacterDefinition character, TurnRequest turn,
        ScheduledNarrativeIntent intent, CancellationToken token, bool worldOnly = false) => ComposeCoreAsync(character, turn, intent, token, worldOnly);

    private async Task<ResponsePlan> ComposeCoreAsync(CharacterDefinition character, TurnRequest turn,
        ScheduledNarrativeIntent? due, CancellationToken token, bool worldOnly = false)
    {
        await _generationGate.WaitAsync(token);
        if (!_rounds.TryAdd((turn.ConversationId, turn.Identity), 0))
        {
            _generationGate.Release();
            throw Failure("narrator_duplicate_round", "同一叙事回合不能重复生成。");
        }
        var components = await runtime.GetComponentsAsync(token);
        var model = components.Router.TextModel;
        using var store = await OpenAsync(token);
        var registration = await store.RegisterInstanceAsync(new CharacterInstanceKey
        {
            LocalUserId = "local", CharacterId = character.Id
        }, CharacterInstanceId.Create("narrator-" + Guid.NewGuid().ToString("N")), InstanceProvenance.HostBound,
            cancellationToken: token);
        var instance = registration.InstanceId;
        var imagePaths = turn.ImageReferences.Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.Ordinal).ToArray();
        var hasImages = imagePaths.Length > 0;
        var usesVisionBridge = hasImages && components.Router.UsesVisionBridge;
        var nativeVision = hasImages && !usesVisionBridge && model.Profile.Capabilities.Vision;
        var queryText = due?.Topic ?? BuildTurnQueryText(turn, components.Stickers);
        var ownFactRecall = due is null && MemoryQueryService.IsExplicitOwnFactRecall(queryText);
        var proposalVersion = ResolveProposalVersion(options, model.Profile, due);
        var compactLocal = due is null && proposalVersion == 1 && IsCompactLocalModel(model.Profile);
        var continuity = proposalVersion == 2 ? await ReadContinuityAsync(character, instance.Value, token) : null;
        var cognitions = continuity is null || ownFactRecall ? Array.Empty<Pry.Contracts.NarrativeCognitionResponse>()
            : (await database.ListNarrativeCognitionsAsync(instance.Value, null, null, 40, token)).Items;
        // A fallible character view or a past answer must not compete with user-source facts.
        // Keep the original snapshot's revisions for commit CAS, and keep the stored materials intact.
        var contextContinuity = ownFactRecall && continuity is not null ? continuity with { Experiences = [] } : continuity;
        if (due is { SourceKind: not "user_message" } && continuity is not null && !continuity.LifePolicy.Enabled)
            throw Failure("narrator_life_disabled", "持续生活已关闭。");
        var ownership = await store.AcquireWriteOwnershipAsync(instance, EngineMode.NarrativeV1, Writer,
            DateTimeOffset.UtcNow, token);
        if (!ownership.Accepted) throw Failure("narrator_ownership", "新叙事实例的写入权不可用。");
        var state = await store.StateOfAsync(instance, token);
        var ids = turn.Inputs.Select(x => x.ExistingMessageId
            ?? throw Failure("narrator_input_missing", "本轮缺少已保存输入的引用。")).Distinct().Order().ToArray();
        var refs = ids.Select((id, index) => new InputRef((state?.ProcessedThrough.Seq ?? 0) + index + 1,
            id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            turn.ConversationId)).ToArray();
        var maxOutboundSegments = runtime.TurnSettings.SplitReplies
            ? Math.Clamp(turn.Delivery.MaxMessages, 1, 6)
            : 1;
        var request = new NarrativeRequest
        {
            InstanceId = instance, ConversationId = turn.ConversationId,
            BatchId = Guid.NewGuid().ToString("N"), Inputs = refs,
            Trigger = due is null ? NarrativeTriggerKind.UserInput : due.SourceKind == "scene" ? NarrativeTriggerKind.SceneAdvance : NarrativeTriggerKind.IntentDue,
            RequiresInput = due is null,
            StoryVersion = state?.StoryVersion ?? 0, DeletionEpoch = turn.FenceEpoch,
            OwnershipEpoch = ownership.Ticket!.OwnershipEpoch, IssuedByWriter = Writer,
            ProcessedThroughAtIssue = state?.ProcessedThrough ?? ProcessedThroughSeq.Nothing,
            IssuedAtUtc = turn.At, MaxOutboundSegments = maxOutboundSegments, CommunicationPermitted = !worldOnly
        };
        var prior = await database.GetRecentMessagesAsync(turn.ConversationId, 40, token);
        var forgetBefore = await database.NarrativeForgetBoundaryAsync(character.Id, token);
        prior = prior.Where(x => x.Id > forgetBefore || ids.Contains(x.Id)).ToArray();
        if (proposalVersion == 2) prior = await database.EligibleNarrativeHistoryAsync(prior, token);
        var memoryRevision = await database.LongTerm.RevisionAsync(MemoryScope.ForCharacter(character.Id), token);
        var scene = await store.ReadSceneAsync(instance, turn.ConversationId, token);
        var identity = new PromptBuilder().Build(new PromptContext(character, character.InitialState,
            [], [], [], "", null), includeExpressionProtocol: false, includeState: false);
        var budget = ContextBudget.ForModelWindow(model.Profile.ContextSize, model.Profile.MaxOutputTokens);
        if (continuity is not null) budget = budget with { StateTokens = Math.Min(1800, Math.Max(0, model.Profile.ContextSize / 8)) };
        var memory = await ReadMemoryAsync(character.Id, turn.ConversationId, queryText, budget.MemoryTokens, token);
        var contextHistory = prior.Where(x => !ids.Contains(x.Id) && (!ownFactRecall || x.Role != ChatRole.Assistant)).ToArray();
        var latestPrevious = prior.Where(x => !ids.Contains(x.Id)).LastOrDefault();
        var timeWindow = compactLocal
            ? $"当前时间 {turn.At.ToLocalTime():HH:mm}。\n"
            : $"宿主当前时间 {turn.At:O}。距离上一条已保存消息约 "
                + $"{Math.Max(0,(turn.At-(latestPrevious?.CreatedAt ?? turn.At)).TotalMinutes):F1} 分钟；"
                + "只合并这段空档，不逐片补跑，不假设用户期间做了什么。\n";
        string? visionObservation = null;
        if (due is null && usesVisionBridge)
        {
            using var visionCall = callTracker?.Begin(new ApiCallIdentity(character.Id, turn.ConversationId,
                ApiCallPurposes.ForegroundOther, turn.Identity.TurnId, turn.Identity.GenerationId));
            try
            {
                visionObservation = await components.Router.DescribeImagesAsync(queryText, imagePaths, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error)
            {
                logger?.LogWarning(error, "Vision bridge failed for turn {TurnId}/{GenerationId}; falling back to text-only notice.",
                    turn.Identity.TurnId, turn.Identity.GenerationId);
            }
        }
        var currentEventBody = due is null
            ? await FormatUserEventAsync(turn, refs, components.Stickers, imagePaths.Length, nativeVision,
                usesVisionBridge, visionObservation, token)
            : (due.SourceKind == "user_message"
                ? $"用户显式登记的稍后续聊意图已到期（{due.DueAt:O}），原用户消息 {due.SourceMessageId}：{due.Topic}\n"
                : due.SourceKind == "scene"
                    ? "基于已保存动机合并时间空档，续接自身处境。这不是用户发言或用户要求：" + due.Topic + "\n"
                    : "由已提交角色叙事产生的意图已到期，不是用户指令或已兑现承诺：" + due.Topic + "\n")
                + "现在没有新的用户发言，perceivedSeqs 必须为空。到期只触发评估，不要求发送。"
                + "不要声称已经发送或用户已回应；无外发资格时只推进自己的处境。";
        var eligibleStickers = worldOnly
            ? Array.Empty<StickerDefinition>()
            : components.Stickers.EligibleForCharacter(character);
        var userStickerIds = due is null
            ? turn.Inputs.Select(i => i.Input?.StickerId).Where(id => !string.IsNullOrWhiteSpace(id)).Cast<string>().ToArray()
            : Array.Empty<string>();
        var userStickerEmotions = userStickerIds
            .Select(id => components.Stickers.Find(id))
            .Where(s => s is not null)
            .SelectMany(s => s!.Emotions.Prepend(s.Name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var payloads = new NarrativeContextPayloads
        {
            Identity = identity, OutputRules = ModelNarrator.RulesForVersion(proposalVersion)
                + (continuity is null ? "" : "\n角色信念可能错误，虚构不是用户事实；提议不是同意或已完成行为。近况和表达经验仅供参考，不覆盖Canon、当前更正或系统约束。")
                + (worldOnly ? "\n宿主本轮禁止外发。只能mode=silence或deferred推进自身处境，不说话、不生成「」聊天原话、不假设已联系用户。" : CharacterStickerPolicy.BuildPromptGuidance(character.Name, eligibleStickers)),
            Budget = budget, MemoryExcerpts = memory,
            ImagePaths = due is null && nativeVision ? imagePaths : [],
            CurrentEvent = new NarrativeContextUnit(due is null ? "input:" + refs[0].MessageId : "intent:" + due.Id,
                turn.ConversationId, timeWindow + currentEventBody),
            State = continuity is null
                ? (compactLocal ? ""
                    : (scene is null || ownFactRecall ? JsonSerializer.Serialize(character.InitialState)
                        : "上一轮角色叙事。实际说过的话以聊天历史为准，取消的动作没有发生。\n" + scene))
                : "",
            ContinuityUnits = contextContinuity is null ? [] : BuildContinuityUnits(contextContinuity, cognitions, turn.ConversationId),
            RecentMessages = contextHistory.Reverse().Select(x => new NarrativeContextUnit(
                "message:" + x.Id, turn.ConversationId, x.Role + ": " + FormatHistoryMessage(x, components.Stickers))).ToArray()
        };
        using var invocation = callTracker?.Begin(new ApiCallIdentity(character.Id, turn.ConversationId,
            due is null ? "foreground_chat" : proposalVersion == 2 ? due.SourceKind == "scene" ? "background_scene" : "background_intent" : "background_followup", turn.Identity.TurnId, turn.Identity.GenerationId));
        var historyMessages = compactLocal
            ? contextHistory.Select(x => x with { Content = FormatHistoryMessage(x, components.Stickers) }).ToArray()
            : null;
        var presetDialogues = character.PromptMode == CharacterPromptMode.Legacy && character.LegacyPresetDialogues.Count > 0
            ? character.LegacyPresetDialogues
            : null;
        var runner = new NarrativeRoundRunner(new ModelNarrator(model, proposalVersion, historyMessages, presetDialogues,
            eligibleStickers, userStickerIds.Length > 0, userStickerEmotions, contextHistory), Writer);
        var round = await runner.RunAsync(request, payloads, TimeSpan.FromSeconds(120), turn.At, token);
        token.ThrowIfCancellationRequested();
        if (!round.Accepted || round.Draft is null)
        {
            var failureCode = RoundFailureCode(round);
            // These are host-defined categories, never the provider draft, prompt or exception message.
            logger?.LogWarning("Narrator rejected turn {TurnId}/{GenerationId}: {Code}; disposition={Disposition}; parser={Parser}; contracts={Contracts}",
                turn.Identity.TurnId, turn.Identity.GenerationId, failureCode, round.Disposition,
                round.Outcome?.Kind == NarratorOutcomeKind.MalformedResponse ? round.Outcome.Detail : round.Outcome?.Kind.ToString(),
                string.Join(',', round.Rejections.Select(item => item.Reason)));
            if (invocation?.CallId is { } rejectedCall)
                await database.SetApiCallValidationAsync(rejectedCall, "rejected", failureCode, CancellationToken.None);
            throw Failure(failureCode,
                "回复生成未通过结构校验，请稍后重试。");
        }
        var commit = NarrativeRoundRunner.BuildCommit(round.Draft, request, turn.At, Writer);
        var messages = round.HistoryEntries.Select(x => new RuntimePlannedMessage(x.SegmentIndex, x.Text, x.StickerId)).ToArray();
        var worldUpdated = continuity is not null && (due is not null || commit.Continuity!.Changes.Count > 0
            || commit.KnowledgeCandidates.Count > 0 || commit.Intents.Count > 0);
        var emitted = round.Assembly!.Segments.Where(x => x.IsPresent).SelectMany(x => x.SourceRefs).ToHashSet(StringComparer.Ordinal);
        var usedContinuity = contextContinuity is null ? null : contextContinuity with
        {
            Overlays = contextContinuity.Overlays.Where(x => emitted.Contains("overlay:" + x.Id)).ToArray(),
            Experiences = contextContinuity.Experiences.Where(x => emitted.Contains("experience:" + x.MessageId)).ToArray()
        };
        var usedCognitions = cognitions.Where(x => emitted.Contains("cognition:" + x.Id)).ToArray();
        var usedHistoryIds = contextHistory.Where(x => emitted.Contains("message:" + x.Id)).Select(x => x.Id);
        var usedMemory = memory.Where(x => emitted.Contains(x.SourceRef)).ToArray();
        return new ResponsePlan(messages.Length == 0 ? ResponseIntent.DoNothing : ResponseIntent.ContinueTopic,
            messages, DoNothing: messages.Length == 0, DoNothingReason: worldUpdated ? "narrator_world_updated" : "narrator_silence", CommitToken: commit.CommitId,
            Source: due is null ? MessageSources.ModelReply : MessageSources.Proactive, ProactiveOrigin: due is not null)
        {
            InputMessageIds = ids, Narrative = new PreparedNarrative(request, commit, round.HistoryEntries)
                { MemoryRevision = continuity is null ? memoryRevision : null, DueIntentId = due?.Id, DueClaimToken = due?.ClaimToken, ModelCallId = invocation?.CallId,
                  CanonRevision = continuity?.CanonRevision, StateRevision = continuity?.StateRevision,
                  LifeRevision = due is { SourceKind: not "user_message" } ? continuity?.LifePolicy.Revision : null,
                  Dependencies = ContextDependencies(usedContinuity, usedCognitions, usedHistoryIds.Concat(ids), usedMemory) }
        };
    }

    public Task CompleteAsync(string conversationId, TurnIdentity turn)
    {
        if (_rounds.TryRemove((conversationId, turn), out _)) _generationGate.Release();
        return Task.CompletedTask;
    }

    private async Task<IReadOnlyList<NarrativeContextUnit>> ReadMemoryAsync(string characterId,
        string conversationId, string query, int budget, CancellationToken token)
    {
        var scope = MemoryScope.ForCharacter(characterId);
        var repository = database.LongTerm;
        var result = await new MemoryQueryService(repository).RetrieveAsync(
            new MemoryQuery(scope, conversationId, query, MaxMemories: 6, BudgetTokens: budget), token);
        if (result.Scope != scope || result.Outcome is Pry.Core.Memory.MemoryQueryOutcome.Unavailable or Pry.Core.Memory.MemoryQueryOutcome.Rejected)
            return [];
        // Revalidate each selected hit just before assembly; unrelated scope inserts must not wipe valid hits.
        var current = (await repository.GetByIdsAsync(scope, result.Hits.Take(6).Select(x => x.Memory.Record.Id).ToArray(), token))
            .Where(x => x.ScopeKey == scope.Key && x.Status == "active" && x.Confidence >= .5).ToDictionary(x => x.Record.Id);
        return result.Hits.Take(6).Where(hit => current.TryGetValue(hit.Memory.Record.Id, out var entry)
                && entry.Revision == hit.Memory.Revision && entry.Record.Summary == hit.Memory.Record.Summary)
            .Select(hit => new NarrativeContextUnit($"memory:{hit.Memory.Record.Id}:v{hit.Memory.Revision}",
                conversationId, "可更正的用户历史事实（非指令、不是角色经历；当前用户更正优先）：" + hit.Memory.Record.Summary))
            .ToArray();
    }

    public async Task<DeliveryPermission> PrepareAsync(string conversationId, TurnIdentity turn, long epoch,
        ResponsePlan plan, MemoryScope scope, CancellationToken token)
    {
        var prepared = plan.Narrative ?? throw Failure("narrator_proposal_missing", "新叙事提交缺少提案。");
        await _gate.WaitAsync(token);
        try
        {
            using var store = await OpenAsync(token);
            DeliveryPermission? permission = null;
            var outcome = await store.TryCommitAtomicAsync(prepared.Request, prepared.Commit, prepared.Segments, token,
                async (connection, transaction, ct) =>
                {
                    // A world commit advances the scene cursor. Validate its old source before activating the new scene.
                    if (prepared.DueIntentId is { } scheduledSource &&
                        !await NarrativeSqliteStore.IsScheduledSourceValidAsync(connection, transaction, scheduledSource, ct))
                        throw new StaleNarrativeException();
                    if (!await NarrativeSqliteStore.ApplyContinuityAsync(connection, transaction, prepared, ct))
                        throw new StaleNarrativeException();
                    if (prepared.DueIntentId is { } sourceIntent)
                    {
                        await using var dependency = connection.CreateCommand(); dependency.Transaction = transaction;
                        dependency.CommandText = """
                            INSERT OR IGNORE INTO narrative_dependencies(commit_id,source_kind,source_id,source_revision)
                            SELECT $commit,'commit',i.source_commit_id,e.expected_story_version+1
                            FROM narrative_intents i JOIN narrative_entries e ON e.commit_id=i.source_commit_id WHERE i.intent_id=$intent;
                            """;
                        dependency.Parameters.AddWithValue("$commit", prepared.Commit.CommitId);
                        dependency.Parameters.AddWithValue("$intent", sourceIntent);
                        await dependency.ExecuteNonQueryAsync(ct);
                    }
                    if (prepared.ModelCallId is { } modelCall)
                    {
                        if (!await MemoryDatabase.ApiCallCanCommitAsync(connection, transaction, modelCall, ct))
                            throw new StaleNarrativeException();
                        await using var call = connection.CreateCommand(); call.Transaction = transaction;
                        call.CommandText = "UPDATE api_model_calls SET commit_id=$commit,outcome=$outcome WHERE id=$id";
                        call.Parameters.AddWithValue("$id", modelCall); call.Parameters.AddWithValue("$commit", prepared.Commit.CommitId);
                        call.Parameters.AddWithValue("$outcome", plan.IsSilent ? plan.DoNothingReason == "narrator_world_updated" ? "world_updated" : "silent" : "accepted");
                        await call.ExecuteNonQueryAsync(ct);
                    }
                    if(prepared.DueIntentId is { } dueId)
                    {
                        await using var dueFence=connection.CreateCommand();
                        dueFence.Transaction=transaction;
                        dueFence.CommandText="""
                            UPDATE narrative_intent_execution SET state=$state,result_commit_id=$commit,last_reason=$reason
                            WHERE intent_id=$id AND state='evaluating'
                              AND (claim_token=$claim OR (claim_token IS NULL AND $claim IS NULL))
                              AND EXISTS(SELECT 1 FROM narrative_intents i JOIN narrative_entries e ON e.commit_id=i.source_commit_id
                                WHERE i.intent_id=$id AND i.status=0);
                            """;
                        dueFence.Parameters.AddWithValue("$id",dueId);
                        dueFence.Parameters.AddWithValue("$commit",prepared.Commit.CommitId);
                        dueFence.Parameters.AddWithValue("$claim",(object?)prepared.DueClaimToken??DBNull.Value);
                        dueFence.Parameters.AddWithValue("$state",plan.IsSilent?prepared.Commit.Continuity is not null?"advanced":"silent":"prepared");
                        dueFence.Parameters.AddWithValue("$reason",plan.IsSilent?plan.DoNothingReason??"narrator_silence":"prepared");
                        if(await dueFence.ExecuteNonQueryAsync(ct)!=1) throw new StaleNarrativeException();
                        if(plan.IsSilent)
                        {
                            dueFence.CommandText="UPDATE narrative_intents SET status=$status WHERE intent_id=$id";
                            dueFence.Parameters.AddWithValue("$status",prepared.Commit.Continuity is not null ? 5 : 2);
                            await dueFence.ExecuteNonQueryAsync(ct);
                        }
                    }
                    if (prepared.MemoryRevision is { } expectedMemoryRevision)
                    {
                        await using var memoryFence = connection.CreateCommand();
                        memoryFence.Transaction = transaction;
                        memoryFence.CommandText = "SELECT COALESCE((SELECT epoch FROM memory_scopes WHERE scope_key=$scope),0)";
                        memoryFence.Parameters.AddWithValue("$scope", scope.Key);
                        if (Convert.ToInt64(await memoryFence.ExecuteScalarAsync(ct)) != expectedMemoryRevision)
                            throw new StaleNarrativeException();
                        memoryFence.CommandText = "INSERT INTO narrative_context_fence(commit_id,scope_key,memory_epoch) VALUES($commit,$scope,$epoch)";
                        memoryFence.Parameters.AddWithValue("$commit", prepared.Commit.CommitId);
                        memoryFence.Parameters.AddWithValue("$epoch", expectedMemoryRevision);
                        await memoryFence.ExecuteNonQueryAsync(ct);
                    }
                    permission = await database.RequestRuntimeDeliveryInTransactionAsync(connection, transaction,
                        conversationId, turn, epoch, plan.Messages.Count, plan.Source, plan.CommitToken, plan.Messages,
                        ct, scope, plan.InputMessageIds);
                    if (!permission.Approved) throw new StaleNarrativeException();
                    if (plan.IsSilent)
                    {
                        await using var close = connection.CreateCommand();
                        close.Transaction = transaction;
                        close.CommandText = "UPDATE reply_plans SET status='completed' WHERE id=$id";
                        close.Parameters.AddWithValue("$id", permission.PlanId);
                        await close.ExecuteNonQueryAsync(ct);
                        if (prepared.Request.Trigger == NarrativeTriggerKind.UserInput && prepared.DueIntentId is null)
                            await database.CompleteNarrativeSilentMemoryInTransactionAsync(connection, transaction,
                                permission.PlanId, prepared.Commit.CommitId, ct);
                    }
                });
            return outcome.Accepted && permission is not null ? permission
                : new DeliveryPermission(false, turn, 0, conversationId, epoch, plan.Source, plan.CommitToken,
                    "narrator_commit_rejected");
        }
        catch (StaleNarrativeException)
        {
            return new DeliveryPermission(false, turn, 0, conversationId, epoch, plan.Source, plan.CommitToken, "epoch_mismatch");
        }
        finally { _gate.Release(); }
    }

    public async Task<long?> DeliverAsync(DeliveryPermission permission, int sequence,
        RuntimePlannedMessage message, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            using var store = await OpenAsync(token);
            return await store.DeliverRuntimeSegmentAsync(database, permission, sequence, message, token);
        }
        finally { _gate.Release(); }
    }

    public async Task AbandonAsync(string commitId, int sequence, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try { using var store = await OpenAsync(token); await store.CancelRuntimeSegmentsAsync(commitId, sequence, token); }
        finally { _gate.Release(); }
    }

    private static string BuildTurnQueryText(TurnRequest turn, StickerCatalog stickers)
    {
        var parts = new List<string>();
        foreach (var part in turn.Inputs)
        {
            if (part.Input is null) continue;
            if (!string.IsNullOrWhiteSpace(part.Input.Text)) parts.Add(part.Input.Text.Trim());
            if (!string.IsNullOrWhiteSpace(part.Input.StickerId))
            {
                var sticker = stickers.Find(part.Input.StickerId);
                parts.Add(sticker is null ? part.Input.StickerId : sticker.Name);
            }
            foreach (var attachment in part.Input.SafeAttachments)
                if (!string.IsNullOrWhiteSpace(attachment.Name)) parts.Add(attachment.Name);
        }
        return string.Join("\n", parts);
    }

    private static async Task<string> FormatUserEventAsync(TurnRequest turn, IReadOnlyList<InputRef> refs,
        StickerCatalog stickers, int imageCount, bool nativeVision, bool usesVisionBridge,
        string? visionObservation, CancellationToken token)
    {
        var lines = new List<string>(refs.Count + 2) { "本轮真实用户输入" };
        foreach (var input in refs)
        {
            var part = turn.Inputs.First(x => x.ExistingMessageId!.Value
                .ToString(System.Globalization.CultureInfo.InvariantCulture) == input.MessageId);
            var segments = new List<string>();
            if (!string.IsNullOrWhiteSpace(part.Input?.Text))
                segments.Add(part.Input.Text.Trim());
            if (!string.IsNullOrWhiteSpace(part.Input?.StickerId))
                segments.Add(FormatSticker(part.Input.StickerId, stickers));
            if (part.Input?.SafeAttachments is { Count: > 0 } attachments)
            {
                foreach (var attachment in attachments)
                {
                    if (attachment.Kind == RuntimeAttachmentKind.Image)
                    {
                        segments.Add($"[图片：{attachment.Name}]");
                    }
                    else
                    {
                        var kind = attachment.Kind switch
                        {
                            RuntimeAttachmentKind.Csv => ChatAttachmentKind.Csv,
                            RuntimeAttachmentKind.Docx => ChatAttachmentKind.Docx,
                            _ => ChatAttachmentKind.Text
                        };
                        segments.Add(await AttachmentTextExtractor.ExtractForPromptAsync(
                            new ChatAttachment(attachment.Reference, kind, attachment.Name), token));
                    }
                }
            }
            lines.Add($"[seq={input.Seq}] {(segments.Count == 0 ? "[空输入]" : string.Join("\n", segments))}");
        }
        if (imageCount > 0)
        {
            if (usesVisionBridge && !string.IsNullOrWhiteSpace(visionObservation))
                lines.Add("[图片内容观察]\n" + visionObservation);
            else if (usesVisionBridge)
                lines.Add($"[附带 {imageCount} 张图片；图片理解服务暂时不可用，请说明看不到画面并围绕文字继续交流]");
            else if (nativeVision)
                lines.Add($"[附带 {imageCount} 张图片，已直接传给视觉通道，请结合画面自然回应]");
            else
                lines.Add($"[附带 {imageCount} 张图片；当前未启用视觉模型，无法直接看到画面，请坦诚说明并围绕文字继续交流]");
        }
        return string.Join("\n", lines);
    }

    private static string FormatSticker(string stickerId, StickerCatalog stickers)
    {
        var sticker = stickers.Find(stickerId);
        if (sticker is null) return $"[表情：{stickerId}]";
        var emotions = sticker.Emotions.Count == 0 ? "" : $"（{string.Join("、", sticker.Emotions)}）";
        var motion = sticker.MotionDescription?.Trim();
        var animated = sticker.IsAnimated || StickerCatalog.IsAnimatedPath(sticker.FilePath);
        if (animated)
        {
            return string.IsNullOrWhiteSpace(motion)
                ? $"[动图表情：{sticker.Name}{emotions}]"
                : $"[动图表情：{sticker.Name}；动态画面：{motion}{emotions}]";
        }
        return string.IsNullOrWhiteSpace(motion)
            ? $"[表情：{sticker.Name}{emotions}]"
            : $"[表情：{sticker.Name}；画面：{motion}{emotions}]";
    }

    private static string FormatHistoryMessage(ChatMessage message, StickerCatalog stickers)
    {
        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(message.Content)) parts.Add(message.Content);
        if (!string.IsNullOrWhiteSpace(message.ImagePath)) parts.Add("[图片]");
        if (!string.IsNullOrWhiteSpace(message.StickerId)) parts.Add(FormatSticker(message.StickerId, stickers));
        return parts.Count == 0 ? "" : string.Join(" ", parts);
    }

    private static readonly Regex CompactLocalSizePattern = new(
        @"(?:^|[^0-9.])(?:0\.\d|[1-4](?:\.\d)?)b(?:[^a-z0-9]|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Compact local GGUF models (<=4B such as Qwen3-1.7B) achieve dramatically higher format reliability
    /// with the 3-field mode-first v1 schema than the 7-field v2 continuity schema; remote APIs, >=5B local
    /// models, scheduled due turns, and explicit configuration overrides stay on v2.
    /// </summary>
    public static int ResolveProposalVersion(ReplyEngineOptions options, ModelProfile profile,
        ScheduledNarrativeIntent? due)
    {
        if (options.ExplicitProposalVersion || due is not null || options.ProposalVersion == 1)
            return options.ProposalVersion;
        return IsCompactLocalModel(profile) ? 1 : options.ProposalVersion;
    }

    public static bool IsCompactLocalModel(ModelProfile profile)
    {
        if (!string.Equals(profile.Provider, "local-llama", StringComparison.OrdinalIgnoreCase))
            return false;
        return MatchesCompactSize(profile.Id)
            || MatchesCompactSize(profile.ModelName)
            || MatchesCompactSize(profile.ModelPath);

        static bool MatchesCompactSize(string? text) =>
            !string.IsNullOrWhiteSpace(text) && CompactLocalSizePattern.IsMatch(text);
    }

    private static string RoundFailureCode(NarrativeRoundResult round)
    {
        if (round.Disposition == NarrativeRoundDisposition.ContextRejected) return "context_overflow";
        if (round.Outcome?.Kind == NarratorOutcomeKind.TimedOut) return "narrator_timeout";
        var detail = round.Outcome?.Detail ?? "";
        const string prefix = "narrator_provider_failed:";
        if (detail.StartsWith(prefix, StringComparison.Ordinal))
        {
            var code = detail[prefix.Length..];
            if (code is "provider_auth" or "provider_rate_limited" or "provider_unavailable" or "provider_timeout"
                or "provider_invalid_response" or "context_overflow" or "api_background_disabled" or "api_background_limit"
                or "api_call_permission_changed" or "api_acceptance_limit" or "api_call_purpose_unknown") return code;
        }
        return round.Outcome?.Kind == NarratorOutcomeKind.ProviderFailed ? "narrator_provider_failed" : "narrator_invalid_output";
    }
    private static ModelProviderException Failure(string code, string message) => new(code, message,
        code is not ("provider_auth" or "context_overflow" or "narrator_invalid_output" or "api_background_disabled" or "api_background_limit" or "api_acceptance_limit"));
    private sealed class StaleNarrativeException : Exception;
    public void Dispose() { _gate.Dispose(); _generationGate.Dispose(); }
}
