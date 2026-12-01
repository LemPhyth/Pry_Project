using System.Text.Json;
using Pry.Client;
using Pry.Contracts;

namespace Pry.App.Services;

/// <summary>
/// 控制器要做的那五件事与界面怎么做到它们之间的一层薄接口。刻意不叫"视图"：它不渲染任何东西，
/// 只是把"补历史、刷列表、改状态栏、改发送态、改轮次相位"这五个可数的动作交出去。
/// </summary>
public interface IMessengerStreamSurface
{
    Task RefreshHistoryAsync(string roomId, long revision);

    Task RefreshRoomsAsync();

    void SetSending(bool sending);

    void SetStatusText(string text);

    void ShowTurnState(string? state);

    void ShowTurnOutcome(string text) => SetStatusText(text);
    void ShowTurnError(PryUserError error, string roomId, long revision, bool fallback = false) => ShowTurnOutcome(error.Body);
    void ShowStreamError(PryUserError error, string roomId, long revision) => SetStatusText(error.Body);
}

/// <summary>
/// 事件流宿主到界面的接线（UI-027）。抽成可测类是本仓库对"窗口代码后置里那些判不掉的逻辑"的既有做法
/// （<c>tests/Pry.App.Tests</c> 里的 *Controller* / *Factory* 系列），因为仓库没有 headless Avalonia 设施。
/// <para>
/// 为什么这一层需要自己的用例：<see cref="ConversationEventStreamRunner"/> 的判据在
/// <c>Pry.Client.Tests</c> 有十五例，但它只证明"Runner 什么时候该说什么"，证明不了"界面听没听见"。
/// 接线本身此前零判据——把 <c>Faulted</c> 那一行删掉，或者把重连后的补取接到已经离开的房间，
/// 全部门禁仍然全绿（QA-P5-01）。这里把四个回调的判定集中成一处，切房的 <c>revision</c> 门成为它的不变量。
/// </para>
/// </summary>
public sealed class MessengerEventStreamController(
    string roomId,
    long revision,
    Func<long> currentRevision,
    IMessengerStreamSurface surface)
{
    private long _newestKnownTurnId;
    private long _newestKnownGenerationId;
    /// <summary>接线只有一个入口：四个回调在这里一次绑完，窗口侧不再各自 lambda。</summary>
    public void Attach(ConversationEventStreamRunner runner)
    {
        runner.EventReceived = HandleEventAsync;
        runner.Resumed = HandleResumedAsync;
        runner.StateChanged = HandleStateChanged;
        runner.Faulted = HandleFaulted;
    }

    /// <summary>切房之后旧流还会收到属于上一个房间的事件：游标已经换人，这里只能整条丢弃。</summary>
    public bool IsCurrentRoom => revision == currentRevision();

    public async Task HandleEventAsync(ConversationEvent item)
    {
        if (!IsCurrentRoom) return;
        switch (item.Type)
        {
            case "message.created":
            case "conversation.changed":
            case "stream.resumed":
                await surface.RefreshHistoryAsync(roomId, revision);
                await surface.RefreshRoomsAsync();
                break;
            case "conversation.read":
                await surface.RefreshRoomsAsync();
                break;
            case "turn.cancelled":
                if (IsOlderTurn(item.Data)) break;
                surface.SetSending(false);
                surface.ShowTurnOutcome("已停止这轮回复");
                break;
            case "turn.completed":
                if (IsOlderTurn(item.Data)) break;
                surface.SetSending(false);
                break;
            case "turn.failed":
                if (item.Data is JsonElement { ValueKind: JsonValueKind.Object } failedRoom &&
                    Text(failedRoom, "conversationId") is { } conversation && conversation != roomId) break;
                if (IsOlderTurn(item.Data)) break;
                surface.SetSending(false);
                var failure = item.Data is JsonElement { ValueKind: JsonValueKind.Object } failed ? failed : default;
                surface.ShowTurnError(PryErrorPresenter.DescribeTurnFailure(Text(failure, "code"),
                    Text(failure, "message"), Text(failure, "traceId"), Boolean(failure, "retryable")), roomId, revision);
                break;
            case "turn.outcome" when item.Data is JsonElement { ValueKind: JsonValueKind.Object } outcomeData:
                if (IsOlderTurn(outcomeData)) break;
                var outcome = Text(outcomeData, "outcome");
                var reason = Text(outcomeData, "reason");
                if (outcome == "Failed")
                {
                    surface.SetSending(false);
                    // A producer without turn.failed still leaves a reachable diagnostic.
                    // The window retains the richer failed event if it arrives before this outcome.
                    surface.ShowTurnError(PryErrorPresenter.DescribeTurnFailure(reason, null, null), roomId, revision, fallback: true);
                    break;
                }
                if (MessengerTurnStatus.OutcomeText(outcome, reason) is { } text)
                {
                    var waiting = outcome is "Deferred" or "Superseded" ||
                        outcome == "Interrupted" && reason == "user_started_typing";
                    surface.SetSending(waiting);
                    surface.ShowTurnOutcome(text);
                }
                break;
            case "turn.state" when item.Data is JsonElement { ValueKind: JsonValueKind.Object } payload &&
                payload.TryGetProperty("state", out var phase) && phase.ValueKind is JsonValueKind.String or JsonValueKind.Null:
                // Turn IDs are local to a runtime lifetime; eviction/restart may reuse
                // them. A new busy phase starts a fresh presentation cycle.
                if (phase.ValueKind == JsonValueKind.String && !string.Equals(phase.GetString(), "Idle", StringComparison.OrdinalIgnoreCase))
                { _newestKnownTurnId = 0; _newestKnownGenerationId = 0; }
                surface.ShowTurnState(phase.GetString());
                break;
            // 未识别的 type 落到这里什么都不做，也不断连：这就是"只增 minor"的前向兼容判据（PLT-011）。
        }
    }

    private bool IsOlderTurn(object data)
    {
        if (data is not JsonElement { ValueKind: JsonValueKind.Object } payload) return false;
        if (payload.TryGetProperty("currentTurnId", out var current) && current.ValueKind == JsonValueKind.Number && current.TryGetInt64(out var currentId))
        {
            if (currentId > _newestKnownTurnId) _newestKnownGenerationId = 0;
            _newestKnownTurnId = Math.Max(_newestKnownTurnId, currentId);
        }
        if (!payload.TryGetProperty("turnId", out var turn) || turn.ValueKind != JsonValueKind.Number || !turn.TryGetInt64(out var id)) return false;
        if (id < _newestKnownTurnId) return true;
        if (id > _newestKnownTurnId) _newestKnownGenerationId = 0;
        _newestKnownTurnId = Math.Max(_newestKnownTurnId, id);
        if (payload.TryGetProperty("generationId", out var generation) && generation.ValueKind == JsonValueKind.Number && generation.TryGetInt64(out var generationId))
        {
            if (generationId < _newestKnownGenerationId) return true;
            _newestKnownGenerationId = Math.Max(_newestKnownGenerationId, generationId);
        }
        return false;
    }
    private static string? Text(JsonElement data, string name) => data.ValueKind == JsonValueKind.Object && data.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static bool? Boolean(JsonElement data, string name) => data.ValueKind == JsonValueKind.Object &&
        data.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;

    /// <summary>断线期间落库的消息不会出现在续传游标之后，所以重连成功的第一件事是补取历史。</summary>
    public async Task HandleResumedAsync()
    {
        if (!IsCurrentRoom) return;
        await surface.RefreshHistoryAsync(roomId, revision);
        await surface.RefreshRoomsAsync();
    }

    public void HandleStateChanged(PryStreamState state)
    {
        // 连接状态同样受切房门约束：旧流的"正在重连"不该盖掉新房间的状态栏。
        if (state != PryStreamState.Reconnecting || !IsCurrentRoom) return;
        surface.SetStatusText("事件连接中断，正在重连…");
    }

    /// <summary>Runner 说"不再重连"才是终点：禁令与连续失败到上限共用这一个出口，文案由呈现表单点给出。</summary>
    public void HandleFaulted(Exception error)
    {
        if (!IsCurrentRoom) return;
        surface.ShowStreamError(PryErrorPresenter.Describe(error), roomId, revision);
    }
}
