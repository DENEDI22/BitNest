using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using BitNest.DTOs;
using BitNest.Models;
using BitNest.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace BitNest.Tests.Storage;

public class AccessControlTests
{
    private static Task GrantAsync(ApiTestHost host, TestUser owner, int fileId, TestUser grantee) =>
        host.WithDbAsync(async db =>
        {
            db.FileGrants.Add(new FileGrant { FileId = fileId, GrantedUserId = grantee.Id, GrantedByUserId = owner.Id });
            return await db.SaveChangesAsync();
        });

    private static async Task<List<FileMetadataDTO>> ListAsync(ApiTestHost host, TestUser user, int page = 1)
    {
        using var client = host.ClientFor(user);
        var response = await client.GetAsync($"/Storage/{page}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<List<FileMetadataDTO>>())!;
    }

    private static IEnumerable<string> RevocationsSent(ApiTestHost host) =>
        host.Sharing.Requests.Where(r => r.StartsWith("DELETE internal/files/"));

    [Fact]
    public async Task Storage_requires_authentication()
    {
        await using var host = await ApiTestHost.StartAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Client.GetAsync("/Storage/1")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Client.GetAsync("/Storage/download/1")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Client.DeleteAsync("/Storage/1")).StatusCode);
    }

    [Fact]
    public async Task File_list_includes_owned_and_granted_files_only_and_marks_ownership()
    {
        await using var host = await ApiTestHost.StartAsync();
        var owner = await host.SignupAsync("owner-user");
        var grantee = await host.SignupAsync("granted-user");
        var stranger = await host.SignupAsync("unauthorized-user");
        var shared = await host.UploadFileAsync(owner, "shared.txt", "shared!");
        var granteeOwn = await host.UploadFileAsync(grantee, "mine.txt");
        await GrantAsync(host, owner, shared, grantee);

        Assert.Empty(await ListAsync(host, stranger));

        var ownerFiles = await ListAsync(host, owner);
        var ownerFile = Assert.Single(ownerFiles);
        Assert.Equal((shared, "shared.txt", 7L, true), (ownerFile.Id, ownerFile.FileName, ownerFile.Size, ownerFile.IsOwner));

        var granteeFiles = await ListAsync(host, grantee);
        Assert.Equal([(shared, false), (granteeOwn, true)], granteeFiles.Select(f => (f.Id, f.IsOwner)));
    }

    [Fact]
    public async Task Owner_and_grantee_download_the_exact_bytes_others_get_404()
    {
        await using var host = await ApiTestHost.StartAsync();
        var owner = await host.SignupAsync("owner-user");
        var grantee = await host.SignupAsync("granted-user");
        var stranger = await host.SignupAsync("unauthorized-user");
        var fileId = await host.UploadFileAsync(owner, "report.txt", "exact content");
        await GrantAsync(host, owner, fileId, grantee);

        foreach (var user in new[] { owner, grantee })
        {
            using var client = host.ClientFor(user);
            var response = await client.GetAsync($"/Storage/download/{fileId}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("exact content", await response.Content.ReadAsStringAsync());
            Assert.Equal("report.txt", response.Content.Headers.ContentDisposition?.FileName);
        }

        using var strangerClient = host.ClientFor(stranger);
        Assert.Equal(HttpStatusCode.NotFound, (await strangerClient.GetAsync($"/Storage/download/{fileId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await strangerClient.GetAsync("/Storage/download/9999")).StatusCode);
    }

    [Fact]
    public async Task Browser_downloads_can_authenticate_with_a_token_query_parameter()
    {
        await using var host = await ApiTestHost.StartAsync();
        var owner = await host.SignupAsync("owner-user");
        var fileId = await host.UploadFileAsync(owner, "report.txt", "via query");

        var response = await host.Client.GetAsync($"/Storage/download/{fileId}?token={Uri.EscapeDataString(owner.AccessToken)}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("via query", await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Client.GetAsync($"/Storage/download/{fileId}?token=forged")).StatusCode);
    }

    [Fact]
    public async Task Owner_delete_revokes_public_copies_then_hides_the_file()
    {
        await using var host = await ApiTestHost.StartAsync();
        var owner = await host.SignupAsync("owner-user");
        var fileId = await host.UploadFileAsync(owner, "doomed.txt");
        using var client = host.ClientFor(owner);

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/Storage/{fileId}")).StatusCode);

        Assert.Equal([$"DELETE internal/files/{fileId}"], RevocationsSent(host));
        Assert.Empty(await ListAsync(host, owner));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/Storage/download/{fileId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"/Storage/{fileId}")).StatusCode);
        Assert.True(await host.WithDbAsync(db => db.Files.Where(x => x.Id == fileId).Select(x => x.IsDeleted).SingleAsync()));
    }

    [Fact]
    public async Task Grantee_cannot_delete_the_owners_file()
    {
        await using var host = await ApiTestHost.StartAsync();
        var owner = await host.SignupAsync("owner-user");
        var grantee = await host.SignupAsync("granted-user");
        var fileId = await host.UploadFileAsync(owner, "keep.txt");
        await GrantAsync(host, owner, fileId, grantee);
        using var client = host.ClientFor(grantee);

        var response = await client.DeleteAsync($"/Storage/{fileId}");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("not_owner", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.Empty(RevocationsSent(host));
        Assert.Single(await ListAsync(host, owner));
    }

    [Fact]
    public async Task Unauthorized_delete_looks_like_a_missing_file()
    {
        await using var host = await ApiTestHost.StartAsync();
        var owner = await host.SignupAsync("owner-user");
        var stranger = await host.SignupAsync("unauthorized-user");
        var fileId = await host.UploadFileAsync(owner, "test-file.txt");
        using var client = host.ClientFor(stranger);

        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"/Storage/{fileId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync("/Storage/9999")).StatusCode);
        Assert.Empty(RevocationsSent(host));
        Assert.Single(await ListAsync(host, owner));
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task Delete_fails_closed_with_503_when_sharing_does_not_confirm_revocation(HttpStatusCode sharingStatus)
    {
        await using var host = await ApiTestHost.StartAsync();
        var owner = await host.SignupAsync("owner-user");
        var fileId = await host.UploadFileAsync(owner, "still-here.txt");
        host.Sharing.RevokeStatus = sharingStatus;
        using var client = host.ClientFor(owner);

        var response = await client.DeleteAsync($"/Storage/{fileId}");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("retry", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString());
        Assert.Single(await ListAsync(host, owner));

        host.Sharing.RevokeStatus = HttpStatusCode.NoContent;
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/Storage/{fileId}")).StatusCode);
    }

    [Fact]
    public async Task File_list_is_paged_by_50_in_upload_order()
    {
        await using var host = await ApiTestHost.StartAsync();
        var owner = await host.SignupAsync("owner-user");
        var other = await host.SignupAsync("other-user");
        await host.UploadFileAsync(other, "not-mine.txt");
        for (var i = 0; i < 51; i++)
            Assert.Equal(HttpStatusCode.OK, (await host.UploadAsync(owner, [(byte)i], $"file-{i:D2}.bin")).StatusCode);

        var first = await ListAsync(host, owner, 1);
        var second = await ListAsync(host, owner, 2);

        Assert.Equal(Enumerable.Range(0, 50).Select(i => $"file-{i:D2}.bin"), first.Select(f => f.FileName));
        Assert.Equal(["file-50.bin"], second.Select(f => f.FileName));
        Assert.Empty(await ListAsync(host, owner, 3));
        using var client = host.ClientFor(owner);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/Storage/0")).StatusCode);
    }

    [Fact]
    public async Task Upload_without_a_file_is_rejected()
    {
        await using var host = await ApiTestHost.StartAsync();
        var owner = await host.SignupAsync("owner-user");
        using var client = host.ClientFor(owner);
        using var content = new MultipartFormDataContent { { new StringContent("not a file"), "other" } };

        var response = await client.PostAsync("/Storage", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("missing_file", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.False(await host.WithDbAsync(db => db.Files.AnyAsync()));
    }

    [Fact]
    public async Task Uploaded_file_keeps_its_name_extension_owner_and_hash()
    {
        await using var host = await ApiTestHost.StartAsync();
        var owner = await host.SignupAsync("owner-user");

        var fileId = await host.UploadFileAsync(owner, "Quarterly Report.PDF", "pdf bytes");

        var file = await host.WithDbAsync(db => db.Files.SingleAsync(x => x.Id == fileId));
        Assert.Equal(".PDF", file.Extention);
        Assert.Equal(owner.Id, file.OwnerUserId);
        Assert.Equal(Blake3.Hasher.Hash(Encoding.UTF8.GetBytes("pdf bytes")).ToString(), file.ContentHash);
    }
}
