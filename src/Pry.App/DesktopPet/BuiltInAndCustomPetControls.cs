using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Rendering;

namespace Pry.App.DesktopPet;

/// <summary>
/// Built-in minimalist 4-pointed star charm pet demonstrating decoupled pluggable pet stages.
/// </summary>
public sealed class StarCharmPetControl : Control, ICustomHitTest, IDesktopPetStageControl
{
    private static readonly SolidColorBrush OutlineBrush = new(Color.Parse("#3D224B"));
    private static readonly SolidColorBrush StarYellowFlat = new(Color.Parse("#FCE14B"));
    private static readonly SolidColorBrush AccentLilacFlat = new(Color.Parse("#C496EA"));
    private static readonly SolidColorBrush DangerStopFlat = new(Color.Parse("#FFEF4D5A"));
    private static readonly SolidColorBrush BadgeDarkFlat = new(Color.Parse("#1A1622"));
    private static readonly SolidColorBrush BadgeTextLight = new(Color.Parse("#FFF9DB"));

    private static readonly Pen StarOutlinePen = new(OutlineBrush, 4.2, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
    private static readonly Pen MiniOutlinePen = new(OutlineBrush, 2.8, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
    private static readonly Pen SendGlyphPen = new(OutlineBrush, 3.0, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
    private static readonly Pen ThinkingDashPen = new(StarYellowFlat, 3.2, new DashStyle([3.4, 5.4], 0), lineCap: PenLineCap.Round);
    private static readonly Pen BadgeBorderPen = new(StarYellowFlat, 2.6, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);

    private static readonly StreamGeometry MainStarGeom = BuildFourPointStar(27.0, 30.0, 10.6);
    private static readonly StreamGeometry OrbitStarGeom = BuildFourPointStar(9.5, 10.5, 3.8);
    private static readonly StreamGeometry SendArrowGeom = BuildSendArrow();

    private readonly DesktopPetMotionController _motion;

    public StarCharmPetControl(DesktopPetMotionController motion)
    {
        _motion = motion;
        Width = DesktopPetGeometry.BowStageWidth;
        Height = DesktopPetGeometry.BowStageHeight;
        ClipToBounds = false;
    }

    public Control VisualControl => this;

    public bool HitTest(Point point) => HitTestLocal(point) != DesktopPetHitZone.None;

    public DesktopPetHitZone HitTestLocal(Point localPoint)
    {
        var dx = localPoint.X - DesktopPetGeometry.BowStageStarLocalX;
        var dy = localPoint.Y - DesktopPetGeometry.BowStageStarLocalY;
        var distSq = dx * dx + dy * dy;
        var starR = _motion.Mode == DesktopPetMode.ChatOpen ? DesktopPetGeometry.StarChatHitRadius : 32.0;
        if (distSq <= starR * starR) return DesktopPetHitZone.Star;
        if (_motion.Mode == DesktopPetMode.BowIdle && distSq <= 54.0 * 54.0) return DesktopPetHitZone.Bow;
        return DesktopPetHitZone.None;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var cx = DesktopPetGeometry.BowStageStarLocalX;
        var cy = DesktopPetGeometry.BowStageStarLocalY;
        var breatheY = _motion.BreathingOffsetY;
        var starX = cx + _motion.StarRecoilOffsetX * _motion.MorphProgress;
        var starY = cy + breatheY;

        if (_motion.BowScale > 0.05)
        {
            var orbitAngle = _motion.ThinkingOrbitAngleDeg * 0.4 + _motion.BowRotationDeg;
            var rad1 = (orbitAngle - 35) * Math.PI / 180.0;
            var rad2 = (orbitAngle + 145) * Math.PI / 180.0;
            var r = 42.0 * _motion.BowScale;
            using (context.PushOpacity(_motion.BowScale))
            {
                using (context.PushTransform(CreatePivot(cx + Math.Cos(rad1) * r, cy + breatheY + Math.Sin(rad1) * r * 0.72, -orbitAngle, 1, 1)))
                    context.DrawGeometry(AccentLilacFlat, MiniOutlinePen, OrbitStarGeom);
                using (context.PushTransform(CreatePivot(cx + Math.Cos(rad2) * r, cy + breatheY + Math.Sin(rad2) * r * 0.72, orbitAngle, 0.82, 0.82)))
                    context.DrawGeometry(StarYellowFlat, MiniOutlinePen, OrbitStarGeom);
            }
        }

        if (_motion.IsThinking)
        {
            var orbitR = 36.0 + _motion.MorphProgress * 10.0;
            using (context.PushTransform(CreatePivot(starX, starY, _motion.ThinkingOrbitAngleDeg, 1, 1)))
                context.DrawEllipse(null, ThinkingDashPen, new Point(0, 0), orbitR, orbitR);
        }

        var scale = Math.Min(1.42, _motion.StarScale * (0.94 + _motion.MorphProgress * 0.12));
        using (context.PushTransform(CreatePivot(starX, starY, _motion.StarRotationDeg, scale, scale)))
            context.DrawGeometry(StarYellowFlat, StarOutlinePen, MainStarGeom);

        if (_motion.MorphProgress > 0.65)
        {
            if (_motion.IsThinking)
                context.DrawRectangle(DangerStopFlat, MiniOutlinePen, new Rect(starX - 7, starY - 7, 14, 14), 3, 3);
            else if (_motion.SendArmedProgress > 0.08)
            {
                using (context.PushOpacity(_motion.SendArmedProgress))
                using (context.PushTransform(CreatePivot(starX, starY, _motion.RigidStarWobbleDeg * _motion.MorphProgress, 1, 1)))
                    context.DrawGeometry(null, SendGlyphPen, SendArrowGeom);
            }
        }

        foreach (var sparkle in _motion.Sparkles)
        {
            var lifeT = sparkle.Age / sparkle.Lifetime;
            var alpha = 1.0 - Math.Clamp((lifeT - 0.45) / 0.55, 0, 1);
            var s = sparkle.Size / 10.0;
            using (context.PushOpacity(alpha))
            using (context.PushTransform(CreatePivot(cx + sparkle.X, cy + breatheY + sparkle.Y, sparkle.RotationDeg, s, s)))
                context.DrawGeometry(StarYellowFlat, MiniOutlinePen, OrbitStarGeom);
        }

        if (_motion.UnreadCount > 0 && _motion.Mode == DesktopPetMode.BowIdle)
        {
            var badgeCenter = new Point(_motion.ExpandRight ? cx - 40 : cx + 40, cy - 30 + breatheY * 0.5);
            context.DrawEllipse(BadgeDarkFlat, BadgeBorderPen, badgeCenter, 12.5, 12.5);
            var label = _motion.UnreadCount > 99 ? "99" : _motion.UnreadCount.ToString(CultureInfo.InvariantCulture);
            var formatted = new FormattedText(label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Bold), 11, BadgeTextLight);
            context.DrawText(formatted, new Point(badgeCenter.X - formatted.Width / 2.0, badgeCenter.Y - formatted.Height / 2.0 - 0.5));
        }
    }

    private static Matrix CreatePivot(double tx, double ty, double angleDeg, double sx, double sy) =>
        Matrix.CreateScale(sx, sy) * Matrix.CreateRotation(angleDeg * Math.PI / 180.0) * Matrix.CreateTranslation(tx, ty);

    private static StreamGeometry BuildFourPointStar(double rx, double ry, double inner)
    {
        var g = new StreamGeometry();
        using var ctx = g.Open();
        ctx.BeginFigure(new Point(0, -ry), isFilled: true);
        ctx.QuadraticBezierTo(new Point(inner * 0.56, -inner * 0.56), new Point(rx, 0));
        ctx.QuadraticBezierTo(new Point(inner * 0.56, inner * 0.56), new Point(0, ry));
        ctx.QuadraticBezierTo(new Point(-inner * 0.56, inner * 0.56), new Point(-rx, 0));
        ctx.QuadraticBezierTo(new Point(-inner * 0.56, -inner * 0.56), new Point(0, -ry));
        ctx.EndFigure(isClosed: true);
        return g;
    }

    private static StreamGeometry BuildSendArrow()
    {
        var g = new StreamGeometry();
        using var ctx = g.Open();
        ctx.BeginFigure(new Point(0, 7.5), isFilled: false);
        ctx.LineTo(new Point(0, -6.5));
        ctx.EndFigure(isClosed: false);
        ctx.BeginFigure(new Point(-5.5, -1.5), isFilled: false);
        ctx.LineTo(new Point(0, -7.2));
        ctx.LineTo(new Point(5.5, -1.5));
        ctx.EndFigure(isClosed: false);
        return g;
    }
}

/// <summary>
/// User-customizable sprite desktop pet renderer: supports static images, animated GIF/WebP,
/// PNG/WebP frame sequences, auto-sorted frame folders, and sprite sheets across 8 interactive states
/// (idle, hover, drag, poke, chat, typing, thinking, reply) with optional procedural motion and pixel-art scaling.
/// </summary>
public sealed class CustomSpritePetControl : Control, ICustomHitTest, IDesktopPetStageControl
{
    private static readonly SolidColorBrush BadgeDarkFlat = new(Color.Parse("#1A1622"));
    private static readonly SolidColorBrush StarYellowFlat = new(Color.Parse("#FCE14B"));
    private static readonly SolidColorBrush OutlineBrush = new(Color.Parse("#3D224B"));
    private static readonly SolidColorBrush DangerStopFlat = new(Color.Parse("#FFEF4D5A"));
    private static readonly SolidColorBrush BadgeTextLight = new(Color.Parse("#FFF9DB"));
    private static readonly Pen BadgeBorderPen = new(StarYellowFlat, 2.6, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
    private static readonly Pen OutlinePen = new(OutlineBrush, 2.6, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
    private static readonly Pen ThinkingDashPen = new(StarYellowFlat, 3.0, new DashStyle([3.4, 5.4], 0), lineCap: PenLineCap.Round);

    private readonly DesktopPetMotionController _motion;
    private readonly Dictionary<string, DesktopPetSpriteClip> _clips = new(StringComparer.OrdinalIgnoreCase);
    private readonly DesktopPetSpriteRenderOptions _options;
    private string _activeState = "idle";
    private double _clipStartElapsed;

    public CustomSpritePetControl(
        DesktopPetMotionController motion,
        string packDirectory,
        IReadOnlyDictionary<string, DesktopPetAnimationSpec> animations,
        DesktopPetSpriteRenderOptions options)
    {
        _motion = motion;
        _options = options;
        foreach (var (key, spec) in animations)
        {
            var loaded = DesktopPetSpriteLoader.LoadClip(packDirectory, spec);
            if (loaded is not null) _clips[key] = loaded;
        }
        Width = DesktopPetGeometry.BowStageWidth;
        Height = DesktopPetGeometry.BowStageHeight;
        ClipToBounds = false;
        DetachedFromVisualTree += (_, _) => DisposeClips();
    }

    public Control VisualControl => this;

    public int? PreferredFrameIntervalMs => ResolveActiveClip(out _)?.Timeline.RecommendedIntervalMs;

    public bool HitTest(Point point) => HitTestLocal(point) != DesktopPetHitZone.None;

    public DesktopPetHitZone HitTestLocal(Point localPoint)
    {
        var dx = localPoint.X - (DesktopPetGeometry.BowStageStarLocalX + _options.OffsetX);
        var dy = localPoint.Y - (DesktopPetGeometry.BowStageStarLocalY + _options.OffsetY);
        var distSq = dx * dx + dy * dy;
        if (distSq <= 42.0 * 42.0) return DesktopPetHitZone.Star;
        if (_motion.Mode == DesktopPetMode.BowIdle && distSq <= DesktopPetGeometry.BowHitRadius * DesktopPetGeometry.BowHitRadius)
            return DesktopPetHitZone.Bow;
        return DesktopPetHitZone.None;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var cx = DesktopPetGeometry.BowStageStarLocalX + _options.OffsetX;
        var cy = DesktopPetGeometry.BowStageStarLocalY + _options.OffsetY;
        var breatheY = _options.EnableProceduralMotion ? _motion.BreathingOffsetY : 0.0;
        var recoilX = _options.EnableProceduralMotion ? _motion.StarRecoilOffsetX * _motion.MorphProgress : 0.0;
        var px = cx + recoilX;
        var py = cy + breatheY;

        var clip = ResolveActiveClip(out var stateKey);
        if (!string.Equals(stateKey, _activeState, StringComparison.OrdinalIgnoreCase))
        {
            _activeState = stateKey;
            _clipStartElapsed = _motion.ElapsedSeconds;
        }
        var clipElapsed = Math.Max(0.0, _motion.ElapsedSeconds - _clipStartElapsed);
        var bitmap = clip?.GetFrame(clipElapsed);

        if (_motion.IsThinking)
        {
            using (context.PushTransform(CreatePivot(px, py, _motion.ThinkingOrbitAngleDeg, 1, 1)))
                context.DrawEllipse(null, ThinkingDashPen, new Point(0, 0), 46, 46);
        }

        if (bitmap is not null)
        {
            double angle = 0.0, sx = 1.0, sy = 1.0;
            if (_options.EnableProceduralMotion)
            {
                angle = _motion.TiltDeg * 0.45 + _motion.RigidStarWobbleDeg * _motion.MorphProgress;
                var hover = 1.0 + _motion.HoverProgress * 0.06;
                var pop = 1.0 + Math.Max(0, _motion.PasteSurgeAmount) * 0.10;
                sx = hover * pop * (_motion.Mode == DesktopPetMode.BowIdle ? _motion.SquashX : 1.0);
                sy = hover * pop * (_motion.Mode == DesktopPetMode.BowIdle ? _motion.SquashY : 1.0);
            }
            if (_options.FlipOnExpandRight && _motion.ExpandRight)
                sx = -sx;

            var maxDim = _options.RenderSize;
            var aspect = bitmap.PixelSize.Width / Math.Max(1.0, bitmap.PixelSize.Height);
            var drawW = aspect >= 1.0 ? maxDim : maxDim * aspect;
            var drawH = aspect >= 1.0 ? maxDim / aspect : maxDim;
            var dest = new Rect(-drawW / 2.0, -drawH / 2.0, drawW, drawH);

            var renderOptions = new RenderOptions
            {
                BitmapInterpolationMode = _options.PixelArt
                    ? BitmapInterpolationMode.None
                    : BitmapInterpolationMode.HighQuality
            };
            using (context.PushRenderOptions(renderOptions))
            using (context.PushTransform(CreatePivot(px, py, angle, sx, sy)))
                context.DrawImage(bitmap, dest);
        }

        if (_motion.MorphProgress > 0.65 && _options.ShowSendArrow)
        {
            var badgeCenter = new Point(px, py + 34);
            if (_motion.SendArmedProgress > 0.08)
            {
                using (context.PushOpacity(_motion.SendArmedProgress))
                {
                    context.DrawEllipse(StarYellowFlat, OutlinePen, badgeCenter, 13, 13);
                    var arrow = new FormattedText("↑", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                        new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Bold), 13, OutlineBrush);
                    context.DrawText(arrow, new Point(badgeCenter.X - arrow.Width / 2.0, badgeCenter.Y - arrow.Height / 2.0 - 0.5));
                }
            }
            else if (_motion.IsThinking)
            {
                context.DrawEllipse(DangerStopFlat, OutlinePen, badgeCenter, 13, 13);
                context.DrawRectangle(Brushes.White, null, new Rect(badgeCenter.X - 4.5, badgeCenter.Y - 4.5, 9, 9), 2, 2);
            }
        }

        if (_motion.UnreadCount > 0 && _motion.Mode == DesktopPetMode.BowIdle)
        {
            var badgeCenter = new Point(_motion.ExpandRight ? cx - 44 : cx + 44, cy - 36 + breatheY * 0.5);
            context.DrawEllipse(BadgeDarkFlat, BadgeBorderPen, badgeCenter, 12.5, 12.5);
            var label = _motion.UnreadCount > 99 ? "99" : _motion.UnreadCount.ToString(CultureInfo.InvariantCulture);
            var formatted = new FormattedText(label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Bold), 11, BadgeTextLight);
            context.DrawText(formatted, new Point(badgeCenter.X - formatted.Width / 2.0, badgeCenter.Y - formatted.Height / 2.0 - 0.5));
        }
    }

    private DesktopPetSpriteClip? ResolveActiveClip(out string resolvedKey)
    {
        if (_motion.IsDragging && TryClip("drag", out var dragClip)) { resolvedKey = "drag"; return dragClip; }
        if (_motion.IsThinking)
        {
            if (TryClip("thinking", out var thinkClip)) { resolvedKey = "thinking"; return thinkClip; }
            if (TryClip("chat", out var thinkChatClip)) { resolvedKey = "chat"; return thinkChatClip; }
        }
        if (_motion.IsPokeActive && TryClip("poke", out var pokeClip)) { resolvedKey = "poke"; return pokeClip; }
        if (_motion.IsReplyActive && TryClip("reply", out var replyClip)) { resolvedKey = "reply"; return replyClip; }
        if (_motion.Mode == DesktopPetMode.ChatOpen)
        {
            if (_motion.IsTypingActive && TryClip("typing", out var typingClip)) { resolvedKey = "typing"; return typingClip; }
            if (TryClip("chat", out var chatClip)) { resolvedKey = "chat"; return chatClip; }
        }
        if (_motion.IsHovered && TryClip("hover", out var hoverClip)) { resolvedKey = "hover"; return hoverClip; }

        resolvedKey = "idle";
        return _clips.TryGetValue("idle", out var idleClip) ? idleClip : _clips.Values.FirstOrDefault();
    }

    private bool TryClip(string key, out DesktopPetSpriteClip clip) =>
        _clips.TryGetValue(key, out clip!);

    private static Matrix CreatePivot(double tx, double ty, double angleDeg, double sx, double sy) =>
        Matrix.CreateScale(sx, sy) * Matrix.CreateRotation(angleDeg * Math.PI / 180.0) * Matrix.CreateTranslation(tx, ty);

    private void DisposeClips()
    {
        foreach (var clip in _clips.Values)
            clip.Dispose();
        _clips.Clear();
    }
}
