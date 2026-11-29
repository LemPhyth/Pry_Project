using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Pry.App.Services;
using Pry.Client;
using Pry.Contracts;
using Pry.Core.Models;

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

    private enum CatalogViewMode { Cards, Table }

    private readonly PryBackendClient _api;
    private IReadOnlyList<ModelProfileResponse> _models;
    private readonly ContentControl _catalogHost = new();
    private readonly Border _editorCard;
    private readonly StackPanel _editor = new() { Spacing = 12 };
    private readonly TextBox _search = new() { Watermark = "搜索模型名称、ID 或标签…", MinHeight = 32 };
    private readonly ComboBox _source = new() { ItemsSource = new[] { "全部来源", "外接 API", "内置本地", "本地发现" }, SelectedIndex = 0, MinWidth = 114, MinHeight = 32 };
    private readonly ComboBox _purpose = new() { ItemsSource = new[] { "全部用途", "聊天", "视觉", "记忆检索" }, SelectedIndex = 0, MinWidth = 114, MinHeight = 32 };
    private readonly Button _viewCardsBtn;
    private readonly Button _viewTableBtn;
    private readonly TextBlock _summaryStats = Text("");
    private readonly ComboBox _embedding = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly CheckBox _enabled = new() { Content = "启用语义记忆检索" };
    private readonly TextBlock _embeddingStatus = Text("正在读取记忆索引状态…"), _status = Text("");
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly HashSet<string> _editingTagIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _confirmDeleteIds = new(StringComparer.Ordinal);
    private CatalogViewMode _viewMode = CatalogViewMode.Cards;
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
            Background = PryVisualTheme.Get("Sidebar"),
            BorderBrush = PryVisualTheme.Get("Accent"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(20),
            Child = _editor
        };

        // 1. External API Quick-Connect
        var quickConnect = new StackPanel { Spacing = 12 };
        quickConnect.Children.Add(PryUi.Heading("外接 API 快捷接入"));
        quickConnect.Children.Add(PryUi.Hint("选择常用服务商一键填好接口地址，粘贴 API Key 即可加密保存到本机并启用（支持任何 OpenAI 兼容接口）。"));

        var presetWrap = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var preset in Presets)
        {
            var btn = new Button
            {
                Content = $"+ {preset.Label}",
                Margin = new Thickness(0, 0, 8, 8),
                Padding = new Thickness(14, 6),
                CornerRadius = new CornerRadius(16)
            };
            btn.Click += (_, _) => EditNetwork(null, preset);
            presetWrap.Children.Add(btn);
        }
        var customBtn = new Button
        {
            Content = "+ 自定义 OpenAI 兼容 API",
            Classes = { "primary" },
            Margin = new Thickness(0, 0, 8, 8),
            Padding = new Thickness(14, 6),
            CornerRadius = new CornerRadius(16)
        };
        customBtn.Click += (_, _) => EditNetwork(null, null);
        presetWrap.Children.Add(customBtn);

        quickConnect.Children.Add(presetWrap);
        quickConnect.Children.Add(_status);
        quickConnect.Children.Add(_editorCard);

        // 2. Redesigned Model Catalog Dashboard (2-Column Card Grid / Compact Table)
        _viewCardsBtn = MakeViewChip("卡片视图", () => SetViewMode(CatalogViewMode.Cards));
        _viewTableBtn = MakeViewChip("紧凑表格", () => SetViewMode(CatalogViewMode.Table));
        var scan = ActionButton("↻ 扫描本地模型", async () =>
        {
            var result = await _api.ScanModelsAsync();
            UpdateModels(result.Models);
            _status.Text = $"本地扫描完成，新增 {result.AddedCount} 个模型";
        });
        scan.Height = 32;
        scan.MinHeight = 32;
        scan.Margin = new Thickness(0);

        var catalogHead = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 12,
            Children =
            {
                new StackPanel { Spacing = 2, Children = { PryUi.Heading("模型库总览"), _summaryStats } },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center, Children = { _viewCardsBtn, _viewTableBtn } }
            }
        };
        Grid.SetColumn(catalogHead.Children[1], 1);

        var filterBar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto"),
            ColumnSpacing = 8,
            Children = { _search, _source, _purpose, scan }
        };
        Grid.SetColumn(_source, 1);
        Grid.SetColumn(_purpose, 2);
        Grid.SetColumn(scan, 3);

        var catalog = new StackPanel
        {
            Spacing = 14,
            Children = { catalogHead, filterBar, _catalogHost }
        };

        // 3. Semantic Memory (Embedding)
        var memory = new StackPanel { Spacing = 12 };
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
            Spacing = 18,
            Children = { PryUi.Section(quickConnect), PryUi.Section(catalog), PryUi.Section(memory) }
        };

        _search.TextChanged += (_, _) => Render();
        _source.SelectionChanged += (_, _) => Render();
        _purpose.SelectionChanged += (_, _) => Render();
        SetViewMode(CatalogViewMode.Cards);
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

    private void SetViewMode(CatalogViewMode mode)
    {
        _viewMode = mode;
        _viewCardsBtn.Classes.Set("primary", mode == CatalogViewMode.Cards);
        _viewTableBtn.Classes.Set("primary", mode == CatalogViewMode.Table);
        Render();
    }

    private static Button MakeViewChip(string text, Action action)
    {
        var b = new Button
        {
            Content = text,
            Height = 28,
            MinHeight = 28,
            Padding = new Thickness(12, 0),
            CornerRadius = new CornerRadius(14),
            FontSize = 12
        };
        b.Click += (_, _) => action();
        return b;
    }

    private static TextBlock Text(string value, double size = 12.5) => new()
    {
        Text = value,
        FontSize = size,
        FontWeight = size >= 15.5 ? FontWeight.SemiBold : FontWeight.Normal,
        Foreground = PryVisualTheme.Get(size >= 15.5 ? "Text" : "Muted"),
        TextWrapping = TextWrapping.Wrap,
        LineHeight = size >= 15.5 ? 23 : 19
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

    private ModelProfileResponse[] FilteredModels() =>
        _models
            .OrderByDescending(m => m.Id == _activeTextModelId)
            .ThenByDescending(m => m.Source == "network")
            .ThenBy(m => m.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .Where(x =>
                (_source.SelectedIndex == 0 || Source(x.Source) == _source.SelectedItem?.ToString()) &&
                (_purpose.SelectedIndex switch
                {
                    1 => x.Capabilities.Text,
                    2 => x.Capabilities.Vision,
                    3 => x.Capabilities.Embeddings,
                    _ => true
                }) &&
                $"{x.DisplayName} {x.ModelName} {string.Join(' ', x.Tags)}".Contains(_search.Text ?? "", StringComparison.OrdinalIgnoreCase))
            .ToArray();

    private void Render()
    {
        var visible = FilteredModels();
        var apiCount = _models.Count(m => m.Source == "network");
        var localCount = _models.Count - apiCount;
        var activeName = _models.FirstOrDefault(m => m.Id == _activeTextModelId)?.DisplayName ?? "未选择";
        _summaryStats.Text = $"共 {_models.Count} 个模型（外接 API {apiCount} · 本地 {localCount}）· 当前使用：{activeName}";

        if (visible.Length == 0)
        {
            _catalogHost.Content = PryUi.InsetCard(Text("没有符合条件的模型。可调整筛选、扫描本地模型或点击上方预设快捷接入外接 API。"));
            return;
        }

        _catalogHost.Content = _viewMode == CatalogViewMode.Cards
            ? BuildCardGrid(visible)
            : BuildCompactTable(visible);
    }

    private Control BuildCardGrid(ModelProfileResponse[] models)
    {
        var wrap = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var model in models)
            wrap.Children.Add(BuildModelCard(model));
        return wrap;
    }

    private Border BuildModelCard(ModelProfileResponse model)
    {
        var isCurrent = model.Id == _activeTextModelId;
        var isReady = model.Source == "network" ? model.HasApiKey : model.Available;

        // Top Title + Status Badges
        var titleText = new TextBlock
        {
            Text = model.DisplayName,
            FontSize = 14.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = PryVisualTheme.Get("Text"),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var badges = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        if (isCurrent) badges.Children.Add(PryUi.PillBadge("当前使用", highlight: true));
        badges.Children.Add(PryUi.PillBadge(Source(model.Source), highlight: model.Source == "network"));

        var topRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        topRow.Children.Add(titleText);
        Grid.SetColumn(badges, 1);
        topRow.Children.Add(badges);

        // Sub-line: Model ID + Ready Indicator
        var statusColor = isReady ? PryVisualTheme.Get("Online") : PryVisualTheme.Get("Warning");
        var statusText = model.Source == "network"
            ? (model.HasApiKey ? "本机密钥就绪" : "未填 Key")
            : (model.Available ? "本地就绪" : "文件缺失");

        var metaRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        metaRow.Children.Add(new TextBlock
        {
            Text = model.ModelName,
            FontSize = 12,
            Foreground = PryVisualTheme.Get("Muted"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        });
        var statusChip = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new Border { Width = 7, Height = 7, CornerRadius = new CornerRadius(4), Background = statusColor, VerticalAlignment = VerticalAlignment.Center },
                new TextBlock { Text = statusText, FontSize = 11.5, Foreground = PryVisualTheme.Get("Muted") }
            }
        };
        Grid.SetColumn(statusChip, 1);
        metaRow.Children.Add(statusChip);

        // Capability & Tag Chips (compact, scannable — no bulky Expanders!)
        var chips = new WrapPanel { Orientation = Orientation.Horizontal };
        if (model.Capabilities.Text) chips.Children.Add(MiniChip("聊天"));
        if (model.Capabilities.Vision) chips.Children.Add(MiniChip("视觉"));
        if (model.Capabilities.Embeddings) chips.Children.Add(MiniChip("记忆检索"));
        foreach (var tag in model.Tags.Take(3))
            chips.Children.Add(MiniChip($"#{tag}", muted: true));

        // Action Bar
        var actions = new WrapPanel { Orientation = Orientation.Horizontal };
        if (model.Capabilities.Text && model.Available && !isCurrent)
        {
            var useBtn = MakeCardAction("设为当前", primary: true, () => ActivateModel(model));
            actions.Children.Add(useBtn);
        }
        if (model.Source == "network")
        {
            actions.Children.Add(MakeCardAction("编辑 / Key", primary: false, () => EditNetwork(model, null)));
            var confirming = _confirmDeleteIds.Contains(model.Id);
            var delBtn = MakeCardAction(confirming ? "确认删除" : "删除", primary: false, async () =>
            {
                if (!confirming)
                {
                    _confirmDeleteIds.Add(model.Id);
                    Render();
                    return;
                }
                _confirmDeleteIds.Remove(model.Id);
                await DeleteNetworkModelAsync(model);
            }, danger: true);
            actions.Children.Add(delBtn);
        }
        var editingTags = _editingTagIds.Contains(model.Id);
        actions.Children.Add(MakeCardAction(editingTags ? "收起标签" : "标签", primary: false, () =>
        {
            if (!_editingTagIds.Add(model.Id)) _editingTagIds.Remove(model.Id);
            Render();
        }));

        var body = new StackPanel
        {
            Spacing = 9,
            Children = { topRow, metaRow, chips, actions }
        };

        if (editingTags)
        {
            var tagBox = new TextBox { Text = string.Join(", ", model.Tags), Watermark = "逗号分隔标签", MinHeight = 30, FontSize = 12 };
            var saveTagBtn = MakeCardAction("保存标签", primary: true, async () =>
            {
                var updated = await _api.UpdateModelTagsAsync(model.Id, new UpdateModelTagsRequest(Tags(tagBox.Text)));
                _editingTagIds.Remove(model.Id);
                UpdateModels(_models.Select(x => x.Id == updated.Id ? updated : x).ToArray());
                _status.Text = "标签已保存";
            });
            var tagRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6 };
            tagRow.Children.Add(tagBox);
            Grid.SetColumn(saveTagBtn, 1);
            tagRow.Children.Add(saveTagBtn);
            body.Children.Add(tagRow);
        }

        return new Border
        {
            Width = 376,
            Margin = new Thickness(0, 0, 12, 12),
            Padding = new Thickness(15, 13),
            CornerRadius = new CornerRadius(14),
            Background = PryVisualTheme.Get(isCurrent ? "Selection" : "Sidebar"),
            BorderBrush = PryVisualTheme.Get(isCurrent ? "Accent" : "Border"),
            BorderThickness = new Thickness(isCurrent ? 1.5 : 1),
            Child = body
        };
    }

    private Control BuildCompactTable(ModelProfileResponse[] models)
    {
        var head = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,84,96,90,174"),
            ColumnSpacing = 8,
            Margin = new Thickness(12, 8)
        };
        head.Children.Add(TableHeader("模型名称 / ID"));
        var h1 = TableHeader("来源"); Grid.SetColumn(h1, 1); head.Children.Add(h1);
        var h2 = TableHeader("能力"); Grid.SetColumn(h2, 2); head.Children.Add(h2);
        var h3 = TableHeader("状态"); Grid.SetColumn(h3, 3); head.Children.Add(h3);
        var h4 = TableHeader("操作", HorizontalAlignment.Right); Grid.SetColumn(h4, 4); head.Children.Add(h4);

        var rows = new StackPanel { Spacing = 0 };
        rows.Children.Add(new Border
        {
            Background = PryVisualTheme.Get("Sidebar"),
            BorderBrush = PryVisualTheme.Get("Border"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = head
        });

        foreach (var model in models)
        {
            var isCurrent = model.Id == _activeTextModelId;
            var isReady = model.Source == "network" ? model.HasApiKey : model.Available;
            var caps = string.Join("/", new[]
            {
                model.Capabilities.Text ? "聊" : null,
                model.Capabilities.Vision ? "图" : null,
                model.Capabilities.Embeddings ? "忆" : null
            }.Where(x => x is not null));

            var nameCol = new StackPanel
            {
                Spacing = 1,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new TextBlock { Text = isCurrent ? $"★ {model.DisplayName}" : model.DisplayName, FontSize = 13, FontWeight = isCurrent ? FontWeight.Bold : FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                    new TextBlock { Text = model.ModelName, FontSize = 11, Foreground = PryVisualTheme.Get("Muted"), TextTrimming = TextTrimming.CharacterEllipsis }
                }
            };

            var ops = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            if (model.Capabilities.Text && model.Available && !isCurrent)
                ops.Children.Add(MakeCardAction("启用", primary: true, () => ActivateModel(model), compact: true));
            if (model.Source == "network")
            {
                ops.Children.Add(MakeCardAction("编辑", primary: false, () => EditNetwork(model, null), compact: true));
                var confirming = _confirmDeleteIds.Contains(model.Id);
                ops.Children.Add(MakeCardAction(confirming ? "确认" : "删", primary: false, async () =>
                {
                    if (!confirming) { _confirmDeleteIds.Add(model.Id); Render(); return; }
                    _confirmDeleteIds.Remove(model.Id);
                    await DeleteNetworkModelAsync(model);
                }, danger: true, compact: true));
            }

            var grid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,84,96,90,174"),
                ColumnSpacing = 8,
                Margin = new Thickness(12, 8)
            };
            grid.Children.Add(nameCol);
            var srcCell = new TextBlock { Text = Source(model.Source), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Foreground = PryVisualTheme.Get("Muted") };
            Grid.SetColumn(srcCell, 1); grid.Children.Add(srcCell);
            var capCell = new TextBlock { Text = caps, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(capCell, 2); grid.Children.Add(capCell);
            var stCell = new TextBlock { Text = isReady ? "就绪" : "待配置", FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Foreground = isReady ? PryVisualTheme.Get("Online") : PryVisualTheme.Get("Warning") };
            Grid.SetColumn(stCell, 3); grid.Children.Add(stCell);
            Grid.SetColumn(ops, 4); grid.Children.Add(ops);

            rows.Children.Add(new Border
            {
                Background = isCurrent ? PryVisualTheme.Get("Selection") : Brushes.Transparent,
                BorderBrush = PryVisualTheme.Get("Border"),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Child = grid
            });
        }

        return new Border
        {
            CornerRadius = new CornerRadius(12),
            ClipToBounds = true,
            Background = PryVisualTheme.Get("Card"),
            BorderBrush = PryVisualTheme.Get("Border"),
            BorderThickness = new Thickness(1),
            Child = rows
        };
    }

    private void ActivateModel(ModelProfileResponse model)
    {
        _activeTextModelId = model.Id;
        Render();
        ModelActivated?.Invoke(model);
        _status.Text = $"已选为当前文字模型：{model.DisplayName}";
    }

    private async Task DeleteNetworkModelAsync(ModelProfileResponse model)
    {
        try
        {
            await _api.DeleteNetworkModelAsync(model.Id);
            UpdateModels(_models.Where(x => x.Id != model.Id).ToArray());
            _status.Text = $"已删除外接 API 配置：{model.DisplayName}";
        }
        catch (Exception ex) { _status.Text = $"删除失败：{ex.Message}"; }
    }

    private static TextBlock TableHeader(string text, HorizontalAlignment align = HorizontalAlignment.Left) => new()
    {
        Text = text,
        FontSize = 11.5,
        FontWeight = FontWeight.SemiBold,
        Foreground = PryVisualTheme.Get("Muted"),
        HorizontalAlignment = align,
        VerticalAlignment = VerticalAlignment.Center
    };

    private static Border MiniChip(string label, bool muted = false) => new()
    {
        CornerRadius = new CornerRadius(8),
        Padding = new Thickness(7, 2),
        Margin = new Thickness(0, 0, 5, 4),
        Background = PryVisualTheme.Get(muted ? "Card" : "BadgeSurface"),
        BorderBrush = PryVisualTheme.Get("Border"),
        BorderThickness = new Thickness(muted ? 1 : 0),
        Child = new TextBlock
        {
            Text = label,
            FontSize = 11,
            Foreground = PryVisualTheme.Get(muted ? "Muted" : "BadgeText")
        }
    };

    private static Button MakeCardAction(string label, bool primary, Action onClick, bool danger = false, bool compact = false)
    {
        var btn = new Button
        {
            Content = label,
            Height = compact ? 26 : 28,
            MinHeight = compact ? 26 : 28,
            Padding = compact ? new Thickness(9, 0) : new Thickness(11, 0),
            CornerRadius = new CornerRadius(12),
            FontSize = 11.5,
            Margin = compact ? new Thickness(0) : new Thickness(0, 0, 6, 4)
        };
        if (primary) btn.Classes.Add("primary");
        if (danger) btn.Classes.Add("danger");
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Button MakeCardAction(string label, bool primary, Func<Task> onClick, bool danger = false, bool compact = false)
    {
        var btn = new Button
        {
            Content = label,
            Height = compact ? 26 : 28,
            MinHeight = compact ? 26 : 28,
            Padding = compact ? new Thickness(9, 0) : new Thickness(11, 0),
            CornerRadius = new CornerRadius(12),
            FontSize = 11.5,
            Margin = compact ? new Thickness(0) : new Thickness(0, 0, 6, 4)
        };
        if (primary) btn.Classes.Add("primary");
        if (danger) btn.Classes.Add("danger");
        btn.Click += async (_, _) => await onClick();
        return btn;
    }

    private static string[] Tags(string? value) =>
        (value ?? "").Split([',', '，'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private void EditNetwork(ModelProfileResponse? model, NetworkPreset? preset)
    {
        _editor.Children.Clear();
        _editorCard.IsVisible = true;
        UiMotion.AnimateFadeSlide(_editorCard, fromY: 8, durationMs: 170);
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
