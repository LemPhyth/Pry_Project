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

public static class DataStorageModes
{
    public const string UserProfile = "user_profile";
    public const string Portable = "portable";
    public const string CustomOverride = "custom_override";
}

public sealed record DataStorageLocationResponse(
    string CurrentDataDirectory,
    string Mode,
    string UserProfileDirectory,
    string PortableDirectory,
    string PortableMarkerPath,
    bool CanSwitchMode,
    string? CannotSwitchReason = null);

public sealed record MigrateStorageLocationRequest(
    string TargetMode,
    bool DeleteOldDataAfterSwitch = true);

public sealed record MigrateStorageLocationResponse(
    string TargetMode,
    string TargetDataDirectory,
    int MigratedFileCount,
    long DatabaseBytes,
    bool CredentialsCopied,
    bool CustomPetsCopied,
    bool CleanupScheduled,
    string StatusDetail);
