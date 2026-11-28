using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Pry.App.Services;
using Pry.Client;
using Pry.Contracts;
using Xunit;

namespace Pry.App.Tests;

public sealed class NarrativeFollowupActionsTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    [Theory]
    [InlineData("legacy", true, "room", FollowupScheduleDisposition.NarratorRequired)]
    [InlineData("legacy-scene", true, "room", FollowupScheduleDisposition.NarratorRequired)]
    [InlineData("narrator", false, "room", FollowupScheduleDisposition.ContactDisabled)]
    [InlineData("narrator", true, "other", FollowupScheduleDisposition.WrongConversation)]
    public async Task Existing_mode_and_contact_policy_are_required_without_enabling_or_retargeting_anything(
        string engine, bool enabled, string policyRoom, FollowupScheduleDisposition expected)
    {
        using var transport = new Handler { Enabled = enabled, PolicyRoom = policyRoom };
        var actions = Actions(transport, new Clock());
        Assert.Equal(expected, (await actions.ScheduleAsync(engine, "room", "character", 12, 1, Token)).Disposition);
        Assert.Empty(transport.Posts);
        Assert.All(transport.Methods, method => Assert.Equal(HttpMethod.Get, method));
        if (engine != "narrator") Assert.Empty(transport.Methods);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    public async Task A_schedule_uses_the_real_source_id_and_a_bounded_evaluation_window(int minutes)
    {
        using var transport = new Handler();
        var clock = new Clock();
        var result = await Actions(transport, clock).ScheduleAsync("narrator", "room", "character", 123, minutes, Token);
        Assert.Equal(FollowupScheduleDisposition.Scheduled, result.Disposition);
        var request = Assert.Single(transport.Posts);
        Assert.Equal(123, request.SourceMessageId);
        Assert.Equal(clock.GetUtcNow().AddMinutes(minutes), request.DueAtUtc);
        Assert.Equal(request.DueAtUtc.AddHours(24), request.ExpiresAtUtc);
        Assert.True(Guid.TryParseExact(request.IdempotencyKey, "N", out _));
        Assert.DoesNotContain(transport.Methods, method => method == HttpMethod.Put);
    }

    [Fact]
    public async Task An_unknown_receipt_is_not_automatically_retried_and_manual_retry_preserves_key_and_times()
    {
        using var transport = new Handler { FailFirstPost = true };
        var clock = new Clock(); var actions = Actions(transport, clock);
        await Assert.ThrowsAsync<HttpRequestException>(() => actions.ScheduleAsync("narrator", "room", "character", 123, 1, Token));
        Assert.Single(transport.Posts);
        var first = transport.Posts[0];
        clock.Advance(TimeSpan.FromMinutes(2));
        transport.ResultState = "cancelled"; // the original intent can finish before a lost receipt is recovered
        var result = await actions.ScheduleAsync("narrator", "room", "character", 123, 1, Token);
        Assert.Equal(FollowupScheduleDisposition.Scheduled, result.Disposition);
        Assert.Equal(first, transport.Posts[1]);
        Assert.Contains("已取消", NarrativeFollowupText.Confirmation(result.Intent!));
        Assert.DoesNotContain("起评估", NarrativeFollowupText.Confirmation(result.Intent!));
    }

    [Fact]
    public async Task Repeated_click_while_policy_or_receipt_is_pending_cannot_create_an_extra_schedule()
    {
        using var transport = new Handler { HoldPolicy = true };
        var actions = Actions(transport, new Clock());
        var first = actions.ScheduleAsync("narrator", "room", "character", 123, 1, Token);
        Assert.Equal(FollowupScheduleDisposition.AlreadySubmitting,
            (await actions.ScheduleAsync("narrator", "room", "character", 123, 1, Token)).Disposition);
        transport.ReleasePolicy();
        Assert.Equal(FollowupScheduleDisposition.Scheduled, (await first).Disposition);
        Assert.Single(transport.Posts);
    }

    [Fact]
    public async Task A_mismatched_room_receipt_is_not_reported_as_registration_success()
    {
        using var transport = new Handler { WrongRoomReceipt = true };
        await Assert.ThrowsAsync<InvalidDataException>(() => Actions(transport, new Clock())
            .ScheduleAsync("narrator", "room", "character", 123, 1, Token));
    }

    [Theory]
    [InlineData("pending", true)]
    [InlineData("evaluating", true)]
    [InlineData("prepared", true)]
    [InlineData("sent", false)]
    [InlineData("silent", false)]
    [InlineData("cancelled", false)]
    public void Pending_list_includes_inflight_evaluations_and_does_not_claim_silence_was_sent(string state, bool pending)
    {
        var intent = new NarrativeIntentResponse("intent", "room", 12, "合成话题", DateTimeOffset.UnixEpoch,
            DateTimeOffset.UnixEpoch.AddHours(24), state, "", null);
        Assert.Equal(pending, NarrativeFollowupText.IsPending(intent));
        if (state == "silent") Assert.DoesNotContain("已发送", NarrativeFollowupText.State(intent));
    }

    private static NarrativeFollowupActions Actions(Handler handler, Clock clock) =>
        new(new PryBackendClient(new HttpClient(handler) { BaseAddress = new("http://test.invalid/") }), clock);
    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 11, 11, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan duration) => _now += duration;
    }
    private sealed class Handler : HttpMessageHandler
    {
        public bool Enabled = true, FailFirstPost, HoldPolicy, WrongRoomReceipt;
        public string PolicyRoom = "room";
        public string ResultState = "pending";
        public List<HttpMethod> Methods { get; } = [];
        public List<ScheduleNarrativeIntentRequest> Posts { get; } = [];
        private readonly TaskCompletionSource<HttpResponseMessage> _policy = new();
        private ProactivePolicyResponse Policy => new("character", 1, PolicyRoom, Enabled, 60, 60, 3, "Asia/Shanghai", 0, 0, false, true);
        public void ReleasePolicy() => _policy.SetResult(Json(Policy));
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Methods.Add(request.Method);
            if (request.Method == HttpMethod.Get) return HoldPolicy ? await _policy.Task : Json(Policy);
            var body = (await request.Content!.ReadFromJsonAsync<ScheduleNarrativeIntentRequest>(token))!;
            Posts.Add(body);
            if (FailFirstPost && Posts.Count == 1) throw new HttpRequestException("unknown receipt");
            return Json(new NarrativeIntentResponse("intent", WrongRoomReceipt ? "other" : "room", body.SourceMessageId,
                "合成话题", body.DueAtUtc, body.ExpiresAtUtc, ResultState, "", null));
        }
        private static HttpResponseMessage Json<T>(T body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
}
