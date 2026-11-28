using Avalonia.Input;
using Pry.App.Services;
using Xunit;

namespace Pry.App.Tests;

public sealed class ShortcutGestureMatcherTests
{
    [Theory]
    [InlineData(Key.Enter, KeyModifiers.None, "Enter")]
    [InlineData(Key.Return, KeyModifiers.Shift, "Shift+Enter")]
    [InlineData(Key.E, KeyModifiers.Control, "Ctrl+E")]
    [InlineData(Key.C, KeyModifiers.Control | KeyModifiers.Shift, "Ctrl+Shift+C")]
    public void Matches_valid_gestures(Key key, KeyModifiers modifiers, string gesture) =>
        Assert.True(ShortcutGestureMatcher.Matches(key, modifiers, gesture));

    [Theory]
    [InlineData(Key.Enter, KeyModifiers.Control, "Enter")]
    [InlineData(Key.E, KeyModifiers.None, "Ctrl+E")]
    [InlineData(Key.C, KeyModifiers.Control, "Ctrl+Shift+C")]
    [InlineData(Key.Enter, KeyModifiers.None, "")]
    [InlineData(Key.E, KeyModifiers.None, "Foo+E")]
    public void Rejects_wrong_key_or_modifiers(Key key, KeyModifiers modifiers, string gesture) =>
        Assert.False(ShortcutGestureMatcher.Matches(key, modifiers, gesture));

    [Theory]
    [InlineData("Enter")]
    [InlineData("Ctrl+Shift+C")]
    [InlineData("Win+E")]
    public void Accepts_supported_gesture_formats(string gesture) =>
        Assert.True(ShortcutGestureMatcher.IsValid(gesture));

    [Theory]
    [InlineData("")]
    [InlineData("Foo+E")]
    [InlineData("Ctrl+NotAKey")]
    public void Rejects_unsupported_gesture_formats(string gesture) =>
        Assert.False(ShortcutGestureMatcher.IsValid(gesture));

    [Theory]
    [InlineData(Key.Enter, KeyModifiers.None, "Enter")]
    [InlineData(Key.Return, KeyModifiers.Shift, "Shift+Enter")]
    [InlineData(Key.Enter, KeyModifiers.Control, "Ctrl+Enter")]
    [InlineData(Key.C, KeyModifiers.Control | KeyModifiers.Shift, "Ctrl+Shift+C")]
    [InlineData(Key.Escape, KeyModifiers.None, "Escape")]
    public void TryFormat_records_valid_key_combinations(Key key, KeyModifiers modifiers, string expected)
    {
        Assert.True(ShortcutGestureMatcher.TryFormat(key, modifiers, out var actual));
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(Key.LeftCtrl, KeyModifiers.Control)]
    [InlineData(Key.RightShift, KeyModifiers.Shift)]
    [InlineData(Key.LeftAlt, KeyModifiers.Alt)]
    [InlineData(Key.ImeProcessed, KeyModifiers.None)]
    [InlineData(Key.None, KeyModifiers.None)]
    public void TryFormat_ignores_lone_modifiers_and_ime_keys(Key key, KeyModifiers modifiers)
    {
        Assert.False(ShortcutGestureMatcher.TryFormat(key, modifiers, out var actual));
        Assert.Equal("", actual);
    }
}
