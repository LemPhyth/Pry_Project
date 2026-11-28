using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Pry.Client;
using Pry.Contracts;
using Pry.Core.Models;
using Pry.App.Services;

namespace Pry.App;

internal sealed class ModelLibraryPanel : UserControl
{
    private sealed record NetworkPreset(string Label, string DisplayName, string ModelName, string BaseUrl,
        bool Vision, int ContextSize, int MaxOutputTokens, double Temperature, bool EnableThinking, string[] Tags);

    private static readonly NetworkPreset[] Presets =
    [
        new("DeepSeek", "DeepSeek Chat", "deepseek-chat", "https://api.deepseek.com/v1",
            false, 65536, 4096, 0.7, false, ["network", "deepseek"]),
        new("DeepSeek 推理", "DeepSeek Reasoner", "deepseek-reasoner", "https://api.deepseek.com/v1",
            false, 65536, 4096, 0.7, true, ["network", "deepseek", "reasoning"]),
        new("OpenAI", "OpenAI GPT-4o mini", "gpt-4o-mini", "https://api.openai.com/v1",
            true, 128000, 4096, 0.7, false, ["network", "openai"]),
        new("通义千问", "通义千问 Qwen-Plus", "qwen-plus", "https://dashscope.aliyuncs.com/compatible-mode/v1",
            false, 131072, 4096, 0.7, false, ["network", "qwen"]),
        new("硅基流动", "SiliconFlow Qwen2.5", "Qwen/Qwen2.5-7B-Instruct", "https://api.siliconflow.cn/v1",
            false, 32768, 2048, 0.7, false, ["network", "siliconflow"]),
        new("OpenRouter", "OpenRouter DeepSeek", "deepseek/deepseek-chat", "https://openrouter.ai/api/v1",
            false, 65536, 4096, 0.7, false, ["network", "openrouter"]),
    ];

    private readonly PryBackendClient _api;
    private IReadOnlyList<ModelProfileResponse> _models;
    private readonly StackPanel _rows = new() { Spacing = 10 };
    private readonly Border _editorCard;
    private readonly StackPanel _editor = new() { Spacing = 12 };
    private readonly TextBox _search = new() { Watermark = "搜索模型名称、标识或标签" };
    private readonly ComboBox _source = new() { ItemsSource = new[] { "全部来源", "外接 API", "内置本地", "本地发现" }, SelectedIndex = 0 };
    private readonly ComboBox _purpose = new() { ItemsSource = new[] { "全部用途", "聊天", "视觉", "记忆检索" }, SelectedIndex = 0 };
    private readonly ComboBox _embedding = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly CheckBox _enabled = new() { Content = "启用语义记忆检索" };
    private readonly TextBlock _embeddingStatus = Text("正在读取记忆索引状态…"), _status = Text("");
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(5) };
    private bool _polling, _embeddingLoaded;
    private string? _activeTextModelId;

    public event Action<IReadOnlyList<ModelProfileResponse>>? ModelsChanged;
    public event Action<ModelProfileResponse>? ModelActivated;

    public ModelLibraryPanel(PryBackendClient api, IReadOnlyList<ModelProfileResponse> models, string? activeTextModelId = null)
    {
        _api = api;
        _models = models;
        _activeTextModelId = activeTextModelId ?? models.FirstOrDefault(m => m.SelectedForText)?.Id;

        _editorCard = new Border
        {
            IsVisible = false,
            Background = PryVisualTheme.Get("Panel"),
            BorderBrush = PryVisualTheme.Get("Accent"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(20),
            Child = _editor
        };

        // 1. Top prominent External API Quick-Connect + Model Library card
        var quickConnect = new StackPanel { Spacing = 14 };
        quickConnect.Children.Add(PryUi.Heading("外接 API 快捷接入"));
        quickConnect.Children.Add(PryUi.Hint("选择常用服务商一键填好接口地址，只需粘贴 API Key 即可加密保存到本机并启用（支持任何 OpenAI 兼容接口）。"));

        var presetWrap = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var preset in Presets)
        {
            var btn = new Button
            {
                Content = $"+ {preset.Label}",
                Margin = new Thickness(0, 0, 8, 8),
                Padding = new Thickness(14, 7),
                CornerRadius = new CornerRadius(18)
            };
            btn.Click += (_, _) => EditNetwork(null, preset);
            presetWrap.Children.Add(btn);
        }
        var customBtn = new Button
        {
            Content = "+ 自定义 OpenAI 兼容 API",
            Classes = { "primary" },
            Margin = new Thickness(0, 0, 8, 8),
            Padding = new Thickness(14, 7),
            CornerRadius = new CornerRadius(18)
        };
        customBtn.Click += (_, _) => EditNetwork(null, null);
        presetWrap.Children.Add(customBtn);

        quickConnect.Children.Add(presetWrap);
        quickConnect.Children.Add(_status);
        quickConnect.Children.Add(_editorCard);

        // 2. Model Catalog card
        var catalog = new StackPanel { Spacing = 14 };
        catalog.Children.Add(PryUi.Heading("已配置模型列表"));
        catalog.Children.Add(PryUi.Hint("管理本地模型与已接入的外接 API，支持一键切换当前聊天模型。"));
        catalog.Children.Add(_search);
        var scan = ActionButton("扫描本地模型", async () =>
        {
            var result = await _api.ScanModelsAsync();
            UpdateModels(result.Models);
            _status.Text = $"本地扫描完成，新增 {result.AddedCount} 个模型";
        });
        _source.MinWidth = 128;
        _purpose.MinWidth = 128;
        catalog.Children.Add(PryUi.Actions(_source, _purpose, scan));
        catalog.Children.Add(_rows);

        // 3. Semantic Memory (Embedding) card — placed cleanly below model management
        var memory = new StackPanel { Spacing = 14 };
        memory.Children.Add(PryUi.Heading("语义记忆检索（Embedding）"));
        memory.Children.Add(PryUi.Hint("可选增强：用 Embedding 帮助角色按语义查找相关记忆，不负责生成聊天回复。"));
        memory.Children.Add(_enabled);
        memory.Children.Add(PryUi.Field("记忆检索模型", _embedding));
        memory.Children.Add(_embeddingStatus);
        var apply = ActionButton("保存记忆检索设置", async () =>
        {
            var id = (_embedding.SelectedItem as ComboBoxItem)?.Tag as string;
            var state = await _api.UpdateEmbeddingSettingsAsync(new UpdateEmbeddingSettingsRequest(_enabled.IsChecked == true, _enabled.IsChecked == true ? id : null));
            ShowEmbeddingStatus(state);
            _status.Text = "记忆检索设置已保存";
        });
        var reindex = ActionButton("补建索引", async () => ShowEmbeddingStatus(await _api.ReindexMemoriesAsync()));
        memory.Children.Add(PryUi.Actions(apply, reindex));

        Content = new StackPanel
        {
            Spacing = 20,
            Children = { PryUi.Section(quickConnect), PryUi.Section(catalog), PryUi.Section(memory) }
        };

        _search.TextChanged += (_, _) => Render();
        _source.SelectionChanged += (_, _) => Render();
        _purpose.SelectionChanged += (_, _) => Render();
        Render();
        PopulateEmbedding();
        AttachedToVisualTree += async (_, _) => { await PollEmbeddingAsync(); _timer.Start(); };
        DetachedFromVisualTree += (_, _) => _timer.Stop();
        _timer.Tick += async (_, _) => await PollEmbeddingAsync();
    }

    public void OpenNewExternalApiForm() => EditNetwork(null, Presets[0]);

    public void SetActiveTextModelId(string? modelId)
    {
        if (_activeTextModelId == modelId) return;
        _activeTextModelId = modelId;
        Render();
    }

    private static TextBlock Text(string value, double size = 13) => new()
    {
        Text = value, FontSize = size,
        FontWeight = size >= 16 ? FontWeight.SemiBold : FontWeight.Normal,
        Foreground = PryVisualTheme.Get(size >= 16 ? "Text" : "Muted"),
        TextWrapping = TextWrapping.Wrap, LineHeight = size >= 16 ? 24 : 20
    };

    private static Border Badge(string text, bool highlight = false) => new()
    {
        Background = PryVisualTheme.Get(highlight ? "BadgeSurface" : "Button"),
        CornerRadius = new CornerRadius(10),
        Padding = new Thickness(9, 3),
        Margin = new Thickness(0, 0, 6, 0),
        Child = new TextBlock
        {
            Text = text,
            FontSize = 11,
            FontWeight = highlight ? FontWeight.SemiBold : FontWeight.Normal,
            Foreground = PryVisualTheme.Get(highlight ? "BadgeText" : "Muted")
        }
    };

    private Button ActionButton(string label, Func<Task> action, bool primary = false)
    {
        var button = new Button { Content = label, Margin = new Thickness(0, 0, 8, 4) };
        if (primary) button.Classes.Add("primary");
        button.Click += async (_, _) =>
        {
            if (!IsEnabled) return;
            IsEnabled = false;
            try { await action(); }
            catch (Exception ex) { _status.Text = $"操作失败：{ex.Message}"; }
            finally { IsEnabled = true; }
        };
        return button;
    }

    private void UpdateModels(IReadOnlyList<ModelProfileResponse> models)
    {
        _models = models;
        Render();
        PopulateEmbedding();
        ModelsChanged?.Invoke(models);
    }

    private void PopulateEmbedding()
    {
        var selected = (_embedding.SelectedItem as ComboBoxItem)?.Tag as string;
        _embedding.ItemsSource = _models.Where(x => x.Capabilities.Embeddings).Select(x => new ComboBoxItem
        {
            Tag = x.Id,
            Content = $"{x.DisplayName} · {Source(x.Source)}{(x.Available ? "" : " · 文件不可用")}",
            IsEnabled = x.Available
        }).ToArray();
        _embedding.SelectedItem = _embedding.Items.Cast<ComboBoxItem>().FirstOrDefault(x => (string?)x.Tag == selected);
        _embedding.PlaceholderText = _embedding.ItemCount == 0 ? "尚未发现 Embedding 模型，可稍后添加或扫描本地模型" : "请选择记忆检索模型";
    }

    private async Task PollEmbeddingAsync()
    {
        if (_polling) return;
        _polling = true;
        try
        {
            var state = await _api.GetEmbeddingStatusAsync();
            ShowEmbeddingStatus(state);
            if (!_embeddingLoaded)
            {
                _enabled.IsChecked = state.Enabled;
                _embedding.SelectedItem = _embedding.Items.Cast<ComboBoxItem>().FirstOrDefault(x => (string?)x.Tag == state.ModelId);
                _embeddingLoaded = true;
            }
        }
        catch (Exception ex) { _embeddingStatus.Text = $"读取失败，将自动重试：{ex.Message}"; }
        finally { _polling = false; }
    }

    private void ShowEmbeddingStatus(EmbeddingStatusResponse state) => _embeddingStatus.Text =
        (state.State switch
        {
            "disabled" => "已停用",
            "idle" => "已选择，等待按需启动",
            "indexing" => "正在建立索引",
            "ready" => "语义记忆就绪",
            "degraded" => "语义检索暂不可用，仍可使用关键词记忆与普通聊天",
            _ => "等待状态更新"
        }) + $" · 已索引 {state.IndexedCount}，待处理 {state.PendingCount}";

    private static string Source(string source) => source switch
    {
        "built-in" => "内置本地",
        "network" => "外接 API",
        _ => "本地发现"
    };

    private void Render()
    {
        _rows.Children.Clear();
        var ordered = _models
            .OrderByDescending(m => m.Id == _activeTextModelId)
            .ThenByDescending(m => m.Source == "network")
            .ThenBy(m => m.DisplayName, StringComparer.CurrentCultureIgnoreCase);

        foreach (var model in ordered.Where(x =>
                     (_source.SelectedIndex == 0 || Source(x.Source) == _source.SelectedItem?.ToString()) &&
                     (_purpose.SelectedIndex switch
                     {
                         1 => x.Capabilities.Text,
                         2 => x.Capabilities.Vision,
                         3 => x.Capabilities.Embeddings,
                         _ => true
                     }) &&
                     $"{x.DisplayName} {x.ModelName} {string.Join(' ', x.Tags)}".Contains(_search.Text ?? "", StringComparison.OrdinalIgnoreCase)))
        {
            var isCurrent = model.Id == _activeTextModelId;
            var cardContent = new StackPanel { Spacing = 8 };

            var header = new WrapPanel { Orientation = Orientation.Horizontal };
            header.Children.Add(new TextBlock
            {
                Text = model.DisplayName,
                FontSize = 15,
                FontWeight = FontWeight.SemiBold,
                Foreground = PryVisualTheme.Get("Text"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            });
            header.Children.Add(Badge(Source(model.Source), highlight: model.Source == "network"));
            if (isCurrent) header.Children.Add(Badge("当前聊天模型", highlight: true));
            cardContent.Children.Add(header);

            var availability = model.Source == "network"
                ? (model.HasApiKey ? "密钥已本机加密保存" : "未填写密钥（请点编辑填入 Key，或配置环境变量）")
                : (model.Available ? "本地文件就绪" : "文件不可用，请恢复后重新扫描");
            var caps = string.Join(" / ", new[]
            {
                model.Capabilities.Text ? "聊天" : null,
                model.Capabilities.Vision ? "视觉" : null,
                model.Capabilities.Embeddings ? "记忆检索" : null
            }.Where(x => x is not null));
            cardContent.Children.Add(Text($"{model.ModelName}  ·  {caps}  ·  {availability}"));

            var actionControls = new List<Control>();
            if (model.Capabilities.Text && model.Available && !isCurrent)
            {
                var useBtn = new Button { Content = "设为当前聊天模型", Classes = { "primary" }, Margin = new Thickness(0, 0, 8, 4) };
                useBtn.Click += (_, _) =>
                {
                    _activeTextModelId = model.Id;
                    Render();
                    ModelActivated?.Invoke(model);
                    _status.Text = $"已选为当前文字模型：{model.DisplayName}（点击底部「保存设置」或立即生效）";
                };
                actionControls.Add(useBtn);
            }
            if (model.Source == "network")
            {
                var edit = new Button { Content = "编辑配置 / API Key", Margin = new Thickness(0, 0, 8, 4) };
                edit.Click += (_, _) => EditNetwork(model, null);
                var remove = ActionButton("确认删除", async () =>
                {
                    await _api.DeleteNetworkModelAsync(model.Id);
                    UpdateModels(_models.Where(x => x.Id != model.Id).ToArray());
                    _status.Text = $"已删除外接 API 配置：{model.DisplayName}";
                });
                remove.Classes.Add("danger");
                actionControls.Add(edit);
                actionControls.Add(new Expander { Header = "删除…", Content = remove });
            }

            var tags = new TextBox { Text = string.Join(", ", model.Tags), Watermark = "标签，用逗号分隔" };
            var tagSave = ActionButton("保存标签", async () =>
            {
                var updated = await _api.UpdateModelTagsAsync(model.Id, new UpdateModelTagsRequest(Tags(tags.Text)));
                UpdateModels(_models.Select(x => x.Id == updated.Id ? updated : x).ToArray());
                _status.Text = "标签已保存";
            });
            if (actionControls.Count > 0) cardContent.Children.Add(PryUi.Actions(actionControls.ToArray()));
            cardContent.Children.Add(new Expander
            {
                Header = model.Tags.Count == 0 ? "标签管理" : "标签：" + string.Join(" · ", model.Tags.Take(4)),
                Content = new StackPanel { Spacing = 8, Margin = new Thickness(0, 6, 0, 0), Children = { tags, tagSave } }
            });

            _rows.Children.Add(new Border
            {
                Padding = new Thickness(16),
                CornerRadius = new CornerRadius(12),
                Background = PryVisualTheme.Get(isCurrent ? "Selection" : "Panel"),
                BorderBrush = PryVisualTheme.Get(isCurrent ? "Accent" : "Border"),
                BorderThickness = new Thickness(1),
                Child = cardContent
            });
        }
        if (_rows.Children.Count == 0)
            _rows.Children.Add(Text("没有符合条件的模型。可调整筛选、扫描本地模型或点击上方预设快捷接入外接 API。"));
    }

    private static string[] Tags(string? value) =>
        (value ?? "").Split(new[] { ',', '，' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private void EditNetwork(ModelProfileResponse? model, NetworkPreset? preset)
    {
        _editor.Children.Clear();
        _editorCard.IsVisible = true;
        _editor.Children.Add(Text(model is null
            ? (preset is null ? "接入自定义 OpenAI 兼容 API" : $"快捷接入 {preset.Label}")
            : $"编辑外接 API：{model.DisplayName}", 16));
        _editor.Children.Add(Text("API 密钥仅以 Windows DPAPI 加密存于本机，绝不写入明文配置或备份包。"));

        TextBox Field(string label, string? value, string? watermark = null)
        {
            var box = new TextBox { Text = value, Watermark = watermark };
            _editor.Children.Add(PryUi.Field(label, box));
            return box;
        }

        var name = Field("显示名称", model?.DisplayName ?? preset?.DisplayName, "例如 DeepSeek Chat");
        var identifier = Field("模型 ID（model）", model?.ModelName ?? preset?.ModelName, "例如 deepseek-chat / gpt-4o-mini");
        var url = Field("API 基础地址（Base URL，需 HTTPS 或本机回环）", preset?.BaseUrl,
            model is null ? "例如 https://api.deepseek.com/v1" : "留空保留原地址，输入新地址则覆盖");
        var apiKeyBox = new TextBox
        {
            PasswordChar = '•',
            Watermark = model?.HasApiKey == true ? "已加密保存；留空保留原密钥，输入新值可替换" : "粘贴你的 API Key（如 sk-...）"
        };
        _editor.Children.Add(PryUi.Field("API 密钥（本机 DPAPI 加密保存）", apiKeyBox));
        var clearApiKey = new CheckBox { Content = "清除此模型已保存的本机密钥", IsVisible = model?.HasApiKey == true };
        if (model?.HasApiKey == true) _editor.Children.Add(clearApiKey);

        var chat = new CheckBox { Content = "用于文字聊天", IsChecked = model?.Capabilities.Text ?? true };
        var vision = new CheckBox { Content = "支持图片识别（视觉）", IsChecked = model?.Capabilities.Vision ?? preset?.Vision ?? false };
        var embedding = new CheckBox { Content = "用于 Embedding 记忆检索", IsChecked = model?.Capabilities.Embeddings ?? false };
        _editor.Children.Add(PryUi.Actions(chat, vision, embedding));

        var context = new TextBox { Text = (model?.ContextSize ?? preset?.ContextSize ?? 65536).ToString() };
        var output = new TextBox { Text = (model?.MaxOutputTokens ?? preset?.MaxOutputTokens ?? 4096).ToString() };
        var temperature = new TextBox { Text = (model?.Temperature ?? preset?.Temperature ?? 0.7).ToString(System.Globalization.CultureInfo.InvariantCulture) };
        var thinking = new CheckBox { Content = "启用思考模式（如 deepseek-reasoner）", IsChecked = model?.EnableThinking ?? preset?.EnableThinking ?? false };
        var tags = new TextBox { Text = model is null ? string.Join(", ", preset?.Tags ?? ["network"]) : string.Join(", ", model.Tags) };
        var advanced = new Expander
        {
            Header = "高级参数（上下文长度 / 输出上限 / 温度 / 标签）",
            Content = new StackPanel
            {
                Spacing = 10,
                Margin = new Thickness(0, 8, 0, 0),
                Children =
                {
                    PryUi.Field("上下文长度", context),
                    PryUi.Field("最大输出 Token", output),
                    PryUi.Field("默认温度", temperature),
                    thinking,
                    PryUi.Field("标签", tags)
                }
            }
        };
        _editor.Children.Add(advanced);

        var activateAfterSave = new CheckBox
        {
            Content = "保存后立即切换为当前文字聊天模型",
            IsChecked = model is null || model.Id == _activeTextModelId
        };
        _editor.Children.Add(activateAfterSave);

        var save = ActionButton("保存外接 API", async () =>
        {
            if (string.IsNullOrWhiteSpace(name.Text)) { name.Focus(); throw new InvalidOperationException("请填写显示名称"); }
            if (string.IsNullOrWhiteSpace(identifier.Text)) { identifier.Focus(); throw new InvalidOperationException("请填写模型 ID"); }
            if (!(model is not null && string.IsNullOrWhiteSpace(url.Text)) && !Uri.TryCreate(url.Text?.Trim(), UriKind.Absolute, out _))
            { url.Focus(); throw new InvalidOperationException("请填写有效的 API 基础地址（例如 https://api.deepseek.com/v1）"); }
            if (!int.TryParse(context.Text, out var c) || !int.TryParse(output.Text, out var o) || !double.TryParse(temperature.Text, System.Globalization.CultureInfo.InvariantCulture, out var t))
                throw new InvalidOperationException("请检查高级参数中的上下文长度、输出上限和温度格式");

            var newKey = string.IsNullOrWhiteSpace(apiKeyBox.Text) ? null : apiKeyBox.Text.Trim();
            var request = new SaveNetworkModelRequest(name.Text.Trim(), identifier.Text.Trim(), url.Text?.Trim() ?? "",
                new ModelCapabilities { Text = chat.IsChecked == true, Vision = vision.IsChecked == true, Embeddings = embedding.IsChecked == true },
                c, o, t, 0, "remote", thinking.IsChecked == true, Tags(tags.Text),
                ApiKey: newKey, ClearApiKey: clearApiKey.IsChecked == true && newKey is null);

            var saved = model is null
                ? await _api.CreateNetworkModelAsync(request)
                : await _api.UpdateNetworkModelAsync(model.Id, request);
            apiKeyBox.Text = "";

            var updatedList = _models.Where(x => x.Id != saved.Id).Append(saved).ToArray();
            if (activateAfterSave.IsChecked == true && saved.Capabilities.Text)
                _activeTextModelId = saved.Id;
            UpdateModels(updatedList);
            _editorCard.IsVisible = false;

            if (activateAfterSave.IsChecked == true && saved.Capabilities.Text)
            {
                ModelActivated?.Invoke(saved);
                _status.Text = $"外接 API「{saved.DisplayName}」已保存并设为当前文字模型";
            }
            else
            {
                _status.Text = $"外接 API「{saved.DisplayName}」已保存";
            }
        }, primary: true);
        var cancel = new Button { Content = "收起表单" };
        cancel.Click += (_, _) => _editorCard.IsVisible = false;
        _editor.Children.Add(PryUi.Actions(save, cancel));

        Dispatcher.UIThread.Post(() =>
        {
            if (preset is not null) apiKeyBox.Focus();
            else name.Focus();
        }, DispatcherPriority.Input);
    }
}
