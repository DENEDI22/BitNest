using System.Net;
using System.Text.Json;
using BitNest.Models;
using BitNest.Tests.Infrastructure;

namespace BitNest.Tests.Storage;

/// <summary>Calls and fixtures for GET /api/files tests.</summary>
internal static class FilesApi
{
    public sealed record Seed(string Name, long Size = 1, DateTime? UploadedAt = null);

    public static async Task<(HttpStatusCode Status, JsonElement Body, string Raw)> GetAsync(HttpClient client, string url)
    {
        var response = await client.GetAsync(url);
        var raw = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, raw.Length == 0 ? default : JsonDocument.Parse(raw).RootElement.Clone(), raw);
    }

    public static async Task<JsonElement> OkAsync(HttpClient client, string url)
    {
        var (status, body, raw) = await GetAsync(client, url);
        Assert.True(status == HttpStatusCode.OK, $"GET {url} answered {(int)status}: {raw}");
        return body;
    }

    public static List<int> Ids(JsonElement page) =>
        page.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("id").GetInt32()).ToList();

    public static string? NextCursor(JsonElement page) => page.GetProperty("nextCursor").GetString();

    /// <summary>Follows nextCursor until hasMore is false; returns every page.</summary>
    public static async Task<List<JsonElement>> AllPagesAsync(HttpClient client, string query, params int[] limits)
    {
        var pages = new List<JsonElement>();
        string? cursor = null;
        for (var i = 0; ; i++)
        {
            var limit = limits.Length == 0 ? 50 : limits[Math.Min(i, limits.Length - 1)];
            var url = $"/api/files?{query}&limit={limit}" + (cursor == null ? "" : $"&cursor={cursor}");
            var page = await OkAsync(client, url);
            pages.Add(page);
            var hasMore = page.GetProperty("hasMore").GetBoolean();
            cursor = NextCursor(page);
            Assert.Equal(hasMore, cursor != null);
            if (!hasMore) return pages;
            Assert.True(i < 1000, "Paging did not end.");
        }
    }

    public static async Task<List<int>> AllIdsAsync(HttpClient client, string query, params int[] limits) =>
        (await AllPagesAsync(client, query, limits)).SelectMany(Ids).ToList();

    /// <summary>Stores file rows directly (no bytes), so tests control names, sizes and upload times.</summary>
    public static Task<List<int>> SeedAsync(ApiTestHost host, TestUser owner, params Seed[] files) =>
        host.WithDbAsync(async db =>
        {
            var rows = files.Select(f => new FileMetadata
            {
                Name = f.Name,
                Extention = Path.GetExtension(f.Name),
                Size = f.Size,
                ContentHash = new string('a', 64),
                IsUploaded = true,
                OwnerUserId = owner.Id,
                UploadedAt = f.UploadedAt
            }).ToList();
            db.Files.AddRange(rows);
            await db.SaveChangesAsync();
            return rows.Select(r => r.Id).ToList();
        });

    public static async Task<int> SeedOneAsync(ApiTestHost host, TestUser owner, string name, DateTime? uploadedAt = null) =>
        (await SeedAsync(host, owner, new Seed(name, UploadedAt: uploadedAt)))[0];

    public static string Utc(int year, int month, int day, int hour = 0, int minute = 0, int second = 0) =>
        new DateTime(year, month, day, hour, minute, second, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
}
