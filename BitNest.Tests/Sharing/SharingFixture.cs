using BitNest.Data;
using BitNest.Services;
using BitNest.Sharing;
using BitNest.Tests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace BitNest.Tests.Sharing;

/// <summary>
/// The sharing service built through <see cref="SharingApp"/> (as its Program.cs does) on a test server, plus a
/// private database for the API side. Requests carrying Test-Internal-Port arrive on the internal listener.
/// </summary>
public sealed class SharingFixture : IAsyncDisposable
{
    public const string Key = "test-management-secret-at-least-32-characters";
    public const int PublicPort = 8080;
    public const int InternalPort = 8081;
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "bitnest-split-tests", Guid.NewGuid().ToString("N"));
    public string PublicRoot => Path.Combine(Root, "public");
    public string PrivateRoot => Path.Combine(Root, "private");
    private readonly string publicDatabase = "sharing_test_" + Guid.NewGuid().ToString("N");
    private readonly string privateDatabase = "private_test_" + Guid.NewGuid().ToString("N");
    private WebApplication app = null!;
    public HttpClient Public { get; private set; } = null!;
    public HttpClient Internal { get; private set; } = null!;
    public SharingClient Client => new(Internal);

    public SharingDbContext PublicDb() => new(new DbContextOptionsBuilder<SharingDbContext>()
        .UseNpgsql(PostgresTestServer.ConnectionFor(publicDatabase)).Options);
    public AppDbContext PrivateDb() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseNpgsql(PostgresTestServer.ConnectionFor(privateDatabase)).Options);
    public StorageService Storage(AppDbContext db) => new(db, PrivateRoot, NullLogger<StorageService>.Instance, Client);

    public async Task InitializeAsync()
    {
        await PostgresTestServer.CreateDatabaseAsync(publicDatabase);
        await PostgresTestServer.CreateDatabaseAsync(privateDatabase);
        await using (var db = PrivateDb()) await db.Database.MigrateAsync();

        Directory.CreateDirectory(Root);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing", ContentRootPath = Root });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Sharing"] = PostgresTestServer.ConnectionFor(publicDatabase),
            ["Sharing:PublicPort"] = PublicPort.ToString(),
            ["Sharing:InternalPort"] = InternalPort.ToString(),
            ["Sharing:ManagementKey"] = Key,
            ["Sharing:PublicUrl"] = "https://public.example/",
            ["Sharing:MaxUploadBytes"] = (1024 * 1024).ToString(),
            ["Sharing:ObjectsPath"] = PublicRoot
        });
        builder.WebHost.UseTestServer();
        SharingApp.ConfigureServices(builder);
        app = builder.Build();
        await SharingApp.InitializeAsync(app);
        // A test server has no listeners; emulate which one a request arrived on before the real pipeline runs.
        app.Use((context, next) =>
        {
            context.Connection.LocalPort = context.Request.Headers.ContainsKey("Test-Internal-Port") ? InternalPort : PublicPort;
            return next(context);
        });
        SharingApp.ConfigurePipeline(app);
        await app.StartAsync();

        Public = app.GetTestClient();
        Internal = app.GetTestClient();
        Internal.DefaultRequestHeaders.Add("Test-Internal-Port", "true");
        Internal.DefaultRequestHeaders.Add("X-Sharing-Key", Key);
    }

    public async ValueTask DisposeAsync()
    {
        Public?.Dispose();
        Internal?.Dispose();
        if (app != null)
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
        await PostgresTestServer.DropDatabaseAsync(publicDatabase);
        await PostgresTestServer.DropDatabaseAsync(privateDatabase);
        if (Directory.Exists(Root)) Directory.Delete(Root, true);
    }
}
