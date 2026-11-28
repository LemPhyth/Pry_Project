using Pry.Api.Services;
using Pry.Contracts;
using Pry.Core.Memory;
using Pry.Core.Models;
using Pry.Core.Narrative.Storage;
using Pry.Core.Runtime;

namespace Pry.Api.Narrative;

/// <summary>One persisted queue and one Narrator for bounded due intents and source-backed scene events.</summary>
public sealed class NarrativeIntentService(MemoryDatabase database, BackendRuntime runtime,
    IConfiguration configuration,ReplyEngineOptions options,NarrativeHost host,ConversationSessionService sessions,
    CompanionActivityService activity,CompanionOperationCoordinator operations,TimeProvider clock,
    ILogger<NarrativeIntentService> logger) : BackgroundService
{
    private readonly SemaphoreSlim _run=new(1,1);
    private readonly string _path=Path.Combine(RuntimeDescriptorService.ResolveDataDirectory(configuration),"memory.db");
    private async Task<NarrativeSqliteStore> OpenAsync(CancellationToken token)
    {
        var store=new NarrativeSqliteStore(_path);
        try {await store.InitializeAsync(token);return store;} catch {store.Dispose();throw;}
    }
    private void RequireNarrator()
    {
        if(!options.IsNarrator) throw new InteractionRejectedException("narrator_required","稍后续聊只在新叙事实验中可用。");
    }
    public async Task<IReadOnlyList<NarrativeIntentResponse>> ListAsync(string room,CancellationToken token)
    {
        RequireNarrator();
        _=await database.GetConversationAsync(room,token)??throw new ResourceNotFoundException("conversation",room);
        using var store=await OpenAsync(token);
        return (await store.ListScheduledAsync(room,token)).Select(Response).ToArray();
    }
    public async Task<ProactiveStatusResponse> GetStatusAsync(string characterId,CancellationToken token)
    {
        if(!runtime.Characters.Any(x=>x.Id==characterId))throw new ResourceNotFoundException("character",characterId);
        var policy=(await database.GetProactivePolicyAsync(characterId,token))?.Policy??new ProactivePolicy(characterId);
        using var store=await OpenAsync(token);
        var items=(await store.ListScheduledAsync(policy.ConversationId,token)).Where(x=>x.CharacterId==characterId).ToArray();
        var next=items.Where(x=>x.State=="pending").MinBy(x=>x.DueAt);
        var running=items.FirstOrDefault(x=>x.State is "evaluating" or "prepared");
        var now=clock.GetUtcNow();
        var local=TimeZoneInfo.ConvertTime(now,TimeZoneInfo.FindSystemTimeZoneById(policy.TimeZoneId));
        var usage=await store.ScheduledUsageAsync(characterId,new DateTimeOffset(local.Date,local.Offset).ToUniversalTime(),token);
        var latest=policy.ConversationId is null?null:(await database.GetRecentMessagesAsync(policy.ConversationId,1,token)).LastOrDefault();
        var eligibility=next is null?new ProactiveEligibility("no_due_intent"):await EligibleAsync(next,policy,store,false,token);
        var state=running is not null?"generating":!policy.Enabled?"disabled":next is null?"no_due_intent":
            next.DueAt>now?"intent_scheduled":eligibility.Reason;
        return new(characterId,policy.ConversationId,state,items.FirstOrDefault(x=>x.State is not ("pending" or "evaluating" or "prepared"))?.State,
            usage.LastAttempt,next?.DueAt,usage.SentToday,usage.LastSent is {} sent && (latest?.Id??0)<=sent);
    }
    public async Task<NarrativeIntentResponse> ScheduleAsync(string room,ScheduleNarrativeIntentRequest request,CancellationToken token)
    {
        RequireNarrator();
        _=await database.GetConversationAsync(room,token)??throw new ResourceNotFoundException("conversation",room);
        var key=ContractValidation.Required(request.IdempotencyKey,"idempotencyKey",128);
        var now=clock.GetUtcNow();
        if(request.SourceMessageId<=0)throw new ApiValidationException("sourceMessageId","需要真实用户消息。");
        using var store=await OpenAsync(token);
        var existing=(await store.ListScheduledAsync(room,token,requestKey:key)).SingleOrDefault();
        if(existing is not null)
        {
            if(existing.SourceMessageId!=request.SourceMessageId || existing.DueAt!=request.DueAtUtc || existing.ExpiresAt!=request.ExpiresAtUtc)
                throw new InteractionRejectedException("idempotency_conflict","该登记标识已用于其他续聊计划。");
            return Response(existing);
        }
        if(request.DueAtUtc<now || request.DueAtUtc>now.AddDays(7) || request.ExpiresAtUtc<=request.DueAtUtc
            ||request.ExpiresAtUtc>request.DueAtUtc.AddDays(1))
            throw new ApiValidationException("dueAtUtc","到期须在未来7天内，有效期须晚于到期且不超过一天。");
        ScheduledNarrativeIntent? result;
        try {result=await store.RegisterFollowupAsync(room,request.SourceMessageId,key,request.DueAtUtc.ToUniversalTime(),
            request.ExpiresAtUtc.ToUniversalTime(),token)
            ??throw new InteractionRejectedException("intent_source_unavailable","需要本会话真实用户消息及其已完成的新叙事回合。");}
        catch(NarrativeIntentCapacityException){throw new InteractionRejectedException("intent_capacity","待处理续聊已达64条，请先取消不需要的计划。");}
        if(result.SourceMessageId!=request.SourceMessageId || result.DueAt!=request.DueAtUtc || result.ExpiresAt!=request.ExpiresAtUtc)
            throw new InteractionRejectedException("idempotency_conflict","该登记标识已用于其他续聊计划。");
        return Response(result);
    }
    public async Task CancelAsync(string room,string id,CancellationToken token)
    {
        RequireNarrator();
        using var state=await operations.EnterStateAsync(token);
        using var store=await OpenAsync(token);
        if(!(await store.ListScheduledAsync(room,token,intentId:id)).Any())throw new ResourceNotFoundException("intent",id);
        operations.Invalidate(room);
        await store.SetScheduledOutcomeAsync(id,"cancelled","user_cancelled",clock.GetUtcNow(),token);
    }
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if(!options.IsNarrator)return;
        using(var store=await OpenAsync(stoppingToken))await store.RecoverScheduledAsync(stoppingToken);
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(5),clock);
        while(await timer.WaitForNextTickAsync(stoppingToken))
        {
            try {await RunOnceAsync(stoppingToken);}
            catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested){break;}
            catch(Exception ex){logger.LogWarning("Narrative due evaluation failed ({ErrorType})",ex.GetType().Name);}
        }
    }
    public async Task RunOnceAsync(CancellationToken token)
    {
        if(!options.IsNarrator || !await _run.WaitAsync(0,token))return;
        try
        {
            using var store=await OpenAsync(token);
            if(options.ProposalVersion==2)await store.SynchronizeLifeQueueAsync(clock.GetUtcNow(),token);
            // The store orders rooms by their last evaluation before the intent due time.
            foreach(var pending in await store.ListScheduledAsync(null,token,true))
            {
                var intent=pending;
                var now=clock.GetUtcNow();
                if(intent.ExpiresAt<=now){await store.SetScheduledOutcomeAsync(intent.Id,"expired","expired",now,token);continue;}
                if(intent.DueAt>now)continue;
                if(!await store.IsScheduledSourceValidAsync(intent.Id,token))
                {await store.SetScheduledOutcomeAsync(intent.Id,"cancelled","source_invalid",now,token);continue;}
                CancellationTokenSource generation;
                StoredProactivePolicy policy;
                using(await operations.EnterStateAsync(token))
                {
                    policy=await PolicyAsync(intent.CharacterId,token);
                    var eligibility=await EligibleAsync(intent,policy.Policy,store,false,token);
                    if(!eligibility.Eligible)
                    {
                        await store.SetScheduledOutcomeAsync(intent.Id,"pending",eligibility.Reason,
                            eligibility.NextEligibleAt??now.AddSeconds(30),token);continue;
                    }
                    var claim=Guid.NewGuid().ToString("N");
                    if(!await store.ClaimScheduledAsync(intent.Id,now,token,claim))continue;
                    intent=intent with{ClaimToken=claim};
                    generation=operations.BeginGeneration(token,intent.ConversationId);
                }
                await EvaluateAsync(intent,policy,generation,token);
                return; // At most one model evaluation per wakeup. There is no time-slice catch-up loop.
            }
        }
        finally{_run.Release();}
    }
    private async Task<ProactiveEligibility> EligibleAsync(ScheduledNarrativeIntent intent,ProactivePolicy policy,
        NarrativeSqliteStore store,bool completing,CancellationToken token)
    {
        var now=clock.GetUtcNow();
        if(intent.ExpiresAt<=now)return new("expired");
        if(options.ProposalVersion==2 && intent.SourceKind!="user_message" && !(await store.LifePolicyForScheduledAsync(intent.Id,token)).Enabled)
            return new("life_disabled");
        if(runtime.LoadedComponents is null)return new("model_not_loaded");
        var activeModel = runtime.LoadedComponents.Router.TextModel.Profile;
        if (activeModel.Provider != "local-llama")
        {
            var apiPolicy = await database.GetApiCallPolicyAsync(activeModel.Id, token);
            if (!apiPolicy.AllowBackgroundCalls) return new("api_background_disabled");
            var apiDay = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
            var apiUsage = await database.GetApiUsageAsync(activeModel.Id, apiDay, apiDay.AddDays(1), token);
            // The outgoing call already consumed its attempt. Completion may use its reserved last slot.
            if (!completing && apiUsage.BackgroundCalls >= apiPolicy.DailyBackgroundLimit) return new("api_background_limit");
        }
        var room=await database.GetConversationAsync(intent.ConversationId,token);
        if(room?.CharacterId!=intent.CharacterId)return new("target_unavailable");
        if(operations.ForegroundBusyFor(intent.ConversationId) || (!completing && sessions.HasActiveTurnsIn(intent.ConversationId)))
            return new("user_busy");
        // World-only work has a life/API permit and uses the same Runtime gate, but needs no contact lease.
        if(WorldOnly(intent,policy))return new("eligible");
        var snapshot=activity.Snapshot(intent.ConversationId);
        var local=TimeZoneInfo.ConvertTime(now,TimeZoneInfo.FindSystemTimeZoneById(policy.TimeZoneId));
        var midnight=new DateTimeOffset(local.Date,local.Offset).ToUniversalTime();
        var usage=await store.ScheduledUsageAsync(intent.CharacterId,midnight,token);
        var latest=(await database.GetRecentMessagesAsync(intent.ConversationId,1,token)).LastOrDefault();
        var rules=ProactivePolicyRules.Evaluate(policy,now,snapshot.Fresh,snapshot.Busy,
            snapshot.IdleFor<operations.IdleForRoom(intent.ConversationId)?snapshot.IdleFor:operations.IdleForRoom(intent.ConversationId),
            snapshot.TargetMatches && room?.CharacterId==intent.CharacterId && policy.ConversationId==intent.ConversationId,
            operations.ForegroundBusyFor(intent.ConversationId)||(!completing && sessions.HasActiveTurnsIn(intent.ConversationId)),
            completing?null:usage.LastAttempt,completing?Math.Max(0,usage.Attempts-1):usage.Attempts,
            usage.LastSent is {} sent && (latest?.Id??0)<=sent);
        return rules;
    }
    private async Task EvaluateAsync(ScheduledNarrativeIntent intent,StoredProactivePolicy stored,
        CancellationTokenSource generation,CancellationToken serviceToken)
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(120));
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(generation.Token,timeout.Token);
        using var monitorStop=CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
        var worldOnly=WorldOnly(intent,stored.Policy);
        var monitor=MonitorAsync(intent,generation,worldOnly,monitorStop.Token);
        TurnIdentity? capturedIdentity=null;
        var outcome="failed";
        try
        {
            var capture=await sessions.TryCaptureNarrativeAsync(intent.ConversationId,intent.Id,intent.ExpiresAt,worldOnly,linked.Token);
            if(capture is null){outcome="cancelled";return;}
            var captured=capture.Value;
            capturedIdentity=captured.Candidate.CapturedIdentity;
            var character=runtime.Characters.Single(x=>x.Id==intent.CharacterId);
            var turn=new TurnRequest(intent.ConversationId,capturedIdentity,clock.GetUtcNow(),[],[],[],[],
                capturedIdentity.FencedRevision,new("",1,1,2000));
            var plan=await host.ComposeDueAsync(character,turn,intent,linked.Token,worldOnly);
            linked.Token.ThrowIfCancellationRequested();
            if(plan.IsSilent)
            {
                var permission=await sessions.CommitProactiveWorldAsync(captured.Runtime,captured.Candidate with{Plan=plan},async ct=>
                {
                    using var state=await operations.EnterStateAsync(ct);
                    using var store=await OpenAsync(ct);
                    var currentPolicy=await PolicyAsync(intent.CharacterId,ct);
                    if(currentPolicy.Revision!=stored.Revision || !(await EligibleAsync(intent,currentPolicy.Policy,store,true,ct)).Eligible)
                        return new(false,capturedIdentity,0,intent.ConversationId,turn.FenceEpoch,Reason:"policy_changed");
                    return await host.PrepareAsync(intent.ConversationId,capturedIdentity,turn.FenceEpoch,plan,
                        MemoryScope.ForCharacter(intent.CharacterId),ct);
                },linked.Token);
                outcome=permission.Approved?(options.ProposalVersion==2?"advanced":"silent"):"cancelled";
                return;
            }
            if(worldOnly)throw new InteractionRejectedException("narrator_contact_not_permitted","本轮仅允许角色世界更新，模型不能生成外发消息。");
            var candidate=captured.Candidate with{Plan=plan,AttemptToken=plan.CommitToken,
                ExpiresAt=intent.ExpiresAt<captured.Candidate.ExpiresAt?intent.ExpiresAt:captured.Candidate.ExpiresAt};
            var report=await sessions.DeliverProactiveAsync(captured.Runtime,candidate,async(permission,message,ct)=>
            {
                using var state=await operations.EnterStateAsync(ct);
                using var store=await OpenAsync(ct);
                ct.ThrowIfCancellationRequested();
                var currentPolicy=await PolicyAsync(intent.CharacterId,ct);
                if(currentPolicy.Revision!=stored.Revision || !(await EligibleAsync(intent,currentPolicy.Policy,store,true,ct)).Eligible)return null;
                return await host.DeliverAsync(permission,message.Sequence,message,ct);
            },linked.Token);
            outcome=report.Delivered==1?"sent":"cancelled";
        }
        catch(OperationCanceledException){outcome=timeout.IsCancellationRequested?"timed_out":"cancelled";}
        catch(Exception ex){logger.LogWarning("Narrative intent {IntentId} failed ({ErrorType})",intent.Id,ex.GetType().Name);}
        finally
        {
            await monitorStop.CancelAsync();try{await monitor;}catch(OperationCanceledException){}
            if(capturedIdentity is not null)await host.CompleteAsync(intent.ConversationId,capturedIdentity);
            using(await operations.EnterStateAsync(CancellationToken.None))operations.EndGeneration(generation);
            if(outcome is not ("sent" or "silent" or "advanced"))
            {
                using var store=await OpenAsync(CancellationToken.None);
                await store.SetScheduledOutcomeAsync(intent.Id,outcome,outcome,clock.GetUtcNow(),CancellationToken.None,intent.ClaimToken);
            }
        }
    }
    private async Task<StoredProactivePolicy> PolicyAsync(string characterId,CancellationToken token) =>
        await database.GetProactivePolicyAsync(characterId,token)??new(new ProactivePolicy(characterId),0);

    private bool WorldOnly(ScheduledNarrativeIntent intent,ProactivePolicy policy) => options.ProposalVersion==2 &&
        intent.SourceKind!="user_message" &&
        (intent.SourceKind=="scene" || !policy.Enabled || policy.ConversationId!=intent.ConversationId);

    private async Task MonitorAsync(ScheduledNarrativeIntent intent,CancellationTokenSource generation,bool worldOnly,CancellationToken token)
    {
        using var store=await OpenAsync(token);
        var life=options.ProposalVersion==2 && intent.SourceKind!="user_message"?await store.LifePolicyForScheduledAsync(intent.Id,token):(true,0L);
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(1),clock);
        while(await timer.WaitForNextTickAsync(token))
        {
            var currentLife=options.ProposalVersion==2 && intent.SourceKind!="user_message"?await store.LifePolicyForScheduledAsync(intent.Id,token):(true,0L);
            if(currentLife!=life || !currentLife.Item1 || !await store.IsScheduledSourceValidAsync(intent.Id,token))
            {await generation.CancelAsync();return;}
            var s=activity.Snapshot(intent.ConversationId);
            if(!operations.ForegroundBusyFor(intent.ConversationId) && (worldOnly || s.Fresh && !s.Busy && s.TargetMatches))continue;
            await generation.CancelAsync();return;
        }
    }
    private static NarrativeIntentResponse Response(ScheduledNarrativeIntent x)=>new(x.Id,x.ConversationId,x.SourceMessageId,
        x.Topic,x.DueAt,x.ExpiresAt,x.State,x.Reason,x.DeliveredMessageId)
        {SourceKind=x.SourceKind,SourceCommitId=x.SourceCommitId};
}
