using Pry.Contracts;
using Pry.Core.Backup;

namespace Pry.Api.Services;

public sealed class BackupApplicationService(
    IConfiguration configuration,
    CompanionOperationCoordinator operations,
    ILogger<BackupApplicationService> logger)
{
    private readonly DataBackupService _backup = new();
    private readonly DataRestoreService _restore = new();

    public string DataDirectory => Path.GetFullPath(RuntimeDescriptorService.ResolveDataDirectory(configuration));

    public string DefaultBackupDirectory
    {
        get
        {
            var dataDir = Path.TrimEndingDirectorySeparator(DataDirectory);
            var defaultData = Path.TrimEndingDirectorySeparator(Path.GetFullPath(PryProtocol.DefaultDataDirectory));
            if (string.Equals(dataDir, defaultData, StringComparison.OrdinalIgnoreCase))
            {
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "PryCompanionBackups");
            }
            var parent = Path.GetDirectoryName(dataDir) ?? dataDir;
            var name = Path.GetFileName(dataDir);
            return Path.Combine(parent, string.IsNullOrWhiteSpace(name) ? "PryCompanionBackups" : name + "-Backups");
        }
    }

    public async Task<BackupOverviewResponse> GetOverviewAsync(string? directory, CancellationToken token)
    {
        var scanDirectory = string.IsNullOrWhiteSpace(directory) ? DefaultBackupDirectory : Path.GetFullPath(directory.Trim());
        var bundlePaths = DataBackupService.FindCompleteBundles(scanDirectory);
        var summaries = new List<BackupBundleSummary>(bundlePaths.Count);
        foreach (var path in bundlePaths)
        {
            try
            {
                var manifest = await BackupBundleManifest.LoadAsync(path, token);
                summaries.Add(ToSummary(path, manifest));
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                logger.LogWarning(error, "Skipping unreadable backup manifest under {BundleName}", Path.GetFileName(path));
            }
        }
        return new BackupOverviewResponse(
            DataDirectory,
            DefaultBackupDirectory,
            summaries.OrderByDescending(x => x.CreatedAtUtc, StringComparer.Ordinal).ToArray());
    }

    public async Task<BackupBundleSummary> CreateAsync(CreateBackupRequest? request, CancellationToken token)
    {
        var destination = string.IsNullOrWhiteSpace(request?.DestinationDirectory)
            ? DefaultBackupDirectory
            : Path.GetFullPath(ContractValidation.Required(request.DestinationDirectory, "destinationDirectory", 1024));
        using var scope = await operations.EnterForegroundAsync(token);
        var result = await _backup.CreateBackupAsync(DataDirectory, destination, token);
        return ToSummary(result.BundlePath, result.Manifest);
    }

    public async Task<VerifyBackupResponse> VerifyAsync(VerifyBackupRequest request, CancellationToken token)
    {
        var bundlePath = Path.GetFullPath(ContractValidation.Required(request.BundlePath, "bundlePath", 1024));
        if (!Directory.Exists(bundlePath))
            throw new ResourceNotFoundException("backup_bundle", Path.GetFileName(bundlePath));
        var manifest = await DataBackupService.VerifyBundleAsync(bundlePath, token);
        return new VerifyBackupResponse(true, ToSummary(bundlePath, manifest),
            $"备份包核对通过：包含 {manifest.Files.Count} 个受管文件" +
            (manifest.Database is null ? "（无数据库快照）" : $"及一致性数据库快照（{manifest.Database.LengthBytes} 字节）") + "。");
    }

    public async Task<RestoreBackupResponse> RestoreAsync(RestoreBackupRequest request, CancellationToken token)
    {
        var bundlePath = Path.GetFullPath(ContractValidation.Required(request.BundlePath, "bundlePath", 1024));
        var targetDirectory = Path.GetFullPath(ContractValidation.Required(request.TargetDirectory, "targetDirectory", 1024));
        if (!Directory.Exists(bundlePath))
            throw new ResourceNotFoundException("backup_bundle", Path.GetFileName(bundlePath));

        var trimmedLive = Path.TrimEndingDirectorySeparator(DataDirectory);
        var trimmedTarget = Path.TrimEndingDirectorySeparator(targetDirectory);
        if (string.Equals(trimmedLive, trimmedTarget, StringComparison.OrdinalIgnoreCase)
            || trimmedTarget.StartsWith(trimmedLive + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || trimmedLive.StartsWith(trimmedTarget + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new RestoreTargetRejectedException(
                "恢复目标必须是独立于当前数据目录的空隔离目录，不能与当前数据目录重叠或覆盖正在使用的数据。");
        }

        using var scope = await operations.EnterForegroundAsync(token);
        var liveDatabase = Path.Combine(DataDirectory, BackupInclusionPolicy.DatabaseFileName);
        var result = request.ApplyCurrentPrivacyLedger && File.Exists(liveDatabase)
            ? await _restore.RestoreWithCurrentPrivacyAsync(bundlePath, targetDirectory, liveDatabase, token)
            : await _restore.RestoreAsync(bundlePath, targetDirectory, token);

        return new RestoreBackupResponse(
            result.TargetDataDirectory,
            result.Verification.AllPassed,
            result.LaterPrivacyApplied,
            result.PrivacyBoundary,
            result.Verification.Items.Select(x => new RestoreCheckItemResponse(x.Name, x.Expected, x.Actual, x.Passed)).ToArray());
    }

    private static BackupBundleSummary ToSummary(string bundlePath, BackupBundleManifest manifest) =>
        new(
            manifest.BundleId,
            bundlePath,
            manifest.CreatedAtUtc,
            manifest.CreatedByBinarySchemaVersion,
            manifest.Files.Count,
            manifest.Database?.LengthBytes ?? 0,
            manifest.ExcludedRootEntries);
}
