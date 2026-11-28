using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Pry.Api;
using Pry.Api.Services;
using Pry.Contracts;
using Pry.Core.Configuration;
using Pry.Core.Models;
using Xunit;

namespace Pry.Api.Tests;

public sealed class BackendVisionSelectionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Saved_selection_controls_text_and_image_routes_and_null_survives_restart(bool separateVision)
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), $"pry-vision-choice-{Guid.NewGuid():N}");
        var modelsCalled = new List<string>();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var provider = builder.Build();
        provider.MapPost("/v1/chat/completions", async (HttpContext context) =>
        {
            using var payload = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
            var model = payload.RootElement.GetProperty("model").GetString()!;
            modelsCalled.Add(model);
            if (model == "vision")
                Assert.Contains("image_url", payload.RootElement.GetProperty("messages").GetRawText());
            context.Response.ContentType = "text/event-stream";
            var chunk = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = model == "vision" ? "一张测试图" : "文字回复" } } } });
            await context.Response.WriteAsync($"data: {chunk}\n\ndata: [DONE]\n\n", context.RequestAborted);
        });
        await provider.StartAsync(ct);
        try
        {
            var address = provider.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            var text = Profile("text", address, vision: !separateVision);
            var vision = Profile("vision", address, vision: true);
            await JsonConfiguration.SaveAsync(Path.Combine(directory, "preferences.json"), new UserPreferences
            {
                ActiveModelId = "text", ActiveVisionModelId = separateVision ? "vision" : null,
                CustomModels = [text, vision]
            }, ct);

            await using (var app = await StartAsync(directory))
            {
                var runtime = app.Services.GetRequiredService<BackendRuntime>();
                var components = await runtime.GetComponentsAsync(ct);
                Assert.Equal(separateVision ? "vision" : null, runtime.ActiveVisionModelId);
                Assert.Equal(separateVision, components.Router.UsesVisionBridge);
                Assert.Equal("文字回复", await TextAsync(components, ct));

                var image = Path.Combine(directory, "test.png");
                await File.WriteAllBytesAsync(image, Convert.FromBase64String(
                    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aLj8AAAAASUVORK5CYII="), ct);
                if (separateVision)
                    Assert.Equal("一张测试图", await components.Router.DescribeImagesAsync("看图", [image], ct));
                else
                {
                    // No bridge is needed when the chosen text model itself supports images.
                    Assert.Same(components.Router.TextModel, components.Router.Select(needsVision: true));
                    var output = new StringBuilder();
                    await foreach (var token in components.Router.Select(true).StreamAsync("看图", [], [image], null, ct)) output.Append(token);
                    Assert.Equal("文字回复", output.ToString());
                }

                var service = app.Services.GetRequiredService<ConfigurationApplicationService>();
                await service.UpdateModelSelectionAsync(new UpdateModelSelectionRequest("text", null, null, null), ct);
                Assert.Null(runtime.ActiveVisionModelId);
                Assert.Null(service.GetPreferences().ActiveVisionModelId);
                Assert.DoesNotContain(service.GetModels(), item => item.SelectedForVision);
                await app.StopAsync(ct);
            }

            // Resource defaults must not resurrect a missing bundled vision model.
            await using (var restarted = await StartAsync(directory))
            {
                var runtime = restarted.Services.GetRequiredService<BackendRuntime>();
                Assert.Null(runtime.ActiveVisionModelId);
                var components = await runtime.GetComponentsAsync(ct);
                Assert.Null(components.Router.VisionModel);
                Assert.Equal("文字回复", await TextAsync(components, ct));
                await restarted.StopAsync(ct);
            }
            Assert.Contains("text", modelsCalled);
            Assert.Equal(separateVision, modelsCalled.Contains("vision"));
        }
        finally
        {
            await provider.StopAsync(ct);
            SqliteTestPools.Clear(Path.Combine(directory, "memory.db"));
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task Fresh_preferences_seed_the_configured_vision_default_only_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), $"pry-vision-default-{Guid.NewGuid():N}");
        try
        {
            await using var app = await StartAsync(directory);
            var runtime = app.Services.GetRequiredService<BackendRuntime>();
            Assert.Equal("qwen2.5-vl-3b-local", runtime.ActiveVisionModelId);
            var saved = await JsonConfiguration.LoadAsync<UserPreferences>(Path.Combine(directory, "preferences.json"), ct);
            Assert.Equal(runtime.ActiveVisionModelId, saved.ActiveVisionModelId);
            await app.StopAsync(ct);
        }
        finally
        {
            SqliteTestPools.Clear(Path.Combine(directory, "memory.db"));
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    private static ModelProfile Profile(string id, string address, bool vision) => new()
    {
        Id = id, DisplayName = id, ModelName = id, Provider = "openai-compatible", BaseUrl = address + "/v1",
        Capabilities = new ModelCapabilities(Text: true, Vision: vision), EnableThinking = false
    };

    private static async Task<string> TextAsync(RuntimeComponents components, CancellationToken ct)
    {
        var output = new StringBuilder();
        await foreach (var token in components.Router.Select(false).StreamAsync("测试", [], [], null, ct)) output.Append(token);
        return output.ToString();
    }

    private static async Task<WebApplication> StartAsync(string directory)
    {
        var app = await BackendApplication.BuildAsync(configure: builder =>
        {
            builder.Configuration["Pry:DataDirectory"] = directory;
            builder.Configuration["Pry:ModelsDirectory"] = Path.Combine(directory, "models");
            builder.Configuration["Pry:Url"] = "http://127.0.0.1:0";
            builder.Logging.ClearProviders();
        }, token: TestContext.Current.CancellationToken);
        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }
}
