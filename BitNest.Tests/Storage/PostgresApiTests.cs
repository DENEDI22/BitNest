using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BitNest.DTOs;
using BitNest.Models;
using BitNest.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace BitNest.Tests.Storage;

/// <summary>
/// The API on PostgreSQL with the real migrations: catches queries EF in-memory accepts but Npgsql cannot
/// translate, and exercises the row lock that only exists on a relational database.
/// </summary>
public class PostgresApiTests
{
    [PostgresFact]
    public async Task Parallel_uploads_cannot_jointly_exceed_the_quota()
    {
        await using var host = await ApiTestHost.StartAsync(new() { ["Storage:DefaultUserQuotaBytes"] = "10" }, postgres: true);
        var user = await host.SignupAsync("racer");

        // Each upload passes the early check alone; only the locked re-check can stop the second.
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => host.UploadAsync(user, new byte[6])));

        Assert.Single(results, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Equal(3, results.Count(r => r.StatusCode == HttpStatusCode.RequestEntityTooLarge));
        Assert.Equal(6, await host.WithDbAsync(db => db.Files.Where(x => x.OwnerUserId == user.Id && !x.IsDeleted).SumAsync(x => x.Size)));
    }

    [PostgresFact]
    public async Task Auth_storage_and_admin_flow_works_on_postgres()
    {
        await using var host = await ApiTestHost.StartAsync(postgres: true);
        var admin = await host.SignupAsync("boss", isAdmin: true);
        var owner = await host.SignupAsync("owner");
        var grantee = await host.SignupAsync("grantee");

        var fileId = await host.UploadFileAsync(owner, "report.txt", "postgres bytes");
        await host.UploadFileAsync(owner, "second.txt", "12345");
        await host.WithDbAsync(async db =>
        {
            db.FileGrants.Add(new FileGrant { FileId = fileId, GrantedUserId = grantee.Id, GrantedByUserId = owner.Id });
            return await db.SaveChangesAsync();
        });

        using var granteeClient = host.ClientFor(grantee);
        var listed = await granteeClient.GetFromJsonAsync<List<FileMetadataDTO>>("/Storage/1");
        Assert.Equal([(fileId, false)], listed!.Select(f => (f.Id, f.IsOwner)));
        Assert.Equal("postgres bytes", await granteeClient.GetStringAsync($"/Storage/download/{fileId}"));
        Assert.Equal(HttpStatusCode.Forbidden, (await granteeClient.DeleteAsync($"/Storage/{fileId}")).StatusCode);

        using var adminClient = host.ClientFor(admin);
        var users = (await adminClient.GetFromJsonAsync<JsonElement>("/admin/users")).EnumerateArray()
            .ToDictionary(u => u.GetProperty("username").GetString()!, u => u.GetProperty("usedBytes").GetInt64());
        Assert.Equal(new Dictionary<string, long> { ["boss"] = 0, ["owner"] = 19, ["grantee"] = 0 }, users);

        using var ownerClient = host.ClientFor(owner);
        Assert.Equal(HttpStatusCode.NoContent, (await ownerClient.DeleteAsync($"/Storage/{fileId}")).StatusCode);
        Assert.Equal(5, (await ownerClient.GetFromJsonAsync<JsonElement>("/auth/me")).GetProperty("usedBytes").GetInt64());

        var refreshed = await host.Client.PostAsJsonAsync("/auth/refresh", new { refreshToken = owner.RefreshToken });
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await adminClient.PostAsync($"/admin/users/{owner.Id}/disable", null)).StatusCode);
        var afterDisable = await host.Client.PostAsJsonAsync("/auth/refresh",
            new { refreshToken = (await ApiTestHost.ReadTokensAsync(refreshed)).RefreshToken });
        Assert.Equal(HttpStatusCode.Unauthorized, afterDisable.StatusCode);
    }
}
