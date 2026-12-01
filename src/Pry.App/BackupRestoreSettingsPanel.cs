using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Pry.App.Services;
using Pry.Client;
using Pry.Contracts;

namespace Pry.App;

public sealed class BackupRestoreSettingsPanel : UserControl
{
    private readonly PryBackendClient _api;
    private readonly Border _storageModeBadge = new()
    {
        CornerRadius = new CornerRadius(10),
        Padding = new Thickness(10, 4),
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly TextBlock _storageModeBadgeText = new() { FontSize = 12, FontWeight = FontWeight.SemiBold };
    private readonly TextBlock _storageSummaryText = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12.5 };
    private readonly CheckBox _deleteOldDataCheck = new()
    {
        Content = "切换并重新启动后自动清理原数据目录（不留残留文件，推荐）",
        IsChecked = true
    };
    private readonly Button _migrateStorageButton = new() { Content = "一键迁移到软件目录（便携模式）" };
    private readonly Button _cancelMigrateButton = new() { Content = "取消", IsVisible = false };
    private readonly Button _openDataFolderButton = new() { Content = "打开当前数据目录" };
    private readonly TextBlock _storageStatusText = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12.5 };

    private readonly TextBlock _dataDirectoryText = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12.5 };
    private readonly TextBox _backupDirectoryBox = new() { Watermark = "留空则使用默认备份目录（与数据目录分离）" };
    private readonly Button _browseBackupButton = new() { Content = "选择目录" };
    private readonly Button _refreshButton = new() { Content = "刷新备份列表" };
    private readonly Button _createBackupButton = new() { Content = "立即创建一致性备份" };
    private readonly TextBlock _backupStatusText = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12.5 };
    private readonly StackPanel _bundlesHost = new() { Spacing = 10 };

    private readonly TextBox _restoreBundleBox = new() { Watermark = "从上方备份列表选择，或输入备份包目录路径" };
    private readonly TextBox _restoreTargetBox = new() { Watermark = "必须是一个全新的空隔离目录，不会覆盖当前数据" };
    private readonly Button _browseTargetButton = new() { Content = "选择空目录" };
    private readonly CheckBox _applyPrivacyCheck = new()
    {
        Content = "合并备份之后的新遗忘与删除记录（推荐）",
        IsChecked = true
    };
    private readonly Button _restoreButton = new() { Content = "核对并恢复到隔离目录" };
    private readonly TextBlock _restoreStatusText = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12.5 };
    private readonly StackPanel _checksHost = new() { Spacing = 4 };

    private BackupOverviewResponse? _overview;
    private DataStorageLocationResponse? _storageLocation;
    private bool _migrateArmed;
    private bool _busy;

    public event Func<Task>? StorageRestartRequested;

    public BackupRestoreSettingsPanel(PryBackendClient api)
    {
        _api = api;
        _migrateStorageButton.Classes.Add("primary");
        _migrateStorageButton.CornerRadius = new CornerRadius(15);
        _createBackupButton.Classes.Add("primary");
        _createBackupButton.CornerRadius = new CornerRadius(15);
        _restoreButton.Classes.Add("primary");
        _restoreButton.CornerRadius = new CornerRadius(15);
        _storageModeBadge.Child = _storageModeBadgeText;
        _storageModeBadge.Bind(Border.BackgroundProperty, this.GetResourceObservable("PrySelectionBrush"));
        _storageSummaryText.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("PryMutedBrush"));
        _storageStatusText.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("PryMutedBrush"));
        _dataDirectoryText.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("PryMutedBrush"));
        _backupStatusText.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("PryMutedBrush"));
        _restoreStatusText.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("PryMutedBrush"));

        _migrateStorageButton.Click += async (_, _) => await HandleMigrateStorageClickAsync();
        _cancelMigrateButton.Click += (_, _) => DisarmMigrationConfirm();
        _openDataFolderButton.Click += (_, _) => OpenCurrentDataFolder();
        _browseBackupButton.Click += async (_, _) => await PickFolderAsync(_backupDirectoryBox, "选择备份存放目录");
        _browseTargetButton.Click += async (_, _) => await PickFolderAsync(_restoreTargetBox, "选择恢复隔离目录");
        _refreshButton.Click += async (_, _) => await RefreshAsync();
        _createBackupButton.Click += async (_, _) => await CreateBackupAsync();
        _restoreButton.Click += async (_, _) => await RestoreBackupAsync();

        var storageHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10 };
        storageHeader.Children.Add(PryUi.Heading("数据存储位置（用户文件夹 / 便携模式）"));
        Grid.SetColumn(_storageModeBadge, 1);
        storageHeader.Children.Add(_storageModeBadge);

        var storageCard = Card(new StackPanel
        {
            Spacing = 12,
            Children =
            {
                storageHeader,
                PryUi.Hint("默认把聊天记录、记忆、表情与自定义桌宠保存在用户文件夹（重装/升级程序不丢数据）；若希望整套软件完全绿色化、随软件文件夹一并删除不留垃圾，可一键迁移到软件目录下的 PryData。"),
                PryUi.InsetCard(_storageSummaryText),
                _deleteOldDataCheck,
                PryUi.Actions(_migrateStorageButton, _cancelMigrateButton, _openDataFolderButton),
                _storageStatusText
            }
        });

        var backupDirRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        backupDirRow.Children.Add(_backupDirectoryBox);
        Grid.SetColumn(_browseBackupButton, 1);
        backupDirRow.Children.Add(_browseBackupButton);

        var backupCard = Card(new StackPanel
        {
            Spacing = 12,
            Children =
            {
                PryUi.Heading("在线一致性备份"),
                PryUi.Hint("使用 SQLite 在线快照（VACUUM INTO）打包数据库、角色卡、偏好设置与受管媒体，自动排除运行令牌、本机凭据与日志，并写入逐文件 SHA-256 清单。"),
                PryUi.InsetCard(_dataDirectoryText),
                PryUi.Field("备份存放目录", backupDirRow),
                PryUi.Actions(_createBackupButton, _refreshButton),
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
                PryUi.Heading("隔离目录恢复与核对"),
                PryUi.Hint("恢复只写入全新的空隔离目录，绝不覆盖正在使用的数据目录。写入前先校验清单散列与数据库完整性，完成后逐项列出核对结果。"),
                PryUi.Field("备份包路径", _restoreBundleBox),
                PryUi.Field("恢复目标目录（空目录）", targetRow),
                _applyPrivacyCheck,
                _restoreButton,
                _restoreStatusText,
                _checksHost
            }
        });

        Content = new StackPanel { Spacing = 18, Children = { storageCard, backupCard, restoreCard } };
        AttachedToVisualTree += async (_, _) => await RefreshAsync();
    }

    public string BackupStatusMessage => _backupStatusText.Text ?? "";
    public string RestoreStatusMessage => _restoreStatusText.Text ?? "";
    public string StorageStatusMessage => _storageStatusText.Text ?? "";
    public int DisplayedBundleCount => _overview?.Bundles.Count ?? 0;

    public async Task RefreshAsync()
    {
        if (_busy) return;
        SetBusy(true);
        try
        {
            try
            {
                _storageLocation = await _api.GetStorageLocationAsync();
                UpdateStorageLocationUi();
            }
            catch (Exception storageError)
            {
                var presented = PryErrorPresenter.Describe(storageError);
                _storageStatusText.Text = $"读取存储位置失败：{presented.Headline}";
            }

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
        finally { SetBusy(false); }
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
        finally { SetBusy(false); }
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
        finally { SetBusy(false); }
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
        finally { SetBusy(false); }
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
            var details = new StackPanel { Spacing = 6 };
            details.Children.Add(new TextBlock
            {
                Text = $"{bundle.BundleId} · Schema v{bundle.BinarySchemaVersion} · {bundle.FileCount} 个文件 · 数据库 {FormatBytes(bundle.DatabaseBytes)}",
                FontWeight = FontWeight.SemiBold, FontSize = 13.5, TextWrapping = TextWrapping.Wrap
            });
            details.Children.Add(PryUi.Hint($"创建时间：{bundle.CreatedAtUtc}\n位置：{bundle.BundlePath}"));
            if (bundle.ExcludedRootEntries.Count > 0)
                details.Children.Add(PryUi.Hint("已排除项：" + string.Join("；", bundle.ExcludedRootEntries.Take(4))));
            details.Children.Add(PryUi.Actions(verifyButton, selectButton));

            var rowBorder = new Border
            {
                Padding = new Thickness(14),
                CornerRadius = new CornerRadius(12),
                BorderThickness = new Thickness(1),
                Child = details
            };
            rowBorder.Bind(Border.BackgroundProperty, this.GetResourceObservable("PrySidebarBrush"));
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
        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false });
        var path = folders.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path)) target.Text = path;
    }

    private void UpdateStorageLocationUi()
    {
        if (_storageLocation is null)
        {
            _storageModeBadgeText.Text = "状态未知";
            _storageSummaryText.Text = "暂时未能获取当前数据存储位置。";
            _migrateStorageButton.IsEnabled = false;
            _deleteOldDataCheck.IsEnabled = false;
            _cancelMigrateButton.IsVisible = false;
            _openDataFolderButton.IsEnabled = !string.IsNullOrWhiteSpace(_overview?.DataDirectory);
            return;
        }

        var isPortable = string.Equals(_storageLocation.Mode, DataStorageModes.Portable, StringComparison.OrdinalIgnoreCase);
        var isCustom = string.Equals(_storageLocation.Mode, DataStorageModes.CustomOverride, StringComparison.OrdinalIgnoreCase);

        _storageModeBadgeText.Text = isPortable
            ? "便携模式（软件目录）"
            : isCustom
                ? "自定义目录（启动参数）"
                : "默认模式（用户文件夹）";

        var lines = new List<string>
        {
            $"当前生效目录：{_storageLocation.CurrentDataDirectory}",
            $"默认用户目录：{_storageLocation.UserProfileDirectory}",
            $"软件便携目录：{_storageLocation.PortableDirectory}"
        };
        if (!_storageLocation.CanSwitchMode && !string.IsNullOrWhiteSpace(_storageLocation.CannotSwitchReason))
            lines.Add($"说明：{_storageLocation.CannotSwitchReason}");
        _storageSummaryText.Text = string.Join("\n", lines);

        if (!_migrateArmed)
        {
            _migrateStorageButton.Content = isPortable
                ? "一键迁回默认用户文件夹"
                : "一键迁移到软件目录（便携模式）";
            _cancelMigrateButton.IsVisible = false;
        }

        _migrateStorageButton.IsEnabled = !_busy && _storageLocation.CanSwitchMode;
        _deleteOldDataCheck.IsEnabled = !_busy && _storageLocation.CanSwitchMode;
        _openDataFolderButton.IsEnabled = !_busy && !string.IsNullOrWhiteSpace(_storageLocation.CurrentDataDirectory);
    }

    private async Task HandleMigrateStorageClickAsync()
    {
        if (_busy || _storageLocation is null || !_storageLocation.CanSwitchMode) return;
        var isPortable = string.Equals(_storageLocation.Mode, DataStorageModes.Portable, StringComparison.OrdinalIgnoreCase);
        var targetMode = isPortable ? DataStorageModes.UserProfile : DataStorageModes.Portable;
        var targetDir = isPortable ? _storageLocation.UserProfileDirectory : _storageLocation.PortableDirectory;

        if (!_migrateArmed)
        {
            _migrateArmed = true;
            _migrateStorageButton.Content = "确认立即迁移并重载";
            _cancelMigrateButton.IsVisible = true;
            _storageStatusText.Text = _deleteOldDataCheck.IsChecked == true
                ? $"即将把所有聊天记录、记忆、设置、表情、加密 API 密钥与自定义桌宠完整核对后迁移至：{targetDir}，并在重载生效后自动清空原数据目录。再次点击「确认立即迁移并重载」开始。"
                : $"即将把所有数据完整核对后迁移至：{targetDir}（原数据目录将保留作留底）。再次点击「确认立即迁移并重载」开始。";
            return;
        }

        _migrateArmed = false;
        _cancelMigrateButton.IsVisible = false;
        SetBusy(true);
        _storageStatusText.Text = "正在创建在线一致性快照、校验 SHA-256 与数据库完整性并迁移…";
        try
        {
            var result = await _api.MigrateStorageLocationAsync(
                new MigrateStorageLocationRequest(targetMode, _deleteOldDataCheck.IsChecked == true));
            _storageStatusText.Text = result.StatusDetail;
            if (StorageRestartRequested is not null)
            {
                _storageStatusText.Text = $"{result.StatusDetail} 正在自动重载后端并切换到新目录…";
                await StorageRestartRequested.Invoke();
                return;
            }
            _storageLocation = await _api.GetStorageLocationAsync();
        }
        catch (Exception error)
        {
            var presented = PryErrorPresenter.Describe(error);
            _storageStatusText.Text = $"迁移未完成：{presented.Headline}（{presented.Body}）";
        }
        finally
        {
            SetBusy(false);
            UpdateStorageLocationUi();
        }
    }

    private void DisarmMigrationConfirm()
    {
        if (!_migrateArmed) return;
        _migrateArmed = false;
        _cancelMigrateButton.IsVisible = false;
        _storageStatusText.Text = "已取消迁移，当前数据位置未变动。";
        UpdateStorageLocationUi();
    }

    private void OpenCurrentDataFolder()
    {
        var directory = _storageLocation?.CurrentDataDirectory ?? _overview?.DataDirectory;
        if (string.IsNullOrWhiteSpace(directory)) return;
        try
        {
            if (!Directory.Exists(directory)) Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo { FileName = directory, UseShellExecute = true });
        }
        catch (Exception error)
        {
            var presented = PryErrorPresenter.Describe(error);
            _storageStatusText.Text = $"无法打开数据目录：{presented.Headline}";
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        _migrateStorageButton.IsEnabled = !busy && _storageLocation?.CanSwitchMode == true;
        _cancelMigrateButton.IsEnabled = !busy;
        _deleteOldDataCheck.IsEnabled = !busy && _storageLocation?.CanSwitchMode == true;
        _openDataFolderButton.IsEnabled = !busy && !string.IsNullOrWhiteSpace(_storageLocation?.CurrentDataDirectory ?? _overview?.DataDirectory);
        _createBackupButton.IsEnabled = !busy;
        _refreshButton.IsEnabled = !busy;
        _restoreButton.IsEnabled = !busy;
        _browseBackupButton.IsEnabled = !busy;
        _browseTargetButton.IsEnabled = !busy;
    }

    private static Border Card(Control child)
    {
        var border = PryUi.Section(child);
        border.Classes.Add("card");
        return border;
    }

    private static string FormatBytes(long bytes) =>
        bytes < 1024 ? $"{bytes} B"
        : bytes < 1024 * 1024 ? $"{bytes / 1024.0:0.0} KiB"
        : $"{bytes / (1024.0 * 1024.0):0.00} MiB";
}
