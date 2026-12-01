using System.Globalization;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

namespace Pry.App.Services;

/// <summary>
/// Hardware-composited micro-animations and time-formatting helpers for the QQ-style IM workspace.
/// Uses RenderTransform and Opacity so animations run smoothly without layout thrashing.
/// </summary>
public static class UiMotion
{
    public static void AnimateFadeSlide(Control control, double fromY = 10, double fromX = 0, int durationMs = 210)
    {
        var transform = new TranslateTransform(fromX, fromY);
        control.RenderTransform = transform;
        control.Opacity = 0;

        var animation = new Animation
        {
            Duration = TimeSpan.FromMilliseconds(durationMs),
            Easing = new CubicEaseOut(),
            FillMode = FillMode.Forward,
            Children =
            {
                new KeyFrame
                {
                    Cue = new Cue(0d),
                    Setters =
                    {
                        new Setter(Visual.OpacityProperty, 0d),
                        new Setter(TranslateTransform.XProperty, fromX),
                        new Setter(TranslateTransform.YProperty, fromY)
                    }
                },
                new KeyFrame
                {
                    Cue = new Cue(1d),
                    Setters =
                    {
                        new Setter(Visual.OpacityProperty, 1d),
                        new Setter(TranslateTransform.XProperty, 0d),
                        new Setter(TranslateTransform.YProperty, 0d)
                    }
                }
            }
        };
        _ = RunSafeAsync(animation, control);
    }

    public static void AnimateScaleIn(Control control, double fromScale = 0.95, int durationMs = 190)
    {
        control.RenderTransformOrigin = RelativePoint.Center;
        control.RenderTransform = new ScaleTransform(fromScale, fromScale);
        control.Opacity = 0;

        var animation = new Animation
        {
            Duration = TimeSpan.FromMilliseconds(durationMs),
            Easing = new CubicEaseOut(),
            FillMode = FillMode.Forward,
            Children =
            {
                new KeyFrame
                {
                    Cue = new Cue(0d),
                    Setters =
                    {
                        new Setter(Visual.OpacityProperty, 0d),
                        new Setter(ScaleTransform.ScaleXProperty, fromScale),
                        new Setter(ScaleTransform.ScaleYProperty, fromScale)
                    }
                },
                new KeyFrame
                {
                    Cue = new Cue(1d),
                    Setters =
                    {
                        new Setter(Visual.OpacityProperty, 1d),
                        new Setter(ScaleTransform.ScaleXProperty, 1d),
                        new Setter(ScaleTransform.ScaleYProperty, 1d)
                    }
                }
            }
        };
        _ = RunSafeAsync(animation, control);
    }

    public static void AnimatePokeBounce(Control control)
    {
        control.RenderTransformOrigin = RelativePoint.Center;
        control.RenderTransform = new ScaleTransform(1, 1);

        var animation = new Animation
        {
            Duration = TimeSpan.FromMilliseconds(360),
            Easing = new CubicEaseOut(),
            FillMode = FillMode.Forward,
            Children =
            {
                new KeyFrame { Cue = new Cue(0d), Setters = { new Setter(ScaleTransform.ScaleXProperty, 1d), new Setter(ScaleTransform.ScaleYProperty, 1d) } },
                new KeyFrame { Cue = new Cue(0.28d), Setters = { new Setter(ScaleTransform.ScaleXProperty, 0.86d), new Setter(ScaleTransform.ScaleYProperty, 0.86d) } },
                new KeyFrame { Cue = new Cue(0.62d), Setters = { new Setter(ScaleTransform.ScaleXProperty, 1.12d), new Setter(ScaleTransform.ScaleYProperty, 1.12d) } },
                new KeyFrame { Cue = new Cue(0.84d), Setters = { new Setter(ScaleTransform.ScaleXProperty, 0.97d), new Setter(ScaleTransform.ScaleYProperty, 0.97d) } },
                new KeyFrame { Cue = new Cue(1d), Setters = { new Setter(ScaleTransform.ScaleXProperty, 1d), new Setter(ScaleTransform.ScaleYProperty, 1d) } }
            }
        };
        _ = RunSafeAsync(animation, control);
    }

    /// <summary>
    /// Creates a 3-dot bouncing QQ typing indicator whose keyframe loops ONLY run while explicitly activated
    /// and attached to the visual tree (zero hidden 60fps background ticking when idle!).
    /// </summary>
    public static Control CreateTypingDots()
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center
        };
        var dots = new Ellipse[3];
        for (var i = 0; i < 3; i++)
        {
            dots[i] = new Ellipse
            {
                Width = 6,
                Height = 6,
                Fill = PryVisualTheme.Get("Accent"),
                Opacity = 0.4,
                RenderTransform = new TranslateTransform(0, 0)
            };
            panel.Children.Add(dots[i]);
        }

        var controller = new TypingDotsController(dots);
        panel.Tag = controller;
        panel.AttachedToVisualTree += (_, _) => controller.SetAttached(true);
        panel.DetachedFromVisualTree += (_, _) => controller.SetAttached(false);
        return panel;
    }

    public static void SetTypingDotsActive(Control? dotsControl, bool active)
    {
        if (dotsControl?.Tag is TypingDotsController controller)
            controller.SetActive(active);
    }

    private sealed class TypingDotsController(Ellipse[] dots)
    {
        private CancellationTokenSource? _loopCts;
        private bool _attached;
        private bool _active;

        public void SetAttached(bool attached)
        {
            _attached = attached;
            Sync();
        }

        public void SetActive(bool active)
        {
            _active = active;
            Sync();
        }

        private void Sync()
        {
            var shouldRun = _attached && _active;
            if (!shouldRun)
            {
                _loopCts?.Cancel();
                _loopCts?.Dispose();
                _loopCts = null;
                return;
            }
            if (_loopCts is not null) return;
            _loopCts = new CancellationTokenSource();
            var token = _loopCts.Token;
            for (var i = 0; i < dots.Length; i++)
            {
                var dot = dots[i];
                var animation = new Animation
                {
                    Duration = TimeSpan.FromMilliseconds(960),
                    Delay = TimeSpan.FromMilliseconds(i * 160),
                    IterationCount = IterationCount.Infinite,
                    Easing = new SineEaseInOut(),
                    Children =
                    {
                        new KeyFrame { Cue = new Cue(0d), Setters = { new Setter(TranslateTransform.YProperty, 0d), new Setter(Visual.OpacityProperty, 0.35d) } },
                        new KeyFrame { Cue = new Cue(0.32d), Setters = { new Setter(TranslateTransform.YProperty, -4.5d), new Setter(Visual.OpacityProperty, 1d) } },
                        new KeyFrame { Cue = new Cue(0.65d), Setters = { new Setter(TranslateTransform.YProperty, 0d), new Setter(Visual.OpacityProperty, 0.35d) } },
                        new KeyFrame { Cue = new Cue(1d), Setters = { new Setter(TranslateTransform.YProperty, 0d), new Setter(Visual.OpacityProperty, 0.35d) } }
                    }
                };
                _ = RunSafeAsync(animation, dot, token);
            }
        }
    }

    public static string FormatConversationTime(DateTimeOffset timestamp, DateTimeOffset? nowOverride = null)
    {
        var now = nowOverride ?? DateTimeOffset.Now;
        var local = timestamp.ToOffset(now.Offset);
        if (local.Date == now.Date) return local.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (local.Date == now.Date.AddDays(-1)) return "昨天";
        if (local.Year == now.Year) return local.ToString("MM/dd", CultureInfo.InvariantCulture);
        return local.ToString("yy/MM/dd", CultureInfo.InvariantCulture);
    }

    public static string FormatTimelineDivider(DateTimeOffset timestamp, DateTimeOffset? nowOverride = null)
    {
        var now = nowOverride ?? DateTimeOffset.Now;
        var local = timestamp.ToOffset(now.Offset);
        if (local.Date == now.Date) return local.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (local.Date == now.Date.AddDays(-1)) return $"昨天 {local.ToString("HH:mm", CultureInfo.InvariantCulture)}";
        if (local.Year == now.Year) return local.ToString("M月d日 HH:mm", CultureInfo.InvariantCulture);
        return local.ToString("yyyy年M月d日 HH:mm", CultureInfo.InvariantCulture);
    }

    private static async Task RunSafeAsync(Animation animation, Animatable target, CancellationToken token = default)
    {
        try { await animation.RunAsync(target, token); }
        catch { }
    }
}
