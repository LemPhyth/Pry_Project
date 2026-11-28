using Microsoft.Extensions.Configuration;
using Pry.Api.Services;
using Pry.Contracts;
using Pry.Core.Inference;
using Pry.Core.Memory;
using Xunit;

namespace Pry.Api.Tests;

public sealed class ApiCallPurposeContractTests
{
    [Theory]
    [InlineData("foreground_chat", false)] [InlineData("foreground_other", false)]
    [InlineData("background_followup", true)] [InlineData("background_embedding", true)]
    [InlineData("background_intent", true)] [InlineData("background_scene", true)]
    public void Every_known_purpose_has_an_explicit_category_and_scope(string purpose, bool background)
    {
        Assert.True(ApiCallPurposes.IsKnown(purpose));
        Assert.Equal(background, ApiCallPurposes.IsBackground(purpose));
        // No database initialization is needed to open and restore the synchronous identity scope.
        var tracker = new ModelCallTracker(new MemoryDatabase("unused-synthetic-path"), TimeProvider.System,
            new ConfigurationBuilder().Build());
        using var scope = tracker.Begin(new("character", "room", purpose, 1, 1));
        Assert.Equal(purpose, scope.Identity.Purpose);
        Assert.Null(scope.CallId);
    }

    [Theory]
    [InlineData(null)] [InlineData("")] [InlineData("background_")] [InlineData("background_maintenance")]
    [InlineData("foreground_narrative")] [InlineData("Background_scene")] [InlineData("background_scene ")]
    [InlineData("foreground_other\n")] [InlineData("unknown")]
    public void Unknown_purpose_is_rejected_before_database_or_provider_and_does_not_echo_it(string? purpose)
    {
        Assert.False(ApiCallPurposes.IsKnown(purpose)); Assert.False(ApiCallPurposes.IsBackground(purpose));
        var tracker = new ModelCallTracker(new MemoryDatabase("unused-synthetic-path"), TimeProvider.System,
            new ConfigurationBuilder().Build());
        var error = Assert.Throws<ModelProviderException>(() => tracker.Begin(new("character", "room", purpose!, 1, 1)));
        Assert.Equal("api_call_purpose_unknown", error.Code);
        Assert.Equal("API调用用途未获支持。", error.Message);
        // A refused scope must not poison later valid foreground identity admission.
        using var next = tracker.Begin(new("character", "room", ApiCallPurposes.ForegroundChat, 1, 2));
        Assert.Equal(ApiCallPurposes.ForegroundChat, next.Identity.Purpose);
    }
}
