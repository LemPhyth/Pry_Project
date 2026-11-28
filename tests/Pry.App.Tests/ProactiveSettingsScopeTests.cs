using Avalonia.Controls;
using Pry.App;
using Pry.Client;
using Xunit;

namespace Pry.App.Tests;

public sealed class ProactiveSettingsScopeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Only_narrator_settings_expose_the_new_API_policy_and_both_paths_explain_its_scope(bool narrator)
    {
        // Only constructs the control tree. No Window/visual attachment or HTTP request.
        var type = typeof(PryMessengerWindow).Assembly.GetType("Pry.App.ProactiveSettingsPanel")!;
        var panel = (Control)Activator.CreateInstance(type, PryBackendClient.Unattached(), "synthetic-character", "synthetic-room", narrator)!;
        var controls = Descendants(panel).ToArray();
        Assert.Equal(narrator ? 1 : 0, controls.Count(c => c.GetType().Name == "ApiCallSettingsPanel"));
        Assert.Equal(narrator ? 1 : 0, controls.Count(c => c.GetType().Name == "NarrativeLifeSettingsPanel"));
        Assert.Contains(controls.OfType<TextBlock>(), t => t.Text?.Contains("仅适用于新叙事实验（Narrator）", StringComparison.Ordinal) == true);
        if (!narrator)
            Assert.Contains(controls.OfType<TextBlock>(), t => t.Text?.Contains("旧回复链继续沿用原策略", StringComparison.Ordinal) == true);
        Assert.Contains(controls.OfType<TextBlock>(), t => t.Text == (narrator ? "每日叙事评估尝试上限" : "每日最多消息数"));
    }

    private static IEnumerable<Control> Descendants(Control control)
    {
        yield return control;
        IEnumerable<Control> children = control switch
        {
            Panel panel => panel.Children,
            Decorator { Child: { } child } => [child],
            ContentControl { Content: Control content } => [content],
            _ => []
        };
        foreach (var child in children)
            foreach (var nested in Descendants(child)) yield return nested;
    }
}
