using System.Net;
using System.Net.Http.Json;
using Pry.Client;
using Pry.Contracts;
using Xunit;

namespace Pry.Client.Tests;

public sealed class ApiCallControlClientTests
{
    [Fact]
    public async Task Model_routes_escape_ids_and_policy_save_preserves_the_independent_CAS_request()
    {
        using var handler = new Handler();
        var api = new PryBackendClient(new HttpClient(handler) { BaseAddress = new("http://test.invalid/") });
        var usage = await api.GetApiUsageAsync("model/id", TestContext.Current.CancellationToken);
        Assert.Equal("/api/v1/models/model%2Fid/api-usage", handler.Path);
        Assert.Equal(HttpMethod.Get, handler.Method);
        Assert.Equal(2, usage.BackgroundRemaining);
        Assert.Null(Assert.Single(usage.RecentCalls).TotalTokens);
        var request = new SaveApiCallPolicyRequest(17, true, 8);
        var saved = await api.SaveApiCallPolicyAsync("model/id", request, TestContext.Current.CancellationToken);
        Assert.Equal("/api/v1/models/model%2Fid/api-call-policy", handler.Path);
        Assert.Equal(HttpMethod.Put, handler.Method);
        Assert.Equal(request, handler.Body);
        Assert.Equal(18, saved.Revision);
    }

    [Theory]
    [InlineData("api_background_disabled", "许可")]
    [InlineData("api_background_limit", "上限")]
    [InlineData("api_call_permission_changed", "变化")]
    [InlineData("api_acceptance_limit", "测试")]
    public void Permission_errors_keep_specific_actions_even_when_retry_is_forbidden(string code, string expected)
    {
        var described = PryErrorPresenter.Describe(new PryBackendException(HttpStatusCode.Conflict, code, "raw-diagnostic", "trace-test", false));
        Assert.Contains(expected, described.Headline + described.Body);
        Assert.DoesNotContain("raw-diagnostic", described.Body);
        Assert.DoesNotContain("重新启动", described.Body);
        Assert.Contains("trace-test", described.TechnicalDetail);
        Assert.False(described.CanRetry);
    }

    [Theory]
    [InlineData("provider_auth", "API Key")]
    [InlineData("narrator_provider_failed:provider_auth", "API Key")]
    [InlineData("context_overflow", "上下文")]
    [InlineData("narrator_timeout", "用量")]
    [InlineData("narrator_invalid_output", "校验")]
    [InlineData("api_background_disabled", "许可")]
    [InlineData("api_background_limit", "剩余")]
    public void Turn_failures_are_actionable_and_never_offer_an_automatic_regeneration(string code, string expected)
    {
        var described = PryErrorPresenter.DescribeTurnFailure(code, "safe-server-diagnostic", "trace-turn", false);
        Assert.Contains(expected, described.Headline + described.Body);
        Assert.DoesNotContain("safe-server-diagnostic", described.Body);
        Assert.Contains("safe-server-diagnostic", described.TechnicalDetail);
        Assert.Contains("trace-turn", described.TechnicalDetail);
        Assert.Contains("retryable=false", described.TechnicalDetail);
        Assert.False(described.CanRetry);
    }

    [Fact]
    public void A_provider_cancellation_is_not_relabelled_as_a_failed_generation()
    {
        var described = PryErrorPresenter.DescribeTurnFailure("provider_cancelled", null, null);
        Assert.Contains("停止", described.Body);
        Assert.DoesNotContain("失败", described.Body);
        Assert.Contains("消耗", described.Body);
    }

    private sealed class Handler : HttpMessageHandler
    {
        public string? Path;
        public HttpMethod? Method;
        public SaveApiCallPolicyRequest? Body;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Path = request.RequestUri!.AbsolutePath; Method = request.Method;
            if (request.Method == HttpMethod.Put)
            {
                Body = await request.Content!.ReadFromJsonAsync<SaveApiCallPolicyRequest>(token);
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new ApiCallPolicyResponse("model/id", 18, Body!.AllowBackgroundCalls, Body.DailyBackgroundLimit)) };
            }
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new ApiUsageResponse("model/id",
                new("model/id", 17, false, 3), DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(1),
                1, 1, 2, 0, 0, 0, 0, 1,
                [new("call", "background_followup", DateTimeOffset.UnixEpoch, null, "cancelled", "unknown", null, null, null, null, false)])) };
        }
    }
}
