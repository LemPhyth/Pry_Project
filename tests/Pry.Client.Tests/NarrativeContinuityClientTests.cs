using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Pry.Client;
using Pry.Contracts;
using Xunit;

namespace Pry.Client.Tests;

public sealed class NarrativeContinuityClientTests
{
    [Fact]
    public async Task Metadata_reads_escape_identifiers_bound_pages_and_preserve_source_fields()
    {
        using var handler = new Handler(); var api = Client(handler); var token = TestContext.Current.CancellationToken;
        var snapshot = await api.GetNarrativeContinuityAsync("role/id", token);
        Assert.Equal("/api/v1/characters/role%2Fid/narrative-continuity", handler.LastPath);
        Assert.False(snapshot.LifePolicy.Enabled);
        await api.GetNarrativeCognitionsAsync("role/id", "CharacterBelief", "opaque/+", 400, token);
        Assert.Equal("/api/v1/characters/role%2Fid/narrative-cognitions?kind=CharacterBelief&cursor=opaque%2F%2B&limit=100", handler.LastPath);
        var memories = await api.GetMemoryPageAsync("role/id", -2, 40, "a&b", token);
        Assert.Equal("/api/v1/memories/page?characterId=role%2Fid&after=0&limit=40&query=a%26b", handler.LastPath);
        Assert.Equal("preserve,tag", Assert.Single(memories.Items).Tags);
        Assert.Equal(42, memories.Items[0].Evidence[0].MessageId);
        Assert.All(handler.Methods, x => Assert.Equal(HttpMethod.Get, x));
        Assert.Equal(3, handler.Methods.Count);
    }

    [Fact]
    public async Task Mutations_send_frozen_CAS_and_idempotency_fields_without_changing_contact_or_API_policy()
    {
        using var handler = new Handler(); var api = Client(handler); var token = TestContext.Current.CancellationToken;
        var mutation = new MutateNarrativeCognitionRequest(7, "cog-key");
        await api.ForgetNarrativeCognitionAsync("role/id", "cog/id", mutation, token);
        Assert.Equal("/api/v1/characters/role%2Fid/narrative-cognitions/cog%2Fid/forget", handler.LastPath); AssertBody(handler, mutation);
        await api.ConfirmNarrativeCognitionAsync("role/id", "cog/id", mutation, token);
        Assert.EndsWith("/confirm", handler.LastPath); AssertBody(handler, mutation);
        var edit = new EditNarrativeStateRequest(4, 8, "scene", "synthetic", "edit-key");
        await api.EditNarrativeStateAsync("role/id", edit, token); Assert.Equal(HttpMethod.Put, handler.Methods[^1]); AssertBody(handler, edit);
        var revert = new RevertNarrativeStateRequest(4, 8, 3, "revert-key");
        await api.RevertNarrativeStateAsync("role/id", "overlay/id", revert, token);
        Assert.EndsWith("/narrative-state/overlay%2Fid/revert", handler.LastPath); AssertBody(handler, revert);
        var life = new SaveNarrativeLifePolicyRequest(9, true, 7200, "life-key");
        await api.SaveNarrativeLifePolicyAsync("role/id", life, token); AssertBody(handler, life);
        Assert.Equal(HttpMethod.Put, handler.Methods[^1]); Assert.EndsWith("/narrative-life-policy", handler.LastPath);
        Assert.DoesNotContain(handler.Paths, x => x.Contains("proactive-policy") || x.Contains("api-call-policy"));
    }

    [Fact]
    public async Task New_feedback_has_GET_DELETE_and_explicit_versioned_POST_while_legacy_boolean_call_remains()
    {
        using var handler = new Handler(); var api = Client(handler); var token = TestContext.Current.CancellationToken;
        var state = await api.GetNarrativeFeedbackAsync("room/id", 42, token);
        Assert.True(state.Eligible); Assert.Equal(42, state.MessageId);
        Assert.Equal("/api/v1/conversations/room%2Fid/messages/42/expression-feedback", handler.LastPath);
        var request = new ExpressionFeedbackRequest(true, "feedback-key", 5);
        await api.SendNarrativeFeedbackAsync("room/id", 42, request, token); AssertBody(handler, request);
        var revoke = new RevokeNarrativeFeedbackRequest(6, "revoke-key");
        await api.RevokeNarrativeFeedbackAsync("room/id", 42, revoke, token); AssertBody(handler, revoke); Assert.Equal(HttpMethod.Delete, handler.Methods[^1]);
        await api.SendExpressionFeedbackAsync("legacy", 43, false, token);
        var legacy = JsonSerializer.Deserialize<ExpressionFeedbackRequest>(handler.LastBody!, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.False(legacy.Approved); Assert.Null(legacy.ExpectedRevision); Assert.Null(legacy.IdempotencyKey);
    }

    private static PryBackendClient Client(Handler handler) => new(new HttpClient(handler) { BaseAddress = new("http://test.invalid/") });
    private static void AssertBody<T>(Handler handler, T request) => Assert.Equal(request, JsonSerializer.Deserialize<T>(handler.LastBody!, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    private sealed class Handler : HttpMessageHandler
    {
        public string? LastPath, LastBody;
        public List<HttpMethod> Methods = [];
        public List<string> Paths = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            LastPath = request.RequestUri!.PathAndQuery; Methods.Add(request.Method); Paths.Add(LastPath);
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(token);
            object result = new NarrativeMutationResponse("applied", "", 8, "id");
            if (LastPath.EndsWith("narrative-continuity")) result = new NarrativeContinuityResponse("role/id", "i", 4, 8, "scene", "mood", "motive", [], [], [], new(9, false, 7200), new("disabled", "life_disabled", null, null, 0));
            else if (LastPath.Contains("/narrative-cognitions?") ) result = new NarrativeCognitionPageResponse([], "next");
            else if (LastPath.Contains("memories/page")) result = new MemoryDetailsPageResponse([new(1, "role/id", "fact", "synthetic", "active", .5, .7, "UserMessageEvidence", 2, "topic", [new(42, "room", "synthetic excerpt")]) { Tags = "preserve,tag" }], null);
            else if (LastPath.EndsWith("narrative-life-policy")) result = new NarrativeLifePolicyResponse(10, true, 7200);
            else if (LastPath.Contains("expression-feedback")) result = request.Method == HttpMethod.Get ? new NarrativeFeedbackStateResponse(42, true, "", "none", 5, 3) : request.Method == HttpMethod.Delete ? result : new ExpressionFeedbackResponse(42, "applied");
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(result, result.GetType()) };
        }
    }
}
