using System.Net;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Media;
using Pry.App.Services;
using Pry.Client;
using Pry.Contracts;
using Pry.Core.Models;
using SkiaSharp;
using Xunit;

namespace Pry.App.Tests;

public sealed class UiRefactorComponentsTests
{
    private static readonly byte[] TinyPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");

    [Fact]
    public async Task Bounded_cache_deduplicates_inflight_requests_caches_results_and_supports_invalidation()
    {
        var token = TestContext.Current.CancellationToken;
        var gate = new TaskCompletionSource();
        var calls = 0;
        using var handler = new StubMediaHandler(async (path, ct) =>
        {
            Interlocked.Increment(ref calls);
            if (path.EndsWith("/slow.png", StringComparison.Ordinal)) await gate.Task.WaitAsync(ct);
            if (path.EndsWith("/missing.png", StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.NotFound);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(TinyPng) };
            response.Content.Headers.ContentType = new("image/png");
            return response;
        });
        var api = new PryBackendClient(new HttpClient(handler) { BaseAddress = new Uri("http://test.invalid/") });
        var cache = new BoundedAsyncCache<byte[]>(async (url, ct) => (await api.DownloadAsync(url, ct)).Bytes, capacity: 16);

        var t1 = cache.GetAsync("/api/v1/media/slow.png", token);
        var t2 = cache.GetAsync("/api/v1/media/slow.png", token);
        gate.SetResult();
        var b1 = await t1;
        var b2 = await t2;

        Assert.NotNull(b1);
        Assert.Same(b1, b2);
        Assert.Equal(1, calls);
        Assert.True(cache.TryGet("/api/v1/media/slow.png", out var cached));
        Assert.Same(b1, cached);

        cache.Invalidate("/api/v1/media/slow.png");
        Assert.False(cache.TryGet("/api/v1/media/slow.png", out _));
        var b3 = await cache.GetAsync("/api/v1/media/slow.png", token);
        Assert.NotNull(b3);
        Assert.Equal(2, calls);

        var missing = await cache.GetAsync("/api/v1/media/missing.png", token);
        Assert.Null(missing);
    }

    [Fact]
    public async Task Bounded_cache_enforces_bounded_capacity()
    {
        var token = TestContext.Current.CancellationToken;
        var cache = new BoundedAsyncCache<byte[]>((_, _) => Task.FromResult<byte[]?>(TinyPng), capacity: 16);

        for (var i = 0; i < 24; i++)
            Assert.NotNull(await cache.GetAsync($"/api/v1/media/img-{i}.png", token));

        Assert.True(cache.Count <= 16);
    }

    [Fact]
    public void Motion_time_formatters_produce_qq_style_relative_labels()
    {
        var now = new DateTimeOffset(2026, 11, 28, 18, 30, 0, TimeSpan.FromHours(8));
        var today = new DateTimeOffset(2026, 11, 28, 9, 15, 0, TimeSpan.FromHours(8));
        var yesterday = new DateTimeOffset(2026, 11, 27, 21, 5, 0, TimeSpan.FromHours(8));
        var sameYear = new DateTimeOffset(2026, 5, 3, 14, 0, 0, TimeSpan.FromHours(8));
        var lastYear = new DateTimeOffset(2025, 12, 31, 23, 59, 0, TimeSpan.FromHours(8));

        Assert.Equal("09:15", UiMotion.FormatConversationTime(today, now));
        Assert.Equal("昨天", UiMotion.FormatConversationTime(yesterday, now));
        Assert.Equal("05/03", UiMotion.FormatConversationTime(sameYear, now));
        Assert.Equal("25/12/31", UiMotion.FormatConversationTime(lastYear, now));

        Assert.Equal("09:15", UiMotion.FormatTimelineDivider(today, now));
        Assert.Equal("昨天 21:05", UiMotion.FormatTimelineDivider(yesterday, now));
        Assert.Equal("5月3日 14:00", UiMotion.FormatTimelineDivider(sameYear, now));
        Assert.Equal("2025年12月31日 23:59", UiMotion.FormatTimelineDivider(lastYear, now));

        // Cross-timezone determinism: independent of host OS timezone (e.g. UTC+0 GitHub Actions vs UTC+8 local)
        var utcInstant = new DateTimeOffset(2026, 11, 28, 1, 15, 0, TimeSpan.Zero);
        var utcNow = new DateTimeOffset(2026, 11, 28, 10, 30, 0, TimeSpan.Zero);
        var estNow = new DateTimeOffset(2026, 11, 28, 5, 30, 0, TimeSpan.FromHours(-5));
        Assert.Equal("09:15", UiMotion.FormatConversationTime(utcInstant, now));
        Assert.Equal("01:15", UiMotion.FormatConversationTime(utcInstant, utcNow));
        Assert.Equal("昨天", UiMotion.FormatConversationTime(utcInstant, estNow));
        Assert.Equal("昨天 20:15", UiMotion.FormatTimelineDivider(utcInstant, estNow));
    }

    [Fact]
    public void Typing_dots_creates_three_animated_dots_and_supports_idle_toggle()
    {
        var control = Assert.IsType<StackPanel>(UiMotion.CreateTypingDots());
        Assert.Equal(3, control.Children.Count);
        UiMotion.SetTypingDotsActive(control, true);
        UiMotion.SetTypingDotsActive(control, false);
    }

    [Fact]
    public void Preblurred_wallpaper_renderer_downscales_and_blurs_off_ui_thread()
    {
        using var srcBmp = new SKBitmap(320, 180, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(srcBmp))
        {
            canvas.Clear(SKColors.CornflowerBlue);
            using var paint = new SKPaint { Color = SKColors.Gold };
            canvas.DrawRect(40, 30, 120, 80, paint);
        }
        using var img = SKImage.FromBitmap(srcBmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 95);
        var bytes = data.ToArray();

        var sharpBytes = UiBitmapCache.RenderPreBlurredWallpaperPng(bytes, blurRadiusPx: 0, maxEdgePx: 160);
        Assert.NotNull(sharpBytes);
        using var sharp = SKBitmap.Decode(sharpBytes);
        Assert.NotNull(sharp);
        Assert.Equal(160, sharp.Width);
        Assert.Equal(90, sharp.Height);

        var blurredBytes = UiBitmapCache.RenderPreBlurredWallpaperPng(bytes, blurRadiusPx: 12, maxEdgePx: 160);
        Assert.NotNull(blurredBytes);
        using var blurred = SKBitmap.Decode(blurredBytes);
        Assert.NotNull(blurred);
        Assert.Equal(160, blurred.Width);
        Assert.Equal(90, blurred.Height);
        // Verify blur actually softened the transition right outside the gold box edge (x=18, y=35 in 160x90)
        Assert.NotEqual(sharp.GetPixel(18, 35), blurred.GetPixel(18, 35));
    }

    [Theory]
    [InlineData("light", "#2F7BF6")]
    [InlineData("dark", "#5B8CFF")]
    [InlineData("light", "#FACC15")]
    [InlineData("dark", "#FACC15")]
    [InlineData("light", "#B148C6")]
    [InlineData("dark", "#16A36A")]
    public void Visual_theme_keeps_user_bubble_text_readable_across_light_dark_and_custom_accents(string mode, string accent)
    {
        PryVisualTheme.Apply(new ThemePreferences { ThemeMode = mode, AccentColor = accent });
        var bubble = PryVisualTheme.Get("UserBubble").Color;
        var text = PryVisualTheme.Get("UserBubbleText").Color;
        var ratio = ContrastRatio(bubble, text);
        Assert.True(ratio >= 4.5, $"{mode}/{accent}: contrast {ratio:F2} < 4.5");
        Assert.NotEqual(default, PryVisualTheme.Get("Rail").Color);
        Assert.NotEqual(default, PryVisualTheme.Get("Sidebar").Color);
        Assert.NotEqual(default, PryVisualTheme.Get("UnreadBadge").Color);
        Assert.NotEqual(default, PryVisualTheme.Get("Online").Color);
    }

    [Fact]
    public void Every_vector_icon_geometry_in_PryIcons_parses_cleanly()
    {
        var type = typeof(PryMessengerWindow).Assembly.GetType("Pry.App.Services.PryIcons")!;
        var fields = type.GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.FieldType == typeof(string) && f.IsLiteral)
            .ToArray();
        Assert.True(fields.Length >= 15);
        foreach (var field in fields)
        {
            var data = (string)field.GetRawConstantValue()!;
            using var path = SKPath.ParseSvgPathData(data);
            Assert.NotNull(path);
            Assert.False(path.Bounds.IsEmpty, $"Icon {field.Name} produced empty bounds.");
        }
    }

    [Fact]
    public void Settings_save_service_preserves_composer_style_and_status_hint_preferences()
    {
        var candidate = new UserPreferences
        {
            ActiveModelId = "text-model",
            Theme = new ThemePreferences
            {
                ChatComposerStyle = ChatComposerStyles.Capsule,
                ShowComposerStatusHint = true
            }
        };
        var request = SettingsSaveService.CreatePreferencesRequest(candidate, "room-1");
        Assert.NotNull(request.Theme);
        Assert.Equal(ChatComposerStyles.Capsule, request.Theme.ChatComposerStyle);
        Assert.True(request.Theme.ShowComposerStatusHint);

        var response = new ClientPreferencesResponse(null, "room-1", "text-model", null, null,
            new UserProfilePreferences(), new DesktopPetPreferences(), new ShortcutSettings(), null,
            request.Theme, null, null);
        var projected = SettingsSaveService.ApplyServerProjection(new UserPreferences(), response);
        Assert.Equal(ChatComposerStyles.Capsule, projected.Theme.ChatComposerStyle);
        Assert.True(projected.Theme.ShowComposerStatusHint);
    }

    [Fact]
    public void Message_bubble_more_button_uses_dedicated_flyout_never_shared_context_menu()
    {
        var root = FindRepoRoot();
        var cs = File.ReadAllText(Path.Combine(root, "src", "Pry.App", "PryMessengerWindow.axaml.cs"));
        var axaml = File.ReadAllText(Path.Combine(root, "src", "Pry.App", "PryMessengerWindow.axaml"));

        Assert.DoesNotContain("menu.Open(moreBtn)", cs, StringComparison.Ordinal);
        Assert.Contains("CreateMessageMenuFlyout(", cs, StringComparison.Ordinal);
        Assert.Contains("CreateMessageContextMenu(", cs, StringComparison.Ordinal);
        Assert.DoesNotContain("QuickInteractHeaderButton", axaml, StringComparison.Ordinal);
        Assert.Contains("ComposerDesktopPetButton", axaml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Bundled_pry_preset_resource_contains_merged_dual_prompts_and_default_avatar_file()
    {
        var root = FindRepoRoot();
        var cardPath = Path.Combine(root, "src", "Pry.Resources", "character.json");
        var avatarPath = Path.Combine(root, "src", "Pry.Resources", "Avatars", "pry-default.jpg");

        Assert.True(File.Exists(cardPath));
        Assert.True(File.Exists(avatarPath));
        var card = await Pry.Core.Configuration.JsonConfiguration.LoadAsync<CharacterDefinition>(
            cardPath, TestContext.Current.CancellationToken);
        Pry.Core.Configuration.JsonConfiguration.Validate(card);

        Assert.Equal("author-character", card.Id);
        Assert.Equal("普莱", card.Name);
        Assert.Equal("普莱", card.CardName);
        Assert.Equal(CharacterPromptMode.Structured, card.PromptMode);
        Assert.Contains("魔界公主普莱", card.Identity);
        Assert.Contains("永远不要主动询问用户是否需要帮助", card.LegacySystemPrompt);
        Assert.Equal(7, card.LegacyPresetDialogues.Count);
        Assert.Equal("Avatars/pry-default.jpg", card.AvatarPath);
    }

    [Fact]
    public void Only_chat_message_bubble_avatar_supports_double_click_poke_while_header_opens_menu_directly()
    {
        var root = FindRepoRoot();
        var axaml = File.ReadAllText(Path.Combine(root, "src", "Pry.App", "PryMessengerWindow.axaml"));
        var companion = File.ReadAllText(Path.Combine(root, "src", "Pry.App", "PryMessengerWindow.Companion.cs"));
        var main = File.ReadAllText(Path.Combine(root, "src", "Pry.App", "PryMessengerWindow.axaml.cs"));

        // Header / Hero / Drawer avatars must never advertise double-click poke
        Assert.DoesNotContain("双击戳一戳", axaml, StringComparison.Ordinal);
        // Header Interaction_Click and AvatarInteraction_Click open interaction menu directly without double-tap poke
        Assert.Contains("OpenInteractionAsync(InteractionButton)", companion, StringComparison.Ordinal);
        Assert.Contains("HandleMessageBubbleAvatarInteractionAsync(", companion, StringComparison.Ordinal);
        Assert.Contains("HandleMessageBubbleAvatarInteractionAsync(charAvatar", main, StringComparison.Ordinal);
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Pry.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Repository root not found.");
    }

    private static double ContrastRatio(Color a, Color b)
    {
        static double Lum(Color c)
        {
            static double Lin(byte v) => v / 255d <= .04045 ? v / 255d / 12.92 : Math.Pow((v / 255d + .055) / 1.055, 2.4);
            return .2126 * Lin(c.R) + .7152 * Lin(c.G) + .0722 * Lin(c.B);
        }
        var l1 = Lum(a);
        var l2 = Lum(b);
        return (Math.Max(l1, l2) + .05) / (Math.Min(l1, l2) + .05);
    }

    private sealed class StubMediaHandler(Func<string, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request.RequestUri!.AbsolutePath, cancellationToken);
    }
}
