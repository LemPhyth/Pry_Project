using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Pry.Api.Services;
using Pry.Contracts;
using Pry.Core.Memory;
using Pry.Core.Models;
using Xunit;

namespace Pry.Api.Tests;

public sealed class BackupEndpointTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Backup_create_list_verify_tamper_rejection_and_isolated_restore_work_end_to_end()
    {
        var root = Path.Combine(Path.GetTempPath(), "pry-backup-api-" + Guid.NewGuid().ToString("N"));
        var dataDir = Path.Combine(root, "data");
        var backupDir = Path.Combine(root, "backups");
        var restoreDir = Path.Combine(root, "restored-isolated");
        var nonEmptyDir = Path.Combine(root, "non-empty");
        Directory.CreateDirectory(nonEmptyDir);
        await File.WriteAllTextAsync(Path.Combine(nonEmptyDir, "existing.txt"), "keep", Token);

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

            var db = app.Services.GetRequiredService<MemoryDatabase>();
            var characterId = app.Services.GetRequiredService<BackendRuntime>().Characters[0].Id;
            await db.EnsureConversationAsync("room-bkp", characterId, Token);
            await db.AddMessageAsync("room-bkp", ChatRole.User, "这是一条需要完整备份的记录", null, Token);

            // 1. Overview before any backup
            var initial = await http.GetFromJsonAsync<BackupOverviewResponse>($"api/v1/backup?directory={Uri.EscapeDataString(backupDir)}", Token);
            Assert.NotNull(initial);
            Assert.Equal(Path.GetFullPath(dataDir), initial!.DataDirectory);
            Assert.Empty(initial.Bundles);

            // 2. Reject creating backup inside DataDirectory
            using var insideBad = await http.PostAsJsonAsync("api/v1/backup/create",
                new CreateBackupRequest(Path.Combine(dataDir, "nested-backup")), Token);
            Assert.Equal(HttpStatusCode.Conflict, insideBad.StatusCode);
            var insideProblem = await insideBad.Content.ReadFromJsonAsync<ApiProblemResponse>(Token);
            Assert.Equal("restore_target_rejected", insideProblem?.Code);
            Assert.Equal(false, insideProblem?.Retryable);

            // 3. Create valid backup
            using var createResp = await http.PostAsJsonAsync("api/v1/backup/create",
                new CreateBackupRequest(backupDir), Token);
            Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
            var created = await createResp.Content.ReadFromJsonAsync<BackupBundleSummary>(Token);
            Assert.NotNull(created);
            Assert.True(Directory.Exists(created!.BundlePath));
            Assert.True(created.DatabaseBytes > 0);

            // 4. Overview discovers the created bundle
            var listed = await http.GetFromJsonAsync<BackupOverviewResponse>($"api/v1/backup?directory={Uri.EscapeDataString(backupDir)}", Token);
            Assert.Single(listed!.Bundles);
            Assert.Equal(created.BundleId, listed.Bundles[0].BundleId);

            // 5. Verify bundle passes
            using var verifyResp = await http.PostAsJsonAsync("api/v1/backup/verify",
                new VerifyBackupRequest(created.BundlePath), Token);
            Assert.Equal(HttpStatusCode.OK, verifyResp.StatusCode);
            var verified = await verifyResp.Content.ReadFromJsonAsync<VerifyBackupResponse>(Token);
            Assert.True(verified!.Valid);

            // 6. Reject restoring onto live DataDirectory or non-empty target
            using var liveRestore = await http.PostAsJsonAsync("api/v1/backup/restore",
                new RestoreBackupRequest(created.BundlePath, dataDir, ApplyCurrentPrivacyLedger: true), Token);
            Assert.Equal(HttpStatusCode.Conflict, liveRestore.StatusCode);
            Assert.Equal("restore_target_rejected", (await liveRestore.Content.ReadFromJsonAsync<ApiProblemResponse>(Token))?.Code);

            using var nonEmptyRestore = await http.PostAsJsonAsync("api/v1/backup/restore",
                new RestoreBackupRequest(created.BundlePath, nonEmptyDir, ApplyCurrentPrivacyLedger: true), Token);
            Assert.Equal(HttpStatusCode.Conflict, nonEmptyRestore.StatusCode);

            // 7. Restore to clean isolated directory succeeds with per-item verification report
            using var restoreResp = await http.PostAsJsonAsync("api/v1/backup/restore",
                new RestoreBackupRequest(created.BundlePath, restoreDir, ApplyCurrentPrivacyLedger: true), Token);
            Assert.Equal(HttpStatusCode.OK, restoreResp.StatusCode);
            var restored = await restoreResp.Content.ReadFromJsonAsync<RestoreBackupResponse>(Token);
            Assert.NotNull(restored);
            Assert.True(restored!.AllPassed);
            Assert.True(restored.LaterPrivacyApplied);
            Assert.NotEmpty(restored.Checks);
            Assert.True(File.Exists(Path.Combine(restoreDir, "memory.db")));

            // 8. Tampering the database snapshot fails verification with 400 backup_integrity_failed
            var snapshotPath = Path.Combine(created.BundlePath, "database", "memory.db");
            await File.AppendAllTextAsync(snapshotPath, "tamper", Token);
            using var tamperedResp = await http.PostAsJsonAsync("api/v1/backup/verify",
                new VerifyBackupRequest(created.BundlePath), Token);
            Assert.Equal(HttpStatusCode.BadRequest, tamperedResp.StatusCode);
            var tamperedProblem = await tamperedResp.Content.ReadFromJsonAsync<ApiProblemResponse>(Token);
            Assert.Equal("backup_integrity_failed", tamperedProblem?.Code);
            Assert.Equal(false, tamperedProblem?.Retryable);

            await app.StopAsync(Token);
        }
        finally
        {
            SqliteTestPools.ClearAndDeleteRoot(Path.Combine(dataDir, "memory.db"), root);
            SqliteTestPools.ClearAndDeleteRoot(Path.Combine(restoreDir, "memory.db"), root);
        }
    }
}
