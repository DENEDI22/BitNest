using System.Net;
using System.Text;
using System.Text.Json;
using BitNest.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using static BitNest.Tests.Storage.FilesApi;

namespace BitNest.Tests.Storage;

/// <summary>
/// GET /api/files request validation, the type catalog and compatibility of the old listing. These need no
/// database features; search, ordering and paging run on PostgreSQL in <see cref="FilesApiPostgresTests"/>.
/// </summary>
public class FilesApiTests
{
    private static string Cursor(object json) => Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(json))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static TheoryData<string, string, string> InvalidRequests() => new()
    {
        // Repeated single-valued parameters, checked first.
        { "q=a&q=b", "invalid_parameter", "q" },
        { "limit=5&limit=6", "invalid_parameter", "limit" },
        { "scope=all&scope=all", "invalid_parameter", "scope" },
        { "cursor=a&cursor=b", "invalid_parameter", "cursor" },
        { "q=a&q=b&scope=bad", "invalid_parameter", "q" },
        // Scope and collection.
        { "scope=ALL", "invalid_parameter", "scope" },
        { "scope=everything", "invalid_parameter", "scope" },
        { "scope=collection", "invalid_parameter", "collectionId" },
        { "scope=collection&collectionId=0", "invalid_parameter", "collectionId" },
        { "scope=collection&collectionId=-3", "invalid_parameter", "collectionId" },
        { "scope=collection&collectionId=x", "invalid_parameter", "collectionId" },
        { "scope=all&collectionId=5", "invalid_parameter", "collectionId" },
        { "collectionId=5", "invalid_parameter", "collectionId" },
        // Search text.
        { "q=" + new string('a', 201), "invalid_parameter", "q" },
        { "q=a b c d e f g h i j k", "invalid_parameter", "q" },
        { "q=a%09b", "invalid_parameter", "q" },
        { "q=a%0Ab", "invalid_parameter", "q" },
        { "q=a%00b", "invalid_parameter", "q" },
        { "type=foo&q=%09", "invalid_parameter", "q" },
        // Type and extension.
        { "type=foo", "invalid_parameter", "type" },
        { "type=IMAGE", "invalid_parameter", "type" },
        { "type=image,foo", "invalid_parameter", "type" },
        { "ext=a-b", "invalid_parameter", "ext" },
        { "ext=..pdf", "invalid_parameter", "ext" },
        { "ext=" + new string('a', 17), "invalid_parameter", "ext" },
        { "ext=" + string.Join(',', Enumerable.Range(0, 21).Select(i => $"e{i}")), "invalid_parameter", "ext" },
        { "type=foo&ext=a-b", "invalid_parameter", "type" },
        // Dates: UTC with Z only, from before to.
        { "uploadedFrom=2026-12-01", "invalid_parameter", "uploadedFrom" },
        { "uploadedFrom=2026-12-01T00:00:00%2B01:00", "invalid_parameter", "uploadedFrom" },
        { "uploadedFrom=2026-12-01T00:00:00", "invalid_parameter", "uploadedFrom" },
        { "uploadedFrom=2026-12-01T00:00:00.12345678Z", "invalid_parameter", "uploadedFrom" },
        { "uploadedFrom=2026-13-01T00:00:00Z", "invalid_parameter", "uploadedFrom" },
        { "uploadedTo=2026-12-01", "invalid_parameter", "uploadedTo" },
        { "uploadedFrom=2026-12-01T00:00:00Z&uploadedTo=2026-12-01T00:00:00Z", "invalid_parameter", "uploadedTo" },
        { "uploadedFrom=2026-12-02T00:00:00Z&uploadedTo=2026-12-01T00:00:00Z", "invalid_parameter", "uploadedTo" },
        { "ext=a-b&uploadedFrom=x", "invalid_parameter", "ext" },
        // Sort, order, limit.
        { "sort=date", "invalid_parameter", "sort" },
        { "sort=Name", "invalid_parameter", "sort" },
        { "order=up", "invalid_parameter", "order" },
        { "limit=0&sort=bad", "invalid_parameter", "sort" },
        { "limit=0", "invalid_parameter", "limit" },
        { "limit=101", "invalid_parameter", "limit" },
        { "limit=abc", "invalid_parameter", "limit" },
        { "limit=-1", "invalid_parameter", "limit" },
        { "limit=1.5", "invalid_parameter", "limit" },
        { "scope=bad&limit=0", "invalid_parameter", "scope" },
        // Cursor.
        { "cursor=%25%25%25", "invalid_cursor", "cursor" },
        { "cursor=" + new string('A', 1025), "invalid_cursor", "cursor" },
        { "cursor=bm90IGpzb24", "invalid_cursor", "cursor" },
        { "limit=0&cursor=%25", "invalid_parameter", "limit" }
    };

    [Theory]
    [MemberData(nameof(InvalidRequests))]
    public async Task Invalid_requests_answer_400_with_the_first_failing_field(string query, string code, string field)
    {
        await using var host = await ApiTestHost.StartAsync();
        var user = await host.SignupAsync("validator");
        using var client = host.ClientFor(user);

        var (status, body, raw) = await GetAsync(client, "/api/files?" + query);

        Assert.True(status == HttpStatusCode.BadRequest, raw);
        Assert.Equal(["code", "field", "message"], body.EnumerateObject().Select(p => p.Name));
        Assert.Equal((code, field), (body.GetProperty("code").GetString(), body.GetProperty("field").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("message").GetString()));
    }

    [Fact]
    public async Task Structurally_wrong_cursors_are_invalid()
    {
        await using var host = await ApiTestHost.StartAsync();
        var user = await host.SignupAsync("cursors");
        using var client = host.ClientFor(user);
        var fingerprint = new string('0', 16);

        foreach (var json in new object[]
                 {
                     new { },
                     new[] { 1, 2 },
                     new { v = 2, s = "name", o = "asc", f = fingerprint, k = new object[] { "a", 1 } },
                     new { v = 1, s = "date", o = "asc", f = fingerprint, k = new object[] { "a", 1 } },
                     new { v = 1, s = "name", o = "up", f = fingerprint, k = new object[] { "a", 1 } },
                     new { v = 1, s = "name", o = "asc", f = fingerprint, k = new object[] { 1, 1 } },
                     new { v = 1, s = "name", o = "asc", f = fingerprint, k = new object[] { "a" } },
                     new { v = 1, s = "name", o = "asc", f = fingerprint, k = new object[] { "a", 1.5 } },
                     new { v = 1, s = "size", o = "asc", f = fingerprint, k = new object[] { "1", 1 } },
                     new { v = 1, s = "uploaded", o = "asc", f = fingerprint, k = new object?[] { true, 5, 1 } },
                     new { v = 1, s = "uploaded", o = "asc", f = fingerprint, k = new object?[] { false, null, 1 } },
                     new { v = 1, s = "uploaded", o = "asc", f = fingerprint, k = new object?[] { false, long.MaxValue, 1 } },
                     new { v = 1, s = "type", o = "asc", f = fingerprint, k = new object?[] { 0, "png", null, 1 } },
                     new { v = 1, s = "name", o = "asc", f = 7, k = new object[] { "a", 1 } }
                 })
        {
            var (status, body, raw) = await GetAsync(client, "/api/files?cursor=" + Cursor(json));
            Assert.True(status == HttpStatusCode.BadRequest, raw);
            Assert.Equal("invalid_cursor", body.GetProperty("code").GetString());
        }

        // Well formed but made for another listing.
        var (mismatch, mismatchBody, _) = await GetAsync(client, "/api/files?cursor=" +
            Cursor(new { v = 1, s = "uploaded", o = "desc", f = fingerprint, k = new object?[] { true, null, 1 } }));
        Assert.Equal(HttpStatusCode.BadRequest, mismatch);
        Assert.Equal("cursor_mismatch", mismatchBody.GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("q=&scope=&limit=&type=&ext=&sort=&order=&cursor=&uploadedFrom=&uploadedTo=&collectionId=")]
    [InlineData("q=%20%20")]
    [InlineData("SCOPE=all&Limit=1")]
    [InlineData("scope=unsorted&sort=size&order=asc&limit=100")]
    [InlineData("type=image,,video&type=audio&type=image&ext=.PDF,pdf&ext=Png")]
    [InlineData("ext=" + "e0,e1,e2,e3,e4,e5,e6,e7,e8,e9,e10,e11,e12,e13,e14,e15,e16,e17,e18,e19,e0")]
    [InlineData("uploadedFrom=2026-12-01T00:00:00.1234567Z&uploadedTo=2026-12-01T00:00:01Z")]
    [InlineData("uploadedFrom=2026-12-25T23:00:00.000Z")]
    [InlineData("unknown=1&page=7")]
    public async Task Valid_requests_answer_200(string query)
    {
        await using var host = await ApiTestHost.StartAsync();
        var user = await host.SignupAsync("valid");
        using var client = host.ClientFor(user);

        var page = await OkAsync(client, "/api/files?" + query);

        Assert.Equal(["items", "nextCursor", "hasMore"], page.EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public async Task Both_routes_require_authentication()
    {
        await using var host = await ApiTestHost.StartAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Client.GetAsync("/api/files")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Client.GetAsync("/api/files?scope=all&q=x")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Client.GetAsync("/api/files/types")).StatusCode);
    }

    [Fact]
    public async Task Type_catalog_is_exactly_the_contract_list()
    {
        await using var host = await ApiTestHost.StartAsync();
        var user = await host.SignupAsync("types");
        using var client = host.ClientFor(user);

        var (status, _, raw) = await GetAsync(client, "/api/files/types");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("""
            {"categories":[
            {"type":"image","extensions":["png","jpg","jpeg","gif","webp","avif","bmp","svg","tif","tiff","heic","heif","ico"]},
            {"type":"video","extensions":["mp4","m4v","mov","mkv","webm","avi","wmv","mpg","mpeg"]},
            {"type":"audio","extensions":["mp3","wav","flac","ogg","oga","opus","m4a","aac","wma"]},
            {"type":"document","extensions":["pdf","doc","docx","odt","rtf","txt","md"]},
            {"type":"spreadsheet","extensions":["xls","xlsx","ods","csv","tsv"]},
            {"type":"presentation","extensions":["ppt","pptx","odp","key"]},
            {"type":"archive","extensions":["zip","7z","rar","tar","gz","tgz","bz2","xz","zst"]},
            {"type":"other","extensions":[]}]}
            """.Replace("\n", "").Replace("\r", ""), raw);
    }

    [Fact]
    public async Task Missing_and_foreign_collections_answer_the_same_404()
    {
        await using var host = await ApiTestHost.StartAsync();
        var owner = await host.SignupAsync("owner");
        var other = await host.SignupAsync("other");
        var collection = await host.CreateCollectionAsync(owner, "private");
        var addOnly = await host.CreateCollectionAsync(owner, "add-only");
        await host.SetMemberAsync(owner, addOnly, other, view: false, add: true, remove: true);
        using var client = host.ClientFor(other);

        var missing = await GetAsync(client, "/api/files?scope=collection&collectionId=999999");
        var foreign = await GetAsync(client, $"/api/files?scope=collection&collectionId={collection}");
        var noView = await GetAsync(client, $"/api/files?scope=collection&collectionId={addOnly}");

        Assert.Equal(HttpStatusCode.NotFound, missing.Status);
        Assert.Equal("""{"code":"not_found","message":"The collection does not exist."}""", missing.Raw);
        Assert.Equal((missing.Status, missing.Raw), (foreign.Status, foreign.Raw));
        Assert.Equal((missing.Status, missing.Raw), (noView.Status, noView.Raw));
    }

    [Fact]
    public async Task Uploads_record_their_time_and_the_list_shows_it_in_utc()
    {
        await using var host = await ApiTestHost.StartAsync();
        var user = await host.SignupAsync("uploader");
        var before = DateTime.UtcNow;
        var id = await host.UploadFileAsync(user, "Bericht Q4.PDF");
        var after = DateTime.UtcNow;
        using var client = host.ClientFor(user);

        var stored = await host.WithDbAsync(db => db.Files.Where(f => f.Id == id).Select(f => f.UploadedAt).SingleAsync());
        Assert.InRange(stored!.Value, before.AddSeconds(-5), after.AddSeconds(5));

        var item = (await OkAsync(client, "/api/files")).GetProperty("items").EnumerateArray().Single();
        Assert.Equal(["id", "fileName", "extension", "type", "size", "uploadedAt", "isOwner", "canDelete", "collections"],
            item.EnumerateObject().Select(p => p.Name));
        Assert.Equal(("Bericht Q4.PDF", "pdf", "document"), (item.GetProperty("fileName").GetString(),
            item.GetProperty("extension").GetString(), item.GetProperty("type").GetString()));
        var shown = item.GetProperty("uploadedAt").GetString()!;
        Assert.EndsWith("Z", shown);
        Assert.Equal(stored.Value, DateTime.Parse(shown, null, System.Globalization.DateTimeStyles.RoundtripKind));
    }

    [Fact]
    public async Task Old_listing_keeps_its_exact_json_shape()
    {
        await using var host = await ApiTestHost.StartAsync();
        var user = await host.SignupAsync("legacy");
        var id = await host.UploadFileAsync(user, "kept.txt");
        await host.CreateCollectionAsync(user, "box", id);
        using var client = host.ClientFor(user);

        var (status, body, _) = await GetAsync(client, "/Storage/1");

        Assert.Equal(HttpStatusCode.OK, status);
        var file = body.EnumerateArray().Single();
        Assert.Equal(["Id", "FileName", "Size", "IsOwner", "CanDelete", "Collections"], file.EnumerateObject().Select(p => p.Name));
        Assert.Equal(["Id", "Name", "CanOpen", "CanUnlink"],
            file.GetProperty("Collections").EnumerateArray().Single().EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public void Upload_time_is_not_given_to_files_the_old_listing_shows() =>
        // The model gained UploadedAt; the old DTO must not, or the old route's JSON would change.
        Assert.DoesNotContain(typeof(BitNest.DTOs.FileMetadataDTO).GetProperties(), p => p.Name == "UploadedAt");

    [Fact]
    public void Cursor_round_trips_and_rejects_padding_free_garbage()
    {
        var cursor = new BitNest.Services.FileListCursor
        {
            Sort = BitNest.Services.FileListSort.Type, Descending = true, Fingerprint = "0123456789abcdef", Id = 17,
            Rank = 7, ExtNorm = "", LowerName = "scan"
        };
        var text = cursor.Encode();
        Assert.DoesNotContain('=', text);
        Assert.Equal("""{"v":1,"s":"type","o":"desc","f":"0123456789abcdef","k":[7,"","scan",17]}""",
            Encoding.UTF8.GetString(Convert.FromBase64String(text.Replace('-', '+').Replace('_', '/').PadRight((text.Length + 3) / 4 * 4, '='))));
        var decoded = BitNest.Services.FileListCursor.Decode(text, out var error);
        Assert.Null(error);
        Assert.Equal((17, 7, "", "scan", true), (decoded!.Id, decoded.Rank, decoded.ExtNorm, decoded.LowerName, decoded.Descending));
    }
}
