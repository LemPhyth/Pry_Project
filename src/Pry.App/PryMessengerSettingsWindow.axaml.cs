using System.Diagnostics;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Pry.App.DesktopPet;
using Pry.Client;
using Pry.Contracts;
using Pry.Core.Models;
using Pry.App.Services;

namespace Pry.App;

public sealed partial class PryMessengerSettingsWindow : UserControl
{
    private static readonly string[] CuratedAccents =
    [
        "#2563EB", "#3B6CE8", "#6D4AFF", "#9333EA", "#DB2777",
        "#0D9488", "#15803D", "#C2410C", "#DC2626", "#475569"
    ];

    private readonly PryBackendClient _api;
    private readonly DesktopPetRegistry _petRegistry;
    private readonly string? _contextCharacterId;
    private readonly string? _contextConversationId;
    private ClientPreferencesResponse? _preferences;
    private IReadOnlyList<ModelProfileResponse> _models = [];
    private IReadOnlyList<SpeechModelResponse> _speechModels = [];
    private IReadOnlyList<ComputeDeviceResponse> _devices = [];
    private ModelLibraryPanel? _modelLibrary;
    private string? _userAvatarMediaId;
    private string? _backgroundMediaId;
    private bool _clearUserAvatar;
    private bool _clearBackground;
    private readonly Dictionary<string, ModelTuningPreferences> _tuningDrafts = new();
    private readonly Dictionary<string, ModelTuningPreferences> _initialTunings = new();
    private string? _editingModelId;
    private bool _refreshingChoices;

    public PryMessengerSettingsWindow() : this(PryBackendClient.Unattached()) { }

    public PryMessengerSettingsWindow(PryBackendClient api, string? characterId = null, string? conversationId = null, DesktopPetRegistry? petRegistry = null)
    {
        _api = api;
        _petRegistry = petRegistry ?? new DesktopPetRegistry();
        _contextCharacterId = characterId;
        _contextConversationId = conversationId;
        InitializeComponent();
        BuildAccentSwatches();
        WireShortcutRecorders();
        BackgroundOpacityBox.PropertyChanged += (_, e) => { if (e.Property == Slider.ValueProperty) UpdateSliderReadouts(); };
        BackgroundDimBox.PropertyChanged += (_, e) => { if (e.Property == Slider.ValueProperty) UpdateSliderReadouts(); };
        BackgroundBlurBox.PropertyChanged += (_, e) => { if (e.Property == Slider.ValueProperty) UpdateSliderReadouts(); };
        AvatarSizeBox.PropertyChanged += (_, e) => { if (e.Property == Slider.ValueProperty) UpdateSliderReadouts(); };
        BubbleFontSizeBox.PropertyChanged += (_, e) => { if (e.Property == Slider.ValueProperty) UpdateSliderReadouts(); };
        DesktopPetScaleBox.PropertyChanged += (_, e) => { if (e.Property == Slider.ValueProperty) UpdateSliderReadouts(); };
        ContextSizeBox.Spinned += (_, args) =>
        {
            args.Handled = true;
            ContextSizeBox.Value = ModelContextSteps.Move((int)(ContextSizeBox.Value ?? 4096),
                args.Direction == SpinDirection.Increase);
        };
        AttachedToVisualTree += async (_, _) => await LoadAsync();
    }

    public bool Saved { get; private set; }
    public bool LayoutChanged { get; private set; }
    public event Action? CloseRequested;

    private void BuildAccentSwatches()
    {
        AccentSwatchPanel.Children.Clear();
        foreach (var hex in CuratedAccents)
        {
            var swatch = new Button
            {
                Classes = { "swatch" },
                Background = Brush.Parse(hex)
            };
            ToolTip.SetTip(swatch, hex);
            swatch.Click += (_, _) => AccentColorBox.Text = hex;
            AccentSwatchPanel.Children.Add(swatch);
        }
    }

    private void UpdateSliderReadouts()
    {
        BackgroundOpacityValue.Text = $"{Math.Round(BackgroundOpacityBox.Value * 100)}%";
        BackgroundDimValue.Text = $"{Math.Round(BackgroundDimBox.Value * 100)}%";
        BackgroundBlurValue.Text = $"{Math.Round(BackgroundBlurBox.Value)} px";
        AvatarSizeValue.Text = $"{Math.Round(AvatarSizeBox.Value)} px";
        BubbleFontSizeValue.Text = $"{BubbleFontSizeBox.Value:0.#} px";
        DesktopPetScaleValue.Text = $"{Math.Round(DesktopPetScaleBox.Value * 100)}%";
    }

    private void SwitchSection(Button activeButton, StackPanel activeSection)
    {
        var pairs = new (Button Btn, StackPanel Section)[]
        {
            (NavAppearanceButton, AppearanceSection),
            (NavChatButton, ChatSection),
            (NavShortcutsButton, ShortcutsSection),
            (NavProfileButton, ProfileSection),
            (NavModelsButton, ModelsSection),
            (NavProactiveButton, ProactiveSection),
            (NavBackupButton, BackupSection)
        };
        foreach (var (btn, section) in pairs)
        {
            var isTarget = ReferenceEquals(section, activeSection);
            btn.Classes.Set("active", isTarget);
            section.IsVisible = isTarget;
        }
        SettingsScroll.ScrollToHome();
        UiMotion.AnimateFadeSlide(activeSection, fromY: 8, durationMs: 170);
    }

    private void NavAppearance_Click(object? sender, RoutedEventArgs e) => SwitchSection(NavAppearanceButton, AppearanceSection);
    private void NavChat_Click(object? sender, RoutedEventArgs e) => SwitchSection(NavChatButton, ChatSection);
    private void NavShortcuts_Click(object? sender, RoutedEventArgs e) => SwitchSection(NavShortcutsButton, ShortcutsSection);
    private void NavProfile_Click(object? sender, RoutedEventArgs e) => SwitchSection(NavProfileButton, ProfileSection);
    private void NavModels_Click(object? sender, RoutedEventArgs e) => SwitchSection(NavModelsButton, ModelsSection);
    private void NavProactive_Click(object? sender, RoutedEventArgs e) => SwitchSection(NavProactiveButton, ProactiveSection);
    private void NavBackup_Click(object? sender, RoutedEventArgs e) => SwitchSection(NavBackupButton, BackupSection);

    private void WireShortcutRecorders()
    {
        foreach (var box in new[]
        {
            SendShortcutBox, NewLineShortcutBox, SendImmediatelyShortcutBox,
            CancelReplyShortcutBox, NewConversationShortcutBox, OpenStickersShortcutBox, OpenCharacterShortcutBox
        })
        {
            box.AddHandler(KeyDownEvent, (_, args) =>
            {
                if (args.Key == Key.Tab) return;
                args.Handled = true;
                if (ShortcutGestureMatcher.TryFormat(args.Key, args.KeyModifiers, out var gesture))
                {
                    box.Text = gesture;
                    StatusText.Text = $"已录制快捷键：{gesture}（点击「保存设置」后生效）";
                }
            }, RoutingStrategies.Tunnel);
        }
    }

    private void ResetShortcuts_Click(object? sender, RoutedEventArgs e)
    {
        var defaults = new ShortcutSettings();
        SendShortcutBox.Text = defaults.Send;
        SendImmediatelyShortcutBox.Text = defaults.SendImmediately;
        NewLineShortcutBox.Text = defaults.NewLine;
        CancelReplyShortcutBox.Text = defaults.CancelReply;
        NewConversationShortcutBox.Text = defaults.NewConversation;
        OpenStickersShortcutBox.Text = defaults.OpenStickers;
        OpenCharacterShortcutBox.Text = defaults.OpenCharacterEditor;
        StatusText.Text = "已填入默认快捷键，点击「保存设置」后生效";
    }

    private void QuickAddApi_Click(object? sender, RoutedEventArgs e)
    {
        _modelLibrary?.OpenNewExternalApiForm();
    }

    private async Task LoadAsync()
    {
        try
        {
            var preferencesTask = _api.GetPreferencesAsync();
            var modelsTask = _api.GetModelsAsync();
            var speechTask = _api.GetSpeechModelsAsync();
            var runtimeTask = _api.GetRuntimeAsync();
            var devicesTask = _api.GetComputeDevicesAsync();
            await Task.WhenAll(preferencesTask, modelsTask, speechTask, runtimeTask, devicesTask);
            _preferences = await preferencesTask;
            _models = await modelsTask;
            foreach (var model in _models) _tuningDrafts[model.Id] = new ModelTuningPreferences
            {
                ActiveModelId = model.Id, Temperature = model.Temperature, ContextSize = model.ContextSize, MaxOutputTokens = model.MaxOutputTokens,
                GpuLayers = model.GpuLayers, ComputeDevice = model.ComputeDevice, EnableThinking = model.EnableThinking
            };
            foreach (var (id, tuning) in _tuningDrafts) _initialTunings[id] = tuning;
            _speechModels = await speechTask;
            var runtime = await runtimeTask;
            _devices = await devicesTask;

            DisplayNameBox.Text = _preferences.UserProfile.DisplayName;
            SignatureBox.Text = _preferences.UserProfile.Signature;
            ThemeModeBox.ItemsSource = new[]
            {
                new ComboBoxItem { Tag = "system", Content = "跟随系统" },
                new ComboBoxItem { Tag = "dark", Content = "深色" },
                new ComboBoxItem { Tag = "light", Content = "浅色" }
            };
            ThemeModeBox.SelectedItem = ThemeModeBox.Items.Cast<ComboBoxItem>().FirstOrDefault(item => (string?)item.Tag == _preferences.Theme.ThemeMode);
            AccentColorBox.Text = _preferences.Theme.AccentColor;
            GlassEffectsBox.IsChecked = _preferences.Theme.UseGlassEffects;
            MainWindowLayoutBox.ItemsSource = new[]
            {
                new ComboBoxItem { Tag = MainWindowLayoutModes.Messenger, Content = "现代三栏陪伴版（默认 · QQ 风格左侧导航栏）" },
                new ComboBoxItem { Tag = MainWindowLayoutModes.Card, Content = "经典双栏沉浸卡片版（老版 UI · 顶部快捷导航 + 居中胶囊画布）" }
            };
            var currentLayoutMode = string.Equals(_preferences.Theme.MainWindowLayoutMode, MainWindowLayoutModes.Card, StringComparison.OrdinalIgnoreCase)
                ? MainWindowLayoutModes.Card
                : MainWindowLayoutModes.Messenger;
            MainWindowLayoutBox.SelectedItem = MainWindowLayoutBox.Items
                .Cast<ComboBoxItem>().FirstOrDefault(item => (string?)item.Tag == currentLayoutMode);

            ChatComposerStyleBox.ItemsSource = new[]
            {
                new ComboBoxItem { Tag = ChatComposerStyles.Edge, Content = "贴边全宽（经典 QQ 风格，气泡与输入栏贴合窗口边界）" },
                new ComboBoxItem { Tag = ChatComposerStyles.Capsule, Content = "悬浮胶囊输入栏（圆角悬浮卡片，让背景壁纸完整透出）" }
            };
            var currentComposerStyle = string.Equals(_preferences.Theme.ChatComposerStyle, ChatComposerStyles.Capsule, StringComparison.OrdinalIgnoreCase)
                ? ChatComposerStyles.Capsule
                : ChatComposerStyles.Edge;
            ChatComposerStyleBox.SelectedItem = ChatComposerStyleBox.Items
                .Cast<ComboBoxItem>().FirstOrDefault(item => (string?)item.Tag == currentComposerStyle);
            AvatarSizeBox.Value = Math.Clamp(_preferences.Theme.AvatarSize, 32, 60);
            BubbleFontSizeBox.Value = Math.Clamp(_preferences.Theme.BubbleFontSize, 12, 20);
            ShowComposerStatusHintBox.IsChecked = _preferences.Theme.ShowComposerStatusHint;
            BackgroundOpacityBox.Value = _preferences.Theme.BackgroundImageOpacity;
            BackgroundDimBox.Value = _preferences.Theme.BackgroundDimOpacity;
            BackgroundBlurBox.Value = _preferences.Theme.BackgroundBlurRadius;
            DesktopPetEnabledBox.IsChecked = _preferences.DesktopPet.Enabled;
            DesktopPetAlwaysOnTopBox.IsChecked = _preferences.DesktopPet.AlwaysOnTop;
            PopulateDesktopPetChoices(_preferences.DesktopPet.PetId);
            DesktopPetExpandDirectionBox.ItemsSource = new[]
            {
                new ComboBoxItem { Tag = "left", Content = "向左展开（默认，适合放在桌面右侧）" },
                new ComboBoxItem { Tag = "right", Content = "向右展开（适合放在桌面左侧）" }
            };
            var currentDir = _preferences.DesktopPet.IsExpandRight ? "right" : "left";
            DesktopPetExpandDirectionBox.SelectedItem = DesktopPetExpandDirectionBox.Items
                .Cast<ComboBoxItem>().FirstOrDefault(item => (string?)item.Tag == currentDir);
            DesktopPetScaleBox.Value = Math.Clamp(_preferences.DesktopPet.Scale, 0.5, 2.0);
            UpdateSliderReadouts();
            var turn = _preferences.TurnTaking ?? new TurnTakingSettings();
            SplitRepliesBox.IsChecked = turn.SplitReplies;
            ListeningSignalsBox.IsChecked = turn.EnableListeningSignals;
            DebounceBox.Value = turn.DebounceMs;
            StyleInstructionBox.Text = turn.StyleInstruction;
            ExplicitFeedbackBox.IsChecked = _preferences.ExplicitExpressionFeedback;
            SendShortcutBox.Text = _preferences.Shortcuts.Send;
            SendImmediatelyShortcutBox.Text = _preferences.Shortcuts.SendImmediately;
            NewLineShortcutBox.Text = _preferences.Shortcuts.NewLine;
            CancelReplyShortcutBox.Text = _preferences.Shortcuts.CancelReply;
            NewConversationShortcutBox.Text = _preferences.Shortcuts.NewConversation;
            OpenStickersShortcutBox.Text = _preferences.Shortcuts.OpenStickers;
            OpenCharacterShortcutBox.Text = _preferences.Shortcuts.OpenCharacterEditor;

            var automaticDevice = PreferredAutomaticDevice(_devices);
            ComputeDeviceBox.ItemsSource = new[]
            {
                new DeviceChoice("auto-discrete", automaticDevice is null ? "自动选择独立显卡" :
                    $"自动 · {automaticDevice.Name}（推荐 {automaticDevice.RecommendedContextSize / 1024}K）",
                    automaticDevice?.RecommendedContextSize)
            }.Append(new DeviceChoice("remote", "网络服务（不使用本地 GPU）")).Concat(_devices.Select(item => new DeviceChoice(item.Id,
                $"{item.Name}（{item.PerformanceTierId} · 推荐 {item.RecommendedContextSize / 1024}K）",
                item.RecommendedContextSize))).ToArray();

            SpeechModelBox.ItemsSource = new[] { new ModelChoice("", "不启用语音识别") }
                .Concat(_speechModels.Where(item => item.Available).Select(item => new ModelChoice(item.Id, item.DisplayName))).ToArray();
            var textModelId = _preferences.ActiveModelId ?? _models.FirstOrDefault(model => model.SelectedForText)?.Id;
            var visionModelId = _preferences.ActiveVisionModelId ?? _models.FirstOrDefault(model => model.SelectedForVision)?.Id;

            _refreshingChoices = true;
            PopulateModelChoices();
            Select(TextModelBox, textModelId);
            Select(VisionModelBox, visionModelId);
            Select(SpeechModelBox, _preferences.ActiveSpeechModelId);
            _refreshingChoices = false;
            if (textModelId is not null && _models.FirstOrDefault(m => m.Id == textModelId) is { } activeModel)
                LoadTuning(activeModel);

            var library = _modelLibrary = new ModelLibraryPanel(_api, _models, textModelId);
            library.ModelsChanged += models =>
            {
                CaptureTuningDraft();
                var currentTextId = Choice(TextModelBox)?.Id;
                var currentVisionId = Choice(VisionModelBox)?.Id;
                _models = models;
                foreach (var m in _models)
                    _tuningDrafts.TryAdd(m.Id, new ModelTuningPreferences
                    {
                        ActiveModelId = m.Id, Temperature = m.Temperature, ContextSize = m.ContextSize, MaxOutputTokens = m.MaxOutputTokens,
                        GpuLayers = m.GpuLayers, ComputeDevice = m.ComputeDevice, EnableThinking = m.EnableThinking
                    });
                _refreshingChoices = true;
                PopulateModelChoices();
                Select(TextModelBox, currentTextId);
                Select(VisionModelBox, currentVisionId);
                _refreshingChoices = false;
            };
            library.ModelActivated += async activated =>
            {
                _refreshingChoices = true;
                Select(TextModelBox, activated.Id);
                _refreshingChoices = false;
                LoadTuning(activated);
                try
                {
                    var visionId = Choice(VisionModelBox)?.Id;
                    var speechId = Choice(SpeechModelBox)?.Id;
                    _models = await _api.UpdateModelSelectionAsync(new UpdateModelSelectionRequest(
                        activated.Id, string.IsNullOrEmpty(visionId) ? null : visionId,
                        string.IsNullOrEmpty(speechId) ? null : speechId, null));
                    Saved = true;
                    StatusText.Text = $"已切换当前文字模型为：{activated.DisplayName}";
                }
                catch (Exception ex) { StatusText.Text = $"模型已选中，请点击「保存设置」确认：{ex.Message}"; }
            };
            ModelLibraryHost.Content = library;

            var charId = _contextCharacterId ?? _preferences.SelectedCharacterId ?? "author-character";
            var convId = _contextConversationId ?? _preferences.ActiveConversationId ?? "";
            ProactiveSettingsHost.Content = new ProactiveSettingsPanel(_api, charId, convId, narrator: true);
            BackupRestoreHost.Content = new BackupRestoreSettingsPanel(_api);

            var activeLabel = _models.FirstOrDefault(m => m.Id == textModelId)?.DisplayName ?? textModelId ?? "未选择";
            RuntimeText.Text = runtime.State == "ready"
                ? $"运行正常\n当前模型：{activeLabel}"
                : $"{runtime.Error ?? runtime.State}\n当前模型：{activeLabel}";
            DeviceText.Text = _devices.Count == 0 ? "未发现可用计算设备" : "计算设备：" + string.Join("、", _devices.Select(item => item.Name));
            await LoadPreviewAsync(UserAvatarPreview, _preferences.UserAvatarUrl);
            await LoadPreviewAsync(BackgroundPreview, _preferences.BackgroundUrl);
        }
        catch (Exception ex) { StatusText.Text = $"设置读取失败：{ex.Message}"; }
    }

    private static ModelChoice? Choice(ComboBox box) => box.SelectedItem as ModelChoice ?? (box.SelectedItem as ComboBoxItem)?.Content as ModelChoice;

    private static void Select(ComboBox box, string? id)
    {
        box.SelectedItem = box.ItemsSource?.Cast<object>().FirstOrDefault(item => (item as ModelChoice ?? (item as ComboBoxItem)?.Content as ModelChoice)?.Id == (id ?? ""));
    }

    private void TextModel_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_refreshingChoices) return;
        CaptureTuningDraft();
        if (Choice(TextModelBox) is not ModelChoice choice || _models.FirstOrDefault(item => item.Id == choice.Id) is not { } model) return;
        LoadTuning(model);
        _modelLibrary?.SetActiveTextModelId(model.Id);
    }

    private void TuningModel_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_refreshingChoices) return;
        CaptureTuningDraft();
        if (Choice(TuningModelBox) is { } choice && _models.FirstOrDefault(x => x.Id == choice.Id) is { } model) LoadTuning(model);
    }

    private void LoadTuning(ModelProfileResponse model)
    {
        _editingModelId = model.Id;
        if (_tuningDrafts.TryGetValue(model.Id, out var draft))
            model = model with
            {
                Temperature = draft.Temperature ?? model.Temperature, MaxOutputTokens = draft.MaxOutputTokens ?? model.MaxOutputTokens,
                ContextSize = draft.ContextSize ?? model.ContextSize, GpuLayers = draft.GpuLayers ?? model.GpuLayers,
                ComputeDevice = draft.ComputeDevice ?? model.ComputeDevice, EnableThinking = draft.EnableThinking ?? model.EnableThinking
            };
        TemperatureBox.Value = (decimal)model.Temperature;
        MaxOutputBox.Value = model.MaxOutputTokens;
        ContextSizeBox.Value = model.ContextSize;
        GpuLayersBox.Value = model.GpuLayers;
        ThinkingBox.IsChecked = model.EnableThinking;
        var configuredDevice = string.IsNullOrWhiteSpace(model.ComputeDevice) ? "auto-discrete" : model.ComputeDevice;
        ComputeDeviceBox.SelectedItem = ComputeDeviceBox.ItemsSource?.Cast<DeviceChoice>().FirstOrDefault(item => item.Id == configuredDevice)
                                        ?? ComputeDeviceBox.ItemsSource?.Cast<DeviceChoice>().FirstOrDefault();
    }

    private static ComboBoxItem ModelItem(ModelProfileResponse model)
    {
        var sourceTag = model.Source switch { "network" => "[外接 API] ", "built-in" => "[内置本地] ", _ => "[本地] " };
        return new()
        {
            Content = new ModelChoice(model.Id, $"{sourceTag}{model.DisplayName} · {model.ModelName}" + (model.Available ? "" : "（文件不可用）")),
            IsEnabled = model.Available
        };
    }

    private void PopulateModelChoices()
    {
        var ordered = _models.OrderByDescending(x => x.Source == "network").ThenBy(x => x.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToArray();
        TuningModelBox.ItemsSource = ordered.Where(x => x.Capabilities.Text || x.Capabilities.Vision).Select(ModelItem).ToArray();
        Select(TuningModelBox, _editingModelId);
        TextModelBox.ItemsSource = ordered.Where(x => x.Capabilities.Text).Select(ModelItem).ToArray();
        VisionModelBox.ItemsSource = new[] { new ComboBoxItem { Content = new ModelChoice("", "不单独指定") } }
            .Concat(ordered.Where(x => x.Capabilities.Vision).Select(ModelItem)).ToArray();
    }

    private void CaptureTuningDraft()
    {
        if (_editingModelId is not { } id) return;
        _tuningDrafts[id] = new ModelTuningPreferences
        {
            ActiveModelId = id, Temperature = (double?)TemperatureBox.Value,
            MaxOutputTokens = (int?)MaxOutputBox.Value, ContextSize = (int?)ContextSizeBox.Value, GpuLayers = (int?)GpuLayersBox.Value,
            ComputeDevice = (ComputeDeviceBox.SelectedItem as DeviceChoice)?.Id, EnableThinking = ThinkingBox.IsChecked == true
        };
    }

    private void AdvancedSettingsToggle_Changed(object? sender, RoutedEventArgs e)
    {
        var expanded = AdvancedSettingsToggle.IsChecked == true;
        AdvancedSettingsPanel.IsVisible = expanded;
        AdvancedSettingsChevron.Text = expanded ? "▴" : "▾";
        if (expanded) UiMotion.AnimateFadeSlide(AdvancedSettingsPanel, fromY: 6, durationMs: 150);
    }

    private void ExplicitFeedbackToggle_Changed(object? sender, RoutedEventArgs e)
    {
        var expanded = ExplicitFeedbackToggle.IsChecked == true;
        ExplicitFeedbackPanel.IsVisible = expanded;
        ExplicitFeedbackChevron.Text = expanded ? "▴" : "▾";
        if (expanded) UiMotion.AnimateFadeSlide(ExplicitFeedbackPanel, fromY: 6, durationMs: 150);
    }

    private async void Save_Click(object? sender, RoutedEventArgs e)
    {
        if (_preferences is null) return;
        var displayName = DisplayNameBox.Text?.Trim();
        var accent = AccentColorBox.Text?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(displayName)) { StatusText.Text = "显示名称不能为空"; SwitchSection(NavProfileButton, ProfileSection); DisplayNameBox.Focus(); return; }
        if (!Regex.IsMatch(accent, "^#[0-9A-Fa-f]{6}([0-9A-Fa-f]{2})?$")) { StatusText.Text = "强调色必须使用 #RRGGBB 格式"; SwitchSection(NavAppearanceButton, AppearanceSection); AccentColorBox.Focus(); return; }
        if (Choice(TextModelBox) is not ModelChoice textModel) { StatusText.Text = "请选择文字模型"; SwitchSection(NavModelsButton, ModelsSection); return; }
        if (_models.Any(x => !x.Available && (x.Id == textModel.Id || x.Id == Choice(VisionModelBox)?.Id)))
        { StatusText.Text = "所选模型文件不可用，请恢复文件并刷新或选择其他模型"; SwitchSection(NavModelsButton, ModelsSection); return; }
        var shortcuts = new ShortcutSettings
        {
            Send = Shortcut(SendShortcutBox, "Enter"),
            SendImmediately = Shortcut(SendImmediatelyShortcutBox, "Ctrl+Enter"),
            NewLine = Shortcut(NewLineShortcutBox, "Shift+Enter"),
            CancelReply = Shortcut(CancelReplyShortcutBox, "Escape"),
            NewConversation = Shortcut(NewConversationShortcutBox, "Ctrl+N"),
            OpenStickers = Shortcut(OpenStickersShortcutBox, "Ctrl+E"),
            OpenCharacterEditor = Shortcut(OpenCharacterShortcutBox, "Ctrl+Shift+C")
        };
        if (SettingsDraftService.ValidateShortcuts(shortcuts) is { } shortcutError)
        {
            StatusText.Text = shortcutError.Message;
            SwitchSection(NavShortcutsButton, ShortcutsSection);
            return;
        }

        try
        {
            IsEnabled = false;
            StatusText.Text = "正在保存…";
            var oldTurn = _preferences.TurnTaking ?? new TurnTakingSettings();
            var turn = oldTurn with
            {
                SplitReplies = SplitRepliesBox.IsChecked == true,
                EnableListeningSignals = ListeningSignalsBox.IsChecked == true,
                DebounceMs = (int)(DebounceBox.Value ?? oldTurn.DebounceMs),
                StyleInstruction = StyleInstructionBox.Text?.Trim() ?? ""
            };
            var selectedLayout = (MainWindowLayoutBox.SelectedItem as ComboBoxItem)?.Tag as string ?? MainWindowLayoutModes.Messenger;
            LayoutChanged = false;
            var selectedComposerStyle = (ChatComposerStyleBox.SelectedItem as ComboBoxItem)?.Tag as string ?? ChatComposerStyles.Edge;
            var theme = _preferences.Theme with
            {
                ThemeMode = (ThemeModeBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "system",
                AccentColor = accent,
                UseGlassEffects = GlassEffectsBox.IsChecked == true,
                BackgroundImageOpacity = BackgroundOpacityBox.Value,
                BackgroundDimOpacity = BackgroundDimBox.Value,
                BackgroundBlurRadius = BackgroundBlurBox.Value,
                AvatarSize = Math.Round(Math.Clamp(AvatarSizeBox.Value, 32, 60)),
                BubbleFontSize = Math.Round(Math.Clamp(BubbleFontSizeBox.Value, 12, 20), 1),
                MainWindowLayoutMode = selectedLayout,
                ChatComposerStyle = selectedComposerStyle,
                ShowComposerStatusHint = ShowComposerStatusHintBox.IsChecked == true
            };
            var expandDirection = (DesktopPetExpandDirectionBox.SelectedItem as ComboBoxItem)?.Tag as string == "right"
                ? "right"
                : null;
            var selectedPetTag = (DesktopPetProviderBox.SelectedItem as ComboBoxItem)?.Tag as string;
            var petId = string.IsNullOrWhiteSpace(selectedPetTag) || string.Equals(selectedPetTag, DesktopPetRegistry.DefaultPetId, StringComparison.OrdinalIgnoreCase)
                ? null
                : selectedPetTag;
            var desktopPet = new DesktopPetPreferences
            {
                Enabled = DesktopPetEnabledBox.IsChecked == true,
                AlwaysOnTop = DesktopPetAlwaysOnTopBox.IsChecked == true,
                Scale = Math.Round(Math.Clamp(DesktopPetScaleBox.Value, 0.5, 3.0), 2),
                ExpandDirection = expandDirection,
                PetId = petId
            };
            var profile = _preferences.UserProfile with { DisplayName = displayName, Signature = SignatureBox.Text?.Trim() ?? "" };
            var visionId = Choice(VisionModelBox)?.Id;
            var speechId = Choice(SpeechModelBox)?.Id;
            CaptureTuningDraft();
            var saved = await _api.SaveSettingsAsync(new SaveSettingsRequest(
                new UpdateClientPreferencesRequest(_preferences.SelectedCharacterId, null, profile, desktopPet, shortcuts, turn, theme, ExplicitFeedbackBox.IsChecked == true),
                new UpdateAppearanceMediaRequest(_backgroundMediaId, _clearBackground, _userAvatarMediaId, _clearUserAvatar, null, null),
                new UpdateModelSelectionRequest(textModel.Id, string.IsNullOrEmpty(visionId) ? null : visionId,
                    string.IsNullOrEmpty(speechId) ? null : speechId, HasTuningChanges() ?
                        _tuningDrafts.Where(pair => _models.Any(model => model.Id == pair.Key)).ToDictionary() : null)));
            _preferences = saved.Preferences;
            _models = saved.Models;
            Saved = true;
            CloseRequested?.Invoke();
        }
        catch (Exception ex) { StatusText.Text = $"保存失败：{ex.Message}"; IsEnabled = true; }
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => CloseRequested?.Invoke();
    private bool HasTuningChanges() => _tuningDrafts.Any(pair => !_initialTunings.TryGetValue(pair.Key, out var initial) || initial != pair.Value);
    private static string Shortcut(TextBox input, string fallback) => string.IsNullOrWhiteSpace(input.Text) ? fallback : input.Text.Trim();
    private sealed record ModelChoice(string Id, string Name) { public override string ToString() => Name; }
    internal static ComputeDeviceResponse? PreferredAutomaticDevice(IEnumerable<ComputeDeviceResponse> devices) =>
        devices.FirstOrDefault(device => !device.IsIntegrated) ?? devices.FirstOrDefault();

    private sealed record DeviceChoice(string Id, string Name, int? RecommendedContextSize = null) { public override string ToString() => Name; }

    private void PopulateDesktopPetChoices(string? selectedPetId)
    {
        _petRegistry.ReloadCustomPacks();
        var descriptors = _petRegistry.GetAllDescriptors();
        DesktopPetProviderBox.ItemsSource = descriptors.Select(d => new ComboBoxItem
        {
            Tag = d.Id,
            Content = $"{d.Name}（{(d.IsBuiltIn ? "内置" : "自定义")}）— {d.Description}"
        }).ToArray();
        var resolvedId = _petRegistry.Resolve(selectedPetId).Descriptor.Id;
        DesktopPetProviderBox.SelectedItem = DesktopPetProviderBox.Items
            .Cast<ComboBoxItem>().FirstOrDefault(item => string.Equals((string?)item.Tag, resolvedId, StringComparison.OrdinalIgnoreCase))
            ?? DesktopPetProviderBox.Items.Cast<ComboBoxItem>().FirstOrDefault();
    }

    private async void ImportCustomPet_Click(object? sender, RoutedEventArgs e)
    {
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null) return;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择自定义桌宠图片（透明底 PNG / WebP 效果最佳）",
            AllowMultiple = false,
            FileTypeFilter = [FilePickerFileTypes.ImageAll]
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        try
        {
            var imported = await _petRegistry.ImportCustomImagePackAsync(path, Path.GetFileNameWithoutExtension(path));
            PopulateDesktopPetChoices(imported.Id);
            DesktopPetEnabledBox.IsChecked = true;
            StatusText.Text = $"已导入自定义桌宠「{imported.Name}」，点击底部「保存设置」即可切换启用";
        }
        catch (Exception ex) { StatusText.Text = $"导入桌宠失败：{ex.Message}"; }
    }

    private void OpenCustomPetFolder_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_petRegistry.CustomPacksDirectory);
            Process.Start(new ProcessStartInfo { FileName = _petRegistry.CustomPacksDirectory, UseShellExecute = true });
        }
        catch (Exception ex) { StatusText.Text = $"无法打开目录：{ex.Message}"; }
    }

    private void RefreshCustomPets_Click(object? sender, RoutedEventArgs e)
    {
        var current = (DesktopPetProviderBox.SelectedItem as ComboBoxItem)?.Tag as string ?? _preferences?.DesktopPet.PetId;
        PopulateDesktopPetChoices(current);
        StatusText.Text = $"已重新扫描自定义桌宠目录（共 {_petRegistry.GetAllDescriptors().Count} 个可用桌宠）";
    }

    private async void ChooseUserAvatar_Click(object? sender, RoutedEventArgs e) => await ChooseImageAsync(true);
    private async void ChooseBackground_Click(object? sender, RoutedEventArgs e) => await ChooseImageAsync(false);
    private void ClearUserAvatar_Click(object? sender, RoutedEventArgs e) { _clearUserAvatar = true; _userAvatarMediaId = null; UserAvatarPreview.Source = null; UserAvatarPreview.IsVisible = false; }
    private void ClearBackground_Click(object? sender, RoutedEventArgs e) { _clearBackground = true; _backgroundMediaId = null; BackgroundPreview.Source = null; BackgroundPreview.IsVisible = false; }
    private async Task ChooseImageAsync(bool avatar)
    {
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider; if (storage is null) return;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions { Title = avatar ? "选择用户头像" : "选择聊天背景", AllowMultiple = false, FileTypeFilter = new[] { FilePickerFileTypes.ImageAll } });
        var file = files.FirstOrDefault(); var path = file?.TryGetLocalPath(); if (file is null || path is null) return;
        try
        {
            await using var stream = File.OpenRead(path); var media = await _api.UploadAsync(stream, file.Name, Mime(path));
            var preview = avatar ? UserAvatarPreview : BackgroundPreview; preview.Source = new Bitmap(path); preview.IsVisible = true;
            if (avatar) { _userAvatarMediaId = media.Id; _clearUserAvatar = false; } else { _backgroundMediaId = media.Id; _clearBackground = false; }
        }
        catch (Exception ex) { StatusText.Text = $"图片读取失败：{ex.Message}"; }
    }
    private async Task LoadPreviewAsync(Image image, string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        try { var content = await _api.DownloadAsync(url); image.Source = new Bitmap(new MemoryStream(content.Bytes)); image.IsVisible = true; } catch { }
    }
    private static string Mime(string path) => Path.GetExtension(path).ToLowerInvariant() switch { ".png" => "image/png", ".webp" => "image/webp", _ => "image/jpeg" };
}
