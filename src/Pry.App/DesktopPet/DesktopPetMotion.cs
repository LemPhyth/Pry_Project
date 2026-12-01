using Avalonia;

namespace Pry.App.DesktopPet;

public enum DesktopPetMode
{
    BowIdle = 0,
    ChatOpen = 1
}

/// <summary>
/// Dynamic physical HWND viewport footprint projected onto the virtual 528x456 logical pet canvas.
/// Keeps the collapsed idle OS window tightly wrapped around just the bow + cat ears + hover buttons (152x196)
/// instead of occupying the full expanded chat rectangle over underlying desktop applications.
/// </summary>
public enum DesktopPetViewportMode
{
    CompactIdle = 0,
    ToastCompact = 1,
    ChatExpanded = 2
}

public enum DesktopPetHitZone
{
    None = 0,
    Star = 1,
    Bow = 2,
    QuickActions = 3,
    InputBar = 4,
    FloatingBubbles = 5,
    AttachmentStrip = 6,
    StickerTray = 7,
    ToastBubble = 8
}

public readonly record struct DesktopPetSparkle(
    double X,
    double Y,
    double Vx,
    double Vy,
    double Size,
    double RotationDeg,
    double SpinDegPerSec,
    double Age,
    double Lifetime);

public readonly record struct FloatingBubbleVisual(double Opacity, double Scale);

/// <summary>
/// Critically/lightly damped spring scalar driven by bounded real-time elapsed seconds.
/// </summary>
public struct SpringScalar
{
    public double Value { get; private set; }
    public double Velocity { get; private set; }

    public SpringScalar(double initial)
    {
        Value = initial;
        Velocity = 0;
    }

    public void Snap(double value)
    {
        Value = value;
        Velocity = 0;
    }

    public void Impulse(double deltaVelocity) => Velocity += deltaVelocity;

    public double Advance(double dt, double target, double stiffness, double damping)
    {
        var force = (target - Value) * stiffness - Velocity * damping;
        Velocity += force * dt;
        Value += Velocity * dt;
        if (Math.Abs(target - Value) < 0.0005 && Math.Abs(Velocity) < 0.0005)
        {
            Value = target;
            Velocity = 0;
        }
        return Value;
    }
}

/// <summary>
/// Pure-C# deterministic motion &amp; state controller for Pry's flat bold-line bow + line-art cat-ears desktop pet.
/// Includes:
/// - Bounded real-time substeps (&lt;= 50ms substep, &lt;= 250ms per-frame catch-up) &amp; per-state FPS throttling.
/// - Giant clamping 4-pointed star scaling during ChatOpen (matching headband hairpin proportions).
/// - Distinct RIGID whole-star rotational &amp; recoil physics for Typing (alternating crisp angular ticks + tiny forward tap),
///   Deleting (consistent downward rigid tilt + stiff mechanical micro-shiver + horizontal pullback away from bar),
///   and Bulk Paste (dramatic rigid angular whip + uniform scale surge + stamp kick + sparkle burst).
/// </summary>
public sealed class DesktopPetMotionController
{
    public const double MaxSubstepSeconds = 0.05;
    public const double MaxFrameCatchupSeconds = 0.25;

    private SpringScalar _morph = new(0);
    private SpringScalar _hover = new(0);
    private SpringScalar _squash = new(0);
    private SpringScalar _tilt = new(0);
    private SpringScalar _leftTail = new(0);
    private SpringScalar _rightTail = new(0);
    private SpringScalar _leftEar = new(0);
    private SpringScalar _rightEar = new(0);
    private SpringScalar _starBonusSpin = new(0);
    private SpringScalar _bowBonusSpin = new(0);
    private SpringScalar _toastSlide = new(0);

    // Rigid whole-star rotational & recoil springs (type / delete / bulk paste — zero soft corner bending!)
    private SpringScalar _starTickAngle = new(0);
    private SpringScalar _starShiver = new(0);
    private SpringScalar _starRecoilX = new(0);
    private SpringScalar _starPop = new(0);
    private SpringScalar _pasteSurge = new(0);
    private SpringScalar _sendArmed = new(0);

    private readonly List<DesktopPetSparkle> _sparkles = [];
    private readonly Random _random;
    private double _elapsed;
    private double _nextIdleEarTwitchAt = 3.2;
    private double _dragVelocityX;
    private double _dragVelocityY;
    private double _toastRemainingSeconds;
    private double _pokePulseRemaining;
    private double _typingPulseRemaining;
    private double _replyPulseRemaining;
    private double _twirlTargetDeg;
    private double _starSpinTargetDeg;
    private int _rapidBowClicks;
    private double _lastBowClickTime = -10;
    private int _typingPolarity = 1;
    private int _typingStrokeCounter;
    private int _deleteTick;

    public DesktopPetMotionController(int? seed = null)
    {
        _random = seed is { } s ? new Random(s) : new Random();
    }

    public DesktopPetMode Mode { get; private set; } = DesktopPetMode.BowIdle;
    public bool ExpandRight { get; set; }
    public bool IsHovered { get; set; }
    public bool IsDragging { get; private set; }
    public bool IsThinking { get; set; }
    public bool HasDraftToSend { get; set; }
    public long UnreadCount { get; set; }
    public double ElapsedSeconds => _elapsed;
    public bool IsPokeActive => _pokePulseRemaining > 0;
    public bool IsTypingActive => _typingPulseRemaining > 0;
    public bool IsReplyActive => _replyPulseRemaining > 0;

    /// <summary>-1 when input bar expands left (left star point clamps the bar); +1 when expanding right.</summary>
    public double InnerTipDirection => ExpandRight ? 1.0 : -1.0;

    public double MorphProgress => Math.Clamp(_morph.Value, 0, 1);
    public double HoverProgress => Math.Clamp(_hover.Value, 0, 1);
    public double ToastProgress => Math.Clamp(_toastSlide.Value, 0, 1);
    public double SendArmedProgress => Math.Clamp(_sendArmed.Value, 0, 1);
    public bool IsToastVisible => _toastRemainingSeconds > 0 || ToastProgress > 0.02;

    /// <summary>Normalized 0..1 tuck progress for the flat cobalt bow wings &amp; wide tails.</summary>
    public double BowFoldProgress => EaseInOutCubic(Math.Clamp(MorphProgress / 0.62, 0, 1));

    /// <summary>Normalized 0..1 slide-out reveal progress for the thick black input bar &amp; transparent floating bubbles.</summary>
    public double ChatSlideProgress => EaseOutBackSoft(Math.Clamp((MorphProgress - 0.18) / 0.82, 0, 1));

    public double BowScale => Math.Max(0, 1.0 - BowFoldProgress);
    public double TiltDeg => _tilt.Value;

    public double BowRotationDeg =>
        BowFoldProgress * 180.0 + _bowBonusSpin.Value + _tilt.Value;

    public double StarRotationDeg =>
        BowFoldProgress * 180.0
        + _starBonusSpin.Value
        + RigidStarWobbleDeg * MorphProgress
        + (IsThinking ? Math.Sin(_elapsed * 4.2) * 14.0 : 0)
        + _tilt.Value * 0.22;

    /// <summary>
    /// Enlarges dramatically during ChatOpen (~1.56x) so the rigid yellow 4-pointed star boldly clamps the black headband bar!
    /// Uses strictly uniform scaling so the star always feels solid and hard.
    /// </summary>
    public double StarScale
    {
        get
        {
            var baseScale = 1.0
                            + MorphProgress * 0.56
                            + SendArmedProgress * 0.06
                            + HoverProgress * 0.05 * (1.0 - MorphProgress)
                            + Math.Clamp(_starPop.Value, -0.10, 0.14)
                            + PasteSurgeAmount * 0.15;
            var thinkingPulse = IsThinking ? Math.Sin(_elapsed * 5.2) * 0.05 : 0;
            var unreadPulse = UnreadCount > 0 && Mode == DesktopPetMode.BowIdle ? Math.Sin(_elapsed * 4.0) * 0.04 : 0;
            return Math.Max(0.5, baseScale + thinkingPulse + unreadPulse);
        }
    }

    public double SquashX => 1.0 + _squash.Value * 0.16;
    public double SquashY => 1.0 - _squash.Value * 0.14;

    public double BreathingOffsetY =>
        (1.0 - MorphProgress * 0.72) * Math.Sin(_elapsed * 2.2) * 2.6;

    public double LeftTailSwayDeg =>
        _leftTail.Value + (1.0 - MorphProgress) * Math.Sin(_elapsed * 1.9 + 0.4) * 3.0;

    public double RightTailSwayDeg =>
        _rightTail.Value - (1.0 - MorphProgress) * Math.Sin(_elapsed * 1.9 + 1.1) * 3.0;

    public double LeftEarTwitchDeg =>
        _leftEar.Value + _tilt.Value * 0.42 - HoverProgress * 4.0;

    public double RightEarTwitchDeg =>
        _rightEar.Value + _tilt.Value * 0.42 + HoverProgress * 4.0;

    // Rigid whole-star angular & recoil telemetry (entire star rotates as a solid body!)
    public double TypingTickAngleDeg => Math.Clamp(_starTickAngle.Value, -40.0, 40.0);
    public double StarShiverDeg => Math.Clamp(_starShiver.Value, -12.0, 12.0);
    public double RigidStarWobbleDeg => Math.Clamp(TypingTickAngleDeg + StarShiverDeg, -44.0, 44.0);
    public double StarRecoilOffsetX => Math.Clamp(_starRecoilX.Value, -10.0, 10.0);
    public double PasteSurgeAmount => Math.Clamp(_pasteSurge.Value, -0.2, 1.5);

    public double ThinkingOrbitAngleDeg => (_elapsed * 95.0) % 360.0;
    public IReadOnlyList<DesktopPetSparkle> Sparkles => _sparkles;

    public void SetMode(DesktopPetMode mode)
    {
        if (Mode == mode) return;
        Mode = mode;
        _squash.Impulse(mode == DesktopPetMode.ChatOpen ? 5.2 : -4.2);
        _leftEar.Impulse(mode == DesktopPetMode.ChatOpen ? -130 : 95);
        _rightEar.Impulse(mode == DesktopPetMode.ChatOpen ? 130 : -95);
        if (mode == DesktopPetMode.ChatOpen)
        {
            _toastRemainingSeconds = 0;
            EmitSparkles(6, radius: 22);
        }
        else
        {
            EmitSparkles(4, radius: 14);
        }
    }

    public void ToggleMode() =>
        SetMode(Mode == DesktopPetMode.BowIdle ? DesktopPetMode.ChatOpen : DesktopPetMode.BowIdle);

    /// <summary>
    /// Typing character input: crisp alternating rigid rotational tick of the ENTIRE 4-pointed star
    /// (like a solid pointer badge rocking ~±16° on a spring pin) + subtle forward tap &amp; tiny rigid scale pop.
    /// </summary>
    public void TriggerTypingInput(int addedChars = 1)
    {
        _typingPulseRemaining = Math.Max(_typingPulseRemaining, 0.45);
        var mag = Math.Clamp(addedChars, 1, 6);
        _typingPolarity = -_typingPolarity;
        _typingStrokeCounter++;

        _starTickAngle.Impulse(_typingPolarity * (460.0 + mag * 42.0));
        _starRecoilX.Impulse(InnerTipDirection * (52.0 + mag * 8.0));
        _starPop.Impulse(1.2 + mag * 0.16);

        if (ExpandRight) _rightEar.Impulse(65.0);
        else _leftEar.Impulse(-65.0);

        if (_typingStrokeCounter % 4 == 0)
            EmitSparklesAtTip(2);
    }

    /// <summary>
    /// Deleting / backspacing text: distinct rigid reverse recoil — consistent downward rigid tilt of the clamping point (~20°),
    /// stiff high-frequency mechanical micro-shiver, horizontal pullback AWAY from the input bar, and taut rigid shrink.
    /// </summary>
    public void TriggerTypingDelete(int removedChars = 1)
    {
        _typingPulseRemaining = Math.Max(_typingPulseRemaining, 0.45);
        var mag = Math.Clamp(removedChars, 1, 10);
        _deleteTick++;

        // InnerTipDirection * positive angle always tilts the bar-clamping tip DOWNWARD (-deg in left mode, +deg in right mode)
        _starTickAngle.Impulse(InnerTipDirection * (560.0 + mag * 40.0));
        _starShiver.Impulse((_deleteTick % 2 == 0 ? 1.0 : -1.0) * (460.0 + mag * 30.0));
        _starRecoilX.Impulse(-InnerTipDirection * (230.0 + mag * 22.0));
        _starPop.Impulse(-1.75);

        if (ExpandRight) _rightEar.Impulse(-85.0);
        else _leftEar.Impulse(85.0);
    }

    /// <summary>
    /// Pasting bulk text: dramatic rigid whole-star whip/overload rock (~±36°) + bold uniform scale surge +
    /// strong forward stamp jolt into the headband bar + both cat ears perk + yellow mini-star burst!
    /// </summary>
    public void TriggerBulkPaste(int pastedChars)
    {
        _typingPulseRemaining = Math.Max(_typingPulseRemaining, 0.65);
        var boost = Math.Clamp(pastedChars / 16.0, 1.0, 2.0);
        _starTickAngle.Impulse((_typingPolarity == 1 ? 1.0 : -1.0) * (1080.0 * boost));
        _typingPolarity = -_typingPolarity;
        _starRecoilX.Impulse(InnerTipDirection * (250.0 * boost));
        _pasteSurge.Impulse(11.0 * Math.Min(boost, 1.45));
        _starPop.Impulse(3.0);
        _leftEar.Impulse(-225.0);
        _rightEar.Impulse(225.0);
        EmitSparklesAtTip(9);
    }

    /// <summary>Satisfying rigid half-turn send kick when clicking the yellow 4-pointed star to send a message.</summary>
    public void TriggerStarSendBurst()
    {
        _starSpinTargetDeg += 180.0;
        _starPop.Impulse(3.0);
        _starRecoilX.Impulse(InnerTipDirection * 110.0);
        _leftEar.Impulse(-150.0);
        _rightEar.Impulse(150.0);
        EmitSparkles(8, radius: 28);
    }

    /// <summary>
    /// Extra playful bow interaction: bouncy flutter + ear flick on 1st/2nd click, celebratory 360° twirl on 3rd rapid click!
    /// </summary>
    public bool TriggerBowPlayfulTap()
    {
        _pokePulseRemaining = Math.Max(_pokePulseRemaining, 0.85);
        if (_elapsed - _lastBowClickTime < 1.1) _rapidBowClicks++;
        else _rapidBowClicks = 1;
        _lastBowClickTime = _elapsed;

        if (_rapidBowClicks >= 3)
        {
            _rapidBowClicks = 0;
            _twirlTargetDeg += 360.0;
            _starSpinTargetDeg -= 180.0;
            _squash.Impulse(7.2);
            _leftTail.Impulse(180);
            _rightTail.Impulse(-180);
            _leftEar.Impulse(-190);
            _rightEar.Impulse(190);
            EmitSparkles(9, radius: 26);
            return true;
        }

        _squash.Impulse(5.0);
        _tilt.Impulse(_rapidBowClicks % 2 == 0 ? 140 : -140);
        _leftTail.Impulse(90);
        _rightTail.Impulse(-90);
        if (_rapidBowClicks % 2 == 0) _rightEar.Impulse(165);
        else _leftEar.Impulse(-165);
        EmitSparkles(5, radius: 20);
        return false;
    }

    public void TriggerPokeBounce()
    {
        _pokePulseRemaining = Math.Max(_pokePulseRemaining, 1.05);
        _squash.Impulse(7.8);
        _starSpinTargetDeg += 180.0;
        _starPop.Impulse(2.4);
        _leftTail.Impulse(-130);
        _rightTail.Impulse(130);
        _leftEar.Impulse(-210);
        _rightEar.Impulse(210);
        EmitSparkles(7, radius: 24);
    }

    public void TriggerIncomingMessagePop(double toastSeconds = 5.5)
    {
        _replyPulseRemaining = Math.Max(_replyPulseRemaining, 1.45);
        _squash.Impulse(-4.8);
        _leftEar.Impulse(-140);
        _rightEar.Impulse(140);
        EmitSparkles(5, radius: 22);
        if (Mode == DesktopPetMode.BowIdle)
            _toastRemainingSeconds = Math.Max(_toastRemainingSeconds, toastSeconds);
    }

    public void ShowToast(double seconds = 4.5)
    {
        if (Mode == DesktopPetMode.BowIdle)
            _toastRemainingSeconds = Math.Max(_toastRemainingSeconds, seconds);
    }

    public void DismissToast() => _toastRemainingSeconds = 0;

    public void BeginDrag()
    {
        IsDragging = true;
        _dragVelocityX = 0;
        _dragVelocityY = 0;
        _squash.Impulse(-3.0);
        _leftEar.Impulse(90);
        _rightEar.Impulse(-90);
    }

    public void UpdateDragDelta(double dx, double dy, double dtSeconds)
    {
        if (!IsDragging) return;
        var dt = Math.Max(0.008, Math.Min(dtSeconds, 0.1));
        var vx = dx / dt;
        var vy = dy / dt;
        _dragVelocityX = _dragVelocityX * 0.55 + vx * 0.45;
        _dragVelocityY = _dragVelocityY * 0.55 + vy * 0.45;
    }

    public void EndDrag()
    {
        if (!IsDragging) return;
        IsDragging = false;
        _squash.Impulse(4.4);
        _leftTail.Impulse(Math.Clamp(-_dragVelocityX * 0.14, -140, 140));
        _rightTail.Impulse(Math.Clamp(-_dragVelocityX * 0.14, -140, 140));
        _leftEar.Impulse(-110);
        _rightEar.Impulse(110);
        _dragVelocityX = 0;
        _dragVelocityY = 0;
    }

    public void Advance(double elapsedSeconds)
    {
        if (elapsedSeconds <= 0 || double.IsNaN(elapsedSeconds) || double.IsInfinity(elapsedSeconds))
            return;

        var remaining = Math.Min(elapsedSeconds, MaxFrameCatchupSeconds);
        while (remaining > 0.0001)
        {
            var step = Math.Min(remaining, MaxSubstepSeconds);
            Step(step);
            remaining -= step;
        }
    }

    public int RecommendedFrameIntervalMs(bool isWindowVisible)
    {
        if (!isWindowVisible) return 0;
        var activeMotion =
            IsDragging ||
            IsThinking ||
            _sparkles.Count > 0 ||
            Math.Abs(_morph.Velocity) > 0.01 ||
            Math.Abs(_morph.Value - (Mode == DesktopPetMode.ChatOpen ? 1.0 : 0.0)) > 0.004 ||
            Math.Abs(_squash.Value) > 0.005 ||
            Math.Abs(_squash.Velocity) > 0.01 ||
            Math.Abs(_starTickAngle.Value) > 0.15 ||
            Math.Abs(_starTickAngle.Velocity) > 0.5 ||
            Math.Abs(_starShiver.Value) > 0.08 ||
            Math.Abs(_starShiver.Velocity) > 0.4 ||
            Math.Abs(_starRecoilX.Value) > 0.06 ||
            Math.Abs(_starRecoilX.Velocity) > 0.3 ||
            Math.Abs(_starPop.Value) > 0.004 ||
            Math.Abs(_starPop.Velocity) > 0.01 ||
            Math.Abs(_pasteSurge.Value) > 0.01 ||
            Math.Abs(_sendArmed.Velocity) > 0.01 ||
            Math.Abs(_leftEar.Velocity) > 0.8 ||
            Math.Abs(_rightEar.Velocity) > 0.8 ||
            Math.Abs(_bowBonusSpin.Value - _twirlTargetDeg) > 0.25 ||
            Math.Abs(_starBonusSpin.Value - _starSpinTargetDeg) > 0.25 ||
            Math.Abs(_toastSlide.Velocity) > 0.01 ||
            Math.Abs(_hover.Velocity) > 0.01;
        return activeMotion ? 16 : 33;
    }

    private void Step(double dt)
    {
        _elapsed += dt;

        // Cute occasional idle cat-ear twitch
        if (_elapsed >= _nextIdleEarTwitchAt)
        {
            _nextIdleEarTwitchAt = _elapsed + 3.6 + _random.NextDouble() * 4.2;
            if (!IsDragging)
            {
                if (_random.Next(2) == 0) _leftEar.Impulse(-145);
                else _rightEar.Impulse(145);
            }
        }

        var morphTarget = Mode == DesktopPetMode.ChatOpen ? 1.0 : 0.0;
        _morph.Advance(dt, morphTarget, stiffness: 165, damping: 21);

        var hoverTarget = IsHovered && Mode == DesktopPetMode.BowIdle && !IsDragging ? 1.0 : 0.0;
        _hover.Advance(dt, hoverTarget, stiffness: 210, damping: 24);

        var armedTarget = Mode == DesktopPetMode.ChatOpen && HasDraftToSend ? 1.0 : 0.0;
        _sendArmed.Advance(dt, armedTarget, stiffness: 220, damping: 22);

        _squash.Advance(dt, 0.0, stiffness: 280, damping: 16);

        // Rigid whole-star rotational & recoil springs (crisp hard-enamel feel, clearly readable angle!)
        _starTickAngle.Advance(dt, 0.0, stiffness: 340, damping: 14.5);
        _starShiver.Advance(dt, 0.0, stiffness: 1100, damping: 15.0);
        _starRecoilX.Advance(dt, 0.0, stiffness: 340, damping: 16.0);
        _starPop.Advance(dt, 0.0, stiffness: 380, damping: 18.0);
        _pasteSurge.Advance(dt, 0.0, stiffness: 180, damping: 12.5);

        var dragTiltTarget = IsDragging ? Math.Clamp(_dragVelocityX * 0.022, -16, 16) : 0.0;
        _tilt.Advance(dt, dragTiltTarget, stiffness: 160, damping: 15);

        var tailLagTarget = IsDragging ? Math.Clamp(-_dragVelocityX * 0.038 + _dragVelocityY * 0.01, -24, 24) : 0.0;
        _leftTail.Advance(dt, tailLagTarget, stiffness: 110, damping: 11);
        _rightTail.Advance(dt, tailLagTarget, stiffness: 115, damping: 11.5);

        _leftEar.Advance(dt, 0.0, stiffness: 220, damping: 15);
        _rightEar.Advance(dt, 0.0, stiffness: 220, damping: 15);

        _bowBonusSpin.Advance(dt, _twirlTargetDeg, stiffness: 135, damping: 16);
        _starBonusSpin.Advance(dt, _starSpinTargetDeg, stiffness: 175, damping: 18);

        if (_toastRemainingSeconds > 0)
            _toastRemainingSeconds = Math.Max(0, _toastRemainingSeconds - dt);
        if (_pokePulseRemaining > 0)
            _pokePulseRemaining = Math.Max(0, _pokePulseRemaining - dt);
        if (_typingPulseRemaining > 0)
            _typingPulseRemaining = Math.Max(0, _typingPulseRemaining - dt);
        if (_replyPulseRemaining > 0)
            _replyPulseRemaining = Math.Max(0, _replyPulseRemaining - dt);
        var toastTarget = _toastRemainingSeconds > 0 && Mode == DesktopPetMode.BowIdle ? 1.0 : 0.0;
        _toastSlide.Advance(dt, toastTarget, stiffness: 180, damping: 22);

        if (!IsDragging)
        {
            _dragVelocityX *= Math.Max(0, 1 - dt * 10);
            _dragVelocityY *= Math.Max(0, 1 - dt * 10);
        }

        for (var i = _sparkles.Count - 1; i >= 0; i--)
        {
            var s = _sparkles[i];
            var nextAge = s.Age + dt;
            if (nextAge >= s.Lifetime)
            {
                _sparkles.RemoveAt(i);
                continue;
            }
            var drag = Math.Max(0.2, 1.0 - dt * 2.4);
            _sparkles[i] = s with
            {
                X = s.X + s.Vx * dt,
                Y = s.Y + s.Vy * dt,
                Vx = s.Vx * drag,
                Vy = (s.Vy + 22.0 * dt) * drag,
                RotationDeg = s.RotationDeg + s.SpinDegPerSec * dt,
                Age = nextAge
            };
        }
    }

    private void EmitSparkles(int count, double radius)
    {
        for (var i = 0; i < count && _sparkles.Count < 24; i++)
        {
            var angle = _random.NextDouble() * Math.PI * 2.0;
            var speed = 44.0 + _random.NextDouble() * 58.0;
            var startR = radius * (0.45 + _random.NextDouble() * 0.55);
            _sparkles.Add(new DesktopPetSparkle(
                X: Math.Cos(angle) * startR,
                Y: Math.Sin(angle) * startR,
                Vx: Math.Cos(angle) * speed,
                Vy: Math.Sin(angle) * speed - 18.0,
                Size: 5.2 + _random.NextDouble() * 4.2,
                RotationDeg: _random.NextDouble() * 90.0,
                SpinDegPerSec: (_random.NextDouble() - 0.5) * 240.0,
                Age: 0,
                Lifetime: 0.42 + _random.NextDouble() * 0.34));
        }
    }

    private void EmitSparklesAtTip(int count)
    {
        var dir = InnerTipDirection;
        var originX = dir * (28.0 + MorphProgress * 10.0);
        for (var i = 0; i < count && _sparkles.Count < 24; i++)
        {
            var spreadAngle = (dir < 0 ? Math.PI : 0.0) + (_random.NextDouble() - 0.5) * 1.45;
            var speed = 52.0 + _random.NextDouble() * 68.0;
            _sparkles.Add(new DesktopPetSparkle(
                X: originX + (_random.NextDouble() - 0.5) * 8.0,
                Y: (_random.NextDouble() - 0.5) * 10.0,
                Vx: Math.Cos(spreadAngle) * speed,
                Vy: Math.Sin(spreadAngle) * speed - 14.0,
                Size: 4.4 + _random.NextDouble() * 3.8,
                RotationDeg: _random.NextDouble() * 90.0,
                SpinDegPerSec: (_random.NextDouble() - 0.5) * 280.0,
                Age: 0,
                Lifetime: 0.36 + _random.NextDouble() * 0.28));
        }
    }

    private static double EaseInOutCubic(double t) =>
        t < 0.5 ? 4 * t * t * t : 1 - Math.Pow(-2 * t + 2, 3) / 2;

    private static double EaseOutBackSoft(double t)
    {
        const double c1 = 0.72;
        const double c3 = c1 + 1.0;
        return Math.Clamp(1.0 + c3 * Math.Pow(t - 1.0, 3) + c1 * Math.Pow(t - 1.0, 2), 0, 1.03);
    }
}

/// <summary>
/// Whole-bubble floating layout &amp; progressive transparency falloff so recent chat bubbles
/// float organically in open space above the black input bar with ZERO harsh rectangular clipping.
/// </summary>
public static class DesktopPetBubbleLayout
{
    public const int DefaultMaxVisibleBubbles = 5;

    public static FloatingBubbleVisual ComputeVisual(int indexFromBottom) => indexFromBottom switch
    {
        <= 0 => new FloatingBubbleVisual(1.00, 1.00),
        1 => new FloatingBubbleVisual(0.95, 0.99),
        2 => new FloatingBubbleVisual(0.84, 0.97),
        3 => new FloatingBubbleVisual(0.66, 0.95),
        4 => new FloatingBubbleVisual(0.46, 0.92),
        _ => new FloatingBubbleVisual(0.28, 0.90)
    };

    public static (int StartIndex, int Count, bool NeedsSoftFeather) SelectWholeWindow(
        IReadOnlyList<double> estimatedHeights,
        double maxSkyHeight,
        int scrollOffsetFromBottom = 0,
        int maxCount = DefaultMaxVisibleBubbles,
        double bubbleSpacing = 8.0)
    {
        if (estimatedHeights.Count == 0) return (0, 0, false);

        var clampedScroll = Math.Clamp(scrollOffsetFromBottom, 0, Math.Max(0, estimatedHeights.Count - 1));
        var endExclusive = estimatedHeights.Count - clampedScroll;
        var usedHeight = 0.0;
        var count = 0;

        for (var i = endExclusive - 1; i >= 0 && count < maxCount; i--)
        {
            var h = Math.Max(28.0, estimatedHeights[i]);
            var nextHeight = count == 0 ? h : usedHeight + bubbleSpacing + h;
            if (count > 0 && nextHeight > maxSkyHeight)
                break;
            usedHeight = nextHeight;
            count++;
        }

        if (count == 0) count = 1;
        var startIndex = Math.Max(0, endExclusive - count);
        var needsFeather = usedHeight > maxSkyHeight * 0.92;
        return (startIndex, count, needsFeather);
    }

    public static double EstimateBubbleHeight(string? text, bool hasImage, bool hasSticker)
    {
        if (hasSticker && string.IsNullOrWhiteSpace(text)) return 88.0;
        var h = 24.0;
        if (hasImage) h += 116.0;
        if (hasSticker) h += 78.0;
        if (!string.IsNullOrWhiteSpace(text))
        {
            var trimmed = text.Trim();
            var explicitLines = trimmed.Split('\n');
            var wrappedLines = 0;
            foreach (var line in explicitLines)
                wrappedLines += Math.Max(1, (int)Math.Ceiling(Math.Max(1, line.Length) / 17.0));
            h += Math.Min(wrappedLines, 6) * 19.5;
        }
        return Math.Clamp(h, 38.0, 210.0);
    }
}

/// <summary>
/// Symmetrically mirrored logical layout, hit-test geometry, and DPI-aware screen clamping
/// supporting BOTH Left-expanding (default, anchor on right) and Right-expanding (anchor on left) modes.
/// </summary>
public static class DesktopPetGeometry
{
    public const double CanvasWidth = 528;
    public const double CanvasHeight = 456;

    public const double BowStageWidth = 152;
    public const double BowStageHeight = 172;
    public const double BowStageTop = 236;
    public const double BowStageStarLocalX = 76;
    public const double BowStageStarLocalY = 108;

    public const double StarIdleHitRadius = 25;
    public const double StarChatHitRadius = 36;
    public const double BowHitRadius = 60;

    private static double MirrorX(double leftX, double width, bool expandRight) =>
        expandRight ? CanvasWidth - leftX - width : leftX;

    public static double GetBowStageLeft(bool expandRight = false) =>
        MirrorX(368, BowStageWidth, expandRight); // Left-mode: 368; Right-mode: 8

    public static Point GetStarCenter(bool expandRight = false) =>
        new(GetBowStageLeft(expandRight) + BowStageStarLocalX, BowStageTop + BowStageStarLocalY); // (444, 344) vs (84, 344)

    public static Point StarCenter => GetStarCenter(false);

    /// <summary>Thick matte-black headband input bar tucking ~28px under the enlarged clamping 4-pointed star.</summary>
    public static Rect GetInputBarRect(bool expandRight = false) =>
        new(MirrorX(18, 426, expandRight), 318, 426, 52);

    public static Rect InputBarRect => GetInputBarRect(false);

    /// <summary>Transparent floating bubbles zone directly above the black bar (cleanly clears the hollow cat ears).</summary>
    public static Rect GetFloatingBubblesMaxRect(bool expandRight = false) =>
        new(MirrorX(18, 368, expandRight), 12, 368, 300);

    public static Rect FloatingBubblesMaxRect => GetFloatingBubblesMaxRect(false);

    public static Rect GetAttachmentStripRect(bool expandRight = false) =>
        new(MirrorX(20, 366, expandRight), 276, 366, 38);

    public static Rect AttachmentStripRect => GetAttachmentStripRect(false);

    public static Rect GetStickerTrayRect(bool expandRight = false) =>
        new(MirrorX(20, 364, expandRight), 82, 364, 230);

    public static Rect StickerTrayRect => GetStickerTrayRect(false);

    public static Rect GetToastRect(bool expandRight = false) =>
        new(MirrorX(64, 304, expandRight), 302, 304, 72);

    public static Rect ToastRect => GetToastRect(false);

    public static Rect GetQuickActionsRect(bool expandRight = false) =>
        new(MirrorX(382, 124, expandRight), 408, 124, 38);

    public static Rect QuickActionsRect => GetQuickActionsRect(false);

    /// <summary>
    /// Logical sub-rectangle of the 528x456 virtual canvas exposed as the actual OS window bounds.
    /// - CompactIdle: 152x196 wrapping ONLY the cat ears + triangular bow + hover orbital buttons (~12% of full area!).
    /// - ToastCompact: 464x196 wrapping the bow + brief horizontal mini-toast without invading the upper sky.
    /// - ChatExpanded: full 528x456 for the black headband input bar, floating bubbles, attachments &amp; sticker tray.
    /// </summary>
    public static Rect GetViewportRect(DesktopPetViewportMode viewportMode, bool expandRight = false) => viewportMode switch
    {
        DesktopPetViewportMode.CompactIdle => new Rect(MirrorX(368, 152, expandRight), 256, 152, 196),
        DesktopPetViewportMode.ToastCompact => new Rect(MirrorX(56, 464, expandRight), 256, 464, 196),
        _ => new Rect(0, 0, CanvasWidth, CanvasHeight)
    };

    public static DesktopPetViewportMode ResolveViewportMode(
        DesktopPetMode mode,
        double chatSlideProgress,
        bool toastVisible,
        bool dragFileOver)
    {
        if (mode == DesktopPetMode.ChatOpen || chatSlideProgress > 0.015 || dragFileOver)
            return DesktopPetViewportMode.ChatExpanded;
        if (toastVisible)
            return DesktopPetViewportMode.ToastCompact;
        return DesktopPetViewportMode.CompactIdle;
    }

    /// <summary>
    /// Computes the new OS window top-left position when switching viewport mode, scale, or expand direction
    /// so the pet's center 4-pointed star stays pinned to the exact same physical screen pixel.
    /// </summary>
    public static PixelPoint TranslatePositionKeepingStarAnchor(
        PixelPoint oldWindowPosition,
        DesktopPetViewportMode oldViewportMode,
        bool oldExpandRight,
        double oldPetScale,
        DesktopPetViewportMode newViewportMode,
        bool newExpandRight,
        double newPetScale,
        double renderScaling)
    {
        var oldViewport = GetViewportRect(oldViewportMode, oldExpandRight);
        var newViewport = GetViewportRect(newViewportMode, newExpandRight);
        var oldStarLocal = GetStarCenter(oldExpandRight) - oldViewport.TopLeft;
        var newStarLocal = GetStarCenter(newExpandRight) - newViewport.TopLeft;

        var oldFactor = Math.Max(0.1, renderScaling * oldPetScale);
        var newFactor = Math.Max(0.1, renderScaling * newPetScale);

        var starScreenX = oldWindowPosition.X + (int)Math.Round(oldStarLocal.X * oldFactor);
        var starScreenY = oldWindowPosition.Y + (int)Math.Round(oldStarLocal.Y * oldFactor);

        return new PixelPoint(
            starScreenX - (int)Math.Round(newStarLocal.X * newFactor),
            starScreenY - (int)Math.Round(newStarLocal.Y * newFactor));
    }

    public static DesktopPetHitZone HitTest(
        double logicalX,
        double logicalY,
        DesktopPetMode mode,
        double chatSlideProgress,
        bool quickActionsVisible,
        bool toastVisible,
        double activeBubblesHeight = 0,
        bool attachmentStripVisible = false,
        bool stickerTrayVisible = false,
        bool dragFileOver = false,
        bool expandRight = false)
    {
        var pt = new Point(logicalX, logicalY);
        var star = GetStarCenter(expandRight);
        var dx = logicalX - star.X;
        var dy = logicalY - star.Y;
        var distSq = dx * dx + dy * dy;

        var starRadius = mode == DesktopPetMode.ChatOpen ? StarChatHitRadius : StarIdleHitRadius;
        if (distSq <= starRadius * starRadius)
            return DesktopPetHitZone.Star;

        // Cat ears contour above the bow/star
        var bowLeft = GetBowStageLeft(expandRight);
        var catEarsRect = new Rect(bowLeft + 18, BowStageTop + 6, BowStageWidth - 36, 62);
        if (catEarsRect.Contains(pt))
            return mode == DesktopPetMode.BowIdle ? DesktopPetHitZone.Bow : DesktopPetHitZone.Star;

        if (mode == DesktopPetMode.BowIdle && distSq <= BowHitRadius * BowHitRadius)
            return DesktopPetHitZone.Bow;

        if (mode == DesktopPetMode.BowIdle && quickActionsVisible && GetQuickActionsRect(expandRight).Contains(pt))
            return DesktopPetHitZone.QuickActions;

        if (chatSlideProgress > 0.12)
        {
            var barRect = GetInputBarRect(expandRight);
            var visibleWidth = barRect.Width * Math.Clamp(chatSlideProgress, 0, 1);
            var activeBar = expandRight
                ? new Rect(barRect.X, barRect.Y, visibleWidth, barRect.Height)
                : new Rect(barRect.Right - visibleWidth, barRect.Y, visibleWidth, barRect.Height);
            if (activeBar.Contains(pt))
                return DesktopPetHitZone.InputBar;

            if (stickerTrayVisible && GetStickerTrayRect(expandRight).Contains(pt))
                return DesktopPetHitZone.StickerTray;

            var attachRect = GetAttachmentStripRect(expandRight);
            if (attachmentStripVisible && attachRect.Contains(pt))
                return DesktopPetHitZone.AttachmentStrip;

            var bubblesMax = GetFloatingBubblesMaxRect(expandRight);
            var bottomAnchorY = attachmentStripVisible ? attachRect.Y - 4 : barRect.Y - 6;
            var hitHeight = dragFileOver ? bubblesMax.Height : Math.Clamp(activeBubblesHeight, 0, bubblesMax.Height);
            if (hitHeight > 4)
            {
                var bubblesActiveRect = new Rect(
                    bubblesMax.X,
                    Math.Max(bubblesMax.Y, bottomAnchorY - hitHeight),
                    bubblesMax.Width,
                    hitHeight);
                if (bubblesActiveRect.Contains(pt))
                    return DesktopPetHitZone.FloatingBubbles;
            }
        }

        if (mode == DesktopPetMode.BowIdle && toastVisible && GetToastRect(expandRight).Contains(pt))
            return DesktopPetHitZone.ToastBubble;

        return DesktopPetHitZone.None;
    }

    public static Point ScreenPixelToLogical(
        int screenPixelX,
        int screenPixelY,
        PixelPoint windowPosition,
        double renderScaling,
        double petScale,
        DesktopPetViewportMode viewportMode = DesktopPetViewportMode.ChatExpanded,
        bool expandRight = false)
    {
        var viewport = GetViewportRect(viewportMode, expandRight);
        var effectiveScale = Math.Max(0.1, renderScaling * petScale);
        return new Point(
            viewport.X + (screenPixelX - windowPosition.X) / effectiveScale,
            viewport.Y + (screenPixelY - windowPosition.Y) / effectiveScale);
    }

    /// <summary>
    /// Keeps the visible pet anchor (and expanded left or right input bar + bubbles, or toast) safely inside the target work area.
    /// </summary>
    public static PixelPoint ClampWindowPosition(
        PixelPoint proposedPosition,
        PixelRect workArea,
        double renderScaling,
        double petScale,
        bool chatExpanded,
        bool expandRight = false,
        DesktopPetViewportMode viewportMode = DesktopPetViewportMode.ChatExpanded)
    {
        var factor = Math.Max(0.1, renderScaling * petScale);
        var viewport = GetViewportRect(viewportMode, expandRight);
        var bowLeft = GetBowStageLeft(expandRight);
        var barRect = GetInputBarRect(expandRight);
        var quickRect = GetQuickActionsRect(expandRight);
        var bubblesMax = GetFloatingBubblesMaxRect(expandRight);
        var toastRect = GetToastRect(expandRight);

        double leftLogical;
        double rightLogical;
        double topLogical;
        double bottomLogical;
        if (chatExpanded)
        {
            leftLogical = Math.Min(barRect.X - 6, bowLeft + 6);
            rightLogical = Math.Max(barRect.Right + 6, bowLeft + BowStageWidth - 6);
            topLogical = bubblesMax.Y;
            bottomLogical = barRect.Bottom + 16;
        }
        else if (viewportMode == DesktopPetViewportMode.ToastCompact)
        {
            leftLogical = Math.Min(toastRect.X - 6, bowLeft + 6);
            rightLogical = Math.Max(toastRect.Right + 6, bowLeft + BowStageWidth - 6);
            topLogical = 262;
            bottomLogical = quickRect.Bottom + 4;
        }
        else
        {
            leftLogical = bowLeft + 6;
            rightLogical = bowLeft + BowStageWidth - 6;
            topLogical = 262;
            bottomLogical = quickRect.Bottom + 4;
        }

        var minX = workArea.X - (int)Math.Round((leftLogical - viewport.X) * factor);
        var maxX = workArea.Right - (int)Math.Round((rightLogical - viewport.X) * factor);
        if (minX > maxX) minX = maxX = workArea.X;

        var minY = workArea.Y - (int)Math.Round((topLogical - viewport.Y) * factor);
        var maxY = workArea.Bottom - (int)Math.Round((bottomLogical - viewport.Y) * factor);
        if (minY > maxY) minY = maxY = workArea.Y;

        return new PixelPoint(
            Math.Clamp(proposedPosition.X, minX, maxX),
            Math.Clamp(proposedPosition.Y, minY, maxY));
    }

    public static PixelPoint DefaultRestingPosition(
        PixelRect workArea,
        double renderScaling,
        double petScale,
        bool expandRight = false,
        DesktopPetViewportMode viewportMode = DesktopPetViewportMode.CompactIdle)
    {
        var factor = Math.Max(0.1, renderScaling * petScale);
        var viewport = GetViewportRect(viewportMode, expandRight);
        var windowWidthPx = (int)Math.Round(viewport.Width * factor);
        var windowHeightPx = (int)Math.Round(viewport.Height * factor);
        var x = expandRight
            ? workArea.X + (int)Math.Round(18 * renderScaling)
            : workArea.Right - windowWidthPx - (int)Math.Round(18 * renderScaling);
        var y = workArea.Bottom - windowHeightPx - (int)Math.Round(12 * renderScaling);
        return ClampWindowPosition(
            new PixelPoint(x, y),
            workArea,
            renderScaling,
            petScale,
            chatExpanded: viewportMode == DesktopPetViewportMode.ChatExpanded,
            expandRight: expandRight,
            viewportMode: viewportMode);
    }
}

/// <summary>
/// Fail-safe OS mouse click-through lease: transparent sky &amp; margins pass clicks straight through
/// to underlying desktop apps, and if hover renewal stops or the window hides or click-through is locked,
/// the OS pass-through flag is restored automatically.
/// </summary>
public sealed class DesktopPetMouseLease
{
    public static readonly TimeSpan DefaultLeaseDuration = TimeSpan.FromMilliseconds(1500);

    private readonly TimeSpan _leaseDuration;
    private DateTimeOffset _leaseExpiresAt = DateTimeOffset.MinValue;

    public DesktopPetMouseLease(TimeSpan? leaseDuration = null)
    {
        _leaseDuration = leaseDuration ?? DefaultLeaseDuration;
    }

    public bool ClickThroughLocked { get; set; }
    public bool IsWindowVisible { get; set; }
    public bool IsDragging { get; set; }
    public bool HasKeyboardFocus { get; set; }
    public bool IsMenuOpen { get; set; }
    public bool IsFileDragOver { get; set; }
    public bool IsPointerOverInteractive { get; private set; }

    public void UpdatePointerHit(bool isOverInteractive, DateTimeOffset now)
    {
        IsPointerOverInteractive = isOverInteractive;
        if (isOverInteractive)
            _leaseExpiresAt = now + _leaseDuration;
    }

    public void Revoke()
    {
        IsPointerOverInteractive = false;
        _leaseExpiresAt = DateTimeOffset.MinValue;
    }

    public bool ShouldPassThrough(DateTimeOffset now)
    {
        if (!IsWindowVisible || ClickThroughLocked) return true;
        if (IsDragging || HasKeyboardFocus || IsMenuOpen || IsFileDragOver) return false;
        if (!IsPointerOverInteractive) return true;
        return now >= _leaseExpiresAt;
    }
}
