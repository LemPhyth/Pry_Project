using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using Avalonia.Controls;
using Pry.App;
using Pry.App.Services;
using Pry.Client;
using Pry.Contracts;
using Xunit;

namespace Pry.App.Tests;

// Frozen server reason/source vocabulary -> actual existing UserControls. No Window or server.
public sealed class NarrativeReasonPresentationContractTests
{
    [Theory]
    [InlineData("not_initialized", "尚无叙事近况")]
    [InlineData("no_motive", "没有待推进的动机")]
    [InlineData("awaiting_due", "等待下次评估")]
    [InlineData("policy_changed", "设置已更新")]
    [InlineData("scene_due", "评估时间")]
    [InlineData("restored_snapshot", "旧计划不会自动重放")]
    public async Task Normal_life_reasons_are_visible_in_Chinese_and_reading_never_writes_a_policy(string reason, string expected)
    {
        using var handler = new Handler(reason); var panel = Create("NarrativeLifeSettingsPanel", Client(handler), "role");
        await Load(panel); var text = Field<TextBlock>(panel, "_status").Text!;
        Assert.Contains(expected, text); Assert.DoesNotContain(reason, text);
        Assert.Equal([HttpMethod.Get], handler.Verbs);
        Assert.Equal(["/api/v1/characters/role/narrative-continuity"], handler.Paths);
    }

    [Theory]
    [InlineData("scene", "场景推进")]
    [InlineData("narrative_commit", "叙事意图")]
    public void Pending_model_source_rows_show_the_actual_source_and_life_off_reason_without_inventing_a_user_message(string source, string expected)
    {
        var panel = Create("NarrativeFollowupPanel", PryBackendClient.Unattached(), "room");
        var intent = Intent(source, "pending", "life_disabled");
        var row = (Control)panel.GetType().GetMethod("Row", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(panel, [intent])!;
        var text = string.Join("\n", Descendants(row).OfType<TextBlock>().Select(x => x.Text));
        Assert.Contains(expected, text); Assert.Contains("持续生活已关闭", text); Assert.Contains("commit-safe", text);
        Assert.DoesNotContain("life_disabled", text); Assert.DoesNotContain("来源未说明", text); Assert.DoesNotContain("用户消息", text); Assert.DoesNotContain("#0", text);
    }

    [Fact]
    public async Task Ineligible_feedback_explains_delivery_or_source_without_enabling_mutations()
    {
        using var handler = new Handler("delivery_or_source_ineligible");
        var panel = Create("NarrativeFeedbackPanel", new NarrativeFeedbackActions(Client(handler)), "room", 42L, true);
        await Load(panel);
        Assert.Contains("投递或来源暂不具备反馈资格", Field<TextBlock>(panel, "_state").Text);
        Assert.DoesNotContain("delivery_or_source_ineligible", Field<TextBlock>(panel, "_state").Text);
        Assert.False(Field<Button>(panel, "_approve").IsEnabled); Assert.False(Field<Button>(panel, "_reject").IsEnabled);
        Assert.False(Field<Button>(panel, "_revoke").IsEnabled); Assert.Equal([HttpMethod.Get], handler.Verbs);
    }

    [Fact]
    public void World_completion_is_not_sent_and_expression_admission_is_not_the_users_feedback_attitude()
    {
        var completed = Intent("scene", "advanced", "narrator_world_updated");
        Assert.Equal("近况已更新，未发送消息", NarrativeFollowupText.State(completed));
        Assert.False(NarrativeFollowupText.IsPending(completed));
        Assert.Equal("已反对表达", NarrativeContinuityText.Feedback("rejected"));
        Assert.Contains("未形成可复用", NarrativeContinuityText.Status("rejected"));
        Assert.Contains("作者设定已更新", NarrativeContinuityText.Status("superseded_canon"));
        Assert.Equal("来源用户消息 #123", NarrativeFollowupText.Source(completed with { SourceKind = "user_message", SourceMessageId = 123 }));
        Assert.Equal("来源未说明", NarrativeFollowupText.Source(completed with { SourceKind = "unknown", SourceMessageId = 123 }));
    }

    private static NarrativeIntentResponse Intent(string source, string state, string reason) => new("intent", "room", null, "synthetic", DateTimeOffset.UnixEpoch,
        DateTimeOffset.UnixEpoch.AddDays(1), state, reason, null) { SourceKind = source, SourceCommitId = "commit-safe" };
    private static object Create(string name, params object[] args) => Activator.CreateInstance(typeof(PryMessengerWindow).Assembly.GetType("Pry.App." + name)!, args)!;
    private static PryBackendClient Client(Handler handler) => new(new HttpClient(handler) { BaseAddress = new("http://test.invalid/") });
    private static T Field<T>(object panel, string name) => (T)panel.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(panel)!;
    private static async Task Load(object panel) => await (Task)panel.GetType().GetMethod("LoadAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(panel, null)!;
    private static IEnumerable<Control> Descendants(Control control)
    {
        yield return control;
        IEnumerable<Control> children = control switch { Panel p => p.Children, Decorator { Child: { } child } => [child], ContentControl { Content: Control child } => [child], _ => [] };
        foreach (var child in children) foreach (var descendant in Descendants(child)) yield return descendant;
    }
    private sealed class Handler(string reason) : HttpMessageHandler
    {
        public List<HttpMethod> Verbs = []; public List<string> Paths = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Verbs.Add(request.Method); Paths.Add(request.RequestUri!.AbsolutePath);
            object body = request.RequestUri.AbsolutePath.EndsWith("expression-feedback", StringComparison.Ordinal)
                ? new NarrativeFeedbackStateResponse(42, false, reason, "none", 0, 0)
                : new NarrativeContinuityResponse("role", "instance", 1, 0, null, null, null, [], [], [],
                    new(0, false, 7200), new("idle", reason, null, null, 0));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body, body.GetType()) });
        }
    }
}
