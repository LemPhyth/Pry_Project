using Avalonia;
using Pry.App.DesktopPet;
using Pry.Contracts;
using Xunit;

namespace Pry.App.Tests;

public sealed class DesktopPetTests
{
    [Fact]
    public void Morph_rotates_and_folds_bow_into_enlarged_clamping_star_and_reverses_cleanly()
    {
        var motion = new DesktopPetMotionController(seed: 42);
        Assert.Equal(DesktopPetMode.BowIdle, motion.Mode);
        Assert.Equal(1.0, motion.BowScale, 3);
        Assert.Equal(0.0, motion.ChatSlideProgress, 3);

        motion.SetMode(DesktopPetMode.ChatOpen);
        Assert.NotEmpty(motion.Sparkles);

        // Mid-transition: bow is rotating & shrinking while black input bar starts emerging
        for (var i = 0; i < 12; i++) motion.Advance(0.016);
        Assert.InRange(motion.BowRotationDeg, 15, 180);
        Assert.InRange(motion.BowScale, 0.0, 0.95);

        // Settle fully into ChatOpen: star scales up dramatically (~1.5x) to clamp the black headband bar
        for (var i = 0; i < 95; i++) motion.Advance(0.016);
        Assert.True(motion.MorphProgress > 0.99);
        Assert.True(motion.BowScale < 0.01);
        Assert.True(motion.ChatSlideProgress >= 0.98);
        Assert.True(motion.StarScale >= 1.45, $"Expected enlarged clamping star >= 1.45x, got {motion.StarScale:F2}");

        // Reverse cleanly back to BowIdle
        motion.SetMode(DesktopPetMode.BowIdle);
        for (var i = 0; i < 110; i++) motion.Advance(0.016);
        Assert.True(motion.MorphProgress < 0.01);
        Assert.True(motion.BowScale > 0.99);
        Assert.True(motion.ChatSlideProgress < 0.01);
        Assert.InRange(motion.BowRotationDeg, -1.0, 1.0);
    }

    [Fact]
    public void Typing_deleting_and_bulk_paste_produce_distinct_rigid_whole_star_motions()
    {
        // 1. Typing input: alternating crisp rigid angular ticks of the entire star + subtle tap toward input bar
        var typeMotion = new DesktopPetMotionController(seed: 5);
        typeMotion.SetMode(DesktopPetMode.ChatOpen);
        for (var i = 0; i < 90; i++) typeMotion.Advance(0.016);
        var restingRotation = typeMotion.StarRotationDeg;

        typeMotion.TriggerTypingInput(1);
        typeMotion.Advance(0.032);
        var firstAngle = typeMotion.TypingTickAngleDeg;
        var firstStarDelta = typeMotion.StarRotationDeg - restingRotation;
        Assert.True(Math.Abs(firstAngle) > 4.0, $"Typing should tick rigid star angle noticeably, got {firstAngle:F2}");
        Assert.True(Math.Abs(firstStarDelta) > 4.0, $"Whole star StarRotationDeg should rotate rigidly, got delta {firstStarDelta:F2}");
        Assert.True(typeMotion.StarRecoilOffsetX * typeMotion.InnerTipDirection > 0.2,
            $"Typing should tap subtly toward the input bar, got recoilX={typeMotion.StarRecoilOffsetX:F2}");

        // Settle briefly then type again -> polarity alternates
        for (var i = 0; i < 35; i++) typeMotion.Advance(0.016);
        typeMotion.TriggerTypingInput(1);
        typeMotion.Advance(0.032);
        var secondAngle = typeMotion.TypingTickAngleDeg;
        Assert.True(Math.Sign(firstAngle) != Math.Sign(secondAngle),
            $"Typing rigid star tick should alternate directions: first={firstAngle:F2}, second={secondAngle:F2}");

        // 2. Deleting text: consistent downward rigid tilt + stiff mechanical micro-shiver + horizontal pullback AWAY from bar
        var delMotion = new DesktopPetMotionController(seed: 5);
        delMotion.SetMode(DesktopPetMode.ChatOpen);
        for (var i = 0; i < 90; i++) delMotion.Advance(0.016);

        delMotion.TriggerTypingDelete(1);
        delMotion.Advance(0.024);
        Assert.True(delMotion.TypingTickAngleDeg * delMotion.InnerTipDirection > 4.0,
            $"Delete should tilt clamping tip consistently downward, got {delMotion.TypingTickAngleDeg:F2}");
        Assert.True(Math.Abs(delMotion.StarShiverDeg) > 1.5,
            $"Delete should apply crisp mechanical micro-shiver, got {delMotion.StarShiverDeg:F2}");
        Assert.True(delMotion.StarRecoilOffsetX * delMotion.InnerTipDirection < -1.0,
            $"Delete should pull the rigid star back away from the bar, got recoilX={delMotion.StarRecoilOffsetX:F2}");

        // 3. Bulk paste: larger rigid rotational whip than single typing + uniform scale surge + strong forward jolt + sparkles
        var pasteMotion = new DesktopPetMotionController(seed: 5);
        pasteMotion.SetMode(DesktopPetMode.ChatOpen);
        for (var i = 0; i < 90; i++) pasteMotion.Advance(0.016);

        pasteMotion.TriggerBulkPaste(42);
        pasteMotion.Advance(0.040);
        Assert.True(Math.Abs(pasteMotion.TypingTickAngleDeg) > Math.Abs(firstAngle) + 6.0,
            $"Bulk paste angular whip ({pasteMotion.TypingTickAngleDeg:F2}) should exceed single typing ({firstAngle:F2})");
        Assert.True(pasteMotion.PasteSurgeAmount > 0.1);
        Assert.True(pasteMotion.Sparkles.Count >= 6);
    }

    [Fact]
    public void Cat_ears_react_to_poke_and_idle_twitches_then_settle()
    {
        var motion = new DesktopPetMotionController(seed: 9);
        motion.TriggerPokeBounce();
        motion.Advance(0.04);
        Assert.True(Math.Abs(motion.LeftEarTwitchDeg) > 1.0);
        Assert.True(Math.Abs(motion.RightEarTwitchDeg) > 1.0);

        for (var i = 0; i < 120; i++) motion.Advance(0.016);
        Assert.InRange(motion.LeftEarTwitchDeg, -2.0, 2.0);
        Assert.InRange(motion.RightEarTwitchDeg, -2.0, 2.0);
    }

    [Fact]
    public void Bounded_real_time_advance_survives_hibernate_gaps_and_invalid_deltas()
    {
        var motion = new DesktopPetMotionController(seed: 7);
        motion.SetMode(DesktopPetMode.ChatOpen);

        motion.Advance(-5.0);
        motion.Advance(double.NaN);
        motion.Advance(double.PositiveInfinity);
        motion.Advance(3600.0);

        Assert.False(double.IsNaN(motion.MorphProgress));
        Assert.False(double.IsNaN(motion.BowRotationDeg));
        Assert.False(double.IsNaN(motion.StarScale));
        Assert.InRange(motion.MorphProgress, 0.0, 1.0);
        Assert.InRange(motion.BowScale, 0.0, 1.0);
    }

    [Fact]
    public void Frame_pacing_stops_when_hidden_slows_at_idle_and_boosts_during_typing_and_interaction()
    {
        var motion = new DesktopPetMotionController(seed: 1);
        Assert.Equal(0, motion.RecommendedFrameIntervalMs(isWindowVisible: false));
        Assert.Equal(33, motion.RecommendedFrameIntervalMs(isWindowVisible: true));

        motion.TriggerTypingInput(1);
        Assert.Equal(16, motion.RecommendedFrameIntervalMs(isWindowVisible: true));

        for (var i = 0; i < 140; i++) motion.Advance(0.02);
        Assert.Equal(33, motion.RecommendedFrameIntervalMs(isWindowVisible: true));
    }

    [Fact]
    public void Playful_bow_taps_trigger_bounce_and_celebratory_twirl_on_third_rapid_click()
    {
        var motion = new DesktopPetMotionController(seed: 11);

        Assert.False(motion.TriggerBowPlayfulTap());
        motion.Advance(0.15);
        Assert.False(motion.TriggerBowPlayfulTap());
        motion.Advance(0.15);
        Assert.True(motion.TriggerBowPlayfulTap());

        for (var i = 0; i < 100; i++) motion.Advance(0.016);
        Assert.InRange(motion.BowRotationDeg, 355.0, 365.0);
    }

    [Fact]
    public void Floating_bubble_layout_picks_whole_bubbles_with_progressive_opacity_and_no_harsh_cut()
    {
        var heights = new double[] { 70, 70, 70, 70, 70, 70 };
        var (start, count, _) = DesktopPetBubbleLayout.SelectWholeWindow(heights, maxSkyHeight: 240, scrollOffsetFromBottom: 0);
        Assert.Equal(3, count);
        Assert.Equal(3, start);

        var (olderStart, olderCount, _) = DesktopPetBubbleLayout.SelectWholeWindow(heights, maxSkyHeight: 240, scrollOffsetFromBottom: 2);
        Assert.Equal(3, olderCount);
        Assert.Equal(1, olderStart);

        var newest = DesktopPetBubbleLayout.ComputeVisual(0);
        var older = DesktopPetBubbleLayout.ComputeVisual(2);
        var oldest = DesktopPetBubbleLayout.ComputeVisual(4);
        Assert.Equal(1.0, newest.Opacity, 3);
        Assert.True(newest.Opacity > older.Opacity && older.Opacity > oldest.Opacity);
    }

    [Fact]
    public void Hit_test_geometry_supports_both_left_and_right_expand_directions_and_keeps_empty_sky_click_through()
    {
        // Left-expanding mode (default): star on right, input bar on left
        var leftStar = DesktopPetGeometry.GetStarCenter(expandRight: false);
        Assert.Equal(DesktopPetHitZone.Star,
            DesktopPetGeometry.HitTest(leftStar.X, leftStar.Y, DesktopPetMode.ChatOpen, 1.0, false, false, expandRight: false));
        Assert.Equal(DesktopPetHitZone.InputBar,
            DesktopPetGeometry.HitTest(180, 344, DesktopPetMode.ChatOpen, 1.0, false, false, expandRight: false));
        Assert.Equal(DesktopPetHitZone.FloatingBubbles,
            DesktopPetGeometry.HitTest(180, 275, DesktopPetMode.ChatOpen, 1.0, false, false, activeBubblesHeight: 90, expandRight: false));
        Assert.Equal(DesktopPetHitZone.None,
            DesktopPetGeometry.HitTest(180, 60, DesktopPetMode.ChatOpen, 1.0, false, false, activeBubblesHeight: 90, expandRight: false));

        // Right-expanding mode: star on left, input bar & floating bubbles mirrored to the right!
        var rightStar = DesktopPetGeometry.GetStarCenter(expandRight: true);
        Assert.True(rightStar.X < DesktopPetGeometry.CanvasWidth / 2.0);
        Assert.Equal(DesktopPetHitZone.Star,
            DesktopPetGeometry.HitTest(rightStar.X, rightStar.Y, DesktopPetMode.ChatOpen, 1.0, false, false, expandRight: true));
        Assert.Equal(DesktopPetHitZone.InputBar,
            DesktopPetGeometry.HitTest(340, 344, DesktopPetMode.ChatOpen, 1.0, false, false, expandRight: true));
        Assert.Equal(DesktopPetHitZone.FloatingBubbles,
            DesktopPetGeometry.HitTest(340, 275, DesktopPetMode.ChatOpen, 1.0, false, false, activeBubblesHeight: 90, expandRight: true));
        Assert.Equal(DesktopPetHitZone.None,
            DesktopPetGeometry.HitTest(340, 60, DesktopPetMode.ChatOpen, 1.0, false, false, activeBubblesHeight: 90, expandRight: true));
    }

    [Fact]
    public void Dpi_scaling_and_screen_clamping_work_for_both_left_and_right_expand_modes()
    {
        var workArea = new PixelRect(0, 0, 1920, 1040);

        // Left mode near left screen edge shifts rightward when expanded
        var collapsedLeft = DesktopPetGeometry.ClampWindowPosition(new PixelPoint(-350, 300), workArea, 1.0, 1.0, chatExpanded: false, expandRight: false);
        var expandedLeft = DesktopPetGeometry.ClampWindowPosition(collapsedLeft, workArea, 1.0, 1.0, chatExpanded: true, expandRight: false);
        Assert.True(expandedLeft.X + DesktopPetGeometry.GetInputBarRect(false).X >= workArea.X);

        // Right mode near right screen edge shifts leftward when expanded
        var collapsedRight = DesktopPetGeometry.ClampWindowPosition(new PixelPoint(1800, 300), workArea, 1.0, 1.0, chatExpanded: false, expandRight: true);
        var expandedRight = DesktopPetGeometry.ClampWindowPosition(collapsedRight, workArea, 1.0, 1.0, chatExpanded: true, expandRight: true);
        Assert.True(expandedRight.X + DesktopPetGeometry.GetInputBarRect(true).Right <= workArea.Right);
    }

    [Fact]
    public void Dynamic_viewport_shrinks_collapsed_window_and_keeps_star_pinned_across_modes_and_dpis()
    {
        var compactLeft = DesktopPetGeometry.GetViewportRect(DesktopPetViewportMode.CompactIdle, expandRight: false);
        var toastLeft = DesktopPetGeometry.GetViewportRect(DesktopPetViewportMode.ToastCompact, expandRight: false);
        var fullLeft = DesktopPetGeometry.GetViewportRect(DesktopPetViewportMode.ChatExpanded, expandRight: false);

        // Collapsed idle window footprint is dramatically smaller than expanded chat (~12% area!)
        Assert.Equal(152, compactLeft.Width);
        Assert.Equal(196, compactLeft.Height);
        Assert.True(compactLeft.Width * compactLeft.Height < fullLeft.Width * fullLeft.Height * 0.15);
        Assert.Equal(196, toastLeft.Height);

        // Mode resolution switches cleanly across CompactIdle, ToastCompact, and ChatExpanded
        Assert.Equal(DesktopPetViewportMode.CompactIdle,
            DesktopPetGeometry.ResolveViewportMode(DesktopPetMode.BowIdle, chatSlideProgress: 0.0, toastVisible: false, dragFileOver: false));
        Assert.Equal(DesktopPetViewportMode.ToastCompact,
            DesktopPetGeometry.ResolveViewportMode(DesktopPetMode.BowIdle, chatSlideProgress: 0.0, toastVisible: true, dragFileOver: false));
        Assert.Equal(DesktopPetViewportMode.ChatExpanded,
            DesktopPetGeometry.ResolveViewportMode(DesktopPetMode.BowIdle, chatSlideProgress: 0.25, toastVisible: false, dragFileOver: false));
        Assert.Equal(DesktopPetViewportMode.ChatExpanded,
            DesktopPetGeometry.ResolveViewportMode(DesktopPetMode.ChatOpen, chatSlideProgress: 0.0, toastVisible: false, dragFileOver: false));

        // Zero-drift star-center screen anchor across 20 expand/collapse cycles at 100%, 125%, and 150% DPI
        foreach (var dpi in new[] { 1.0, 1.25, 1.5 })
        foreach (var expandRight in new[] { false, true })
        {
            var initialCompactPos = new PixelPoint(1400, 680);
            var pos = initialCompactPos;
            var compactRect = DesktopPetGeometry.GetViewportRect(DesktopPetViewportMode.CompactIdle, expandRight);
            var starOffsetCompact = DesktopPetGeometry.GetStarCenter(expandRight) - compactRect.TopLeft;
            var expectedStarX = initialCompactPos.X + (int)Math.Round(starOffsetCompact.X * dpi);
            var expectedStarY = initialCompactPos.Y + (int)Math.Round(starOffsetCompact.Y * dpi);

            for (var cycle = 0; cycle < 20; cycle++)
            {
                pos = DesktopPetGeometry.TranslatePositionKeepingStarAnchor(
                    pos, DesktopPetViewportMode.CompactIdle, expandRight, 1.0,
                    DesktopPetViewportMode.ChatExpanded, expandRight, 1.0, dpi);
                var starLogical = DesktopPetGeometry.ScreenPixelToLogical(
                    expectedStarX, expectedStarY, pos, dpi, 1.0, DesktopPetViewportMode.ChatExpanded, expandRight);
                var expectedCenter = DesktopPetGeometry.GetStarCenter(expandRight);
                Assert.InRange(starLogical.X, expectedCenter.X - 1.0, expectedCenter.X + 1.0);
                Assert.InRange(starLogical.Y, expectedCenter.Y - 1.0, expectedCenter.Y + 1.0);

                pos = DesktopPetGeometry.TranslatePositionKeepingStarAnchor(
                    pos, DesktopPetViewportMode.ChatExpanded, expandRight, 1.0,
                    DesktopPetViewportMode.CompactIdle, expandRight, 1.0, dpi);
            }

            Assert.Equal(initialCompactPos, pos);

            // Hit-testing in CompactIdle maps screen clicks directly onto StarCenter in virtual space
            var compactLogical = DesktopPetGeometry.ScreenPixelToLogical(
                expectedStarX, expectedStarY, pos, dpi, 1.0, DesktopPetViewportMode.CompactIdle, expandRight);
            Assert.Equal(DesktopPetHitZone.Star,
                DesktopPetGeometry.HitTest(compactLogical.X, compactLogical.Y, DesktopPetMode.BowIdle, 0, false, false, expandRight: expandRight));
        }

        // Default resting position in CompactIdle places the compact 152x196 window cleanly in the screen corner
        var workArea = new PixelRect(0, 0, 1920, 1040);
        var restLeft = DesktopPetGeometry.DefaultRestingPosition(workArea, 1.0, 1.0, expandRight: false, DesktopPetViewportMode.CompactIdle);
        Assert.InRange(restLeft.X, 1700, 1775);
        Assert.InRange(restLeft.Y, 800, 850);
    }

    [Fact]
    public void Expand_direction_preference_defaults_to_left_and_recognizes_right()
    {
        var def = new DesktopPetPreferences();
        Assert.Null(def.ExpandDirection);
        Assert.Null(def.PetId);
        Assert.False(def.IsExpandRight);

        var right = def with { ExpandDirection = "right", PetId = DesktopPetRegistry.StarCharmPetId };
        Assert.True(right.IsExpandRight);
        Assert.Equal(DesktopPetRegistry.StarCharmPetId, right.PetId);
    }

    [Fact]
    public void Mouse_lease_passes_through_when_outside_expired_hidden_or_locked()
    {
        var lease = new DesktopPetMouseLease(TimeSpan.FromMilliseconds(1500));
        var t0 = new DateTimeOffset(2026, 11, 29, 0, 0, 0, TimeSpan.Zero);

        lease.IsWindowVisible = false;
        lease.UpdatePointerHit(true, t0);
        Assert.True(lease.ShouldPassThrough(t0));

        lease.IsWindowVisible = true;
        lease.UpdatePointerHit(true, t0);
        Assert.False(lease.ShouldPassThrough(t0));
        Assert.True(lease.ShouldPassThrough(t0.AddMilliseconds(1600)));

        lease.IsFileDragOver = true;
        Assert.False(lease.ShouldPassThrough(t0.AddSeconds(3)));
        lease.ClickThroughLocked = true;
        Assert.True(lease.ShouldPassThrough(t0.AddSeconds(3)));
    }

    [Fact]
    public void Desktop_pet_window_never_leaks_raw_exception_messages()
    {
        var root = FindRepoRoot();
        var source = File.ReadAllText(Path.Combine(root, "src", "Pry.App", "DesktopPet", "DesktopPetWindow.cs"));
        Assert.DoesNotContain(".Message", source, StringComparison.Ordinal);
        Assert.Contains("NoticeContentFactory", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Conversation_sync_bus_broadcasts_messages_turn_state_and_lifecycle_across_surfaces()
    {
        var bus = new Pry.App.Services.ConversationSyncBus();
        string? receivedConv = null;
        IReadOnlyList<ChatMessage>? receivedMessages = null;
        (string Conv, string? State, bool Busy)? receivedTurn = null;
        string? submittedConv = null;
        string? cancelledConv = null;
        string? readConv = null;
        var roomsNotified = 0;

        bus.HistoryUpdated += (conv, msgs) => { receivedConv = conv; receivedMessages = msgs; };
        bus.TurnStateChanged += (conv, state, busy) => receivedTurn = (conv, state, busy);
        bus.TurnSubmitted += conv => submittedConv = conv;
        bus.TurnCancelled += conv => cancelledConv = conv;
        bus.ConversationRead += conv => readConv = conv;
        bus.RoomsChanged += () => roomsNotified++;

        var msg = new ChatMessage(42, "conv-sync", ChatRole.Assistant, "已即时同步到主窗口！", DateTimeOffset.UtcNow);
        bus.PublishActiveConversation("conv-sync", null);
        bus.PublishTurnSubmitted("conv-sync");
        bus.PublishTurnState("conv-sync", "streaming", true);
        bus.PublishHistory("conv-sync", [msg]);
        bus.PublishTurnState("conv-sync", "idle", false);
        bus.PublishConversationRead("conv-sync");
        bus.PublishTurnCancelled("conv-sync");
        bus.PublishRoomsChanged();

        Assert.Equal("conv-sync", bus.ActiveConversationId);
        Assert.Equal("conv-sync", receivedConv);
        Assert.NotNull(receivedMessages);
        Assert.Single(receivedMessages);
        Assert.Equal(42, receivedMessages[0].Id);
        Assert.Equal(("conv-sync", "idle", false), receivedTurn);
        Assert.Equal("conv-sync", submittedConv);
        Assert.Equal("conv-sync", cancelledConv);
        Assert.Equal("conv-sync", readConv);
        Assert.Equal(1, roomsNotified);
    }

    [Fact]
    public async Task Desktop_pet_registry_lists_builtins_and_imports_reloads_and_deletes_custom_pack()
    {
        var token = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), $"pry-pet-reg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var registry = new DesktopPetRegistry(tempDir);
            var builtIns = registry.GetAllDescriptors();
            Assert.Contains(builtIns, p => p.Id == DesktopPetRegistry.DefaultPetId && p.IsBuiltIn);
            Assert.Contains(builtIns, p => p.Id == DesktopPetRegistry.StarCharmPetId && p.IsBuiltIn);
            Assert.Equal(DesktopPetRegistry.DefaultPetId, registry.Resolve("unknown.pet").Descriptor.Id);
            Assert.Equal(DesktopPetRegistry.StarCharmPetId, registry.Resolve(DesktopPetRegistry.StarCharmPetId).Descriptor.Id);

            // Create a tiny valid PNG and import it as a custom user pet pack
            var srcPng = Path.Combine(tempDir, "source-sprite.png");
            await File.WriteAllBytesAsync(srcPng, Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII="), token);

            var imported = await registry.ImportCustomImagePackAsync(srcPng, "星羽团子", token: token);
            Assert.False(imported.IsBuiltIn);
            Assert.Equal("星羽团子", imported.Name);
            Assert.StartsWith("custom.", imported.Id, StringComparison.Ordinal);
            Assert.NotNull(imported.PackDirectory);
            Assert.True(File.Exists(Path.Combine(imported.PackDirectory!, "pet.json")));

            // Fresh registry instance discovers the custom pack from disk automatically
            var reloaded = new DesktopPetRegistry(tempDir);
            var resolved = reloaded.Resolve(imported.Id);
            Assert.Equal(imported.Id, resolved.Descriptor.Id);
            Assert.Equal("星羽团子", resolved.Descriptor.Name);

            // Built-in pets cannot be deleted; custom pack deletes cleanly
            Assert.False(reloaded.DeleteCustomPack(DesktopPetRegistry.DefaultPetId));
            Assert.True(reloaded.DeleteCustomPack(imported.Id));
            Assert.Equal(DesktopPetRegistry.DefaultPetId, reloaded.Resolve(imported.Id).Descriptor.Id);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Desktop_pet_sound_engine_synthesizes_valid_wav_for_every_effect_and_respects_preferences()
    {
        var defaults = new DesktopPetPreferences();
        Assert.Null(defaults.SoundEnabled);
        Assert.True(defaults.IsSoundEnabled);

        var muted = defaults with { SoundEnabled = false };
        Assert.False(muted.IsSoundEnabled);
        var jsonDefault = System.Text.Json.JsonSerializer.Serialize(defaults, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        Assert.DoesNotContain("soundEnabled", jsonDefault, StringComparison.Ordinal);
        var jsonMuted = System.Text.Json.JsonSerializer.Serialize(muted, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        Assert.Contains("\"soundEnabled\":false", jsonMuted, StringComparison.Ordinal);

        foreach (var effect in Enum.GetValues<DesktopPetSoundEffect>())
        {
            var variants = effect == DesktopPetSoundEffect.TypingInput ? 3 : 1;
            for (var variant = 0; variant < variants; variant++)
            {
                var wav = DesktopPetSoundEngine.SynthesizeWavBytes(effect, variant);
                Assert.True(wav.Length > 44, $"WAV too short for {effect}#{variant}");
                Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(wav, 0, 4));
                Assert.Equal("WAVE", System.Text.Encoding.ASCII.GetString(wav, 8, 4));
                Assert.Equal("fmt ", System.Text.Encoding.ASCII.GetString(wav, 12, 4));
                Assert.Equal("data", System.Text.Encoding.ASCII.GetString(wav, 36, 4));

                var sampleRate = BitConverter.ToInt32(wav, 24);
                var bitsPerSample = BitConverter.ToInt16(wav, 34);
                var dataBytes = BitConverter.ToInt32(wav, 40);
                Assert.Equal(44100, sampleRate);
                Assert.Equal(16, bitsPerSample);
                Assert.Equal(wav.Length - 44, dataBytes);

                var peak = 0;
                for (var offset = 44; offset + 1 < wav.Length; offset += 2)
                {
                    var sample = Math.Abs((int)BitConverter.ToInt16(wav, offset));
                    if (sample > peak) peak = sample;
                }
                Assert.True(peak > 300, $"Expected audible signal for {effect}#{variant}, peak was {peak}");
                Assert.True(peak <= 32767, $"Expected unclipped signal for {effect}#{variant}");
            }
        }
    }

    [Fact]
    public void Sprite_animation_timeline_loops_clamps_and_computes_frame_interval_and_natural_sort()
    {
        var staticTimeline = new DesktopPetSpriteClipTimeline([0.1], loop: true);
        Assert.Null(staticTimeline.RecommendedIntervalMs);
        Assert.Equal(0, staticTimeline.GetFrameIndex(5.0));

        var loopTimeline = new DesktopPetSpriteClipTimeline([0.1, 0.1, 0.1], loop: true);
        Assert.InRange(loopTimeline.RecommendedIntervalMs!.Value, 16, 45);
        Assert.Equal(0, loopTimeline.GetFrameIndex(0.0));
        Assert.Equal(1, loopTimeline.GetFrameIndex(0.12));
        Assert.Equal(2, loopTimeline.GetFrameIndex(0.25));
        Assert.Equal(0, loopTimeline.GetFrameIndex(0.32));

        var oneShot = new DesktopPetSpriteClipTimeline([0.1, 0.1, 0.1], loop: false);
        Assert.Equal(0, oneShot.GetFrameIndex(0.02));
        Assert.Equal(2, oneShot.GetFrameIndex(0.99));

        var names = new[] { "frame_10.png", "frame_2.png", "frame_1.png" };
        Array.Sort(names, DesktopPetSpriteLoader.CompareNatural);
        Assert.Equal(["frame_1.png", "frame_2.png", "frame_10.png"], names);

        var motion = new DesktopPetMotionController(seed: 1);
        Assert.False(motion.IsPokeActive);
        Assert.False(motion.IsTypingActive);
        Assert.False(motion.IsReplyActive);
        motion.TriggerPokeBounce();
        motion.TriggerTypingInput(2);
        motion.TriggerIncomingMessagePop();
        Assert.True(motion.IsPokeActive);
        Assert.True(motion.IsTypingActive);
        Assert.True(motion.IsReplyActive);
        for (var i = 0; i < 40; i++) motion.Advance(0.05);
        Assert.False(motion.IsPokeActive);
        Assert.False(motion.IsTypingActive);
        Assert.False(motion.IsReplyActive);
    }

    [Fact]
    public async Task Sprite_loader_decodes_animated_gif_sprite_sheets_folder_packs_and_blocks_path_traversal()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), $"pry-sprite-test-{Guid.NewGuid():N}");
        var packDir = Path.Combine(root, "pack");
        var seqSourceDir = Path.Combine(root, "seq-source");
        var customRoot = Path.Combine(root, "desktop-pets");
        Directory.CreateDirectory(packDir);
        Directory.CreateDirectory(seqSourceDir);
        await File.WriteAllBytesAsync(Path.Combine(root, "outside.png"), Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII="), token);

        try
        {
            // 1. Path traversal must be rejected
            Assert.Null(DesktopPetSpriteLoader.ResolveSafePath(packDir, "../outside.png", expectDirectory: false));

            // 2. Real animated GIF multi-frame decoding
            var realGif = Path.Combine(FindRepoRoot(), "src", "Pry.Resources", "Stickers", "pry_appear.gif");
            Assert.True(File.Exists(realGif));
            var gifFrames = DesktopPetSpriteLoader.DecodeImageFileRaw(realGif);
            Assert.True(gifFrames.Count > 1, $"Expected animated GIF to decode multiple frames, got {gifFrames.Count}");
            Assert.All(gifFrames, f =>
            {
                Assert.True(f.Width > 0 && f.Height > 0);
                Assert.True(f.DurationSeconds >= 0.02);
                Assert.Equal(f.Width * f.Height * 4, f.BgraPixels.Length);
            });

            // 3. Sprite sheet (2x2 grid of 8x8 tiles, FrameCount=3) slicing with distinct pixel colors
            var sheetPath = Path.Combine(packDir, "sheet.png");
            using (var bmp = new SkiaSharp.SKBitmap(16, 16, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Premul))
            using (var canvas = new SkiaSharp.SKCanvas(bmp))
            {
                canvas.Clear(SkiaSharp.SKColors.Transparent);
                using var p0 = new SkiaSharp.SKPaint { Color = new SkiaSharp.SKColor(255, 0, 0, 255) };
                using var p1 = new SkiaSharp.SKPaint { Color = new SkiaSharp.SKColor(0, 255, 0, 255) };
                using var p2 = new SkiaSharp.SKPaint { Color = new SkiaSharp.SKColor(0, 0, 255, 255) };
                canvas.DrawRect(0, 0, 8, 8, p0);
                canvas.DrawRect(8, 0, 8, 8, p1);
                canvas.DrawRect(0, 8, 8, 8, p2);
                using var img = SkiaSharp.SKImage.FromBitmap(bmp);
                using var data = img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
                await File.WriteAllBytesAsync(sheetPath, data.ToArray(), token);
            }

            var sheetFrames = DesktopPetSpriteLoader.DecodeSpecRaw(packDir, new DesktopPetAnimationSpec
            {
                SpriteSheet = "sheet.png",
                FrameWidth = 8,
                FrameHeight = 8,
                FrameCount = 3,
                Columns = 2,
                Fps = 10,
                Loop = true
            });
            Assert.Equal(3, sheetFrames.Count);
            Assert.All(sheetFrames, f => { Assert.Equal(8, f.Width); Assert.Equal(8, f.Height); });
            // BGRA byte order check on center pixel of each tile: Red=(0,0,255,255), Green=(0,255,0,255), Blue=(255,0,0,255)
            Assert.Equal(255, sheetFrames[0].BgraPixels[2]);
            Assert.Equal(255, sheetFrames[1].BgraPixels[1]);
            Assert.Equal(255, sheetFrames[2].BgraPixels[0]);

            // 4. Folder sequence auto-import generates v2 pet.json and reloads cleanly
            var onePx = Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");
            await File.WriteAllBytesAsync(Path.Combine(seqSourceDir, "frame_1.png"), onePx, token);
            await File.WriteAllBytesAsync(Path.Combine(seqSourceDir, "frame_2.png"), onePx, token);
            await File.WriteAllBytesAsync(Path.Combine(seqSourceDir, "frame_10.png"), onePx, token);

            var registry = new DesktopPetRegistry(customRoot);
            var imported = await registry.ImportCustomPackFolderAsync(seqSourceDir, "逐帧小猫", token);
            Assert.False(imported.IsBuiltIn);
            Assert.Equal("逐帧小猫", imported.Name);
            Assert.NotNull(imported.PackDirectory);
            Assert.True(File.Exists(Path.Combine(imported.PackDirectory!, "pet.json")));

            var reloaded = new DesktopPetRegistry(customRoot);
            Assert.Equal(imported.Id, reloaded.Resolve(imported.Id).Descriptor.Id);
            Assert.True(reloaded.DeleteCustomPack(imported.Id));

            // 5. Bundled showcase sample animated pet (pry.chibi-sample) loads automatically and decodes multi-frame GIFs
            var samplePackDir = Path.Combine(FindRepoRoot(), "src", "Pry.Resources", "DesktopPets", "pry-chibi-sample");
            Assert.True(File.Exists(Path.Combine(samplePackDir, "pet.json")));
            var bundledRegistry = new DesktopPetRegistry(customRoot, Path.GetDirectoryName(samplePackDir));
            var sampleDesc = bundledRegistry.GetAllDescriptors().FirstOrDefault(d => d.Id == "pry.chibi-sample");
            Assert.NotNull(sampleDesc);
            Assert.True(sampleDesc!.IsBuiltIn);
            Assert.False(bundledRegistry.DeleteCustomPack("pry.chibi-sample"));
            Assert.True(DesktopPetSpriteLoader.DecodeImageFileRaw(Path.Combine(samplePackDir, "idle.gif")).Count > 1);
            Assert.True(DesktopPetSpriteLoader.DecodeImageFileRaw(Path.Combine(samplePackDir, "cheer.gif")).Count > 1);
            Assert.True(DesktopPetSpriteLoader.DecodeImageFileRaw(Path.Combine(samplePackDir, "angry.gif")).Count > 1);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Follow_up_draft_arms_send_chevron_even_while_pet_is_thinking()
    {
        var motion = new DesktopPetMotionController(seed: 7)
        {
            IsThinking = true,
            HasDraftToSend = false
        };
        motion.SetMode(DesktopPetMode.ChatOpen);
        for (var i = 0; i < 40; i++) motion.Advance(0.03);
        Assert.True(motion.SendArmedProgress < 0.05);

        // Once user starts typing an extra follow-up message while replying, star arms Send!
        motion.HasDraftToSend = true;
        for (var i = 0; i < 40; i++) motion.Advance(0.03);
        Assert.True(motion.SendArmedProgress > 0.85);
    }

    [Fact]
    public async Task Animated_gif_stickers_decode_all_frames_and_render_multi_frame_storyboard_png()
    {
        var stickersDir = Path.Combine(FindRepoRoot(), "src", "Pry.Resources", "Stickers");
        foreach (var gifName in new[] { "pry_appear.gif", "pry_headpat.gif", "pry_magic.gif" })
        {
            var bytes = await File.ReadAllBytesAsync(Path.Combine(stickersDir, gifName), TestContext.Current.CancellationToken);
            Assert.True(Pry.App.Services.DecodedImageAsset.HasAnimatedContainerHeader(bytes));

            var frames = Pry.App.Services.DecodedImageAsset.DecodeAnimatedRaw(bytes, maxEdgePx: 200);
            Assert.True(frames.Count > 1, $"Expected {gifName} to decode multiple animation frames, got {frames.Count}.");
            Assert.Contains(frames, f => f.HasVisiblePixels);
            Assert.All(frames, f =>
            {
                Assert.InRange(f.Width, 1, 200);
                Assert.InRange(f.Height, 1, 200);
                Assert.True(f.DurationMs >= 20);
            });

            var storyboard = Pry.App.Services.DecodedImageAsset.RenderGifStoryboardPng(bytes, tileEdgePx: 128);
            Assert.NotNull(storyboard);
            Assert.True(storyboard!.Length > 500);
            // PNG magic bytes: 89 50 4E 47
            Assert.Equal(0x89, storyboard[0]);
            Assert.Equal((byte)'P', storyboard[1]);
            Assert.Equal((byte)'N', storyboard[2]);
            Assert.Equal((byte)'G', storyboard[3]);
        }
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Pry.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Repository root not found.");
    }
}
