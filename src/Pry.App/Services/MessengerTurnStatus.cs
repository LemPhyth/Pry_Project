using Pry.Client;

namespace Pry.App.Services;

/// <summary>UI-thread status only; outcomes never create conversation messages.</summary>
public sealed class MessengerTurnStatus
{
    private string? _terminal;
    public PryUserError? LastError { get; private set; }
    public void Reset() { _terminal = null; LastError = null; }
    public void Outcome(string text) => _terminal = text;
    public void Error(PryUserError error, bool fallback = false)
    {
        if (fallback && LastError is not null) return;
        LastError = error; _terminal = error.Body;
    }
    public string Phase(string? state)
    {
        if (state is not null && !state.Equals("Idle", StringComparison.OrdinalIgnoreCase)) Reset();
        return _terminal ?? (state switch
        {
            "ModelThinking" => "Pry 正在思考…", "AgentPending" => "Pry 正在组织回复…",
            "AgentSending" => "Pry 正在输入…", "UserPending" => "正在等待处理你的输入…",
            _ => "可以开始对话"
        });
    }
    public string History(bool sending) => _terminal ?? (sending ? "Pry 正在回复…" : "可以开始对话");
    public static string? OutcomeText(string? outcome, string? reason) => outcome switch
    {
        _ when outcome is "world_updated" or "narrator_world_updated" || reason is "world_updated" or "narrator_world_updated" => "近况已更新，未发送消息",
        "DoNothing" => "角色这次选择暂不回应",
        "Interrupted" when reason == "user_started_typing" => "已暂停这轮回复，等待你继续输入",
        "Interrupted" => "已停止这轮回复",
        "Failed" => "这轮回复失败，可查看本次错误",
        "FencedOut" => "这轮回复已失效，已停止后续发送",
        "Superseded" => "新输入已替换这轮回复",
        "Deferred" => "这轮暂缓，等待继续评估",
        "Completed" => "回复已结束", "PartiallyDelivered" => "回复已中断，已发送的内容保留",
        "Evicted" => "这轮回复已结束，等待新的输入", _ => null
    };
}
