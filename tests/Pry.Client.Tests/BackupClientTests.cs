using System.Net;
using System.Net.Http.Json;
using Pry.Client;
using Pry.Contracts;
using Xunit;

namespace Pry.Client.Tests;

public sealed class BackupClientTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Backup_client_methods_call_expected_routes_and_deserialize_responses()
    {
        var seen = new List<string>();
        using var handler = new StubHandler(request =>
        {
            seen.Add($"{request.Method} {request.RequestUri!.PathAndQuery}");
            return request.RequestUri!.AbsolutePath switch
            {
                "/api/v1/backup" => JsonResponse(HttpStatusCode.OK, new BackupOverviewResponse(
                    @"C:\data", @"C:\backups",
                    [new BackupBundleSummary("b-1", @"C:\backups\pry-backup-b-1", "2026-11-28T00:00:00Z", 14, 3, 4096, [])])),
                "/api/v1/backup/create" => JsonResponse(HttpStatusCode.Created,
                    new BackupBundleSummary("b-2", @"C:\backups\pry-backup-b-2", "2026-11-28T01:00:00Z", 14, 4, 8192, [])),
                "/api/v1/backup/verify" => JsonResponse(HttpStatusCode.OK,
                    new VerifyBackupResponse(true,
                        new BackupBundleSummary("b-2", @"C:\backups\pry-backup-b-2", "2026-11-28T01:00:00Z", 14, 4, 8192, []),
                        "ok")),
                "/api/v1/backup/restore" => JsonResponse(HttpStatusCode.OK,
                    new RestoreBackupResponse(@"C:\restored", true, true, "merged",
                        [new RestoreCheckItemResponse("数据库", "ok", "ok", true)])),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        });
        var client = new PryBackendClient(new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1:5078/") });

        var overview = await client.GetBackupOverviewAsync(@"C:\backups", Token);
        Assert.Single(overview.Bundles);

        var created = await client.CreateBackupAsync(new CreateBackupRequest(@"C:\backups"), Token);
        Assert.Equal("b-2", created.BundleId);

        var verified = await client.VerifyBackupAsync(new VerifyBackupRequest(created.BundlePath), Token);
        Assert.True(verified.Valid);

        var restored = await client.RestoreBackupAsync(new RestoreBackupRequest(created.BundlePath, @"C:\restored", true), Token);
        Assert.True(restored.AllPassed);

        Assert.Equal([
            "GET /api/v1/backup?directory=C%3A%5Cbackups",
            "POST /api/v1/backup/create",
            "POST /api/v1/backup/verify",
            "POST /api/v1/backup/restore"
        ], seen);
    }

    [Theory]
    [InlineData("restore_target_rejected", "备份或恢复目标位置不可用")]
    [InlineData("backup_integrity_failed", "备份完整性核对未通过")]
    [InlineData("schema_version_too_new", "备份来自更新版本的 Pry")]
    [InlineData("memory_schema_rejected", "备份数据库组件版本不受支持")]
    public void Error_presenter_maps_backup_guard_errors_to_StorageGuarded_without_retry(string code, string expectedHeadline)
    {
        var presented = PryErrorPresenter.Describe(
            new PryBackendException(HttpStatusCode.Conflict, code, "detail message", "trace-1", retryable: false));
        Assert.Equal(PryErrorKind.StorageGuarded, presented.Kind);
        Assert.Equal(expectedHeadline, presented.Headline);
        Assert.False(presented.CanRetry);
    }

    private static HttpResponseMessage JsonResponse<T>(HttpStatusCode status, T body) =>
        new(status) { Content = JsonContent.Create(body) };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
