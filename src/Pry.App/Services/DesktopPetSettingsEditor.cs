using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Pry.Core.Models;

namespace Pry.App.Services;

public sealed class DesktopPetSettingsEditor
{
    private readonly CheckBox _enabled;
    private readonly CheckBox _alwaysOnTop;
    private readonly NumericUpDown _scale;
    private readonly string? _expandDirection;
    private readonly string? _petId;
    private readonly bool? _soundEnabled;

    public DesktopPetSettingsEditor(DesktopPetPreferences value, SettingsUiFactory ui)
    {
        _expandDirection = value.ExpandDirection;
        _petId = value.PetId;
        _soundEnabled = value.SoundEnabled;
        Panel = new StackPanel { Margin = new Thickness(28), Spacing = 14 };
        ui.AddHeader(Panel, "桌宠与托盘");
        _enabled = new CheckBox { Content = "启用普莱桌面桌宠（粗线条矢量蝴蝶结）", IsChecked = value.Enabled };
        _alwaysOnTop = new CheckBox { Content = "桌宠始终置顶", IsChecked = value.AlwaysOnTop };
        _scale = ui.CreateNumber((decimal)value.Scale, .5m, 3, .1m);
        Panel.Children.Add(_enabled);
        Panel.Children.Add(_alwaysOnTop);
        ui.AddField(Panel, "桌宠缩放", _scale);
        Panel.Children.Add(new TextBlock
        {
            Text = "点击蝴蝶结中心的金色四角星，蝴蝶结会旋转收拢并向左划出黑色对话窗；点击/双击蓝色蝶翼可触发互动与戳一戳。",
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#7F91A4")
        });
    }

    public StackPanel Panel { get; }

    public DesktopPetPreferences BuildDraft() => new()
    {
        Enabled = _enabled.IsChecked == true,
        AlwaysOnTop = _alwaysOnTop.IsChecked == true,
        Scale = Math.Clamp((double)(_scale.Value ?? 1), .5, 3),
        ExpandDirection = _expandDirection,
        PetId = _petId,
        SoundEnabled = _soundEnabled
    };
}
