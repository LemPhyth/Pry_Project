using System.Net;
using System.Net.Http.Json;
using Pry.Client;
using Pry.Contracts;
using Xunit;

namespace Pry.Client.Tests;

public sealed class NarrativeIntentClientTests
{
    [Fact]
    public async Task Intent_routes_escape_room_and_intent_ids_and_preserve_idempotency_and_due_times()
    {
        using var handler = new Handler();
        using var http = new HttpClient(handler) { BaseAddress = new("http://test.invalid/") };
        var api = new PryBackendClient(http); var token = TestContext.Current.CancellationToken;
        Assert.Empty(await api.GetNarrativeIntentsAsync("room id", token));
        Assert.Equal(HttpMethod.Get, handler.Method);
        Assert.Equal("/api/v1/conversations/room%20id/narrative-intents", handler.Path);
        var due = DateTimeOffset.UnixEpoch.AddMinutes(1);
        var request = new ScheduleNarrativeIntentRequest(123, "request-key", due, due.AddHours(24));
        var response = await api.ScheduleNarrativeIntentAsync("room id", request, token);
        Assert.Equal(HttpMethod.Post, handler.Method);
        Assert.Equal(request, handler.Body);
        Assert.Equal(123, response.SourceMessageId);
        await api.CancelNarrativeIntentAsync("room id", "intent/id", token);
        Assert.Equal(HttpMethod.Delete, handler.Method);
        Assert.Equal("/api/v1/conversations/room%20id/narrative-intents/intent%2Fid", handler.Path);
    }

    [Theory]
    [InlineData("narrator_required", "新叙事实验")]
    [InlineData("intent_source_unavailable", "新叙事回合")]
    [InlineData("intent_capacity", "取消")]
    public void Intent_rejections_have_actionable_text_and_are_not_presented_as_success(string code, string expected)
    {
        var presentation = PryErrorPresenter.Describe(new PryBackendException(HttpStatusCode.Conflict, code, "raw-detail", null));
        Assert.Contains(expected, presentation.Headline + presentation.Body);
        Assert.DoesNotContain("raw-detail", presentation.Headline + presentation.Body);
        Assert.False(presentation.CanRetry);
    }

    private sealed class Handler : HttpMessageHandler
    {
        public HttpMethod? Method;
        public string? Path;
        public ScheduleNarrativeIntentRequest? Body;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Method = request.Method; Path = request.RequestUri!.AbsolutePath;
            if (Method == HttpMethod.Delete) return new(HttpStatusCode.NoContent);
            if (Method == HttpMethod.Get) return new(HttpStatusCode.OK) { Content = JsonContent.Create(Array.Empty<NarrativeIntentResponse>()) };
            Body = await request.Content!.ReadFromJsonAsync<ScheduleNarrativeIntentRequest>(token);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new NarrativeIntentResponse("intent/id", "room id",
                Body!.SourceMessageId, "synthetic", Body.DueAtUtc, Body.ExpiresAtUtc, "pending", "", null)) };
        }
    }
}
