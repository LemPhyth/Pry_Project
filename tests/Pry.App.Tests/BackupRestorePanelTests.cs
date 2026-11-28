using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using Avalonia.Controls;
using Pry.App;
using Pry.Client;
using Pry.Contracts;
using Xunit;

namespace Pry.App.Tests;

public sealed class BackupRestorePanelTests
{
    [Fact]
    public async Task Panel_lists_creates_verifies_restores_and_recovers_from_transient_errors()
    {
        using var handler = new StubHandler();
        var client = new PryBackendClient(new HttpClient(handler) { BaseAddress = new Uri("http://test.invalid/") });
        var panel = new BackupRestoreSettingsPanel(client);

        await panel.RefreshAsync();
        Assert.Equal(1, panel.DisplayedBundleCount);
        Assert.Contains("已发现 1 个完整备份包", panel.BackupStatusMessage);

        await panel.CreateBackupAsync();
        Assert.Equal(2, panel.DisplayedBundleCount);
        Assert.Contains("备份完成", panel.BackupStatusMessage);

        await panel.VerifyBundleAsync(@"C:\backups\pry-backup-b-2");
        Assert.Contains("核对通过", panel.BackupStatusMessage);

        await panel.RestoreBackupAsync();
        Assert.Contains("恢复完成", panel.RestoreStatusMessage);
        Assert.Equal(2, Field<StackPanel>(panel, "_checksHost").Children.Count);

        // Transient failure must not permanently lock controls.
        handler.FailNext = true;
        await panel.CreateBackupAsync();
        Assert.Contains("创建备份失败", panel.BackupStatusMessage);
        Assert.True(Field<Button>(panel, "_createBackupButton").IsEnabled);
        Assert.True(Field<Button>(panel, "_restoreButton").IsEnabled);
    }

    private static T Field<T>(object target, string name) =>
        (T)target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(target)!;

    private sealed class StubHandler : HttpMessageHandler
    {
        public bool FailNext;
        private readonly List<BackupBundleSummary> _bundles =
        [
            new("b-1", @"C:\backups\pry-backup-b-1", "2026-11-28T00:00:00Z", 14, 3, 4096, ["logs"])
        ];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (FailNext)
            {
                FailNext = false;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            }
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v1/backup")
                return Task.FromResult(Json(HttpStatusCode.OK, new BackupOverviewResponse(@"C:\data", @"C:\backups", _bundles.ToArray())));
            if (path == "/api/v1/backup/create")
            {
                var created = new BackupBundleSummary("b-2", @"C:\backups\pry-backup-b-2", "2026-11-28T01:00:00Z", 14, 4, 8192, ["logs"]);
                _bundles.Insert(0, created);
                return Task.FromResult(Json(HttpStatusCode.Created, created));
            }
            if (path == "/api/v1/backup/verify")
                return Task.FromResult(Json(HttpStatusCode.OK, new VerifyBackupResponse(true, _bundles[0], "备份包核对通过。")));
            if (path == "/api/v1/backup/restore")
                return Task.FromResult(Json(HttpStatusCode.OK, new RestoreBackupResponse(@"C:\backups\restored-b-2", true, true, "已合并较新隐私账。",
                    [
                        new RestoreCheckItemResponse("完整性", "ok", "ok", true),
                        new RestoreCheckItemResponse("外键检查", "0", "0", true)
                    ])));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static HttpResponseMessage Json<T>(HttpStatusCode status, T value) =>
            new(status) { Content = JsonContent.Create(value) };
    }
}
