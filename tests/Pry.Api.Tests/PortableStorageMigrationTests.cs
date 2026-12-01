using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Pry.Api.Services;
using Pry.Contracts;
using Pry.Core.Backup;
using Pry.Core.Configuration;
using Pry.Core.Memory;
using Pry.Core.Models;
using Xunit;

namespace Pry.Api.Tests;

public sealed class PortableStorageMigrationTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void ResolveDataDirectory_respects_explicit_override_then_portable_marker_then_user_default()
    {
        var root = Path.Combine(Path.GetTempPath(), "pry-resolve-dir-" + Guid.NewGuid().ToString("N"));
        var explicitDir = Path.Combine(root, "explicit-data");
        var portableDir = Path.Combine(root, "app", "PryData");
        var markerPath = Path.Combine(root, "app", PryProtocol.PortableModeMarkerFileName);
        Directory.CreateDirectory(Path.GetDirectoryName(markerPath)!);

        try
        {
            var emptyConfig = new ConfigurationBuilder().Build();
            var explicitConfig = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Pry:DataDirectory"] = explicitDir })
                .Build();

            // 1. No explicit override & no marker -> default user profile directory
            var defaultResolved = RuntimeDescriptorService.ResolveDataDirectory(emptyConfig, markerPath, portableDir);
            Assert.Equal(Path.GetFullPath(PryProtocol.DefaultDataDirectory), defaultResolved);

            // 2. Marker present & no explicit override -> portable directory
            File.WriteAllText(markerPath, "{\"mode\":\"portable\"}");
            var portableResolved = RuntimeDescriptorService.ResolveDataDirectory(emptyConfig, markerPath, portableDir);
            Assert.Equal(Path.GetFullPath(portableDir), portableResolved);

            // 3. Explicit Pry:DataDirectory always wins even when portable.mode exists
            var explicitResolved = RuntimeDescriptorService.ResolveDataDirectory(explicitConfig, markerPath, portableDir);
            Assert.Equal(Path.GetFullPath(explicitDir), explicitResolved);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Portable_migration_round_trip_rebases_paths_copies_credentials_and_pets_and_cleans_old_directory()
    {
        var root = Path.Combine(Path.GetTempPath(), "pry-portable-rt-" + Guid.NewGuid().ToString("N"));
        var userProfileDir = Path.Combine(root, "fake-user-profile", "PryCompanion");
        var appDir = Path.Combine(root, "fake-app");
        var portableDir = Path.Combine(appDir, PryProtocol.PortableDataFolderName);
        var markerPath = Path.Combine(appDir, PryProtocol.PortableModeMarkerFileName);
        Directory.CreateDirectory(userProfileDir);
        Directory.CreateDirectory(appDir);

        try
        {
            // Seed isolated user-profile data directory with DB, media, preferences, character, DPAPI file, custom pet pack
            var mediaDir = Path.Combine(userProfileDir, "media");
            Directory.CreateDirectory(mediaDir);
            var bgFile = Path.Combine(mediaDir, "bg.png");
            var avatarFile = Path.Combine(mediaDir, "char-avatar.png");
            var chatImageFile = Path.Combine(mediaDir, "chat-shot.png");
            await File.WriteAllBytesAsync(bgFile, [137, 80, 78, 71], Token);
            await File.WriteAllBytesAsync(avatarFile, [137, 80, 78, 71], Token);
            await File.WriteAllBytesAsync(chatImageFile, [137, 80, 78, 71], Token);

            var db = new MemoryDatabase(Path.Combine(userProfileDir, "memory.db"), pooling: false);
            await db.InitializeAsync(Token);
            await db.EnsureConversationAsync("conv-migrate", "pry", Token);
            await db.AddMessageAsync("conv-migrate", ChatRole.User, "带着图片一起搬家！", chatImageFile, Token);

            var prefs = new UserPreferences
            {
                Theme = new ThemePreferences
                {
                    BackgroundImagePath = bgFile,
                    BackgroundHistory = [bgFile],
                    BackgroundDisplays = new Dictionary<string, ImageDisplayPreferences>
                    {
                        [bgFile] = new ImageDisplayPreferences()
                    }
                }
            };
            await JsonConfiguration.SaveAsync(Path.Combine(userProfileDir, "preferences.json"), prefs, Token);

            var charsDir = Path.Combine(userProfileDir, "characters");
            Directory.CreateDirectory(charsDir);
            var customChar = new CharacterDefinition
            {
                Id = "custom-pry",
                Name = "普莱测试卡",
                Identity = "测试角色",
                Personality = "傲娇可爱",
                SpeechStyle = "口语自然",
                AvatarPath = avatarFile
            };
            await JsonConfiguration.SaveAsync(Path.Combine(charsDir, "custom-pry.json"), customChar, Token);

            await File.WriteAllTextAsync(Path.Combine(userProfileDir, "credentials.dpapi"), "opaque-dpapi-blob", Token);
            var petPackDir = Path.Combine(userProfileDir, "desktop-pets", "custom-pack");
            Directory.CreateDirectory(petPackDir);
            await File.WriteAllTextAsync(Path.Combine(petPackDir, "pet.json"), "{\"name\":\"星羽团子\"}", Token);

            var service = new BackupApplicationService(
                new ConfigurationBuilder().Build(),
                new CompanionOperationCoordinator(TimeProvider.System),
                NullLogger<BackupApplicationService>.Instance);

            // 1. Migrate user_profile -> portable (with deferred old-folder cleanup)
            var toPortable = await service.MigrateStorageLocationCoreAsync(
                new MigrateStorageLocationRequest(DataStorageModes.Portable, DeleteOldDataAfterSwitch: true),
                activeDataDirectory: userProfileDir,
                hasExplicitOverride: false,
                userProfileDirectory: userProfileDir,
                portableDirectory: portableDir,
                portableMarkerPath: markerPath,
                Token);

            Assert.Equal(DataStorageModes.Portable, toPortable.TargetMode);
            Assert.Equal(Path.GetFullPath(portableDir), toPortable.TargetDataDirectory);
            Assert.True(toPortable.CredentialsCopied);
            Assert.True(toPortable.CustomPetsCopied);
            Assert.True(toPortable.CleanupScheduled);
            Assert.True(File.Exists(markerPath));
            Assert.True(File.Exists(Path.Combine(portableDir, "credentials.dpapi")));
            Assert.True(File.Exists(Path.Combine(portableDir, "desktop-pets", "custom-pack", "pet.json")));
            Assert.True(File.Exists(Path.Combine(portableDir, BackupApplicationService.PendingCleanupMarkerFileName)));

            // Verify absolute paths were cleanly rebased into portableDir
            var portablePrefs = await JsonConfiguration.LoadAsync<UserPreferences>(Path.Combine(portableDir, "preferences.json"), Token);
            var expectedBg = Path.Combine(portableDir, "media", "bg.png");
            Assert.Equal(expectedBg, portablePrefs.Theme.BackgroundImagePath);
            Assert.Contains(expectedBg, portablePrefs.Theme.BackgroundHistory);
            Assert.True(portablePrefs.Theme.BackgroundDisplays.ContainsKey(expectedBg));

            var portableChar = await JsonConfiguration.LoadAsync<CharacterDefinition>(Path.Combine(portableDir, "characters", "custom-pry.json"), Token);
            Assert.Equal(Path.Combine(portableDir, "media", "char-avatar.png"), portableChar.AvatarPath);

            var portableDb = new MemoryDatabase(Path.Combine(portableDir, "memory.db"), pooling: false);
            var portableMsgs = await portableDb.GetRecentMessagesAsync("conv-migrate", 10, Token);
            Assert.Single(portableMsgs);
            Assert.Equal(Path.Combine(portableDir, "media", "chat-shot.png"), portableMsgs[0].ImagePath);

            // 2. Post-restart cleanup deletes the old userProfileDir cleanly
            var cleanedOld = BackupApplicationService.TryCompletePendingStorageCleanup(portableDir, userProfileDir, portableDir);
            Assert.True(cleanedOld);
            Assert.False(Directory.Exists(userProfileDir));
            Assert.False(File.Exists(Path.Combine(portableDir, BackupApplicationService.PendingCleanupMarkerFileName)));

            // 3. Reverse migration portable -> user_profile removes portable.mode and rebases paths back
            var backToUser = await service.MigrateStorageLocationCoreAsync(
                new MigrateStorageLocationRequest(DataStorageModes.UserProfile, DeleteOldDataAfterSwitch: true),
                activeDataDirectory: portableDir,
                hasExplicitOverride: false,
                userProfileDirectory: userProfileDir,
                portableDirectory: portableDir,
                portableMarkerPath: markerPath,
                Token);

            Assert.Equal(DataStorageModes.UserProfile, backToUser.TargetMode);
            Assert.False(File.Exists(markerPath));
            var backPrefs = await JsonConfiguration.LoadAsync<UserPreferences>(Path.Combine(userProfileDir, "preferences.json"), Token);
            Assert.Equal(bgFile, backPrefs.Theme.BackgroundImagePath);

            var cleanedPortable = BackupApplicationService.TryCompletePendingStorageCleanup(userProfileDir, userProfileDir, portableDir);
            Assert.True(cleanedPortable);
            Assert.False(Directory.Exists(portableDir));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Migration_guards_reject_invalid_mode_non_empty_target_override_and_non_whitelisted_cleanup()
    {
        var root = Path.Combine(Path.GetTempPath(), "pry-portable-guard-" + Guid.NewGuid().ToString("N"));
        var userProfileDir = Path.Combine(root, "user-data");
        var appDir = Path.Combine(root, "app");
        var portableDir = Path.Combine(appDir, PryProtocol.PortableDataFolderName);
        var markerPath = Path.Combine(appDir, PryProtocol.PortableModeMarkerFileName);
        var unrelatedDir = Path.Combine(root, "unrelated-victim");
        Directory.CreateDirectory(userProfileDir);
        Directory.CreateDirectory(portableDir);
        Directory.CreateDirectory(unrelatedDir);
        await File.WriteAllTextAsync(Path.Combine(portableDir, "preexisting.txt"), "do-not-overwrite", Token);
        await File.WriteAllTextAsync(Path.Combine(unrelatedDir, "precious.txt"), "must-survive", Token);

        try
        {
            var service = new BackupApplicationService(
                new ConfigurationBuilder().Build(),
                new CompanionOperationCoordinator(TimeProvider.System),
                NullLogger<BackupApplicationService>.Instance);

            // Invalid mode -> 400 validation exception
            await Assert.ThrowsAsync<ApiValidationException>(() =>
                service.MigrateStorageLocationCoreAsync(
                    new MigrateStorageLocationRequest("cloud_sync", true),
                    userProfileDir, false, userProfileDir, portableDir, markerPath, Token));

            // Explicit override -> 409 rejected
            await Assert.ThrowsAsync<RestoreTargetRejectedException>(() =>
                service.MigrateStorageLocationCoreAsync(
                    new MigrateStorageLocationRequest(DataStorageModes.Portable, true),
                    userProfileDir, hasExplicitOverride: true, userProfileDir, portableDir, markerPath, Token));

            // Non-empty target -> 409 rejected, portable.mode NOT created
            await Assert.ThrowsAsync<RestoreTargetRejectedException>(() =>
                service.MigrateStorageLocationCoreAsync(
                    new MigrateStorageLocationRequest(DataStorageModes.Portable, true),
                    userProfileDir, hasExplicitOverride: false, userProfileDir, portableDir, markerPath, Token));
            Assert.False(File.Exists(markerPath));

            // Forged cleanup marker pointing at an unrelated directory MUST be rejected
            var forgedMarker = Path.Combine(userProfileDir, BackupApplicationService.PendingCleanupMarkerFileName);
            await File.WriteAllTextAsync(forgedMarker,
                JsonSerializer.Serialize(new { previousDataDirectory = unrelatedDir, createdAtUtc = DateTimeOffset.UtcNow.ToString("O") }), Token);
            var cleaned = BackupApplicationService.TryCompletePendingStorageCleanup(userProfileDir, userProfileDir, portableDir);
            Assert.False(cleaned);
            Assert.True(File.Exists(Path.Combine(unrelatedDir, "precious.txt")));
            Assert.False(File.Exists(forgedMarker));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Storage_location_http_endpoints_expose_status_and_validate_errors()
    {
        var root = Path.Combine(Path.GetTempPath(), "pry-storage-http-" + Guid.NewGuid().ToString("N"));
        var dataDir = Path.Combine(root, "custom-data");

        try
        {
            await using var app = await BackendApplication.BuildAsync(configure: host =>
            {
                host.Configuration["Pry:DataDirectory"] = dataDir;
                host.Configuration["Pry:ModelsDirectory"] = Path.Combine(root, "models");
                host.Configuration["Pry:Url"] = "http://127.0.0.1:0";
                host.Logging.ClearProviders();
            }, token: Token);
            await app.StartAsync(Token);
            using var http = app.CreateBackendHttpClient();

            var status = await http.GetFromJsonAsync<DataStorageLocationResponse>("api/v1/backup/storage-location", Token);
            Assert.NotNull(status);
            Assert.Equal(Path.GetFullPath(dataDir), status!.CurrentDataDirectory);
            Assert.Equal(DataStorageModes.CustomOverride, status.Mode);
            Assert.False(status.CanSwitchMode);
            Assert.False(string.IsNullOrWhiteSpace(status.CannotSwitchReason));

            using var badMode = await http.PostAsJsonAsync("api/v1/backup/storage-location/migrate",
                new MigrateStorageLocationRequest("invalid_mode", true), Token);
            Assert.Equal(HttpStatusCode.BadRequest, badMode.StatusCode);

            using var blockedMigrate = await http.PostAsJsonAsync("api/v1/backup/storage-location/migrate",
                new MigrateStorageLocationRequest(DataStorageModes.Portable, true), Token);
            Assert.Equal(HttpStatusCode.Conflict, blockedMigrate.StatusCode);
            var problem = await blockedMigrate.Content.ReadFromJsonAsync<ApiProblemResponse>(Token);
            Assert.Equal("restore_target_rejected", problem?.Code);
            Assert.Equal(false, problem?.Retryable);

            await app.StopAsync(Token);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
