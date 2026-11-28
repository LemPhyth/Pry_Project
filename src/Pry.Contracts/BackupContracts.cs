namespace Pry.Contracts;

public sealed record BackupBundleSummary(
    string BundleId,
    string BundlePath,
    string CreatedAtUtc,
    int BinarySchemaVersion,
    int FileCount,
    long DatabaseBytes,
    IReadOnlyList<string> ExcludedRootEntries);

public sealed record BackupOverviewResponse(
    string DataDirectory,
    string DefaultBackupDirectory,
    IReadOnlyList<BackupBundleSummary> Bundles);

public sealed record CreateBackupRequest(string? DestinationDirectory = null);

public sealed record VerifyBackupRequest(string BundlePath);

public sealed record VerifyBackupResponse(
    bool Valid,
    BackupBundleSummary Summary,
    string Message);

public sealed record RestoreBackupRequest(
    string BundlePath,
    string TargetDirectory,
    bool ApplyCurrentPrivacyLedger = true);

public sealed record RestoreCheckItemResponse(
    string Name,
    string Expected,
    string Actual,
    bool Passed);

public sealed record RestoreBackupResponse(
    string TargetDataDirectory,
    bool AllPassed,
    bool LaterPrivacyApplied,
    string PrivacyBoundary,
    IReadOnlyList<RestoreCheckItemResponse> Checks);
