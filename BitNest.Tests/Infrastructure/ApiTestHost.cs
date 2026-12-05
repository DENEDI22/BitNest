using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using BitNest.Data;
using BitNest.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace BitNest.Tests.Infrastructure;

public sealed record TestUser(int Id, string Username, string AccessToken, string RefreshToken);

/// <summary>
/// The private API built through <see cref="BitNestApp"/> exactly as Program.cs builds it, on a test server.
/// Only the database provider and the sharing service's HTTP handler are replaced.
/// </summary>
public sealed class ApiTestHost : IAsyncDisposable
{
    public const string SigningKey = "unit-test-signing-key-not-for-production-0123456789";
    public const string Password = "password123";

    private readonly string root;
    private readonly string? postgresDatabase;

    private ApiTestHost(WebApplication app, FakeSharing sharing, string root, string? postgresDatabase)
    {
        App = app;
        Sharing = sharing;
        this.root = root;
        this.postgresDatabase = postgresDatabase;
        Client = app.GetTestClient();
    }

    public WebApplication App { get; }

    /// <summary>Stands in for the sharing service and records what the API asked it to do.</summary>
    public FakeSharing Sharing { get; }

    /// <summary>An anonymous client. Use <see cref="ClientFor"/> for an authenticated one.</summary>
    public HttpClient Client { get; }

    public static Dictionary<string, string?> BaseSettings(string root) => new()
    {
        ["Auth:SigningKey"] = SigningKey,
        ["Auth:AllowSignup"] = "true",
        ["RateLimit:Auth:PermitLimit"] = "1000",
        ["UploadsPath"] = Path.Combine(root, "storage"),
        ["Sharing:InternalUrl"] = "http://sharing.test/",
        ["Sharing:ManagementKey"] = "test-management-secret-at-least-32-characters",
        // Environment variables are part of the configuration; keep a developer's shell from seeding an admin.
        ["BITNEST_ADMIN_USER"] = "",
        ["BITNEST_ADMIN_PASS"] = ""
    };

    /// <param name="postgres">Use a fresh PostgreSQL database (with the real migrations) instead of EF in-memory.</param>
    public static async Task<ApiTestHost> StartAsync(Dictionary<string, string?>? overrides = null, bool postgres = false)
    {
        var root = Path.Combine(Path.GetTempPath(), "bitnest-api-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        // An empty content root keeps the API project's appsettings.json out: every setting is explicit here.
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Testing",
            ContentRootPath = root
        });
        var settings = BaseSettings(root);
        foreach (var (key, value) in overrides ?? []) settings[key] = value;
        builder.Configuration.AddInMemoryCollection(settings);
        builder.WebHost.UseTestServer();

        string? database = null;
        Action<DbContextOptionsBuilder> configureDatabase;
        if (postgres)
        {
            database = "api_test_" + Guid.NewGuid().ToString("N");
            var connection = await PostgresTestServer.CreateDatabaseAsync(database);
            configureDatabase = o => o.UseNpgsql(connection);
        }
        else
        {
            var name = "api-tests-" + Guid.NewGuid();
            configureDatabase = o => o.UseInMemoryDatabase(name);
        }

        BitNestApp.ConfigureServices(builder, configureDatabase);

        var sharing = new FakeSharing();
        builder.Services.AddHttpClient<SharingClient>().ConfigurePrimaryHttpMessageHandler(() => sharing);

        var app = builder.Build();
        await BitNestApp.InitializeAsync(app);
        BitNestApp.ConfigurePipeline(app);
        await app.StartAsync();
        return new ApiTestHost(app, sharing, root, database);
    }

    public HttpClient ClientFor(TestUser user) => ClientFor(user.AccessToken);

    public HttpClient ClientFor(string accessToken)
    {
        var client = App.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return client;
    }

    /// <summary>Signs up through the API; with <paramref name="isAdmin"/> the user is promoted and signed in again.</summary>
    public async Task<TestUser> SignupAsync(string username, bool isAdmin = false, bool rememberMe = false)
    {
        var response = await Client.PostAsJsonAsync("/auth/signup", new { username, password = Password, rememberMe });
        Assert.True(response.IsSuccessStatusCode, $"Signup failed: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        var tokens = await ReadTokensAsync(response);
        var id = await WithDbAsync(async db =>
        {
            var user = await db.Users.SingleAsync(x => x.NormalizedUsername == username);
            user.IsAdmin = isAdmin;
            await db.SaveChangesAsync();
            return user.Id;
        });
        if (isAdmin)
        {
            // The admin claim is only issued with a new access token.
            tokens = await ReadTokensAsync(await Client.PostAsJsonAsync("/auth/login", new { username, password = Password }));
        }
        return new TestUser(id, username, tokens.AccessToken, tokens.RefreshToken);
    }

    public static async Task<(string AccessToken, string RefreshToken)> ReadTokensAsync(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return (body.GetProperty("accessToken").GetString()!, body.GetProperty("refreshToken").GetString()!);
    }

    public async Task<HttpResponseMessage> UploadAsync(TestUser user, byte[] bytes, string? fileName = null)
    {
        using var content = new MultipartFormDataContent();
        content.Add(new ByteArrayContent(bytes), "formFile", fileName ?? $"{Guid.NewGuid():N}.bin");
        using var client = ClientFor(user);
        return await client.PostAsync("/Storage", content);
    }

    /// <summary>Uploads a file and returns its id.</summary>
    public async Task<int> UploadFileAsync(TestUser user, string fileName, string content = "test content")
    {
        var response = await UploadAsync(user, Encoding.UTF8.GetBytes(content), fileName);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await WithDbAsync(db => db.Files.Where(x => x.Name == fileName && x.OwnerUserId == user.Id)
            .Select(x => x.Id).SingleAsync());
    }

    /// <summary>Creates a collection through the API and returns its id.</summary>
    public async Task<int> CreateCollectionAsync(TestUser creator, string name, params int[] fileIds)
    {
        using var client = ClientFor(creator);
        var response = await client.PostAsJsonAsync("/api/collections", new { name });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var id = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();
        if (fileIds.Length > 0)
            Assert.Equal(HttpStatusCode.NoContent,
                (await client.PostAsJsonAsync($"/api/collections/{id}/files", new { fileIds })).StatusCode);
        return id;
    }

    /// <summary>Gives <paramref name="member"/> exactly these rights on the collection, through the API.</summary>
    public async Task SetMemberAsync(TestUser creator, int collectionId, TestUser member,
        bool view = true, bool add = false, bool remove = false)
    {
        using var client = ClientFor(creator);
        var response = await client.PutAsJsonAsync($"/api/collections/{collectionId}/members/{member.Username}",
            new { canViewDownload = view, canAdd = add, canRemove = remove });
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    /// <summary>Shares one file with another user through a new collection; returns the collection id.</summary>
    public async Task<int> ShareAsync(TestUser owner, int fileId, TestUser member,
        bool view = true, bool add = false, bool remove = false)
    {
        var id = await CreateCollectionAsync(owner, $"shared-{Guid.NewGuid():N}", fileId);
        await SetMemberAsync(owner, id, member, view, add, remove);
        return id;
    }

    public async Task<T> WithDbAsync<T>(Func<AppDbContext, Task<T>> action)
    {
        await using var scope = App.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    /// <summary>Loads matching entities, applies <paramref name="update"/> and saves (works on every provider).</summary>
    public Task<int> UpdateAsync<T>(Func<AppDbContext, IQueryable<T>> query, Action<T> update) where T : class =>
        WithDbAsync(async db =>
        {
            var items = await query(db).ToListAsync();
            items.ForEach(update);
            await db.SaveChangesAsync();
            return items.Count;
        });

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await App.StopAsync();
        await App.DisposeAsync();
        if (postgresDatabase != null) await PostgresTestServer.DropDatabaseAsync(postgresDatabase);
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }
}

/// <summary>
/// In-process replacement for the sharing service's management API. The inbox is always empty and file
/// revocation answers with <see cref="RevokeStatus"/>.
/// </summary>
public sealed class FakeSharing : HttpMessageHandler
{
    public HttpStatusCode RevokeStatus { get; set; } = HttpStatusCode.NoContent;

    /// <summary>Active public download links per file id, as the sharing service would count them.</summary>
    public ConcurrentDictionary<int, int> ActiveLinks { get; } = new();
    public ConcurrentQueue<string> Requests { get; } = new();

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.PathAndQuery.TrimStart('/');
        Requests.Enqueue($"{request.Method} {path}");
        if (request.Method == HttpMethod.Get && path.StartsWith("internal/incoming"))
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(Array.Empty<object>()) });
        if (request.Method == HttpMethod.Get && path.StartsWith("internal/files/") && path.EndsWith("/links"))
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = JsonContent.Create(new { active = ActiveLinks.GetValueOrDefault(int.Parse(path.Split('/')[2])) }) });
        if (request.Method == HttpMethod.Delete && path.StartsWith("internal/files/"))
            return Task.FromResult(new HttpResponseMessage(RevokeStatus));
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    // HttpClientFactory recycles handlers; this one is owned by the test host and must stay usable.
    protected override void Dispose(bool disposing) { }
}

/// <summary>A disposable PostgreSQL server given by BITNEST_TEST_POSTGRES (see <see cref="PostgresFactAttribute"/>).</summary>
public static class PostgresTestServer
{
    public static string AdminConnection => Environment.GetEnvironmentVariable("BITNEST_TEST_POSTGRES")
        ?? throw new InvalidOperationException("BITNEST_TEST_POSTGRES is not set.");

    public static string ConnectionFor(string database) =>
        new NpgsqlConnectionStringBuilder(AdminConnection) { Database = database }.ConnectionString;

    public static async Task<string> CreateDatabaseAsync(string database)
    {
        await using var connection = new NpgsqlConnection(AdminConnection);
        await connection.OpenAsync();
        await new NpgsqlCommand($"CREATE DATABASE \"{database}\"", connection).ExecuteNonQueryAsync();
        return ConnectionFor(database);
    }

    public static async Task DropDatabaseAsync(string database)
    {
        NpgsqlConnection.ClearAllPools();
        await using var connection = new NpgsqlConnection(AdminConnection);
        await connection.OpenAsync();
        await new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)", connection).ExecuteNonQueryAsync();
    }
}

public sealed class PostgresFactAttribute : FactAttribute
{
    public PostgresFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("BITNEST_TEST_POSTGRES")))
            Skip = "Set BITNEST_TEST_POSTGRES to a disposable PostgreSQL server connection string.";
    }
}
