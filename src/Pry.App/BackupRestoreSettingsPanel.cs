using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Pry.Client;
using Pry.Contracts;

namespace Pry.App;

public sealed class BackupRestoreSettingsPanel : UserControl
{
    private readonly PryBackendClient _api;
    private readonly TextBlock _dataDirectoryText = new() { TextWrapping = TextWrapping.Wrap, FontSize = 13 };
    private readonly TextBox _backupDirectoryBox = new() { Watermark = "留空则使用默认备份目录（与数据目录分离）" };
    private readonly Button _browseBackupButton = new() { Content = "选择目录" };
    private readonly Button _refreshButton = new() { Content = "刷新备份列表" };
    private readonly Button _createBackupButton = new() { Content = "立即创建一致性备份" };
    private readonly TextBlock _backupStatusText = new() { TextWrapping = TextWrapping.Wrap, FontSize = 13 };
    private readonly StackPanel _bundlesHost = new() { Spacing = 8 };

    private readonly TextBox _restoreBundleBox = new() { Watermark = "从上方备份列表选择，或输入备份包目录路径" };
    private readonly TextBox _restoreTargetBox = new() { Watermark = "必须是一个全新的空隔离目录，不会覆盖当前数据" };
    private readonly Button _browseTargetButton = new() { Content = "选择空目录" };
    private readonly CheckBox _applyPrivacyCheck = new()
    {
        Content = "合并备份之后的新遗忘与删除记录（推荐）",
        IsChecked = true
    };
    private readonly Button _restoreButton = new() { Content = "核对并恢复到隔离目录" };
    private readonly TextBlock _restoreStatusText = new() { TextWrapping = TextWrapping.Wrap, FontSize = 13 };
    private readonly StackPanel _checksHost = new() { Spacing = 4 };

    private BackupOverviewResponse? _overview;
    private bool _busy;

    public BackupRestoreSettingsPanel(PryBackendClient api)
    {
        _api = api;
        _createBackupButton.Classes.Add("primary");
        _restoreButton.Classes.Add("primary");
        _dataDirectoryText.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("PryMutedBrush"));
        _backupStatusText.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("PryMutedBrush"));
        _restoreStatusText.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("PryMutedBrush"));

        _browseBackupButton.Click += async (_, _) => await PickFolderAsync(_backupDirectoryBox, "选择备份存放目录");
        _browseTargetButton.Click += async (_, _) => await PickFolderAsync(_restoreTargetBox, "选择恢复隔离目录");
        _refreshButton.Click += async (_, _) => await RefreshAsync();
        _createBackupButton.Click += async (_, _) => await CreateBackupAsync();
        _restoreButton.Click += async (_, _) => await RestoreBackupAsync();

        var backupDirRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        backupDirRow.Children.Add(_backupDirectoryBox);
        Grid.SetColumn(_browseBackupButton, 1);
        backupDirRow.Children.Add(_browseBackupButton);

        var backupActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        backupActions.Children.Add(_createBackupButton);
        backupActions.Children.Add(_refreshButton);

        var backupCard = Card(new StackPanel
        {
            Spacing = 12,
            Children =
            {
                new TextBlock { Text = "在线一致性备份", FontSize = 18, FontWeight = FontWeight.SemiBold },
                new TextBlock
                {
                    Text = "使用 SQLite 在线快照（VACUUM INTO）打包数据库、角色卡、偏好设置与受管媒体，自动排除运行令牌、本机凭据与日志，并写入逐文件 SHA-256 清单。",
                    TextWrapping = TextWrapping.Wrap, FontSize = 13
                },
                _dataDirectoryText,
                new TextBlock { Text = "备份存放目录", FontSize = 13 },
                backupDirRow,
                backupActions,
                _backupStatusText,
                _bundlesHost
            }
        });

        var targetRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        targetRow.Children.Add(_restoreTargetBox);
        Grid.SetColumn(_browseTargetButton, 1);
        targetRow.Children.Add(_browseTargetButton);

        var restoreCard = Card(new StackPanel
        {
            Spacing = 12,
            Children =
            {
                new TextBlock { Text = "隔离目录恢复与核对", FontSize = 18, FontWeight = FontWeight.SemiBold },
                new TextBlock
                {
                    Text = "恢复只写入全新的空隔离目录，绝不覆盖正在使用的数据目录。写入前先校验清单散列与数据库完整性，完成后逐项列出核对结果。",
                    TextWrapping = TextWrapping.Wrap, FontSize = 13
                },
                new TextBlock { Text = "备份包路径", FontSize = 13 },
                _restoreBundleBox,
                new TextBlock { Text = "恢复目标目录（空目录）", FontSize = 13 },
                targetRow,
                _applyPrivacyCheck,
                _restoreButton,
                _restoreStatusText,
                _checksHost
            }
        });

        Content = new StackPanel { Spacing = 20, Children = { backupCard, restoreCard } };
        AttachedToVisualTree += async (_, _) => await RefreshAsync();
    }

    public string BackupStatusMessage => _backupStatusText.Text ?? "";
    public string RestoreStatusMessage => _restoreStatusText.Text ?? "";
    public int DisplayedBundleCount => _overview?.Bundles.Count ?? 0;

    public async Task RefreshAsync()
    {
        if (_busy) return;
        SetBusy(true);
        try
        {
            var customDir = string.IsNullOrWhiteSpace(_backupDirectoryBox.Text) ? null : _backupDirectoryBox.Text.Trim();
            _overview = await _api.GetBackupOverviewAsync(customDir);
            _dataDirectoryText.Text = $"当前数据目录：{_overview.DataDirectory}";
            if (string.IsNullOrWhiteSpace(_backupDirectoryBox.Text))
                _backupDirectoryBox.Text = _overview.DefaultBackupDirectory;
            RenderBundles(_overview.Bundles);
            _backupStatusText.Text = _overview.Bundles.Count == 0
                ? "当前目录暂无完整备份包，点击「立即创建一致性备份」即可生成。"
                : $"已发现 {_overview.Bundles.Count} 个完整备份包。";
        }
        catch (Exception error)
        {
            var presented = PryErrorPresenter.Describe(error);
            _backupStatusText.Text = $"读取备份列表失败：{presented.Headline}（{presented.Body}）";
        }
        finally
        {
            SetBusy(false);
        }
    }

    public async Task CreateBackupAsync()
    {
        if (_busy) return;
        SetBusy(true);
        _backupStatusText.Text = "正在创建一致性快照并计算散列…";
        try
        {
            var destination = string.IsNullOrWhiteSpace(_backupDirectoryBox.Text) ? null : _backupDirectoryBox.Text.Trim();
            var created = await _api.CreateBackupAsync(new CreateBackupRequest(destination));
            _backupStatusText.Text = $"备份完成：{created.BundleId}（{created.FileCount} 个文件，数据库 {FormatBytes(created.DatabaseBytes)}）。";
            _restoreBundleBox.Text = created.BundlePath;
            SuggestTargetDirectory(created);
            var customDir = string.IsNullOrWhiteSpace(_backupDirectoryBox.Text) ? null : _backupDirectoryBox.Text.Trim();
            _overview = await _api.GetBackupOverviewAsync(customDir);
            RenderBundles(_overview.Bundles);
        }
        catch (Exception error)
        {
            var presented = PryErrorPresenter.Describe(error);
            _backupStatusText.Text = $"创建备份失败：{presented.Headline}（{presented.Body}）";
        }
        finally
        {
            SetBusy(false);
        }
    }

    public async Task VerifyBundleAsync(string bundlePath)
    {
        if (_busy) return;
        SetBusy(true);
        _backupStatusText.Text = "正在逐文件核对 SHA-256 与数据库完整性…";
        try
        {
            var result = await _api.VerifyBackupAsync(new VerifyBackupRequest(bundlePath));
            _backupStatusText.Text = result.Message;
        }
        catch (Exception error)
        {
            var presented = PryErrorPresenter.Describe(error);
            _backupStatusText.Text = $"核对未通过：{presented.Headline}（{presented.Body}）";
        }
        finally
        {
            SetBusy(false);
        }
    }

    public async Task RestoreBackupAsync()
    {
        if (_busy) return;
        var bundlePath = _restoreBundleBox.Text?.Trim();
        var targetDir = _restoreTargetBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(bundlePath))
        {
            _restoreStatusText.Text = "请先从上方备份列表选择一个备份包，或填写备份包路径。";
            return;
        }
        if (string.IsNullOrWhiteSpace(targetDir))
        {
            _restoreStatusText.Text = "请填写一个全新的空隔离目录作为恢复目标。";
            return;
        }

        SetBusy(true);
        _checksHost.Children.Clear();
        _restoreStatusText.Text = "正在核对备份包并恢复到隔离目录…";
        try
        {
            var result = await _api.RestoreBackupAsync(new RestoreBackupRequest(
                bundlePath, targetDir, _applyPrivacyCheck.IsChecked == true));
            var passedCount = result.Checks.Count(x => x.Passed);
            _restoreStatusText.Text = $"恢复完成：{result.TargetDataDirectory}（核对通过 {passedCount}/{result.Checks.Count} 项）。{result.PrivacyBoundary}";
            foreach (var check in result.Checks)
            {
                _checksHost.Children.Add(new TextBlock
                {
                    Text = $"{(check.Passed ? "✓" : "✗")} {check.Name}：期望 {check.Expected}，实测 {check.Actual}",
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12
                });
            }
        }
        catch (Exception error)
        {
            var presented = PryErrorPresenter.Describe(error);
            _restoreStatusText.Text = $"恢复失败：{presented.Headline}（{presented.Body}）";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void RenderBundles(IReadOnlyList<BackupBundleSummary> bundles)
    {
        _bundlesHost.Children.Clear();
        foreach (var bundle in bundles)
        {
            var verifyButton = new Button { Content = "核对完整性" };
            verifyButton.Click += async (_, _) => await VerifyBundleAsync(bundle.BundlePath);
            var selectButton = new Button { Content = "选为恢复来源" };
            selectButton.Click += (_, _) =>
            {
                _restoreBundleBox.Text = bundle.BundlePath;
                SuggestTargetDirectory(bundle);
                _restoreStatusText.Text = $"已选中备份包 {bundle.BundleId}，确认空隔离目标目录后即可恢复。";
            };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            buttons.Children.Add(verifyButton);
            buttons.Children.Add(selectButton);

            var details = new StackPanel { Spacing = 4 };
            details.Children.Add(new TextBlock
            {
                Text = $"{bundle.BundleId} · Schema v{bundle.BinarySchemaVersion} · {bundle.FileCount} 个文件 · 数据库 {FormatBytes(bundle.DatabaseBytes)}",
                FontWeight = FontWeight.SemiBold,
                TextWrapping = TextWrapping.Wrap
            });
            details.Children.Add(new TextBlock
            {
                Text = $"创建时间：{bundle.CreatedAtUtc}\n位置：{bundle.BundlePath}",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap
            });
            if (bundle.ExcludedRootEntries.Count > 0)
            {
                details.Children.Add(new TextBlock
                {
                    Text = "已排除项：" + string.Join("；", bundle.ExcludedRootEntries.Take(4)),
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap
                });
            }
            details.Children.Add(buttons);

            var rowBorder = new Border
            {
                Padding = new Thickness(12),
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1),
                Child = details
            };
            rowBorder.Bind(Border.BackgroundProperty, this.GetResourceObservable("PryPanelBrush"));
            rowBorder.Bind(Border.BorderBrushProperty, this.GetResourceObservable("PryBorderBrush"));
            _bundlesHost.Children.Add(rowBorder);
        }
    }

    private void SuggestTargetDirectory(BackupBundleSummary bundle)
    {
        if (!string.IsNullOrWhiteSpace(_restoreTargetBox.Text)) return;
        var baseDir = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(bundle.BundlePath))
            ?? _overview?.DefaultBackupDirectory ?? "";
        if (!string.IsNullOrWhiteSpace(baseDir))
            _restoreTargetBox.Text = Path.Combine(baseDir, $"restored-{bundle.BundleId}");
    }

    private async Task PickFolderAsync(TextBox target, string title)
    {
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null) return;
        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false
        });
        var path = folders.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path)) target.Text = path;
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        _createBackupButton.IsEnabled = !busy;
        _refreshButton.IsEnabled = !busy;
        _restoreButton.IsEnabled = !busy;
        _browseBackupButton.IsEnabled = !busy;
        _browseTargetButton.IsEnabled = !busy;
    }

    private Border Card(Control child)
    {
        var border = new Border { Child = child };
        border.Classes.Add("card");
        return border;
    }

    private static string FormatBytes(long bytes) =>
        bytes < 1024 ? $"{bytes} B"
        : bytes < 1024 * 1024 ? $"{bytes / 1024.0:0.0} KiB"
        : $"{bytes / (1024.0 * 1024.0):0.00} MiB";
}
