using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using Avalonia.Controls;
using Pry.App;
using Pry.Client;
using Pry.Contracts;
using Xunit;

namespace Pry.App.Tests;

// UserControl/HTTP-adapter tests: no Window, GUI platform, actual backend or model.
public sealed class NarrativeFollowupPanelTests
{
    [Fact]
    public async Task Pending_list_and_cancel_use_this_rooms_real_api_and_refresh_the_visible_rows()
    {
        using var handler = new Handler();
        var panel = Create(handler);
        Assert.True(await Load(panel));
        Assert.Single(Items(panel).Children);
        await Cancel(panel, handler.Pending);
        Assert.Equal(2, handler.Reads);
        Assert.Equal(["/api/v1/conversations/room/narrative-intents/intent"], handler.Deletes);
        Assert.Empty(Items(panel).Children);
        Assert.Contains("取消请求已处理", Status(panel).Text);
    }

    [Fact]
    public async Task A_cancel_receipt_with_a_failed_refresh_does_not_claim_the_list_is_current()
    {
        using var handler = new Handler { FailAfterCancel = true };
        var panel = Create(handler);
        Assert.True(await Load(panel));
        await Cancel(panel, handler.Pending);
        Assert.Contains("取消请求已处理", Status(panel).Text);
        Assert.Contains("刷新失败", Status(panel).Text);
    }

    [Fact]
    public void Window_wiring_keeps_intents_narrator_only_and_uses_message_id_and_status_presentation()
    {
        var root = Root();
        var source = File.ReadAllText(Path.Combine(root, "src/Pry.App/PryMessengerWindow.axaml.cs"));
        Assert.Contains("if (isUser && _replyEngine == \"narrator\")", source);
        Assert.Contains("new[] { 1, 10 }", source);
        Assert.Contains("_followups.ScheduleAsync(_replyEngine, room, character, message.Id, minutes)", source);
        Assert.Contains("到期评估，不保证发送", source);
        Assert.Contains("查看／取消本房间续聊计划", source);
        Assert.Contains("_turnStatus.Outcome(text)", source);
        Assert.Contains("_turnStatus.History(_sending)", source);
        Assert.Contains("_turnStatus.Phase(state)", source);
        Assert.DoesNotContain("\"UserPending\" => \"消息已送达\"", source);
    }

    private static object Create(Handler handler)
    {
        var type = typeof(PryMessengerWindow).Assembly.GetType("Pry.App.NarrativeFollowupPanel")!;
        return Activator.CreateInstance(type, new PryBackendClient(new HttpClient(handler) { BaseAddress = new("http://test.invalid/") }), "room")!;
    }
    private static Task<bool> Load(object panel) => (Task<bool>)panel.GetType().GetMethod("LoadAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(panel, null)!;
    private static Task Cancel(object panel, NarrativeIntentResponse intent) => (Task)panel.GetType().GetMethod("CancelAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(panel, [intent])!;
    private static StackPanel Items(object panel) => (StackPanel)panel.GetType().GetField("_items", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(panel)!;
    private static TextBlock Status(object panel) => (TextBlock)panel.GetType().GetField("_status", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(panel)!;
    private static string Root()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Pry.slnx"))) return directory.FullName;
        throw new DirectoryNotFoundException("Pry.slnx");
    }
    private sealed class Handler : HttpMessageHandler
    {
        public bool FailAfterCancel;
        public int Reads;
        public List<string> Deletes { get; } = [];
        public NarrativeIntentResponse Pending { get; } = new("intent", "room", 123, "合成话题", DateTimeOffset.UnixEpoch,
            DateTimeOffset.UnixEpoch.AddHours(24), "pending", "", null);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Delete)
            {
                Deletes.Add(request.RequestUri!.AbsolutePath);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }
            Reads++;
            if (FailAfterCancel && Deletes.Count > 0)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                    { Content = JsonContent.Create(new ApiProblemResponse(null, "test refresh failed", 503, null, "internal_error", null)) });
            var list = Deletes.Count == 0 ? new[] { Pending, Pending with { Id = "finished", State = "sent" } } : [];
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(list) });
        }
    }
}
