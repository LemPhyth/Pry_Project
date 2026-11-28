using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using Avalonia.Controls;
using Pry.App;
using Pry.Client;
using Pry.Contracts;
using Xunit;

namespace Pry.App.Tests;

// Real UserControl and Client with a synthetic in-memory HTTP transport. No Window or model.
public sealed class ApiCallSettingsPanelTests
{
    [Fact]
    public async Task Reading_does_not_grant_permission_and_saving_never_changes_the_contact_policy()
    {
        using var handler = new Handler(); var panel = Create(handler);
        await Invoke(panel, "LoadAsync");
        Assert.False(Field<CheckBox>(panel, "_allow").IsChecked);
        Assert.Empty(handler.Saves);
        Field<CheckBox>(panel, "_allow").IsChecked = true;
        Field<NumericUpDown>(panel, "_limit").Value = 7;
        await Invoke(panel, "SaveAsync");
        Assert.Equal(new SaveApiCallPolicyRequest(9, true, 7), Assert.Single(handler.Saves));
        Assert.True(handler.Policy.AllowBackgroundCalls);
        Assert.All(handler.Paths, p => Assert.DoesNotContain("proactive-policy", p));
        Assert.Contains("主动联系策略未被修改", Field<TextBlock>(panel, "_status").Text);
        Assert.Contains("openai-compatible", Field<TextBlock>(panel, "_model").Text);
        Assert.Contains("单次输出上限 512", Field<TextBlock>(panel, "_model").Text);
    }

    [Fact]
    public async Task An_unknown_save_receipt_is_not_retried_until_the_user_has_reloaded_actual_policy()
    {
        using var handler = new Handler { LoseReceipt = true }; var panel = Create(handler);
        await Invoke(panel, "LoadAsync");
        Field<CheckBox>(panel, "_allow").IsChecked = true;
        await Invoke(panel, "SaveAsync");
        Assert.Contains("未确认", Field<TextBlock>(panel, "_status").Text);
        Assert.False(Field<Button>(panel, "_save").IsEnabled);
        await Invoke(panel, "SaveAsync");
        Assert.Single(handler.Saves);
        await Invoke(panel, "LoadAsync");
        Assert.True(Field<CheckBox>(panel, "_allow").IsChecked);
        Assert.True(Field<Button>(panel, "_save").IsEnabled);
        Assert.Single(handler.Saves);
    }

    [Fact]
    public async Task A_confirmed_save_with_failed_refresh_remains_distinct_from_an_unknown_save()
    {
        using var handler = new Handler { FailRefreshAfterSave = true }; var panel = Create(handler);
        await Invoke(panel, "LoadAsync");
        await Invoke(panel, "SaveAsync");
        Assert.Contains("许可已保存", Field<TextBlock>(panel, "_status").Text);
        Assert.Contains("刷新失败", Field<TextBlock>(panel, "_status").Text);
        Assert.Contains("尚未确认", Field<TextBlock>(panel, "_summary").Text);
        Assert.False(Field<Button>(panel, "_save").IsEnabled);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("wrong-model")]
    [InlineData("empty-object")]
    public async Task Unsupported_or_incomplete_usage_does_not_claim_zero_consumption_or_enable_save(string failure)
    {
        using var handler = new Handler { UsageFailure = failure }; var panel = Create(handler);
        await Invoke(panel, "LoadAsync");
        Assert.Contains("不能按零消耗", Field<TextBlock>(panel, "_status").Text);
        Assert.False(Field<Button>(panel, "_save").IsEnabled);
        Assert.True(Field<Border>(panel, "_error").IsVisible);
        Assert.DoesNotContain("总计 0", Field<TextBlock>(panel, "_summary").Text);
        Assert.Empty(handler.Saves);
    }

    [Fact]
    public async Task Local_models_do_not_read_or_write_an_API_policy()
    {
        using var handler = new Handler { Local = true }; var panel = Create(handler);
        await Invoke(panel, "LoadAsync"); await Invoke(panel, "SaveAsync");
        Assert.Contains("本地推理", Field<TextBlock>(panel, "_status").Text);
        Assert.Equal(["/api/v1/models"], handler.Paths);
        Assert.False(Field<CheckBox>(panel, "_allow").IsEnabled);
    }

    [Fact]
    public async Task Recent_records_are_bounded_and_may_have_dates_outside_the_current_day()
    {
        using var handler = new Handler { RecentCount = 22 }; var panel = Create(handler);
        await Invoke(panel, "LoadAsync");
        Assert.Equal(20, Field<StackPanel>(panel, "_recent").Children.Count);
        Assert.Contains("1970-", ((TextBlock)Field<StackPanel>(panel, "_recent").Children[0]).Text);
    }

    [Fact]
    public async Task A_separate_remote_embedding_model_has_its_own_policy_without_switching_active_models()
    {
        using var handler = new Handler { WithEmbedding = true }; var panel = Create(handler);
        await Invoke(panel, "LoadAsync");
        await Invoke(panel, "SelectModelAsync", "embed-api");
        Assert.Contains("embed-model", Field<TextBlock>(panel, "_model").Text);
        Field<CheckBox>(panel, "_allow").IsChecked = true;
        await Invoke(panel, "SaveAsync");
        Assert.False(handler.Policy.AllowBackgroundCalls);
        Assert.True(handler.EmbeddingPolicy.AllowBackgroundCalls);
        Assert.Contains("/api/v1/models/embed-api/api-call-policy", handler.Paths);
        Assert.DoesNotContain("/api/v1/models/selection", handler.Paths);
        Assert.DoesNotContain(handler.Paths, p => p.Contains("proactive-policy", StringComparison.Ordinal));
    }

    private static object Create(Handler handler) => Activator.CreateInstance(typeof(PryMessengerWindow).Assembly.GetType("Pry.App.ApiCallSettingsPanel")!,
        new PryBackendClient(new HttpClient(handler) { BaseAddress = new("http://test.invalid/") }))!;
    private static Task Invoke(object panel, string method, params object[] arguments) => (Task)panel.GetType().GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(panel, arguments)!;
    private static T Field<T>(object panel, string name) => (T)panel.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(panel)!;

    private sealed class Handler : HttpMessageHandler
    {
        public ApiCallPolicyResponse Policy = new("api-model", 9, false, 3);
        public ApiCallPolicyResponse EmbeddingPolicy = new("embed-api", 20, false, 3);
        public List<SaveApiCallPolicyRequest> Saves = [];
        public List<string> Paths = [];
        public bool LoseReceipt, FailRefreshAfterSave, Local, WithEmbedding;
        public string? UsageFailure;
        public int RecentCount = 1;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath; Paths.Add(path);
            if (path == "/api/v1/models")
            {
                List<ModelProfileResponse> models = [new("api-model", "Synthetic API", Local ? "local-llama" : "openai-compatible",
                    "synthetic-model", new(), 4096, 512, .2, 0, "cpu", false, true, false, true)];
                if (WithEmbedding) models.Add(new ModelProfileResponse("embed-api", "Synthetic Embedding", "openai-compatible", "embed-model",
                    new(Text: false, Embeddings: true), 4096, 512, .2, 0, "cpu", false, false, false, true) { SelectedForEmbedding = true });
                return Ok(models);
            }
            var policy = path.Contains("/embed-api/", StringComparison.Ordinal) ? EmbeddingPolicy : Policy;
            if (request.Method == HttpMethod.Put)
            {
                var body = (await request.Content!.ReadFromJsonAsync<SaveApiCallPolicyRequest>(token))!;
                Saves.Add(body);
                Assert.Equal($"/api/v1/models/{policy.ModelId}/api-call-policy", path);
                policy = policy with { Revision = policy.Revision + 1, AllowBackgroundCalls = body.AllowBackgroundCalls, DailyBackgroundLimit = body.DailyBackgroundLimit };
                if (policy.ModelId == "embed-api") EmbeddingPolicy = policy; else Policy = policy;
                if (LoseReceipt) { LoseReceipt = false; throw new HttpRequestException("synthetic lost receipt"); }
                return Ok(policy);
            }
            if (UsageFailure == "missing" || FailRefreshAfterSave && Saves.Count > 0)
                return new(HttpStatusCode.NotFound) { Content = JsonContent.Create(new ApiProblemResponse(null, null, 404, "synthetic diagnostic", "resource_not_found", "trace", false)) };
            if (UsageFailure == "empty-object") return Ok(new { });
            return Ok(new ApiUsageResponse(UsageFailure == "wrong-model" ? "wrong" : policy.ModelId, policy,
                DateTimeOffset.UtcNow.Date, DateTimeOffset.UtcNow.Date.AddDays(1), 1, 1,
                policy.DailyBackgroundLimit - 1, 0, 0, 0, 0, 1,
                Enumerable.Range(0, RecentCount).Select(i => new ApiCallResponse(i.ToString(), "background_embedding", DateTimeOffset.UnixEpoch,
                    null, "cancelled", "unknown", null, null, null, null, false)).ToArray()));
        }
        private static HttpResponseMessage Ok<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
