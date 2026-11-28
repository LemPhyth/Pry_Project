using System.Security.Cryptography;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Pry.Core.Backup;
using Pry.Core.Memory;
using Pry.Core.Models;
using Pry.Core.Narrative.Storage;
using Pry.Core.Runtime;
using Xunit;

namespace Pry.Core.Tests;

/// <summary>DATA-01: synthetic v10 upgrade and public backup/restore API acceptance.
/// Set PRY_DATA_ACCEPTANCE_ARTIFACTS to retain only these generated fixtures and observations.
/// No test resolves the application's real data directory or calls a model.</summary>
public sealed class DataUpgradeRecoveryAcceptanceTests : IAsyncLifetime
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Now = new(2026, 11, 11, 12, 0, 0, TimeSpan.Zero);
    private readonly bool _retain = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PRY_DATA_ACCEPTANCE_ARTIFACTS"));
    private readonly string _root = Path.Combine(Environment.GetEnvironmentVariable("PRY_DATA_ACCEPTANCE_ARTIFACTS")
        ?? Path.GetTempPath(), $"synthetic-data-{Guid.NewGuid():N}");
    private readonly List<string> _databases = [];
    private string Data => Path.Combine(_root, "data");
    private string Database => Path.Combine(Data, "memory.db");
    private string Backups => Path.Combine(_root, "backups");
    private string Restored => Path.Combine(_root, "restored");

    public ValueTask InitializeAsync() { Directory.CreateDirectory(_root); return ValueTask.CompletedTask; }
    public ValueTask DisposeAsync()
    {
        foreach (var path in _databases.Distinct(StringComparer.OrdinalIgnoreCase)) SqliteTestPools.Clear(path);
        if (!_retain && Directory.Exists(_root)) Directory.Delete(_root, true);
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Schema10_upgrade_preserves_actual_rows_evidence_pending_jobs_and_is_idempotent()
    {
        Case("schema10-upgrade");
        var seed = await SeedAsync(legacy10: true);
        Assert.Equal(10L, await Number(Database, "SELECT MAX(version) FROM schema_info"));
        Assert.Equal(0L, await Number(Database, "SELECT COUNT(*) FROM sqlite_master WHERE name='conversation_deletion_fence'"));
        var before = await Rows(Database);
        await Observe("before-rows.json", before);

        var upgraded = new MemoryDatabase(Database);
        await upgraded.InitializeAsync(Token);
        Assert.Equal(MemoryDatabase.SchemaVersion, await upgraded.GetSchemaVersionAsync(Token));
        Assert.Equal(before, await Rows(Database));
        Assert.Equal(0L, await Number(Database, "SELECT COUNT(*) FROM conversation_deletion_fence"));
        Assert.Equal(3, (await upgraded.GetRecentMessagesAsync("room", 20, Token)).Count(x => x.Role == ChatRole.User));
        Assert.Single((await upgraded.LongTerm.ListAsync(seed.Scope, Token)).Single(x => x.Record.Id == seed.ExtractedMemory).Evidence);
        Assert.Equal(1L, await Number(Database, "SELECT COUNT(*) FROM memory_candidates WHERE state='pending'"));
        Assert.Equal(1L, await Number(Database, "SELECT COUNT(*) FROM memory_candidates WHERE state='claimed'"));
        await upgraded.InitializeAsync(Token);
        Assert.Equal(before, await Rows(Database));
        await Observe("after-rows.json", await Rows(Database));
    }

    [Fact]
    public async Task Backup_of_schema10_restores_separately_then_upgrades_without_losing_content()
    {
        Case("schema10-backup-restore-upgrade");
        await SeedAsync(legacy10: true);
        var before = await Rows(Database);
        var backup = await new DataBackupService().CreateBackupAsync(Data, Backups, Token);
        Assert.Equal(10, backup.Manifest.Database!.Fingerprint.SchemaVersion);
        var result = await new DataRestoreService().RestoreAsync(backup.BundlePath, Restored, Token);
        Assert.True(result.Verification.AllPassed);
        var restoredPath = Track(Path.Combine(Restored, "memory.db"));
        Assert.Equal(10L, await Number(restoredPath, "SELECT MAX(version) FROM schema_info"));
        Assert.Equal(before, await Rows(restoredPath));
        await new MemoryDatabase(restoredPath).InitializeAsync(Token);
        Assert.Equal(before, await Rows(restoredPath));
        Assert.Equal(10L, await Number(Database, "SELECT MAX(version) FROM schema_info")); // original not upgraded
        await Observe("restore-verification.json", result.Verification);
    }

    [Fact]
    public async Task Online_schema11_snapshot_keeps_wal_rows_deleted_identity_and_recoverable_work()
    {
        Case("schema11-online-backup-restore");
        var seed = await SeedAsync(legacy10: false);
        await seed.Db.EnsureConversationAsync("deleted-room", "data-character", Token);
        await seed.Db.AddMessageAsync("deleted-room", ChatRole.User, "合成删除记录", null, Token);
        await seed.Db.DeleteConversationAsync("deleted-room", Token);
        // Keep a connection open so the latest committed row remains eligible to live in WAL.
        await using var holder = await Open(Database);
        await Execute(Database, "INSERT INTO messages(conversation_id,role,content,source,created_at) VALUES('room','user','WAL-SYNTHETIC-MARKER','user_input','2026-11-11T12:01:00Z')");
        Assert.True(File.Exists(Database + "-wal") && new FileInfo(Database + "-wal").Length > 0);
        var expected = await Rows(Database, includeFence: true);
        var backup = await new DataBackupService().CreateBackupAsync(Data, Backups, Token);
        var sourceBeforeRestore = await Rows(Database, includeFence: true);
        var restore = await new DataRestoreService().RestoreAsync(backup.BundlePath, Restored, Token);
        Assert.True(restore.Verification.AllPassed);
        var path = Track(Path.Combine(Restored, "memory.db"));
        Assert.Equal(expected, await Rows(path, includeFence: true));
        Assert.Equal(sourceBeforeRestore, await Rows(Database, includeFence: true));
        Assert.False(File.Exists(path + "-wal"));
        Assert.DoesNotContain(Directory.EnumerateFiles(backup.BundlePath, "*", SearchOption.AllDirectories),
            p => p.EndsWith("-wal", StringComparison.OrdinalIgnoreCase) || p.EndsWith("-shm", StringComparison.OrdinalIgnoreCase));

        var reopened = new MemoryDatabase(path);
        await reopened.InitializeAsync(Token);
        Assert.Null(await reopened.GetConversationAsync("deleted-room", Token));
        await Assert.ThrowsAsync<ConversationDeletedException>(() => reopened.AddMessageAsync(
            "deleted-room", ChatRole.Assistant, "不得复活", null, Token));
        await Assert.ThrowsAsync<ConversationDeletedException>(() =>
            reopened.EnsureConversationAsync("deleted-room", "data-character", Token));
        Assert.Null(await reopened.GetConversationAsync("deleted-room", Token));
        var denied = await reopened.RequestRuntimeDeliveryAsync("deleted-room", new(9, 1, 1), 1, 1,
            MessageSources.ModelReply, null, [new(0, "不得送达", null)], Token);
        Assert.False(denied.Approved);
        Assert.Equal("conversation_deleted", denied.Reason);

        // A claimed task cannot be taken before its lease, and becomes recoverable
        // afterwards using authoritative retained input IDs, without a real model.
        Assert.Null(await reopened.LongTerm.ClaimAsync(seed.Policy, Now.AddSeconds(30), Token));
        var recovered = await reopened.LongTerm.ClaimAsync(seed.Policy, Now.AddSeconds(121), Token);
        Assert.NotNull(recovered);
        Assert.Equal(seed.Claimed.Id, recovered.Id);
        Assert.Equal(seed.Claimed.Attempt + 1, recovered.Attempt);
        Assert.NotEqual(seed.Claimed.LeaseToken, recovered.LeaseToken);
        Assert.Equal(seed.Claimed.Turn.InputMessageIds, recovered.Turn.InputMessageIds);
        Assert.True(await reopened.LongTerm.CompleteAsync(recovered,
            recovered.Inputs.SelectMany(ExplicitFactExtractor.Extract).ToArray(), Now.AddSeconds(122), Token));
        Assert.Equal(1L, await Number(path, "SELECT COUNT(*) FROM memory_candidates WHERE state='pending'"));
        Assert.Equal(2L, await Number(path, "SELECT COUNT(*) FROM memory_candidates WHERE state='succeeded'"));
        await Observe("restore-verification.json", restore.Verification);
        await Observe("restored-rows.json", await Rows(path, includeFence: true));
    }

    [Fact]
    public async Task Failed_upgrade_keeps_version_and_preexisting_rows_then_succeeds_after_fault_is_removed()
    {
        Case("schema10-failed-upgrade");
        await SeedAsync(legacy10: true);
        await Execute(Database, "CREATE VIEW conversation_deletion_fence AS SELECT 1 AS wrong_column");
        var before = await Rows(Database);
        var error = await Assert.ThrowsAsync<MemoryMigrationException>(() => new MemoryDatabase(Database).InitializeAsync(Token));
        Assert.Equal("baseline.schema", error.StepId);
        Assert.Equal(10L, await Number(Database, "SELECT MAX(version) FROM schema_info"));
        Assert.Equal(before, await Rows(Database));
        Assert.Equal(0L, await Number(Database, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='conversation_deletion_fence'"));
        await Execute(Database, "DROP VIEW conversation_deletion_fence");
        await new MemoryDatabase(Database).InitializeAsync(Token);
        Assert.Equal(before, await Rows(Database));
        await Observe("failure.json", new { error.StepId, error.Message, BeforeVersion = 10, AfterVersion = MemoryDatabase.SchemaVersion });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unknown_platform_or_component_schema_is_rejected_without_changing_any_file(bool component)
    {
        Case(component ? "future-component-no-write" : "future-platform-no-write");
        await SeedAsync(legacy10: true);
        await Execute(Database, component ? "UPDATE memory_schema SET version=99" : "UPDATE schema_info SET version=99");
        SqliteTestPools.Clear(Database);
        var before = FileState(Data);
        if (component)
            await Assert.ThrowsAsync<MemoryComponentSchemaRejectedException>(() => new MemoryDatabase(Database).InitializeAsync(Token));
        else
            await Assert.ThrowsAsync<SchemaVersionTooNewException>(() => new MemoryDatabase(Database).InitializeAsync(Token));
        SqliteTestPools.Clear(Database);
        var after = FileState(Data);
        await Observe("file-state-before.json", before);
        await Observe("file-state-after.json", after);
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task Backup_verifier_rejects_changed_snapshot_body_even_when_counts_ids_and_integrity_still_match()
    {
        Case("snapshot-body-tamper-verifier");
        var backup = await TamperedBackup();
        await Assert.ThrowsAsync<BackupIntegrityException>(() => DataBackupService.VerifyBundleAsync(backup.BundlePath, Token));
    }

    [Fact]
    public async Task Restore_rejects_changed_snapshot_body_before_publishing_the_target()
    {
        Case("snapshot-body-tamper-restore");
        var backup = await TamperedBackup();
        await Assert.ThrowsAsync<BackupIntegrityException>(() => new DataRestoreService().RestoreAsync(backup.BundlePath, Restored, Token));
        Assert.False(Directory.Exists(Restored));
    }

    [Fact]
    public async Task Restore_rechecks_the_copied_database_before_publishing_and_never_changes_the_original_bundle()
    {
        Case("restore-copy-corruption");
        await SeedAsync(legacy10: false);
        var backup = await new DataBackupService().CreateBackupAsync(Data, Backups, Token);
        var bundleBefore = FileState(backup.BundlePath);
        await Assert.ThrowsAsync<BackupIntegrityException>(() => new DataRestoreService(new CorruptDatabaseCopy())
            .RestoreAsync(backup.BundlePath, Restored, Token));
        Assert.False(Directory.Exists(Restored));
        Assert.Empty(Directory.EnumerateDirectories(_root, "*.restoring-*"));
        Assert.Equal(bundleBefore, FileState(backup.BundlePath));
        Assert.True((await new DataRestoreService().RestoreAsync(backup.BundlePath, Restored, Token)).Verification.AllPassed);
    }

    [Fact]
    public async Task Legacy_database_manifest_without_snapshot_hash_is_explicitly_rejected_and_preserved()
    {
        Case("legacy-unhashed-database");
        await SeedAsync(legacy10: false);
        var backup = await new DataBackupService().CreateBackupAsync(Data, Backups, Token);
        await (backup.Manifest with { ManifestVersion = 1,
            Database = backup.Manifest.Database! with { Sha256 = "", LengthBytes = -1 } }).WriteAsync(backup.BundlePath, Token);
        var before = FileState(backup.BundlePath);
        var error = await Assert.ThrowsAsync<BackupIntegrityException>(() => new DataRestoreService()
            .RestoreAsync(backup.BundlePath, Restored, Token));
        Assert.Contains("旧清单", error.Message);
        Assert.Equal(before, FileState(backup.BundlePath));
        Assert.False(Directory.Exists(Restored));
    }

    [Fact]
    public async Task Legacy_file_only_manifest_still_restores_using_its_existing_per_file_hashes()
    {
        Case("legacy-files-only");
        Directory.CreateDirectory(Data);
        File.WriteAllText(Path.Combine(Data, "preferences.json"), "{\"activeModelId\":\"synthetic\"}");
        var backup = await new DataBackupService().CreateBackupAsync(Data, Backups, Token);
        Assert.Null(backup.Manifest.Database);
        await (backup.Manifest with { ManifestVersion = 1 }).WriteAsync(backup.BundlePath, Token);
        Assert.True((await new DataRestoreService().RestoreAsync(backup.BundlePath, Restored, Token)).Verification.AllPassed);
        Assert.Equal(File.ReadAllText(Path.Combine(Data, "preferences.json")), File.ReadAllText(Path.Combine(Restored, "preferences.json")));
    }

    [Fact]
    public async Task Unknown_manifest_version_and_database_path_escape_are_rejected_before_restore()
    {
        Case("manifest-version-and-database-path-guard");
        await SeedAsync(legacy10: false);
        var backup = await new DataBackupService().CreateBackupAsync(Data, Backups, Token);
        await (backup.Manifest with { ManifestVersion = BackupBundleManifest.CurrentManifestVersion + 1 }).WriteAsync(backup.BundlePath, Token);
        await Assert.ThrowsAsync<BackupIntegrityException>(() => new DataRestoreService().RestoreAsync(backup.BundlePath, Restored, Token));
        await (backup.Manifest with { Database = backup.Manifest.Database! with { RelativePath = "../outside.db" } }).WriteAsync(backup.BundlePath, Token);
        await Assert.ThrowsAsync<BackupIntegrityException>(() => DataBackupService.VerifyBundleAsync(backup.BundlePath, Token));
        await Assert.ThrowsAsync<BackupIntegrityException>(() => new DataRestoreService().RestoreAsync(backup.BundlePath, Restored, Token));
        Assert.False(Directory.Exists(Restored));
        Assert.False(File.Exists(Path.Combine(_root, "outside.db")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Restore_checks_real_snapshot_versions_before_copying_even_if_the_manifest_creator_is_current(bool component)
    {
        Case(component ? "restore-future-component-no-copy" : "restore-future-platform-no-copy");
        await SeedAsync(legacy10: false);
        var backup = await new DataBackupService().CreateBackupAsync(Data, Backups, Token);
        var snapshot = Track(Path.Combine(backup.BundlePath, "database", "memory.db"));
        await Execute(snapshot, component ? "UPDATE memory_schema SET version=99" : "UPDATE schema_info SET version=99");
        var (sha, length) = await new DiskBackupFileCopier().HashFileAsync(snapshot, Token);
        var fingerprint = await SqliteBackupDiagnostics.CaptureFingerprintAsync(snapshot, Token);
        await (backup.Manifest with { Database = backup.Manifest.Database! with
            { Sha256 = sha, LengthBytes = length, Fingerprint = fingerprint } }).WriteAsync(backup.BundlePath, Token);
        var copier = new CountingCopier();
        var service = new DataRestoreService(copier);
        if (component)
            await Assert.ThrowsAsync<MemoryComponentSchemaRejectedException>(() => service.RestoreAsync(backup.BundlePath, Restored, Token));
        else
            await Assert.ThrowsAsync<SchemaVersionTooNewException>(() => service.RestoreAsync(backup.BundlePath, Restored, Token));
        Assert.Equal(0, copier.Copies);
        Assert.False(Directory.Exists(Restored));
        Assert.Empty(Directory.EnumerateDirectories(_root, "*.restoring-*"));
    }

    [Fact]
    public async Task Schema11_narrative_rows_and_deleted_identity_survive_schema12_initialization_and_backup()
    {
        Case("schema11-to12-narrative-and-backup");
        var seed = await SeedAsync(legacy10: false);
        using (var store = new NarrativeSqliteStore(Database)) await store.InitializeAsync(Token);
        await Execute(Database, """
            INSERT INTO character_instance(local_user_id,character_id,instance_id,provenance,mapping_contract_version)
              VALUES('synthetic-user','data-character','synthetic-instance',0,1);
            INSERT INTO narrative_entries(commit_id,instance_id,conversation_id,batch_id,narrative_prose,actions_json,
              processed_through_seq,perceived_input_seqs,consumed_input_seqs,expected_story_version,deletion_epoch,
              ownership_epoch,contract_version,content_hash,committed_by_writer,committed_at_utc,proposal_id,max_outbound_segments)
              VALUES('synthetic-commit','synthetic-instance','room','synthetic-batch','合成角色处境','[]',1,'[1]','[1]',0,0,1,1,
                'synthetic-content-hash','synthetic-writer','2026-11-11T12:00:00Z','synthetic-proposal',1);
            INSERT INTO narrative_intents(intent_id,instance_id,topic,status,source_commit_id,earliest_due_at_utc,latest_due_at_utc,proactive_send_permitted)
              VALUES('synthetic-intent','synthetic-instance','合成未完成动机',0,'synthetic-commit','2026-11-11T12:01:00Z','2026-11-11T13:00:00Z',0);
            INSERT INTO narrative_outbox(commit_id,action_id,segment_index,instance_id,conversation_id,state,text,ownership_epoch)
              VALUES('synthetic-commit','synthetic-action',0,'synthetic-instance','room',0,'尚未送达的合成话语',1);
            -- Remove schema14 behavior as well as schema12/13 tables when synthesizing an old database.
            DROP TRIGGER narrative_invalidation_apply;
            DROP TRIGGER narrative_source_commit_deleted;
            DROP TRIGGER narrative_source_message_deleted;
            DROP TRIGGER narrative_feedback_deleted;
            DROP TRIGGER narrative_feedback_changed;
            DROP TRIGGER narrative_overlay_deleted;
            DROP TRIGGER narrative_overlay_reverted;
            DROP TRIGGER narrative_cognition_changed;
            DROP TRIGGER narrative_cognition_deleted;
            DROP TRIGGER narrative_memory_deleted;
            DROP TRIGGER narrative_memory_changed;
            DROP TRIGGER narrative_forget_boundary;
            DROP TABLE narrative_context_fence;
            DROP TABLE narrative_input_messages;
            DROP TABLE narrative_intent_execution;
            DROP TABLE narrative_intent_usage;
            UPDATE schema_info SET version=11;
            """);
        await seed.Db.EnsureConversationAsync("deleted-v11", "data-character", Token);
        await seed.Db.DeleteConversationAsync("deleted-v11", Token);
        var before = await Rows(Database, includeFence: true);
        await Observe("schema11-before-rows.json", before);
        var upgraded = new MemoryDatabase(Database);
        await upgraded.InitializeAsync(Token);
        using (var store = new NarrativeSqliteStore(Database)) await store.InitializeAsync(Token);
        var after = await Rows(Database, includeFence: true);
        foreach (var (table, rows) in before) Assert.Equal(rows, after[table]);
        Assert.Equal(MemoryDatabase.SchemaVersion, await upgraded.GetSchemaVersionAsync(Token));
        Assert.Equal("", after["narrative_context_fence"]);
        Assert.Equal("", after["narrative_input_messages"]);
        Assert.Equal("", after["narrative_intent_execution"]);
        Assert.Equal("", after["narrative_intent_usage"]);
        await Execute(Database, """
            INSERT INTO narrative_context_fence VALUES('synthetic-commit','character:data-character',1);
            INSERT INTO narrative_input_messages
              SELECT 'synthetic-commit',1,CAST(MIN(id) AS TEXT),'room' FROM messages WHERE conversation_id='room' AND role='user';
            INSERT INTO narrative_intent_execution(intent_id,conversation_id,source_message_id,request_key,state,next_check_at)
              SELECT 'synthetic-intent','room',MIN(id),'synthetic-request','pending','2026-11-11T12:01:00Z'
              FROM messages WHERE conversation_id='room' AND role='user';
            INSERT INTO narrative_intents(intent_id,instance_id,topic,status,source_commit_id,earliest_due_at_utc,latest_due_at_utc,proactive_send_permitted)
              VALUES('synthetic-started-intent','synthetic-instance','合成已开始评估',0,'synthetic-commit','2026-11-11T12:00:00Z','2026-11-11T13:00:00Z',1);
            INSERT INTO narrative_intent_execution(intent_id,conversation_id,source_message_id,request_key,state,next_check_at,started_at)
              SELECT 'synthetic-started-intent','room',MIN(id),'synthetic-started-request','prepared','2026-11-11T12:01:00Z','2026-11-11T12:00:00Z'
              FROM messages WHERE conversation_id='room' AND role='user';
            DROP TABLE narrative_intent_usage;
            """);
        // A pre-publication schema12 sample can already contain started executions.
        // The new independent usage ledger is backfilled once, and repairs stay idempotent.
        using (var store = new NarrativeSqliteStore(Database)) await store.InitializeAsync(Token);
        using (var store = new NarrativeSqliteStore(Database)) await store.InitializeAsync(Token);
        Assert.Equal(1L, await Number(Database, "SELECT COUNT(*) FROM narrative_intent_usage"));
        var expected = await Rows(Database, includeFence: true);
        var backup = await new DataBackupService().CreateBackupAsync(Data, Backups, Token);
        var result = await new DataRestoreService().RestoreAsync(backup.BundlePath, Restored, Token);
        Assert.True(result.Verification.AllPassed);
        var path = Track(Path.Combine(Restored, "memory.db"));
        Assert.Equal(expected, await Rows(path, includeFence: true));
        Assert.Equal(1L, await Number(path, "SELECT COUNT(*) FROM narrative_context_fence"));
        Assert.Equal(1L, await Number(path, "SELECT COUNT(*) FROM narrative_input_messages"));
        Assert.Equal(1L, await Number(path, "SELECT COUNT(*) FROM narrative_intent_execution WHERE state='pending'"));
        Assert.Equal(1L, await Number(path, "SELECT COUNT(*) FROM narrative_intent_usage"));
        await Assert.ThrowsAsync<ConversationDeletedException>(() => new MemoryDatabase(path)
            .AddMessageAsync("deleted-v11", ChatRole.Assistant, "迟到结果", null, Token));
        await Observe("schema12-restored-rows.json", await Rows(path, includeFence: true));
        var usageBeforeDelete = (await Rows(path, includeFence: true))["narrative_intent_usage"];
        await new MemoryDatabase(path).DeleteConversationAsync("room", Token);
        Assert.Equal(0L, await Number(path, "SELECT COUNT(*) FROM narrative_intent_execution"));
        Assert.Equal(0L, await Number(path, "SELECT COUNT(*) FROM narrative_entries"));
        Assert.Equal(usageBeforeDelete, (await Rows(path, includeFence: true))["narrative_intent_usage"]);
        await Observe("usage-after-chat-deletion.json", new { PreservedRows = usageBeforeDelete });
    }

    [Fact]
    public async Task Whitelisted_root_junction_is_not_followed_into_another_synthetic_directory()
    {
        Case("backup-root-junction-boundary");
        Directory.CreateDirectory(Data);
        File.WriteAllText(Path.Combine(Data, "preferences.json"), "{\"activeModelId\":\"synthetic\"}");
        var outside = Path.Combine(_root, "outside-synthetic-characters");
        Directory.CreateDirectory(outside);
        var outsideFile = Path.Combine(outside, "never-include.json");
        File.WriteAllText(outsideFile, "{\"synthetic-only\":\"outside-data-boundary\"}");
        var before = FileState(outside);
        var link = Path.Combine(Data, "characters");
        if (OperatingSystem.IsWindows())
        {
            static string Quote(string path) => "'" + path.Replace("'", "''") + "'";
            var start = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true
            };
            start.ArgumentList.Add("-NoProfile"); start.ArgumentList.Add("-NonInteractive"); start.ArgumentList.Add("-Command");
            start.ArgumentList.Add($"$ErrorActionPreference = 'Stop'\nNew-Item -ItemType Junction -Path {Quote(link)} -Target {Quote(outside)} | Out-Null");
            using var process = Process.Start(start)!;
            var error = process.StandardError.ReadToEndAsync(Token);
            await process.WaitForExitAsync(Token);
            var detail = await error;
            if (process.ExitCode != 0 && (detail.Contains("privilege", StringComparison.OrdinalIgnoreCase)
                || detail.Contains("Access is denied", StringComparison.OrdinalIgnoreCase) || detail.Contains("拒绝访问", StringComparison.Ordinal)))
                Assert.Skip("当前权限无法创建合成 Junction；根重解析点排除判断未作实机验证。");
            Assert.True(process.ExitCode == 0, detail);
        }
        else
        {
            try { Directory.CreateSymbolicLink(link, outside); }
            catch (UnauthorizedAccessException) { Assert.Skip("当前权限无法创建合成目录链接。"); }
        }
        try
        {
            Assert.True(File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint));
            var backup = await new DataBackupService().CreateBackupAsync(Data, Backups, Token);
            Assert.DoesNotContain(backup.Manifest.Files, entry => entry.RelativePath.StartsWith("files/characters/", StringComparison.Ordinal));
            Assert.Contains(backup.Manifest.ExcludedRootEntries, reason => reason.Contains("链接", StringComparison.Ordinal));
            Assert.Equal(before, FileState(outside));
            await Observe("junction-check.json", new { LinkCreated = true, Excluded = backup.Manifest.ExcludedRootEntries,
                OutsideSyntheticDirectoryUnchanged = true });
        }
        finally { if (Directory.Exists(link)) Directory.Delete(link); }
    }

    [Fact]
    public async Task Database_file_link_is_rejected_before_the_online_snapshot_can_follow_it()
    {
        Case("backup-database-file-link-boundary");
        Directory.CreateDirectory(Data);
        var outside = Path.Combine(_root, "outside-synthetic-database");
        var outsideDb = Track(Path.Combine(outside, "memory.db"));
        var database = new MemoryDatabase(outsideDb);
        await database.InitializeAsync(Token);
        await database.AddMessageAsync("outside-room", ChatRole.User, "合成边界外消息", null, Token);
        SqliteTestPools.Clear(outsideDb);
        var before = FileState(outside);
        try { File.CreateSymbolicLink(Database, outsideDb); }
        catch (Exception error) when (error is UnauthorizedAccessException || error is IOException &&
            (error.Message.Contains("privilege", StringComparison.OrdinalIgnoreCase) || error.Message.Contains("特权", StringComparison.Ordinal)))
        {
            Assert.Skip("当前权限无法创建合成文件符号链接；DB快照链接入口未作实机验证。");
        }
        try
        {
            Assert.True(File.GetAttributes(Database).HasFlag(FileAttributes.ReparsePoint));
            var error = await Assert.ThrowsAsync<BackupIntegrityException>(() => new DataBackupService()
                .CreateBackupAsync(Data, Backups, Token));
            Assert.Contains("链接", error.Message);
            Assert.Empty(DataBackupService.FindCompleteBundles(Backups));
            Assert.Equal(before, FileState(outside));
        }
        finally { if (File.Exists(Database)) File.Delete(Database); }
    }

    private async Task<BackupResult> TamperedBackup()
    {
        await SeedAsync(legacy10: false);
        var backup = await new DataBackupService().CreateBackupAsync(Data, Backups, Token);
        var snapshot = Track(Path.Combine(backup.BundlePath, "database", "memory.db"));
        await Execute(snapshot, "UPDATE messages SET content='SYNTHETIC-CHANGED-BODY' WHERE id=(SELECT MIN(id) FROM messages)");
        Assert.True((await SqliteBackupDiagnostics.IntegrityCheckAsync(snapshot, Token)).Ok);
        var fingerprint = await SqliteBackupDiagnostics.CaptureFingerprintAsync(snapshot, Token);
        Assert.Equal(JsonSerializer.Serialize(backup.Manifest.Database!.Fingerprint), JsonSerializer.Serialize(fingerprint));
        await Observe("tampered-fingerprint.json", fingerprint);
        return backup;
    }

    private async Task<Seed> SeedAsync(bool legacy10)
    {
        Track(Database);
        var db = new MemoryDatabase(Database);
        await db.InitializeAsync(Token);
        var scope = MemoryScope.ForCharacter("data-character");
        await db.EnsureConversationAsync("room", scope.CharacterId, Token);
        await db.LongTerm.BindConversationAsync(scope, "room", Token);
        var first = await db.AddMessageAsync("room", ChatRole.User, "我喜欢咖啡", null, Token);
        var firstReply = await db.AddMessageAsync("room", ChatRole.Assistant, "合成确认", null, Token);
        var immediate = new ConsolidationPolicy(DelaySeconds: 0);
        Assert.True((await db.LongTerm.EnqueueAsync(new(scope, "room", "completed-turn", [first], [firstReply]), immediate, Now, Token)).Accepted);
        var extraction = (await db.LongTerm.ClaimAsync(immediate, Now, Token))!;
        Assert.NotNull(extraction);
        Assert.True(await db.LongTerm.CompleteAsync(extraction,
            extraction.Inputs.SelectMany(ExplicitFactExtractor.Extract).ToArray(), Now, Token));
        var extracted = Assert.Single(await db.LongTerm.ListAsync(scope, Token)).Record.Id;
        await db.LongTerm.SaveManualAsync(scope, "fact", "合成保留事实", "manual", .8, null, Token);
        var forgotten = await db.LongTerm.SaveManualAsync(scope, "fact", "合成显式遗忘事实", "", .5, null, Token);
        await db.LongTerm.DeleteAsync(scope, forgotten.Record.Id, Token);
        var orphan = await db.LongTerm.SaveManualAsync(scope, "fact", "合成孤立事实", "", .4, null, Token);
        await Execute(Database, $"UPDATE memories SET status='orphaned' WHERE id={orphan.Record.Id}");

        var pendingInput = await db.AddMessageAsync("room", ChatRole.User, "今天先这样", null, Token);
        var pendingReply = await db.AddMessageAsync("room", ChatRole.Assistant, "稍后再聊", null, Token);
        var policy = new ConsolidationPolicy(DelaySeconds: 3600);
        Assert.True((await db.LongTerm.EnqueueAsync(new(scope, "room", "pending-turn", [pendingInput], [pendingReply]), policy, Now, Token)).Accepted);
        var claimedInput = await db.AddMessageAsync("room", ChatRole.User, "合成读书输入", null, Token);
        var claimedReply = await db.AddMessageAsync("room", ChatRole.Assistant, "合成读书回复", null, Token);
        Assert.True((await db.LongTerm.EnqueueAsync(new(scope, "room", "claimed-turn", [claimedInput], [claimedReply]), immediate, Now, Token)).Accepted);
        var claimed = (await db.LongTerm.ClaimAsync(policy, Now, Token))!;
        Assert.NotNull(claimed);
        await db.SaveRuntimeStateAsync("room", new(7, false, Now, 1), Token);
        var permission = await db.RequestRuntimeDeliveryAsync("room", new(8, 1, 7), 7, 2,
            MessageSources.ModelReply, null, [new(0, "未送达一", null), new(1, "未送达二", null)], Token, scope, [claimedInput]);
        Assert.True(permission.Approved);
        File.WriteAllText(Path.Combine(Data, "preferences.json"), "{\"activeModelId\":\"synthetic-only\"}");
        var characters = Path.Combine(Data, "characters"); Directory.CreateDirectory(characters);
        File.WriteAllText(Path.Combine(characters, "synthetic.json"), "{\"id\":\"data-character\",\"name\":\"合成测试角色\"}");
        if (legacy10)
        {
            // HEAD 8a8def6's MemoryDatabase has schema 10. The sole 10→11 DDL
            // difference in PRY-START is this fence table; remove it, not just the label.
            await Execute(Database, "DROP TABLE conversation_deletion_fence; UPDATE schema_info SET version=10");
        }
        return new(db, scope, extracted, claimed, policy);
    }

    private sealed record Seed(MemoryDatabase Db, MemoryScope Scope, long ExtractedMemory, MemoryJob Claimed, ConsolidationPolicy Policy);
    private sealed class CorruptDatabaseCopy : IBackupFileCopier
    {
        private readonly DiskBackupFileCopier _disk = new();
        public async Task CopyAsync(string sourcePath, string targetPath, CancellationToken cancellationToken)
        {
            await _disk.CopyAsync(sourcePath, targetPath, cancellationToken);
            if (Path.GetFileName(targetPath) == "memory.db")
                await Execute(targetPath, "UPDATE messages SET content='SYNTHETIC-COPY-CORRUPTION' WHERE id=(SELECT MIN(id) FROM messages)");
        }
        public Task<(string Sha256, long LengthBytes)> HashFileAsync(string path, CancellationToken cancellationToken) =>
            _disk.HashFileAsync(path, cancellationToken);
    }
    private sealed class CountingCopier : IBackupFileCopier
    {
        private readonly DiskBackupFileCopier _disk = new();
        public int Copies { get; private set; }
        public Task CopyAsync(string sourcePath, string targetPath, CancellationToken cancellationToken)
        { Copies++; return _disk.CopyAsync(sourcePath, targetPath, cancellationToken); }
        public Task<(string Sha256, long LengthBytes)> HashFileAsync(string path, CancellationToken cancellationToken) =>
            _disk.HashFileAsync(path, cancellationToken);
    }
    private string Track(string path) { _databases.Add(path); return path; }
    private void Case(string name)
    {
        File.WriteAllText(Path.Combine(_root, "case-name.txt"), name);
        TestContext.Current.TestOutputHelper?.WriteLine($"Synthetic fixture: {_root}");
    }
    private Task Observe(string name, object value) => File.WriteAllTextAsync(Path.Combine(_root, name),
        JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }), Token);
    private static async Task<SqliteConnection> Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        await connection.OpenAsync(Token); return connection;
    }
    private static async Task Execute(string path, string sql)
    {
        await using var c = await Open(path); await using var command = c.CreateCommand(); command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Token);
    }
    private static async Task<long> Number(string path, string sql)
    {
        await using var c = await Open(path); await using var command = c.CreateCommand(); command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync(Token));
    }
    private static SortedDictionary<string, string> FileState(string path) => new(Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)
        .ToDictionary(file => Path.GetRelativePath(path, file), file => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)))));
    private static async Task<SortedDictionary<string, string>> Rows(string path, bool includeFence = false)
    {
        var tables = new List<string>();
        await using var c = await Open(path);
        await using (var command = c.CreateCommand())
        {
            command.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT LIKE 'memory_fts%' AND name<>'schema_info' ORDER BY name";
            await using var r = await command.ExecuteReaderAsync(Token);
            while (await r.ReadAsync(Token)) if (includeFence || r.GetString(0) != "conversation_deletion_fence") tables.Add(r.GetString(0));
        }
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var table in tables)
        {
            await using var command = c.CreateCommand(); command.CommandText = $"SELECT * FROM \"{table.Replace("\"", "\"\"")}\"";
            await using var r = await command.ExecuteReaderAsync(Token);
            var rows = new List<string>();
            while (await r.ReadAsync(Token))
            {
                var values = Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? null : r.GetValue(i)).ToArray();
                rows.Add(JsonSerializer.Serialize(values));
            }
            rows.Sort(StringComparer.Ordinal);
            result[table] = string.Join("\n", rows);
        }
        return result;
    }
}
