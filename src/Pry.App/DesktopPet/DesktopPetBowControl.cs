using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Rendering;

namespace Pry.App.DesktopPet;

/// <summary>
/// Pure flat bold-line minimalist sticker vector renderer for Pry's desktop pet:
/// - Clean geometric triangular cobalt bow wings + flaring flat ribbon tails (zero internal crease lines!).
/// - Hollow bold-line cat ears perched on top (with reference sticker's twin edge dashes &amp; live ear twitch springs).
/// - Rigid flat sunny-yellow 4-pointed star that enlarges dramatically (~1.56x) in ChatOpen to clamp the black headband bar!
/// - Rigid whole-star rotational motion on typing, deleting, and bulk pasting (the entire solid star rocks by an angle!).
/// - Integrated send-chevron / stop-square state drawn cleanly inside the star when armed to send or generating!
/// </summary>
public sealed class DesktopPetBowControl : Control, ICustomHitTest, IDesktopPetStageControl
{
    public Control VisualControl => this;
    private static readonly SolidColorBrush OutlineBrush = new(Color.Parse("#3D224B"));
    private static readonly SolidColorBrush EarAccentLineBrush = new(Color.Parse("#C496EA"));
    private static readonly SolidColorBrush BowBlueFlat = new(Color.Parse("#4B84E8"));
    private static readonly SolidColorBrush StarYellowFlat = new(Color.Parse("#FCE14B"));
    private static readonly SolidColorBrush DangerStopFlat = new(Color.Parse("#FFEF4D5A"));
    private static readonly SolidColorBrush BadgeDarkFlat = new(Color.Parse("#1A1622"));
    private static readonly SolidColorBrush BadgeTextLight = new(Color.Parse("#FFF9DB"));

    private static readonly Pen BoldOutlinePen = new(OutlineBrush, 4.4, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
    private static readonly Pen AccentDashPen = new(OutlineBrush, 3.4, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
    private static readonly Pen CatEarOuterPen = new(OutlineBrush, 4.5, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
    private static readonly Pen CatEarInnerLinePen = new(EarAccentLineBrush, 3.0, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
    private static readonly Pen StarOutlinePen = new(OutlineBrush, 4.0, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
    private static readonly Pen SendGlyphPen = new(OutlineBrush, 3.0, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
    private static readonly Pen SparkleOutlinePen = new(OutlineBrush, 2.2, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
    private static readonly Pen ThinkingDashPen = new(StarYellowFlat, 3.2, new DashStyle([3.4, 5.4], 0), lineCap: PenLineCap.Round);
    private static readonly Pen BadgeBorderPen = new(StarYellowFlat, 2.6, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);

    // Clean geometric triangular bow wings + flaring flat tails (zero internal crease lines!)
    private static readonly StreamGeometry LeftTailGeom = BuildWideLeftTailGeometry();
    private static readonly StreamGeometry RightTailGeom = BuildWideRightTailGeometry();
    private static readonly StreamGeometry LeftWingGeom = BuildTriangularLeftWingGeometry();
    private static readonly StreamGeometry RightWingGeom = BuildTriangularRightWingGeometry();

    // Rigid solid 4-pointed star & mini-sparkle geometries
    private static readonly StreamGeometry StarGeom = BuildStaticFourPointStar(21.5, 24.0, 8.6);
    private static readonly StreamGeometry SendArrowGeom = BuildMinimalSendArrow();
    private static readonly StreamGeometry SparkleGeom = BuildStaticFourPointStar(6.8, 7.6, 2.8);

    // Hollow line-art cat ears (unfilled contour + twin outer ear-edge dashes)
    private static readonly StreamGeometry LeftCatEarOuterGeom = BuildLeftCatEarOuter();
    private static readonly StreamGeometry LeftCatEarInnerGeom = BuildLeftCatEarInner();
    private static readonly StreamGeometry LeftCatEarDashesGeom = BuildLeftCatEarDashes();
    private static readonly StreamGeometry RightCatEarOuterGeom = BuildRightCatEarOuter();
    private static readonly StreamGeometry RightCatEarInnerGeom = BuildRightCatEarInner();
    private static readonly StreamGeometry RightCatEarDashesGeom = BuildRightCatEarDashes();

    private readonly DesktopPetMotionController _motion;

    public DesktopPetBowControl(DesktopPetMotionController motion)
    {
        _motion = motion;
        Width = DesktopPetGeometry.BowStageWidth;
        Height = DesktopPetGeometry.BowStageHeight;
        ClipToBounds = false;
    }

    public bool HitTest(Point point) => HitTestLocal(point) != DesktopPetHitZone.None;

    /// <summary>Distinguishes clicking the center yellow 4-pointed star (which enlarges in ChatOpen) from the blue bow wings.</summary>
    public DesktopPetHitZone HitTestLocal(Point localPoint)
    {
        var cx = DesktopPetGeometry.BowStageStarLocalX;
        var cy = DesktopPetGeometry.BowStageStarLocalY;
        var dx = localPoint.X - cx;
        var dy = localPoint.Y - cy;
        var distSq = dx * dx + dy * dy;

        var starRadius = _motion.Mode == DesktopPetMode.ChatOpen
            ? DesktopPetGeometry.StarChatHitRadius
            : DesktopPetGeometry.StarIdleHitRadius;
        if (distSq <= starRadius * starRadius)
            return DesktopPetHitZone.Star;

        // Cat ears contour above the bow/star
        if (localPoint.X >= 18 && localPoint.X <= Width - 18 && localPoint.Y >= 6 && localPoint.Y <= 72)
            return _motion.Mode == DesktopPetMode.BowIdle ? DesktopPetHitZone.Bow : DesktopPetHitZone.Star;

        if (_motion.Mode == DesktopPetMode.BowIdle && distSq <= DesktopPetGeometry.BowHitRadius * DesktopPetGeometry.BowHitRadius)
            return DesktopPetHitZone.Bow;

        return DesktopPetHitZone.None;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var cx = DesktopPetGeometry.BowStageStarLocalX;
        var cy = DesktopPetGeometry.BowStageStarLocalY;
        var breatheY = _motion.BreathingOffsetY;
        var bowScale = _motion.BowScale;
        var hoverLift = _motion.HoverProgress * 0.05 * (1.0 - _motion.MorphProgress);

        // 1. Hollow Bold-Line Cat Ears perched cleanly above the triangular bow & enlarged clamping star!
        // As the star scales up to ~1.56x during ChatOpen, the ears lift smoothly so they never collide with the giant star.
        var earAnchorY = cy + breatheY - 36.0 - _motion.MorphProgress * 13.0;
        var earAnchorX = cx - _motion.InnerTipDirection * (_motion.MorphProgress * 2.0);
        var earScale = 1.0 + _motion.MorphProgress * 0.04 + hoverLift * 0.5;

        using (context.PushTransform(CreatePivotTransform(
                   earAnchorX - 20.0, earAnchorY, _motion.LeftEarTwitchDeg, earScale * _motion.SquashX, earScale * _motion.SquashY)))
        {
            context.DrawGeometry(null, CatEarInnerLinePen, LeftCatEarInnerGeom);
            context.DrawGeometry(null, CatEarOuterPen, LeftCatEarOuterGeom);
            context.DrawGeometry(null, AccentDashPen, LeftCatEarDashesGeom);
        }

        using (context.PushTransform(CreatePivotTransform(
                   earAnchorX + 20.0, earAnchorY, _motion.RightEarTwitchDeg, earScale * _motion.SquashX, earScale * _motion.SquashY)))
        {
            context.DrawGeometry(null, CatEarInnerLinePen, RightCatEarInnerGeom);
            context.DrawGeometry(null, CatEarOuterPen, RightCatEarOuterGeom);
            context.DrawGeometry(null, AccentDashPen, RightCatEarDashesGeom);
        }

        // 2. Clean Geometric Triangular Cobalt Bow (pure flat color blocks + bold outer outline, ZERO internal lines!)
        if (bowScale > 0.02)
        {
            var bowOpacity = 1.0 - SmoothStep(0.68, 1.0, _motion.BowFoldProgress);
            var combinedScaleX = bowScale * (1.0 + hoverLift) * _motion.SquashX;
            var combinedScaleY = bowScale * (1.0 + hoverLift) * _motion.SquashY;

            using (context.PushOpacity(bowOpacity))
            using (context.PushTransform(CreatePivotTransform(cx, cy + breatheY, _motion.BowRotationDeg, combinedScaleX, combinedScaleY)))
            {
                // Clean flat flaring left tail with spring sway
                using (context.PushTransform(CreateLocalPivotRotation(-5, 6, _motion.LeftTailSwayDeg)))
                    context.DrawGeometry(BowBlueFlat, BoldOutlinePen, LeftTailGeom);

                // Clean flat flaring right tail with spring sway
                using (context.PushTransform(CreateLocalPivotRotation(5, 6, _motion.RightTailSwayDeg)))
                    context.DrawGeometry(BowBlueFlat, BoldOutlinePen, RightTailGeom);

                // Clean triangular flat left & right wings (zero internal crease lines!)
                context.DrawGeometry(BowBlueFlat, BoldOutlinePen, LeftWingGeom);
                context.DrawGeometry(BowBlueFlat, BoldOutlinePen, RightWingGeom);
            }
        }

        var starX = cx + _motion.StarRecoilOffsetX * _motion.MorphProgress;
        var starY = cy + breatheY;

        // 3. Thinking minimalist dashed yellow orbit ring around the giant 4-pointed star
        if (_motion.IsThinking)
        {
            var orbitR = 30.0 + _motion.MorphProgress * 12.0;
            using (context.PushTransform(CreatePivotTransform(starX, starY, _motion.ThinkingOrbitAngleDeg, 1, 1)))
                context.DrawEllipse(null, ThinkingDashPen, new Point(0, 0), orbitR, orbitR);
        }

        // 4. RIGID Giant Clamping Flat Yellow 4-Pointed Star!
        // The entire star stays 100% geometrically solid (uniform scale, zero single-corner bending)
        // and rotates crisply by an angle during typing, deleting, and bulk pasting!
        var starScale = _motion.StarScale;
        using (context.PushTransform(CreatePivotTransform(starX, starY, _motion.StarRotationDeg, starScale, starScale)))
        {
            context.DrawGeometry(StarYellowFlat, StarOutlinePen, StarGeom);
        }

        // 5. Integrated Star Action Indicator (Send chevron takes priority whenever user has a draft — even during thinking!
        //    When thinking with an empty composer, shows the Stop square so clicking the star stops the current reply.)
        if (_motion.MorphProgress > 0.65)
        {
            if (_motion.SendArmedProgress > 0.08)
            {
                var glyphAngle = _motion.RigidStarWobbleDeg * _motion.MorphProgress;
                var glyphScale = 1.0 + Math.Max(0, _motion.PasteSurgeAmount) * 0.12;
                using (context.PushOpacity(_motion.SendArmedProgress))
                using (context.PushTransform(CreatePivotTransform(starX, starY, glyphAngle, glyphScale, glyphScale)))
                {
                    context.DrawGeometry(null, SendGlyphPen, SendArrowGeom);
                }
            }
            else if (_motion.IsThinking)
            {
                var stopRect = new Rect(starX - 7.0, starY - 7.0, 14.0, 14.0);
                context.DrawRectangle(DangerStopFlat, AccentDashPen, stopRect, 3.0, 3.0);
            }
        }

        // 6. Flat bold-line bursting yellow 4-pointed sparkle particles
        foreach (var sparkle in _motion.Sparkles)
        {
            var lifeT = sparkle.Age / sparkle.Lifetime;
            var alpha = 1.0 - SmoothStep(0.48, 1.0, lifeT);
            var scale = (sparkle.Size / 7.2) * (0.55 + 0.65 * Math.Sin(Math.Min(1.0, lifeT * 1.4) * Math.PI * 0.5));
            using (context.PushOpacity(alpha))
            using (context.PushTransform(CreatePivotTransform(cx + sparkle.X, cy + breatheY + sparkle.Y, sparkle.RotationDeg, scale, scale)))
            {
                context.DrawGeometry(StarYellowFlat, SparkleOutlinePen, SparkleGeom);
            }
        }

        // 7. Unread flat badge (when folded in bow mode and new messages arrived)
        if (_motion.UnreadCount > 0 && _motion.Mode == DesktopPetMode.BowIdle && bowScale > 0.4)
        {
            var badgeX = _motion.ExpandRight ? cx - 44 : cx + 44;
            var badgeCenter = new Point(badgeX, cy - 28 + breatheY * 0.6);
            context.DrawEllipse(BadgeDarkFlat, BadgeBorderPen, badgeCenter, 12.5, 12.5);
            var label = _motion.UnreadCount > 99 ? "99" : _motion.UnreadCount.ToString(CultureInfo.InvariantCulture);
            var formatted = new FormattedText(
                label,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Bold),
                11,
                BadgeTextLight);
            context.DrawText(formatted, new Point(badgeCenter.X - formatted.Width / 2.0, badgeCenter.Y - formatted.Height / 2.0 - 0.5));
        }
    }

    private static Matrix CreatePivotTransform(double tx, double ty, double angleDeg, double scaleX, double scaleY)
    {
        var rad = angleDeg * Math.PI / 180.0;
        return Matrix.CreateScale(scaleX, scaleY)
               * Matrix.CreateRotation(rad)
               * Matrix.CreateTranslation(tx, ty);
    }

    private static Matrix CreateLocalPivotRotation(double px, double py, double angleDeg)
    {
        var rad = angleDeg * Math.PI / 180.0;
        return Matrix.CreateTranslation(-px, -py)
               * Matrix.CreateRotation(rad)
               * Matrix.CreateTranslation(px, py);
    }

    private static double SmoothStep(double edge0, double edge1, double x)
    {
        var t = Math.Clamp((x - edge0) / (edge1 - edge0), 0, 1);
        return t * t * (3 - 2 * t);
    }

    // ---- Clean Geometric Triangular Cobalt Bow Paths (Zero Internal Lines!) ----

    private static StreamGeometry BuildWideLeftTailGeometry()
    {
        var g = new StreamGeometry();
        using var ctx = g.Open();
        // Clean straight-edged flaring ribbon wedge tucked behind the center star (zero internal lines)
        ctx.BeginFigure(new Point(-4, 4), isFilled: true);
        ctx.LineTo(new Point(-45, 39));
        ctx.LineTo(new Point(-20, 51));
        ctx.LineTo(new Point(-1, 8));
        ctx.EndFigure(isClosed: true);
        return g;
    }

    private static StreamGeometry BuildWideRightTailGeometry()
    {
        var g = new StreamGeometry();
        using var ctx = g.Open();
        ctx.BeginFigure(new Point(4, 4), isFilled: true);
        ctx.LineTo(new Point(45, 39));
        ctx.LineTo(new Point(20, 51));
        ctx.LineTo(new Point(1, 8));
        ctx.EndFigure(isClosed: true);
        return g;
    }

    private static StreamGeometry BuildTriangularLeftWingGeometry()
    {
        var g = new StreamGeometry();
        using var ctx = g.Open();
        // Crisp minimalist geometric triangle wing pointing into the center star (slightly softened outer corners, zero internal lines!)
        ctx.BeginFigure(new Point(-2, 0), isFilled: true);
        ctx.LineTo(new Point(-49.5, -21.0));
        ctx.QuadraticBezierTo(new Point(-54.5, -23.2), new Point(-54.0, -17.6));
        ctx.LineTo(new Point(-51.4, 15.6));
        ctx.QuadraticBezierTo(new Point(-51.0, 21.0), new Point(-46.0, 18.8));
        ctx.LineTo(new Point(-2, 0));
        ctx.EndFigure(isClosed: true);
        return g;
    }

    private static StreamGeometry BuildTriangularRightWingGeometry()
    {
        var g = new StreamGeometry();
        using var ctx = g.Open();
        ctx.BeginFigure(new Point(2, 0), isFilled: true);
        ctx.LineTo(new Point(49.5, -21.0));
        ctx.QuadraticBezierTo(new Point(54.5, -23.2), new Point(54.0, -17.6));
        ctx.LineTo(new Point(51.4, 15.6));
        ctx.QuadraticBezierTo(new Point(51.0, 21.0), new Point(46.0, 18.8));
        ctx.LineTo(new Point(2, 0));
        ctx.EndFigure(isClosed: true);
        return g;
    }

    private static StreamGeometry BuildMinimalSendArrow()
    {
        // Crisp minimalist launch-up arrow stamped onto the rigid yellow 4-pointed star when armed to send!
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

    private static StreamGeometry BuildStaticFourPointStar(double rx, double ry, double inner)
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

    // ---- Hollow Bold-Line Cat Ears (Line-Art Contour Only) ----

    private static StreamGeometry BuildLeftCatEarOuter()
    {
        var g = new StreamGeometry();
        using var ctx = g.Open();
        ctx.BeginFigure(new Point(-26, 4), isFilled: false);
        ctx.QuadraticBezierTo(new Point(-30, -16), new Point(-20, -32));
        ctx.QuadraticBezierTo(new Point(-3, -24), new Point(6, -6));
        ctx.EndFigure(isClosed: false);
        return g;
    }

    private static StreamGeometry BuildLeftCatEarInner()
    {
        var g = new StreamGeometry();
        using var ctx = g.Open();
        ctx.BeginFigure(new Point(-18, -1), isFilled: false);
        ctx.QuadraticBezierTo(new Point(-20, -14), new Point(-15, -21));
        ctx.QuadraticBezierTo(new Point(-7, -15), new Point(-3, -6));
        ctx.EndFigure(isClosed: false);
        return g;
    }

    private static StreamGeometry BuildLeftCatEarDashes()
    {
        var g = new StreamGeometry();
        using var ctx = g.Open();
        ctx.BeginFigure(new Point(-32, -19), isFilled: false);
        ctx.LineTo(new Point(-25, -17));
        ctx.EndFigure(isClosed: false);
        ctx.BeginFigure(new Point(-33, -12), isFilled: false);
        ctx.LineTo(new Point(-26, -11));
        ctx.EndFigure(isClosed: false);
        return g;
    }

    private static StreamGeometry BuildRightCatEarOuter()
    {
        var g = new StreamGeometry();
        using var ctx = g.Open();
        ctx.BeginFigure(new Point(26, 4), isFilled: false);
        ctx.QuadraticBezierTo(new Point(30, -16), new Point(20, -32));
        ctx.QuadraticBezierTo(new Point(3, -24), new Point(-6, -6));
        ctx.EndFigure(isClosed: false);
        return g;
    }

    private static StreamGeometry BuildRightCatEarInner()
    {
        var g = new StreamGeometry();
        using var ctx = g.Open();
        ctx.BeginFigure(new Point(18, -1), isFilled: false);
        ctx.QuadraticBezierTo(new Point(20, -14), new Point(15, -21));
        ctx.QuadraticBezierTo(new Point(7, -15), new Point(3, -6));
        ctx.EndFigure(isClosed: false);
        return g;
    }

    private static StreamGeometry BuildRightCatEarDashes()
    {
        var g = new StreamGeometry();
        using var ctx = g.Open();
        ctx.BeginFigure(new Point(32, -19), isFilled: false);
        ctx.LineTo(new Point(25, -17));
        ctx.EndFigure(isClosed: false);
        ctx.BeginFigure(new Point(33, -12), isFilled: false);
        ctx.LineTo(new Point(26, -11));
        ctx.EndFigure(isClosed: false);
        return g;
    }
}
