using System.Text.Json;
using Microsoft.Data.Sqlite;
using Pry.Contracts;
using Pry.Core.Backup;
using Pry.Core.Configuration;
using Pry.Core.Models;

namespace Pry.Api.Services;

public sealed class BackupApplicationService(
    IConfiguration configuration,
    CompanionOperationCoordinator operations,
    ILogger<BackupApplicationService> logger)
{
    public const string PendingCleanupMarkerFileName = ".pending-storage-cleanup.json";
    private const string CredentialsFileName = "credentials.dpapi";
    private const string CustomPetsFolderName = "desktop-pets";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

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

    // ---- Portable Data Directory Inspection & One-Click Safe Migration ----

    public DataStorageLocationResponse GetStorageLocation() =>
        InspectStorageLocation(
            DataDirectory,
            hasExplicitOverride: !string.IsNullOrWhiteSpace(configuration["Pry:DataDirectory"]),
            userProfileDirectory: Path.GetFullPath(PryProtocol.DefaultDataDirectory),
            portableDirectory: Path.GetFullPath(PryProtocol.PortableDataDirectory),
            portableMarkerPath: Path.GetFullPath(PryProtocol.PortableMarkerPath));

    public Task<MigrateStorageLocationResponse> MigrateStorageLocationAsync(
        MigrateStorageLocationRequest request, CancellationToken token)
    {
        return MigrateStorageLocationCoreAsync(
            request,
            activeDataDirectory: DataDirectory,
            hasExplicitOverride: !string.IsNullOrWhiteSpace(configuration["Pry:DataDirectory"]),
            userProfileDirectory: Path.GetFullPath(PryProtocol.DefaultDataDirectory),
            portableDirectory: Path.GetFullPath(PryProtocol.PortableDataDirectory),
            portableMarkerPath: Path.GetFullPath(PryProtocol.PortableMarkerPath),
            token);
    }

    public static DataStorageLocationResponse InspectStorageLocation(
        string activeDataDirectory,
        bool hasExplicitOverride,
        string userProfileDirectory,
        string portableDirectory,
        string portableMarkerPath)
    {
        var activeNorm = NormalizePath(activeDataDirectory);
        var userNorm = NormalizePath(userProfileDirectory);
        var portableNorm = NormalizePath(portableDirectory);
        var markerNorm = Path.GetFullPath(portableMarkerPath);

        string mode;
        bool canSwitch;
        string? cannotReason = null;

        if (hasExplicitOverride)
        {
            mode = DataStorageModes.CustomOverride;
            canSwitch = false;
            cannotReason = "当前通过启动参数或环境变量 Pry__DataDirectory 指定了独立数据目录，暂不切换默认/便携存储位置。";
        }
        else if (File.Exists(markerNorm) && string.Equals(activeNorm, portableNorm, StringComparison.OrdinalIgnoreCase))
        {
            mode = DataStorageModes.Portable;
            var targetParent = Path.GetDirectoryName(userNorm) ?? userNorm;
            canSwitch = IsDirectoryWritable(targetParent);
            if (!canSwitch) cannotReason = "目标用户数据目录无写入权限，暂时无法迁回默认目录。";
        }
        else
        {
            mode = DataStorageModes.UserProfile;
            var markerParent = Path.GetDirectoryName(markerNorm) ?? portableNorm;
            canSwitch = IsDirectoryWritable(markerParent);
            if (!canSwitch) cannotReason = "软件所在目录没有写入权限（例如位于 Program Files），请先将软件移到普通文件夹后再启用便携模式。";
        }

        return new DataStorageLocationResponse(activeNorm, mode, userNorm, portableNorm, markerNorm, canSwitch, cannotReason);
    }

    public async Task<MigrateStorageLocationResponse> MigrateStorageLocationCoreAsync(
        MigrateStorageLocationRequest request,
        string activeDataDirectory,
        bool hasExplicitOverride,
        string userProfileDirectory,
        string portableDirectory,
        string portableMarkerPath,
        CancellationToken token)
    {
        var targetMode = ContractValidation.Required(request.TargetMode, "targetMode", 32).Trim().ToLowerInvariant();
        if (targetMode is not (DataStorageModes.Portable or DataStorageModes.UserProfile))
            throw new ApiValidationException("targetMode", "目标存储模式仅支持 portable（软件目录便携模式）或 user_profile（用户目录默认模式）。");

        var current = InspectStorageLocation(activeDataDirectory, hasExplicitOverride, userProfileDirectory, portableDirectory, portableMarkerPath);
        if (!current.CanSwitchMode)
            throw new RestoreTargetRejectedException(current.CannotSwitchReason ?? "当前环境不支持切换数据存储位置。");

        if (string.Equals(current.Mode, targetMode, StringComparison.OrdinalIgnoreCase))
            throw new RestoreTargetRejectedException("当前已经处于该存储模式，无需重复迁移。");

        var sourceDir = current.CurrentDataDirectory;
        var targetDir = targetMode == DataStorageModes.Portable ? current.PortableDirectory : current.UserProfileDirectory;

        if (PathsOverlap(sourceDir, targetDir))
            throw new RestoreTargetRejectedException("源数据目录与目标数据目录重叠，已拒绝迁移。");

        if (Directory.Exists(targetDir) && Directory.EnumerateFileSystemEntries(targetDir).Any())
            throw new RestoreTargetRejectedException($"目标目录已存在旧文件（{targetDir}），为防止误覆盖已中止迁移；请先清空或移走该目录后重试。");

        var markerParent = Path.GetDirectoryName(current.PortableMarkerPath);
        if (targetMode == DataStorageModes.Portable && (string.IsNullOrWhiteSpace(markerParent) || !IsDirectoryWritable(markerParent)))
            throw new RestoreTargetRejectedException("软件所在目录无写入权限，无法写入便携模式配置。");

        var tempBackupRoot = Path.Combine(Path.GetTempPath(), $"pry-migrate-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempBackupRoot);
        var createdTargetFresh = !Directory.Exists(targetDir);

        try
        {
            using var scope = await operations.EnterForegroundAsync(token);

            // 1. Consistent online SQLite VACUUM INTO snapshot + SHA-256 manifest
            var backup = await _backup.CreateBackupAsync(sourceDir, tempBackupRoot, token);

            // 2. Restore & verify every file hash + SQLite PRAGMA integrity_check in target directory
            var restored = await _restore.RestoreAsync(backup.BundlePath, targetDir, token);
            if (!restored.Verification.AllPassed)
                throw new RestoreTargetRejectedException("迁移目标核对未全部通过，已中止切换并保留原数据不变。");

            // 3. Carry over same-machine DPAPI API keys (excluded from portable backup bundles by design)
            var credentialsCopied = false;
            var srcCred = Path.Combine(sourceDir, CredentialsFileName);
            if (File.Exists(srcCred))
            {
                File.Copy(srcCred, Path.Combine(targetDir, CredentialsFileName), overwrite: true);
                credentialsCopied = true;
            }

            // 4. Carry over user-imported custom desktop pet packs
            var customPetsCopied = false;
            var srcPets = Path.Combine(sourceDir, CustomPetsFolderName);
            if (Directory.Exists(srcPets) && Directory.EnumerateFileSystemEntries(srcPets).Any())
            {
                CopyDirectoryRecursive(srcPets, Path.Combine(targetDir, CustomPetsFolderName));
                customPetsCopied = true;
            }

            // 4.5 Rebase absolute paths stored inside sourceDir (wallpaper, avatars, chat images) to targetDir
            await RewriteMigratedDataDirectoryPathsAsync(sourceDir, targetDir, token);

            // 5. Schedule safe post-restart cleanup of the old directory ONLY after the new instance boots cleanly
            var cleanupScheduled = false;
            if (request.DeleteOldDataAfterSwitch)
            {
                var pending = new PendingStorageCleanup(sourceDir, DateTimeOffset.UtcNow.ToString("O"));
                await File.WriteAllTextAsync(
                    Path.Combine(targetDir, PendingCleanupMarkerFileName),
                    JsonSerializer.Serialize(pending, JsonOptions),
                    token);
                cleanupScheduled = true;
            }

            // 6. Commit mode marker ONLY after everything in targetDir is verified
            if (targetMode == DataStorageModes.Portable)
            {
                var marker = new PortableModeMarker(
                    DataStorageModes.Portable,
                    DateTimeOffset.UtcNow.ToString("O"),
                    sourceDir);
                await File.WriteAllTextAsync(
                    current.PortableMarkerPath,
                    JsonSerializer.Serialize(marker, JsonOptions),
                    token);
            }
            else if (File.Exists(current.PortableMarkerPath))
            {
                File.Delete(current.PortableMarkerPath);
            }

            var modeLabel = targetMode == DataStorageModes.Portable ? "软件目录便携模式" : "默认用户文件夹模式";
            var detail = $"已将 {backup.Manifest.Files.Count} 个受管文件" +
                         (backup.Manifest.Database is null ? "" : $"与数据库（{backup.Manifest.Database.LengthBytes} 字节）") +
                         (credentialsCopied ? "、本机加密 API 密钥" : "") +
                         (customPetsCopied ? "、自定义桌宠包" : "") +
                         $"完整核对并迁移至{modeLabel}（{targetDir}）。" +
                         (cleanupScheduled ? "重启生效后将自动清理原数据目录。" : "原数据目录已保留作留底。");

            logger.LogInformation("Storage location migrated to {TargetMode} ({TargetDir}), files={Files}, cleanupScheduled={Cleanup}",
                targetMode, targetDir, backup.Manifest.Files.Count, cleanupScheduled);

            return new MigrateStorageLocationResponse(
                targetMode,
                targetDir,
                backup.Manifest.Files.Count,
                backup.Manifest.Database?.LengthBytes ?? 0,
                credentialsCopied,
                customPetsCopied,
                cleanupScheduled,
                detail);
        }
        catch
        {
            if (createdTargetFresh && Directory.Exists(targetDir))
            {
                try
                {
                    ClearSingleDatabasePool(Path.Combine(targetDir, BackupInclusionPolicy.DatabaseFileName));
                    Directory.Delete(targetDir, recursive: true);
                }
                catch { }
            }
            throw;
        }
        finally
        {
            try { Directory.Delete(tempBackupRoot, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// Safely completes deferred cleanup of the old data directory after a successful restart into the new directory.
    /// Strict whitelist: ONLY deletes a directory that matches either <paramref name="allowedUserProfileDir"/>
    /// or <paramref name="allowedPortableDir"/>, never overlaps <paramref name="activeDataDirectory"/>, and has no live host.
    /// </summary>
    public static bool TryCompletePendingStorageCleanup(
        string activeDataDirectory,
        string allowedUserProfileDir,
        string allowedPortableDir,
        ILogger? logger = null)
    {
        var activeNorm = NormalizePath(activeDataDirectory);
        var markerPath = Path.Combine(activeNorm, PendingCleanupMarkerFileName);
        if (!File.Exists(markerPath)) return false;

        try
        {
            var payload = JsonSerializer.Deserialize<PendingStorageCleanup>(File.ReadAllText(markerPath), JsonOptions);
            if (payload is null || string.IsNullOrWhiteSpace(payload.PreviousDataDirectory))
            {
                File.Delete(markerPath);
                return false;
            }

            var prevNorm = NormalizePath(payload.PreviousDataDirectory);
            var userNorm = NormalizePath(allowedUserProfileDir);
            var portableNorm = NormalizePath(allowedPortableDir);

            var isAllowedTarget =
                string.Equals(prevNorm, userNorm, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(prevNorm, portableNorm, StringComparison.OrdinalIgnoreCase);

            if (!isAllowedTarget || PathsOverlap(activeNorm, prevNorm))
            {
                logger?.LogWarning("Refused pending storage cleanup for non-whitelisted or overlapping path {Prev}", prevNorm);
                File.Delete(markerPath);
                return false;
            }

            if (!Directory.Exists(prevNorm))
            {
                File.Delete(markerPath);
                return true;
            }

            var (_, previousAlive) = RuntimeDescriptorService.ObserveDescriptorFacts(prevNorm);
            if (previousAlive)
            {
                logger?.LogWarning("Deferred pending storage cleanup because another Pry process is still alive in {Prev}", prevNorm);
                return false;
            }

            var prevDb = Path.Combine(prevNorm, BackupInclusionPolicy.DatabaseFileName);
            for (var attempt = 0; attempt < 20; attempt++)
            {
                ClearSingleDatabasePool(prevDb);
                try
                {
                    Directory.Delete(prevNorm, recursive: true);
                    File.Delete(markerPath);
                    logger?.LogInformation("Removed previous data directory after verified storage switch: {Prev}", prevNorm);
                    return true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (attempt == 19)
                    {
                        logger?.LogWarning(ex, "Could not completely remove previous data directory {Prev}; will retry on next startup.", prevNorm);
                        return false;
                    }
                    Thread.Sleep(60);
                }
            }
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Failed to process pending storage cleanup marker.");
        }
        return false;
    }

    private static void ClearSingleDatabasePool(string databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath)) return;
        try
        {
            SqliteConnection.ClearPool(new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Cache = SqliteCacheMode.Shared
            }.ToString()));
            SqliteConnection.ClearPool(new SqliteConnection($"Data Source={databasePath}"));
            SqliteConnection.ClearPool(new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                ForeignKeys = true,
                DefaultTimeout = 5
            }.ToString()));
        }
        catch { }
    }

    private static bool IsDirectoryWritable(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var probe = Path.Combine(directory, $".pry-write-probe-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir))
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);
        foreach (var sub in Directory.EnumerateDirectories(sourceDir))
            CopyDirectoryRecursive(sub, Path.Combine(destDir, Path.GetFileName(sub)));
    }

    private static async Task RewriteMigratedDataDirectoryPathsAsync(
        string sourceDir,
        string targetDir,
        CancellationToken token)
    {
        var oldRoot = NormalizePath(sourceDir);
        var newRoot = NormalizePath(targetDir);

        // 1. preferences.json (theme background, user/character avatar paths & display maps)
        var prefsPath = Path.Combine(newRoot, "preferences.json");
        if (File.Exists(prefsPath))
        {
            var prefs = await JsonConfiguration.LoadAsync<UserPreferences>(prefsPath, token);
            var theme = prefs.Theme;
            var changed = false;

            string? RebaseOrTrack(string? p)
            {
                var next = RebaseManagedPath(p, oldRoot, newRoot);
                if (!string.Equals(next, p, StringComparison.Ordinal)) changed = true;
                return next;
            }

            IReadOnlyList<string> RebaseList(IReadOnlyList<string> items)
            {
                var list = new List<string>(items.Count);
                foreach (var item in items) list.Add(RebaseOrTrack(item) ?? item);
                return list;
            }

            IReadOnlyDictionary<string, ImageDisplayPreferences> RebaseMap(IReadOnlyDictionary<string, ImageDisplayPreferences> map)
            {
                var next = new Dictionary<string, ImageDisplayPreferences>(StringComparer.OrdinalIgnoreCase);
                foreach (var (key, value) in map) next[RebaseOrTrack(key) ?? key] = value;
                return next;
            }

            var updatedTheme = theme with
            {
                BackgroundImagePath = RebaseOrTrack(theme.BackgroundImagePath),
                CharacterAvatarPath = RebaseOrTrack(theme.CharacterAvatarPath),
                UserAvatarPath = RebaseOrTrack(theme.UserAvatarPath),
                BackgroundHistory = RebaseList(theme.BackgroundHistory),
                UserAvatarHistory = RebaseList(theme.UserAvatarHistory),
                BackgroundDisplays = RebaseMap(theme.BackgroundDisplays),
                UserAvatarDisplays = RebaseMap(theme.UserAvatarDisplays)
            };
            if (changed)
                await JsonConfiguration.SaveAsync(prefsPath, prefs with { Theme = updatedTheme }, token);
        }

        // 2. character.json & characters/*.json
        var characterFiles = new List<string>();
        var rootChar = Path.Combine(newRoot, "character.json");
        if (File.Exists(rootChar)) characterFiles.Add(rootChar);
        var charsDir = Path.Combine(newRoot, "characters");
        if (Directory.Exists(charsDir))
            characterFiles.AddRange(Directory.EnumerateFiles(charsDir, "*.json", SearchOption.TopDirectoryOnly));
        foreach (var file in characterFiles)
        {
            var character = await JsonConfiguration.LoadAsync<CharacterDefinition>(file, token);
            var rebasedAvatar = RebaseManagedPath(character.AvatarPath, oldRoot, newRoot);
            if (!string.Equals(rebasedAvatar, character.AvatarPath, StringComparison.Ordinal))
                await JsonConfiguration.SaveAsync(file, character with { AvatarPath = rebasedAvatar }, token);
        }

        // 3. memory.db messages.image_path (unpooled so targetDir keeps zero open pool handles)
        var targetDb = Path.Combine(newRoot, BackupInclusionPolicy.DatabaseFileName);
        if (!File.Exists(targetDb)) return;

        var connStr = new SqliteConnectionStringBuilder
        {
            DataSource = targetDb,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString();
        await using var conn = new SqliteConnection(connStr);
        await conn.OpenAsync(token);

        var updates = new List<(long Id, string NewPath)>();
        await using (var select = conn.CreateCommand())
        {
            select.CommandText = "SELECT id, image_path FROM messages WHERE image_path IS NOT NULL AND image_path <> ''";
            await using var reader = await select.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                var id = reader.GetInt64(0);
                var oldPath = reader.GetString(1);
                var nextPath = RebaseManagedPath(oldPath, oldRoot, newRoot);
                if (!string.IsNullOrWhiteSpace(nextPath) && !string.Equals(nextPath, oldPath, StringComparison.Ordinal))
                    updates.Add((id, nextPath));
            }
        }

        if (updates.Count == 0) return;
        await using var tx = conn.BeginTransaction();
        foreach (var (id, nextPath) in updates)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE messages SET image_path = $p WHERE id = $id";
            cmd.Parameters.AddWithValue("$p", nextPath);
            cmd.Parameters.AddWithValue("$id", id);
            await cmd.ExecuteNonQueryAsync(token);
        }
        await tx.CommitAsync(token);
    }

    private static string? RebaseManagedPath(string? value, string oldRoot, string newRoot)
    {
        if (string.IsNullOrWhiteSpace(value)) return value;
        var trimmed = value.Trim();
        var oldPrefix = oldRoot + Path.DirectorySeparatorChar;
        var oldAltPrefix = oldRoot.Replace('\\', '/') + '/';
        if (trimmed.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var rel = trimmed[oldPrefix.Length..].Replace('/', Path.DirectorySeparatorChar);
            return Path.Combine(newRoot, rel);
        }
        var normalizedSlashes = trimmed.Replace('\\', '/');
        if (normalizedSlashes.StartsWith(oldAltPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var rel = normalizedSlashes[oldAltPrefix.Length..].Replace('/', Path.DirectorySeparatorChar);
            return Path.Combine(newRoot, rel);
        }
        return value;
    }

    private static string NormalizePath(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool PathsOverlap(string a, string b)
    {
        var na = NormalizePath(a);
        var nb = NormalizePath(b);
        return string.Equals(na, nb, StringComparison.OrdinalIgnoreCase)
            || nb.StartsWith(na + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || na.StartsWith(nb + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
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

    private sealed record PortableModeMarker(string Mode, string SwitchedAtUtc, string MigratedFrom);
    private sealed record PendingStorageCleanup(string PreviousDataDirectory, string CreatedAtUtc);
}
