using Microsoft.Data.Sqlite;
using Pry.Core.Backup;
using Pry.Core.Memory;
using Pry.Core.Models;
using Pry.Core.Narrative;
using Pry.Core.Narrative.Storage;
using Xunit;

namespace Pry.Core.Tests;

public sealed class NarrativePrivacyRestoreBoundaryTests : IAsyncLifetime
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pry-rel02-privacy-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _staging = [];
    private string Data => Path.Combine(_root, "current");
    private string Db => Path.Combine(Data, "memory.db");
    private string Target => Path.Combine(_root, "restored");
    private MemoryDatabase _db = null!;
    private MemoryEntry _memory = null!;
    private const string Instance = "restore-boundary-instance";
    private static readonly MemoryScope Scope = MemoryScope.ForCharacter("synthetic-character");
    private static readonly DateTimeOffset Now = new(2026, 11, 17, 0, 0, 0, TimeSpan.Zero);
    public async ValueTask InitializeAsync()
    {
        _db = new(Db, pooling: false); await _db.InitializeAsync(Token);
        await _db.EnsureConversationAsync("room-a", "synthetic-character", Token);
        await _db.EnsureConversationAsync("room-b", "synthetic-character", Token);
        await _db.AddMessageAsync("room-a", ChatRole.User, "我喜欢合成红茶。", null, Token);
        await _db.AddMessageAsync("room-b", ChatRole.User, "我们继续画画。", null, Token);
        _memory = await _db.LongTerm.SaveManualAsync(Scope, "fact", "用户喜欢合成红茶", "", .8, token: Token);
        using var store = new NarrativeSqliteStore(Db); await store.InitializeAsync(Token);
        await store.RegisterInstanceAsync(new CharacterInstanceKey { LocalUserId = "local", CharacterId = "synthetic-character" },
            CharacterInstanceId.Create(Instance), InstanceProvenance.HostBound, cancellationToken: Token);
        await _db.EnsureContinuityAsync(Instance, "canon", Now, Token);
        await Execute(Db, """
            INSERT INTO memory_evidence VALUES($memory,1,'room-a','我喜欢合成红茶。');
            INSERT INTO narrative_entries VALUES('source',$i,'room-a','source','她记下合成红茶。','[]',0,'','',0,0,1,1,'h','host',$now,'source',1);
            INSERT INTO narrative_entries VALUES('derived',$i,'room-b','derived','她在另一房间想起合成红茶。','[]',0,'','',1,0,1,1,'h','host',$now,'derived',1);
            INSERT INTO narrative_commit_state(commit_id,instance_id,canon_revision,state_revision) VALUES('source',$i,1,0),('derived',$i,1,0);
            INSERT INTO narrative_dependencies VALUES('source','memory',$memory,1),('source','message','1',1),('derived','commit','source',1);
            INSERT INTO narrative_overlays VALUES('overlay',$i,'room-b','scene','派生合成红茶','derived',2,1,1,0,'active',NULL);
            INSERT INTO narrative_cognitions(id,instance_id,conversation_id,kind,origin,claim,source_quote,confidence,status,source_commit_id,source_revision)
              VALUES('cog',$i,'room-b',1,3,'合成红茶','她在另一房间想起合成红茶。',0.6,'active','derived',2);
            """, ("$memory", _memory.Record.Id), ("$i", Instance), ("$now", Now.ToString("O")));
        File.WriteAllText(Path.Combine(Data, "preferences.json"), "{}");
    }
    public ValueTask DisposeAsync()
    {
        foreach (var path in _staging.Append(Db).Append(Path.Combine(Target, "memory.db"))) SqliteTestPools.Clear(path);
        if (Directory.Exists(_root))
        {
            foreach (var path in Directory.EnumerateFiles(_root, "memory.db", SearchOption.AllDirectories)) SqliteTestPools.Clear(path);
            if (!Path.GetFullPath(_root).StartsWith(Path.Combine(Path.GetTempPath(), "pry-rel02-privacy-"), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Unexpected synthetic cleanup path.");
            Directory.Delete(_root, true);
        }
        return ValueTask.CompletedTask;
    }
    private static async Task Execute(string path, string sql, params (string Key, object? Value)[] parameters)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, ForeignKeys = true }.ToString());
        await connection.OpenAsync(Token); await using var command = connection.CreateCommand(); command.CommandText = sql;
        foreach (var (key, value) in parameters) command.Parameters.AddWithValue(key, value ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(Token);
    }
    private static async Task<object?> Scalar(string path, string sql)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        await connection.OpenAsync(Token); await using var command = connection.CreateCommand(); command.CommandText = sql;
        return await command.ExecuteScalarAsync(Token);
    }
    private Task<BackupResult> Backup() => new DataBackupService().CreateBackupAsync(Data, Path.Combine(_root, "backups"), Token);
    private CountingCopier Copier() => new(_staging);

    [Fact]
    public async Task Later_forget_and_cross_room_invalidation_survive_real_public_backup_restore_and_restart()
    {
        var backup = await Backup();
        await _db.LongTerm.DeleteAsync(Scope, _memory.Record.Id, Token);
        await Execute(Db, "UPDATE memory_scopes SET epoch=MAX(epoch,99),forget_before=MAX(forget_before,88)");
        var result = await new DataRestoreService(Copier()).RestoreWithCurrentPrivacyAsync(backup.BundlePath, Target, Db, Token);
        Assert.True(result.LaterPrivacyApplied); Assert.True(result.Verification.AllPassed);
        var restored = Path.Combine(Target, "memory.db");
        Assert.Equal(0L, Convert.ToInt64(await Scalar(restored, "SELECT COUNT(*) FROM memories WHERE summary LIKE '%合成红茶%'")));
        Assert.Equal(0L, Convert.ToInt64(await Scalar(restored, "SELECT COUNT(*) FROM narrative_entries WHERE narrative_prose LIKE '%合成红茶%'")));
        Assert.Equal(0L, Convert.ToInt64(await Scalar(restored, "SELECT COUNT(*) FROM narrative_overlays")));
        Assert.Equal(0L, Convert.ToInt64(await Scalar(restored, "SELECT COUNT(*) FROM narrative_cognitions")));
        Assert.Equal(99L, Convert.ToInt64(await Scalar(restored, "SELECT epoch FROM memory_scopes")));
        Assert.Equal(88L, Convert.ToInt64(await Scalar(restored, "SELECT forget_before FROM memory_scopes")));
        var reopened = new MemoryDatabase(restored, pooling: false); await reopened.InitializeAsync(Token);
        Assert.Empty(await reopened.LongTerm.ListAsync(Scope, Token));
        Assert.Equal(2L, Convert.ToInt64(await Scalar(restored, "SELECT COUNT(*) FROM narrative_invalidations")));
    }

    [Fact]
    public async Task Later_correction_cannot_restore_the_old_active_assertion_or_derived_prose()
    {
        var backup = await Backup();
        await _db.LongTerm.SaveManualAsync(Scope, "fact", "用户不喜欢合成红茶", "", .8, _memory.Record.Id, Token);
        await new DataRestoreService(Copier()).RestoreWithCurrentPrivacyAsync(backup.BundlePath, Target, Db, Token);
        var restored = Path.Combine(Target, "memory.db");
        Assert.Equal(0L, Convert.ToInt64(await Scalar(restored, "SELECT COUNT(*) FROM memories WHERE status='active' AND summary='用户喜欢合成红茶'")));
        Assert.Equal(0L, Convert.ToInt64(await Scalar(restored, "SELECT COUNT(*) FROM narrative_entries WHERE narrative_prose LIKE '%合成红茶%'")));
        Assert.True((await DataBackupService.VerifyBundleAsync(backup.BundlePath, Token)).Database is not null);
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Newer_known_usage_and_delivery_for_same_call_id_are_not_replaced_by_snapshot_state(bool snapshotAlreadyKnown)
    {
        await _db.TryBeginApiCallAsync("same-call", "model", "synthetic", new("synthetic-character", "room-a", "foreground_chat", 1, 1), Now, token: Token);
        if (snapshotAlreadyKnown) await _db.FinishApiCallAsync("same-call", "response_completed", null, new(11, 2, 13), Now.AddSeconds(1), Token);
        var backup = await Backup();
        if (!snapshotAlreadyKnown) await _db.FinishApiCallAsync("same-call", "response_completed", null, new(11, 2, 13), Now.AddSeconds(1), Token);
        await Execute(Db, "UPDATE api_model_calls SET outcome='delivered',delivered_message_id=321 WHERE id='same-call'");
        await new DataRestoreService(Copier()).RestoreWithCurrentPrivacyAsync(backup.BundlePath, Target, Db, Token);
        var restored = Path.Combine(Target, "memory.db");
        Assert.Equal("provider", await Scalar(restored, "SELECT usage_status FROM api_model_calls WHERE id='same-call'"));
        Assert.Equal(13L, Convert.ToInt64(await Scalar(restored, "SELECT total_tokens FROM api_model_calls WHERE id='same-call'")));
        Assert.Equal("delivered", await Scalar(restored, "SELECT outcome FROM api_model_calls WHERE id='same-call'"));
        Assert.Equal(321L, Convert.ToInt64(await Scalar(restored, "SELECT delivered_message_id FROM api_model_calls WHERE id='same-call'")));
        Assert.Equal(1L, Convert.ToInt64(await Scalar(restored, "SELECT COUNT(*) FROM api_model_calls")));
    }

    [Fact]
    public async Task Restore_without_later_privacy_explicitly_reports_the_snapshot_only_limit()
    {
        var backup = await Backup(); await _db.LongTerm.DeleteAsync(Scope, _memory.Record.Id, Token);
        var result = await new DataRestoreService(Copier()).RestoreAsync(backup.BundlePath, Target, Token);
        Assert.False(result.LaterPrivacyApplied); Assert.Contains("不能证明备份后遗忘", result.PrivacyBoundary);
        Assert.Equal(1L, Convert.ToInt64(await Scalar(Path.Combine(Target, "memory.db"), "SELECT COUNT(*) FROM memories WHERE status='active'")));
    }

    [Fact]
    public async Task Source_message_deletion_and_restart_do_not_revive_cross_room_story_or_pending_background_work()
    {
        await _db.SaveNarrativeLifePolicyAsync(Instance, new(0, true, 60, "restore-life-on"), Token);
        await _db.SaveApiCallPolicyAsync("model", 0, true, 3, Token);
        await Execute(Db, """
            INSERT INTO narrative_life_cursor(instance_id,conversation_id,source_commit_id,next_due_at,state)
              VALUES($i,'room-b','derived',$now,'pending');
            INSERT INTO narrative_intents VALUES('restore-intent',$i,'合成后续',0,'derived',$now,$later,0);
            INSERT INTO narrative_intent_execution(intent_id,conversation_id,source_message_id,request_key,next_check_at,source_kind)
              VALUES('restore-intent','room-b',NULL,'restore-intent',$now,'model_intent');
            """, ("$i", Instance), ("$now", Now.ToString("O")), ("$later", Now.AddDays(1).ToString("O")));
        var backup = await Backup();
        Assert.NotNull(await _db.DeleteMessageAsync("room-a", 1, Token));
        await new DataRestoreService(Copier()).RestoreWithCurrentPrivacyAsync(backup.BundlePath, Target, Db, Token);
        var restored = Path.Combine(Target, "memory.db");
        var reopened = new MemoryDatabase(restored, pooling: false); await reopened.InitializeAsync(Token);
        Assert.Equal(0L, Convert.ToInt64(await Scalar(restored, "SELECT COUNT(*) FROM narrative_entries WHERE narrative_prose LIKE '%合成红茶%'")));
        Assert.Equal(0L, Convert.ToInt64(await Scalar(restored, "SELECT COUNT(*) FROM narrative_cognitions")));
        Assert.Equal(0L, Convert.ToInt64(await Scalar(restored, "SELECT enabled FROM narrative_life_policy")));
        Assert.Equal(DBNull.Value, await Scalar(restored, "SELECT next_due_at FROM narrative_life_cursor"));
        Assert.Equal("cancelled", await Scalar(restored, "SELECT state FROM narrative_intent_execution"));
        Assert.False((await reopened.GetApiCallPolicyAsync("model", Token)).AllowBackgroundCalls);
    }

    [Fact]
    public async Task Unsupported_newer_privacy_schema_is_rejected_before_any_copy_or_final_target_write()
    {
        var backup = await Backup(); await Execute(Db, "UPDATE schema_info SET version=999");
        var copier = Copier();
        var error = await Record.ExceptionAsync(() => new DataRestoreService(copier).RestoreWithCurrentPrivacyAsync(backup.BundlePath, Target, Db, Token));
        Assert.True(error is RestoreTargetRejectedException or SchemaVersionTooNewException);
        Assert.Equal(0, copier.Copies); Assert.False(Directory.Exists(Target));
        Assert.Equal(999L, Convert.ToInt64(await Scalar(Db, "SELECT MAX(version) FROM schema_info")));
    }

    [Fact]
    public async Task Tampered_snapshot_fails_hash_validation_before_copy_and_never_modifies_current_privacy()
    {
        var backup = await Backup();
        var file = Assert.Single(backup.Manifest.Files, x => x.TargetRelativePath == "preferences.json");
        await File.AppendAllTextAsync(Path.Combine(backup.BundlePath, file.RelativePath.Replace('/', Path.DirectorySeparatorChar)), "tamper", Token);
        var copier = Copier();
        await Assert.ThrowsAsync<BackupIntegrityException>(() => new DataRestoreService(copier).RestoreWithCurrentPrivacyAsync(backup.BundlePath, Target, Db, Token));
        Assert.Equal(0, copier.Copies); Assert.False(Directory.Exists(Target));
        Assert.Equal(1L, Convert.ToInt64(await Scalar(Db, "SELECT COUNT(*) FROM memories WHERE status='active'")));
    }

    [Fact]
    public async Task Later_identity_tombstones_cannot_be_reused_by_new_messages_or_memories_after_restore()
    {
        var backup = await Backup();
        var laterMessage = await _db.AddMessageAsync("room-b", ChatRole.Assistant, "later synthetic delivery", null, Token);
        var laterMemory = await _db.AddMemoryAsync(Scope.CharacterId, "fact", "合成后来已遗忘事实", "", .7, null, Token);
        await _db.DeleteMemoryAsync(laterMemory, Scope.CharacterId, Token);
        await Execute(Db, $"INSERT INTO narrative_invalid_message_sources VALUES({laterMessage},'later-commit','source_removed')");
        await new DataRestoreService().RestoreWithCurrentPrivacyAsync(backup.BundlePath, Target, Db, Token);
        var restored = new MemoryDatabase(Path.Combine(Target, "memory.db"), pooling: false);
        var freshMessage = await restored.AddMessageAsync("room-b", ChatRole.Assistant, "new independent message", null, Token);
        var freshMemory = await restored.AddMemoryAsync(Scope.CharacterId, "fact", "新的合成事实", "", .7, null, Token);
        Assert.True(freshMessage > laterMessage); Assert.True(freshMemory > laterMemory);
        var history = await restored.EligibleNarrativeHistoryAsync(await restored.GetRecentMessagesAsync("room-b", 40, Token), Token);
        Assert.Contains(history, x => x.Id == freshMessage);
    }

    private sealed class CountingCopier(List<string> staging) : IBackupFileCopier
    {
        private readonly DiskBackupFileCopier _inner = new();
        public int Copies { get; private set; }
        public Task CopyAsync(string source, string target, CancellationToken token)
        { Copies++; if (Path.GetFileName(target) == "memory.db") staging.Add(target); return _inner.CopyAsync(source, target, token); }
        public Task<(string Sha256, long LengthBytes)> HashFileAsync(string path, CancellationToken token) => _inner.HashFileAsync(path, token);
    }
}
