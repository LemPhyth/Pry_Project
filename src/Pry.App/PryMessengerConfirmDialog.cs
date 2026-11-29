using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Pry.App.Services;

namespace Pry.App;

internal sealed record MessengerDialogAction(string Id, string Label, bool Primary = false, bool Destructive = false);

internal sealed class PryMessengerConfirmDialog : Window
{
    private string? _result;

    private PryMessengerConfirmDialog(string title, string heading, string message,
        IReadOnlyList<MessengerDialogAction> actions, string accentColor)
    {
        Title = title;
        Width = 480;
        Height = 270;
        CanResize = false;
        SystemDecorations = SystemDecorations.None;
        ExtendClientAreaToDecorationsHint = true;
        ExtendClientAreaChromeHints = ExtendClientAreaChromeHints.NoChrome;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = PryVisualTheme.Get("Popup");
        Icon = CreateApplicationIcon();

        var close = new Button
        {
            Width = 32, Height = 32, MinHeight = 32, Padding = new Thickness(0),
            CornerRadius = new CornerRadius(8), Background = Brushes.Transparent,
            Content = PryIcons.Create(PryIcons.Close, 12, PryVisualTheme.Get("Muted"))
        };
        close.Click += (_, _) => Close();

        var titleBar = new Border
        {
            Height = 46,
            Background = PryVisualTheme.Get("Header"),
            BorderBrush = PryVisualTheme.Get("Border"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                Margin = new Thickness(20, 0, 10, 0),
                Children =
                {
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center,
                        Children =
                        {
                            CreateLogoImage(20),
                            new TextBlock { Text = title, FontSize = 13.5, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center }
                        }
                    },
                    close
                }
            }
        };
        Grid.SetColumn(close, 1);
        titleBar.PointerPressed += (_, e) => { if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e); };

        var actionBar = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var action in actions)
        {
            var button = new Button
            {
                Content = action.Label,
                CornerRadius = new CornerRadius(15),
                Padding = new Thickness(18, 7),
                Margin = new Thickness(8, 6, 0, 0)
            };
            if (action.Destructive) button.Classes.Add("danger");
            else if (action.Primary) button.Classes.Add("primary");
            button.Click += (_, _) => { _result = action.Id; Close(); };
            actionBar.Children.Add(button);
        }

        var body = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto"),
            Margin = new Thickness(24, 18, 24, 20),
            RowSpacing = 14,
            Children =
            {
                new ScrollViewer
                {
                    Content = new StackPanel
                    {
                        Spacing = 10,
                        Children = { PryUi.Heading(heading), PryUi.Hint(message) }
                    }
                },
                actionBar
            }
        };
        Grid.SetRow(actionBar, 1);

        var rootGrid = new Grid { RowDefinitions = new RowDefinitions("46,*"), Children = { titleBar, body } };
        Grid.SetRow(body, 1);
        var frame = new Border
        {
            Background = PryVisualTheme.Get("Popup"),
            BorderBrush = PryVisualTheme.Get("FloatingBorder"),
            BorderThickness = new Thickness(1),
            Child = rootGrid
        };
        Content = frame;
        Opened += (_, _) => UiMotion.AnimateScaleIn(frame, 0.96, 160);
        KeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(); } };
    }

    public static async Task<string?> ShowAsync(Window owner, string title, string heading, string message,
        IReadOnlyList<MessengerDialogAction> actions, string accentColor)
    {
        var dialog = new PryMessengerConfirmDialog(title, heading, message, actions, accentColor);
        await dialog.ShowDialog(owner);
        return dialog._result;
    }

    private static Image CreateLogoImage(double size)
    {
        using var stream = AssetLoader.Open(new Uri("avares://Pry.App/Assets/P_logo_2048.png"));
        return new Image { Width = size, Height = size, Stretch = Stretch.Uniform, Source = new Bitmap(stream) };
    }

    private static WindowIcon CreateApplicationIcon()
    {
        using var stream = AssetLoader.Open(new Uri("avares://Pry.App/Assets/Pry.ico"));
        return new WindowIcon(stream);
    }
}
