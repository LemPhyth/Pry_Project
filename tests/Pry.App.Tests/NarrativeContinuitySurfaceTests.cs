using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Pry.App;
using Pry.App.Services;
using Pry.Client;
using Pry.Contracts;
using Xunit;

namespace Pry.App.Tests;

// Actual UserControls with an in-memory HTTP transport. No Window, GUI, API server or model.
public sealed class NarrativeContinuitySurfaceTests
{
    [Fact]
    public async Task Narrator_fact_browsing_reads_one_bounded_metadata_page_and_preserves_tags_and_evidence()
    {
        using var handler = new Handler(); var api = Client(handler);
        var panel = Create("PryMessengerMemoryWindow", api, Character(), true);
        Assert.Empty(handler.Paths);
        await Invoke(panel, "ReloadAsync", (object?)null);
        Assert.Single(handler.Paths); Assert.Contains("/memories/page?characterId=role&after=0&limit=40&query=", handler.Paths[0]);
        Assert.IsType<TabControl>(((UserControl)panel).Content);
        var list = Field<ListBox>(panel, "_inUse"); list.SelectedItem = list.Items[0];
        Assert.Equal("keep,tags", Field<TextBox>(panel, "_tags").Text);
        Assert.Contains("消息 #42", Field<TextBlock>(panel, "_provenance").Text);
        Assert.DoesNotContain("0.731", Field<TextBlock>(panel, "_provenance").Text);
        await Invoke(panel, "SaveAsync");
        Assert.Equal("keep,tags", Assert.Single(handler.MemorySaves).Tags);
        Assert.Equal(2, handler.Paths.Count(x => x.Contains("memories/page")));
    }

    [Fact]
    public async Task Search_typing_only_reads_a_metadata_page_and_semantic_search_requires_its_explicit_action()
    {
        using var handler = new Handler(); var panel = Create("PryMessengerMemoryWindow", Client(handler), Character(), true);
        Field<TextBox>(panel, "_search").Text = "coffee";
        // No desktop dispatcher is running here: raise the same routed TextChanged event explicitly.
        Field<TextBox>(panel, "_search").RaiseEvent(new TextChangedEventArgs(TextBox.TextChangedEvent));
        await WaitUntil(() => handler.Paths.Count == 1);
        Assert.Contains("memories/page", handler.Paths[0]); Assert.DoesNotContain(handler.Paths, x => x.StartsWith("/api/v1/memories?"));
        await Invoke(panel, "SemanticSearchAsync");
        Assert.Single(handler.Paths, x => x.StartsWith("/api/v1/memories?"));
        Assert.Equal(2, handler.Paths.Count);
        Assert.Contains("可能调用远端向量", Field<TextBlock>(panel, "_status").Text);
        await Invoke(panel, "ReloadAsync", (object?)null);
        Field<Button>(panel, "_next").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitUntil(() => handler.Paths.Count == 4);
        Assert.Contains("after=40&limit=40", handler.Paths[^1]);
    }

    [Theory]
    [InlineData(false, false, false)] [InlineData(false, false, true)]
    [InlineData(false, true, false)] [InlineData(false, true, true)]
    [InlineData(true, false, false)] [InlineData(true, false, true)]
    [InlineData(true, true, false)] [InlineData(true, true, true)]
    public async Task Life_saves_are_independent_for_all_contact_API_and_life_switch_combinations(bool contact, bool apiPermission, bool life)
    {
        using var handler = new Handler { Contact = contact, ApiPermission = apiPermission };
        var panel = Create("NarrativeLifeSettingsPanel", Client(handler), "role");
        await Invoke(panel, "LoadAsync");
        Assert.False(Field<CheckBox>(panel, "_enabled").IsChecked);
        Assert.Equal(7200, Field<NumericUpDown>(panel, "_interval").Value);
        Assert.Empty(handler.LifeSaves);
        Field<CheckBox>(panel, "_enabled").IsChecked = life;
        await Invoke(panel, "SaveAsync");
        var saved = Assert.Single(handler.LifeSaves); Assert.Equal(9, saved.ExpectedRevision); Assert.Equal(life, saved.Enabled);
        Assert.Equal(7200, saved.SceneIntervalSeconds); Assert.False(string.IsNullOrWhiteSpace(saved.IdempotencyKey));
        Assert.Equal(contact, handler.Contact); Assert.Equal(apiPermission, handler.ApiPermission);
        Assert.DoesNotContain(handler.Paths, x => x.Contains("proactive-policy") || x.Contains("api-call-policy"));
    }

    [Fact]
    public async Task Transient_life_save_failure_keeps_save_usable_and_reuses_idempotency_key()
    {
        using var handler = new Handler { LoseLifeReceipt = true }; var panel = Create("NarrativeLifeSettingsPanel", Client(handler), "role");
        await Invoke(panel, "LoadAsync"); Field<CheckBox>(panel, "_enabled").IsChecked = true;
        await Invoke(panel, "SaveAsync");
        Assert.True(Field<Button>(panel, "_save").IsEnabled);
        Assert.Contains("保存失败", Field<TextBlock>(panel, "_status").Text);
        await Invoke(panel, "SaveAsync");
        Assert.Equal(2, handler.LifeSaves.Count);
        Assert.Equal(handler.LifeSaves[0].IdempotencyKey, handler.LifeSaves[1].IdempotencyKey);
    }

    [Fact]
    public async Task Explicit_life_retry_after_reading_an_unchanged_version_reuses_the_original_key()
    {
        using var handler = new Handler { LoseLifeReceipt = true, CommitLife = false };
        var panel = Create("NarrativeLifeSettingsPanel", Client(handler), "role");
        await Invoke(panel, "LoadAsync"); Field<CheckBox>(panel, "_enabled").IsChecked = true;
        await Invoke(panel, "SaveAsync"); Assert.Single(handler.LifeSaves);
        await Invoke(panel, "LoadAsync"); Assert.Single(handler.LifeSaves);
        Field<CheckBox>(panel, "_enabled").IsChecked = true; handler.CommitLife = true;
        await Invoke(panel, "SaveAsync");
        Assert.Equal(2, handler.LifeSaves.Count); Assert.Equal(handler.LifeSaves[0], handler.LifeSaves[1]);
    }

    [Fact]
    public async Task Feedback_panel_reads_backend_eligibility_without_mutation_and_revoke_is_available_when_new_feedback_is_off()
    {
        using var handler = new FeedbackHandler(); var api = new PryBackendClient(new HttpClient(handler) { BaseAddress = new("http://test.invalid/") });
        var panel = Create("NarrativeFeedbackPanel", new NarrativeFeedbackActions(api), "room", 42L, false);
        await Invoke(panel, "LoadAsync");
        Assert.False(Field<Button>(panel, "_approve").IsEnabled); Assert.False(Field<Button>(panel, "_reject").IsEnabled);
        Assert.True(Field<Button>(panel, "_revoke").IsEnabled); Assert.Equal([HttpMethod.Get], handler.Verbs);
        handler.State = handler.State with { State = "none", Eligible = false, Reason = "message_not_delivered" };
        await Invoke(panel, "LoadAsync"); Assert.False(Field<Button>(panel, "_revoke").IsEnabled);
        Assert.Contains("未真实送达", Field<TextBlock>(panel, "_state").Text); Assert.All(handler.Verbs, x => Assert.Equal(HttpMethod.Get, x));
    }

    [Fact]
    public async Task State_conflict_keeps_the_draft_and_refresh_does_not_replace_it_or_automatically_write_again()
    {
        using var handler = new Handler { RejectState = true }; var panel = Create("NarrativeContinuityPanel", Client(handler), "role");
        await Invoke(panel, "LoadAsync"); Field<TextBox>(panel, "_draft").Text = "my correction";
        await Invoke(panel, "SaveAsync");
        Assert.Single(handler.StateSaves); Assert.Equal(4, handler.StateSaves[0].ExpectedCanonRevision); Assert.Equal(8, handler.StateSaves[0].ExpectedStateRevision);
        Assert.Equal("my correction", Field<TextBox>(panel, "_draft").Text); Assert.Contains("编辑内容保留", Field<TextBlock>(panel, "_status").Text);
        handler.Snapshot = handler.Snapshot with { StateRevision = 10, Scene = "newer scene" };
        await Invoke(panel, "LoadAsync");
        Assert.Equal("my correction", Field<TextBox>(panel, "_draft").Text); Assert.Single(handler.StateSaves);
    }

    [Fact]
    public async Task Revert_uses_the_displayed_source_version_and_relationship_has_no_edit_control()
    {
        using var handler = new Handler(); var panel = Create("NarrativeContinuityPanel", Client(handler), "role");
        await Invoke(panel, "LoadAsync");
        var overlays = Field<StackPanel>(panel, "_overlays");
        var sceneBody = (StackPanel)((Border)overlays.Children[0]).Child!;
        sceneBody.Children.OfType<Button>().Single().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitUntil(() => handler.Reverts.Count == 1);
        Assert.Equal(3, handler.Reverts[0].ExpectedSourceRevision);
        Assert.Equal(8, handler.Reverts[0].ExpectedStateRevision);
        var relationshipBody = (StackPanel)((Border)Field<StackPanel>(panel, "_overlays").Children[1]).Child!;
        Assert.Empty(relationshipBody.Children.OfType<Button>());
        Assert.Equal(3, Field<ComboBox>(panel, "_domain").ItemCount);
    }

    [Fact]
    public async Task Only_a_live_Proposal_has_explicit_agreement_confirmation_and_metadata_load_never_posts()
    {
        using var handler = new Handler(); var panel = Create("NarrativeCognitionPanel", Client(handler), "role");
        await Invoke(panel, "LoadAsync", (object?)null);
        Assert.Single(handler.Paths); Assert.Contains("limit=40", handler.Paths[0]);
        var rows = Field<StackPanel>(panel, "_items").Children.Cast<Border>().Select(x => (StackPanel)x.Child!).ToArray();
        Assert.Single(rows[0].Children.OfType<Button>(), x => Equals(x.Content, "我确认此约定"));
        Assert.DoesNotContain(rows[1].Children.OfType<Button>(), x => Equals(x.Content, "我确认此约定"));
        rows[0].Children.OfType<Button>().Single(x => Equals(x.Content, "我确认此约定")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitUntil(() => handler.CognitionSaves.Count == 1);
        Assert.Equal(7, handler.CognitionSaves[0].ExpectedRevision);
        Assert.NotEmpty(handler.CognitionSaves[0].IdempotencyKey);
        Assert.DoesNotContain(handler.Paths, x => x.Contains("expression-feedback"));
    }

    [Fact]
    public void World_only_updates_have_clear_terminal_text_and_model_intents_do_not_invent_a_user_message_id()
    {
        var status = new MessengerTurnStatus(); status.Outcome(MessengerTurnStatus.OutcomeText("Completed", "world_updated")!);
        Assert.Equal("近况已更新，未发送消息", status.Phase("Idle"));
        Assert.Equal("近况已更新，未发送消息", ApiUsageText.Outcome("world_updated"));
        var intent = new NarrativeIntentResponse("id", "room", null, "topic", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(1), "pending", "", null) { SourceKind = "narrative_commit", SourceCommitId = "commit" };
        Assert.Contains("角色近况", NarrativeFollowupText.Source(intent)); Assert.DoesNotContain("#0", NarrativeFollowupText.Source(intent));
        Assert.Contains("到期意图", ApiUsageText.Purpose("background_intent")); Assert.Contains("独立生活", ApiUsageText.Purpose("background_scene"));
    }

    private static object Create(string name, params object[] arguments) => Activator.CreateInstance(typeof(PryMessengerWindow).Assembly.GetType("Pry.App." + name)!, arguments)!;
    private static T Field<T>(object panel, string name) => (T)panel.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(panel)!;
    private static async Task Invoke(object panel, string method, params object?[] args) => await (Task)panel.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(panel, args)!;
    private static PryBackendClient Client(Handler h) => new(new HttpClient(h) { BaseAddress = new("http://test.invalid/") });
    private static CharacterSummaryResponse Character() => new("role", "Role", "Card", null, true);
    private static async Task WaitUntil(Func<bool> condition)
    { for (var i = 0; i < 100 && !condition(); i++) await Task.Delay(10, TestContext.Current.CancellationToken); Assert.True(condition()); }
    private sealed class Handler : HttpMessageHandler
    {
        public bool Contact, ApiPermission, LoseLifeReceipt, RejectState, CommitLife = true;
        public List<string> Paths = [];
        public List<UpdateMemoryRequest> MemorySaves = [];
        public List<SaveNarrativeLifePolicyRequest> LifeSaves = [];
        public List<EditNarrativeStateRequest> StateSaves = [];
        public List<RevertNarrativeStateRequest> Reverts = [];
        public List<MutateNarrativeCognitionRequest> CognitionSaves = [];
        private static readonly NarrativeSourceResponse Source = new("narrative_commit", "commit", "room", null, 3, true);
        public NarrativeContinuityResponse Snapshot = new("role", "instance", 4, 8, "scene", "mood", "motive",
            [new("overlay", "scene", "new scene", "active", 7, 8, Source, true), new("relation", "relationship", "彼此更熟悉", "active", 1, 8, Source, true)], [], [], new(9, false, 7200), new("disabled", "life_disabled", null, null, 0));
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.PathAndQuery; Paths.Add(path);
            if (path.EndsWith("narrative-continuity")) return Ok(Snapshot);
            if (path.Contains("/narrative-cognitions?")) return Ok(new NarrativeCognitionPageResponse([
                new("proposal", "Proposal", "NarrativeProse", "想约好某件事", "active", 7, .731, Source),
                new("fiction", "CharacterFiction", "NarrativeProse", "虚构近况", "active", 8, .731, Source)], null));
            if (path.Contains("/narrative-cognitions/")) { CognitionSaves.Add((await request.Content!.ReadFromJsonAsync<MutateNarrativeCognitionRequest>(token))!); return Ok(new NarrativeMutationResponse("confirmed", "", 8, "proposal")); }
            if (path.Contains("memories/page")) return Ok(new MemoryDetailsPageResponse([
                new(1, "role", "fact", "synthetic fact", "active", .5, .731, "UserMessageEvidence", 2, "topic", [new(42, "room", "synthetic excerpt")]) { Tags = "keep,tags" },
                new(2, "role", "fact", "orphan", "orphaned", .5, .731, "UserMessageEvidence", 3, "topic2", [])], 40));
            if (path.StartsWith("/api/v1/memories?")) return Ok(Array.Empty<MemoryRecord>());
            if (path.StartsWith("/api/v1/memories/")) { MemorySaves.Add((await request.Content!.ReadFromJsonAsync<UpdateMemoryRequest>(token))!); return Ok(new MemoryRecord(1, "role", "fact", "synthetic fact", "keep,tags", .5, null, DateTimeOffset.UnixEpoch)); }
            if (path.EndsWith("narrative-life-policy"))
            {
                var save = (await request.Content!.ReadFromJsonAsync<SaveNarrativeLifePolicyRequest>(token))!; LifeSaves.Add(save);
                if (CommitLife) Snapshot = Snapshot with { LifePolicy = new(10, save.Enabled, save.SceneIntervalSeconds) };
                if (LoseLifeReceipt) { LoseLifeReceipt = false; throw new HttpRequestException("synthetic lost receipt"); }
                return Ok(Snapshot.LifePolicy);
            }
            if (path.EndsWith("/revert")) { Reverts.Add((await request.Content!.ReadFromJsonAsync<RevertNarrativeStateRequest>(token))!); return Ok(new NarrativeMutationResponse("reverted", "", 9, "overlay")); }
            if (path.EndsWith("narrative-state"))
            {
                StateSaves.Add((await request.Content!.ReadFromJsonAsync<EditNarrativeStateRequest>(token))!);
                if (RejectState) return new(HttpStatusCode.Conflict) { Content = JsonContent.Create(new ApiProblemResponse(null, null, 409, "synthetic", "narrative_revision_conflict", null)) };
                return Ok(new NarrativeMutationResponse("applied", "", 9, "state"));
            }
            throw new InvalidOperationException("Unexpected request: " + path);
        }
        private static HttpResponseMessage Ok<T>(T body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
    private sealed class FeedbackHandler : HttpMessageHandler
    {
        public NarrativeFeedbackStateResponse State = new(42, true, "", "approved", 3, 1);
        public List<HttpMethod> Verbs = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        { Verbs.Add(request.Method); return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(State) }); }
    }
}
