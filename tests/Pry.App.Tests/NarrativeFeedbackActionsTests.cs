using System.Net;
using System.Net.Http.Json;
using Pry.App.Services;
using Pry.Client;
using Pry.Contracts;
using Xunit;

namespace Pry.App.Tests;

public sealed class NarrativeFeedbackActionsTests
{
    [Theory]
    [InlineData("user_message")]
    [InlineData("message_not_delivered")]
    [InlineData("source_invalidated")]
    public async Task Backend_ineligible_state_never_mutates_even_when_UI_toggle_is_on(string reason)
    {
        using var handler = new Handler { State = new(42, false, reason, "none", 0, 1) };
        var result = await Actions(handler).ApplyAsync("room", 42, NarrativeFeedbackAction.Approve, true, TestContext.Current.CancellationToken);
        Assert.Empty(handler.Writes); Assert.Single(handler.Verbs); Assert.Equal("none", result.State!.State);
    }
    [Fact]
    public async Task Lost_committed_receipt_is_read_back_without_a_second_POST_and_repeated_click_is_noop()
    {
        using var handler = new Handler { LoseReceipt = true }; var actions = Actions(handler);
        var result = await actions.ApplyAsync("room", 42, NarrativeFeedbackAction.Approve, true, TestContext.Current.CancellationToken);
        Assert.Equal("approved", result.State!.State); Assert.Null(result.Error);
        Assert.Equal([HttpMethod.Get, HttpMethod.Post, HttpMethod.Get], handler.Verbs);
        await actions.ApplyAsync("room", 42, NarrativeFeedbackAction.Approve, true, TestContext.Current.CancellationToken);
        Assert.Single(handler.Writes); Assert.Equal(0, handler.Writes[0].ExpectedRevision);
    }
    [Fact]
    public async Task Unknown_uncommitted_attempt_requires_read_first_and_reuses_exact_key_for_explicit_same_retry()
    {
        using var handler = new Handler { LoseReceipt = true, Commit = false }; var actions = Actions(handler);
        var result = await actions.ApplyAsync("room", 42, NarrativeFeedbackAction.Approve, true, TestContext.Current.CancellationToken);
        Assert.NotNull(result.Error); Assert.Equal(3, handler.Verbs.Count); Assert.Single(handler.Writes);
        await actions.ApplyAsync("room", 42, NarrativeFeedbackAction.Reject, true, TestContext.Current.CancellationToken);
        Assert.Single(handler.Writes); // no contradictory mutation while the first receipt is unresolved
        handler.Commit = true;
        await actions.ApplyAsync("room", 42, NarrativeFeedbackAction.Approve, true, TestContext.Current.CancellationToken);
        Assert.Equal(2, handler.Writes.Count); Assert.Equal(handler.Writes[0], handler.Writes[1]);
        Assert.Equal(HttpMethod.Get, handler.Verbs[^3]); Assert.Equal(HttpMethod.Post, handler.Verbs[^2]); Assert.Equal(HttpMethod.Get, handler.Verbs[^1]);
    }
    [Fact]
    public async Task Reaction_switches_get_new_keys_and_revoke_works_with_new_feedback_disabled()
    {
        using var handler = new Handler(); var actions = Actions(handler); var token = TestContext.Current.CancellationToken;
        await actions.ApplyAsync("room", 42, NarrativeFeedbackAction.Approve, true, token);
        await actions.ApplyAsync("room", 42, NarrativeFeedbackAction.Reject, true, token);
        await actions.ApplyAsync("room", 42, NarrativeFeedbackAction.Approve, true, token);
        Assert.Equal(3, handler.Writes.Select(x => x.IdempotencyKey).Distinct().Count());
        Assert.Equal(new long?[] { 0, 1, 2 }, handler.Writes.Select(x => x.ExpectedRevision));
        var result = await actions.ApplyAsync("room", 42, NarrativeFeedbackAction.Revoke, false, token);
        Assert.Equal("revoked", result.State!.State); Assert.Equal(3, handler.Revokes[0].ExpectedRevision);
        await actions.ApplyAsync("room", 42, NarrativeFeedbackAction.Approve, false, token);
        Assert.Equal(3, handler.Writes.Count);
    }
    [Fact]
    public async Task A_mismatched_message_id_or_unknown_feedback_state_fails_closed()
    {
        using var handler = new Handler { State = new(999, true, "", "none", 0, 1) }; var actions = Actions(handler);
        Assert.NotNull((await actions.ApplyAsync("room", 42, NarrativeFeedbackAction.Approve, true, TestContext.Current.CancellationToken)).Error);
        handler.State = handler.State with { MessageId = 42, State = "future_state" };
        await actions.ApplyAsync("room", 42, NarrativeFeedbackAction.Approve, true, TestContext.Current.CancellationToken);
        Assert.Empty(handler.Writes);
    }
    private static NarrativeFeedbackActions Actions(Handler h) => new(new PryBackendClient(new HttpClient(h) { BaseAddress = new("http://test.invalid/") }));
    private sealed class Handler : HttpMessageHandler
    {
        public NarrativeFeedbackStateResponse State = new(42, true, "", "none", 0, 1);
        public bool LoseReceipt, Commit = true;
        public List<ExpressionFeedbackRequest> Writes = [];
        public List<RevokeNarrativeFeedbackRequest> Revokes = [];
        public List<HttpMethod> Verbs = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Verbs.Add(request.Method);
            if (request.Method == HttpMethod.Get) return Ok(State);
            if (request.Method == HttpMethod.Delete)
            {
                Revokes.Add((await request.Content!.ReadFromJsonAsync<RevokeNarrativeFeedbackRequest>(token))!);
                State = State with { State = "revoked", Revision = State.Revision + 1 };
                return Ok(new NarrativeMutationResponse("revoked", "", State.Revision, "id"));
            }
            var body = (await request.Content!.ReadFromJsonAsync<ExpressionFeedbackRequest>(token))!; Writes.Add(body);
            if (Commit) State = State with { State = body.Approved ? "approved" : "rejected", Revision = State.Revision + 1 };
            if (LoseReceipt) { LoseReceipt = false; throw new HttpRequestException("synthetic lost receipt"); }
            return Ok(new ExpressionFeedbackResponse(42, "applied"));
        }
        private static HttpResponseMessage Ok<T>(T body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
}
