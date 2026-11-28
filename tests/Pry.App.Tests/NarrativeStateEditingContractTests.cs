using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Input;
using Pry.App;
using Pry.App.Services;
using Pry.Client;
using Pry.Contracts;
using Xunit;

namespace Pry.App.Tests;

// Small REL-02 UI follow-up: real routed text input and real Client with synthetic HTTP only.
public sealed class NarrativeStateEditingContractTests
{
    [Theory]
    [InlineData("manual", "人工")]
    [InlineData("extraction", "用户消息提取")]
    [InlineData("correction", "用户更正")]
    [InlineData("legacy", "继承")]
    public void Existing_fact_origins_have_distinct_Chinese_labels(string origin, string label)
    { Assert.Contains(label, NarrativeContinuityText.Origin(origin)); Assert.DoesNotContain("未说明", NarrativeContinuityText.Origin(origin)); }

    [Fact]
    public async Task Clearing_motive_sends_exactly_one_empty_text_request_with_the_current_CAS()
    {
        using var handler = new Handler(); var panel = Create(handler);
        await Invoke(panel, "LoadAsync"); Field<ComboBox>(panel, "_domain").SelectedIndex = 2;
        Field<TextBox>(panel, "_draft").Text = "";
        await Invoke(panel, "SaveAsync");
        var request = Assert.Single(handler.Saves);
        Assert.Equal("motive", request.Domain); Assert.Equal("", request.Text);
        Assert.Equal(4, request.ExpectedCanonRevision); Assert.Equal(8, request.ExpectedStateRevision); Assert.NotEmpty(request.IdempotencyKey);
    }

    [Theory]
    [InlineData(0)] [InlineData(1)]
    public async Task Empty_scene_or_mood_is_rejected_without_a_mutation(int domain)
    {
        using var handler = new Handler(); var panel = Create(handler);
        await Invoke(panel, "LoadAsync"); Field<ComboBox>(panel, "_domain").SelectedIndex = domain;
        Field<TextBox>(panel, "_draft").Text = "";
        await Invoke(panel, "SaveAsync"); Assert.Empty(handler.Saves);
        Assert.Contains("场景和心情不能为空", Field<TextBlock>(panel, "_status").Text);
    }

    [Fact]
    public async Task Routed_typing_is_bounded_to320_and_external_oversized_text_cannot_be_sent()
    {
        using var handler = new Handler(); var panel = Create(handler);
        await Invoke(panel, "LoadAsync"); var draft = Field<TextBox>(panel, "_draft"); draft.Text = "";
        draft.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = new string('字', 321) });
        Assert.Equal(320, draft.Text!.Length);
        await Invoke(panel, "SaveAsync"); Assert.Equal(320, Assert.Single(handler.Saves).Text.Length);
        // Programmatic assignment can bypass an editor's input limit; the submission guard must still reject it.
        draft.Text = new string('x', 321); await Invoke(panel, "SaveAsync"); Assert.Single(handler.Saves);
    }
    private static object Create(Handler handler) => Activator.CreateInstance(typeof(PryMessengerWindow).Assembly.GetType("Pry.App.NarrativeContinuityPanel")!,
        new PryBackendClient(new HttpClient(handler) { BaseAddress = new("http://test.invalid/") }), "role")!;
    private static T Field<T>(object panel, string name) => (T)panel.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(panel)!;
    private static async Task Invoke(object panel, string method) => await (Task)panel.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(panel, null)!;
    private sealed class Handler : HttpMessageHandler
    {
        public List<EditNarrativeStateRequest> Saves = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Put)
            { Saves.Add((await request.Content!.ReadFromJsonAsync<EditNarrativeStateRequest>(token))!); return Ok(new NarrativeMutationResponse("applied", "", 9, "id")); }
            return Ok(new NarrativeContinuityResponse("role", "instance", 4, 8, "scene", "mood", "motive", [], [], [],
                new(0, false, 7200), new("idle", "no_motive", null, null, 0)));
        }
        private static HttpResponseMessage Ok<T>(T body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
}
