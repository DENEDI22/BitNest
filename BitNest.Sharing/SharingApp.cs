using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.EntityFrameworkCore;

namespace BitNest.Sharing;

public record SharingSettings(string PublicUrl, long MaxUploadBytes);

/// <summary>Validated sharing configuration. Any invalid value stops startup.</summary>
public sealed record SharingOptions(int PublicPort, int InternalPort, string ManagementKey, string PublicUrl,
    long MaxUploadBytes, string ObjectsPath)
{
    public static SharingOptions FromConfiguration(IConfiguration configuration)
    {
        var publicPort = configuration.GetValue("Sharing:PublicPort", 8080);
        var internalPort = configuration.GetValue("Sharing:InternalPort", 8081);
        if (publicPort == internalPort) throw new InvalidOperationException("Sharing listeners must be separate.");
        var key = configuration["Sharing:ManagementKey"];
        if (string.IsNullOrWhiteSpace(key) || key.Length < 32)
            throw new InvalidOperationException("Sharing:ManagementKey must contain at least 32 characters.");
        var publicUrl = configuration["Sharing:PublicUrl"];
        if (!Uri.TryCreate(publicUrl, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && uri.Scheme != "http"))
            throw new InvalidOperationException("Sharing:PublicUrl must be an absolute HTTP(S) URL.");
        var maxBytes = configuration.GetValue<long>("Sharing:MaxUploadBytes", 1024L * 1024 * 1024);
        if (maxBytes < 1) throw new InvalidOperationException("Sharing:MaxUploadBytes must be positive.");
        var objectsPath = configuration["Sharing:ObjectsPath"]
            ?? throw new InvalidOperationException("Sharing:ObjectsPath is required.");
        return new SharingOptions(publicPort, internalPort, key, publicUrl!.TrimEnd('/'), maxBytes, objectsPath);
    }
}

/// <summary>
/// Service registrations and pipeline of the public sharing service, shared by Program.cs and the tests.
/// </summary>
public static class SharingApp
{
    public static SharingOptions ConfigureServices(WebApplicationBuilder builder,
        Action<DbContextOptionsBuilder>? configureDatabase = null)
    {
        var options = SharingOptions.FromConfiguration(builder.Configuration);
        // Bearer tokens are in browser route paths; do not put them in routine access logs.
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.WebHost.ConfigureKestrel(o =>
        {
            o.ListenAnyIP(options.PublicPort);
            var internalHost = builder.Configuration["Sharing:InternalHost"] ?? "127.0.0.1";
            o.Listen(System.Net.Dns.GetHostAddresses(internalHost).First(x => x.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork),
                options.InternalPort);
            o.Limits.MaxRequestBodySize = options.MaxUploadBytes + 1024 * 1024;
        });
        // Headroom above the limit so ObjectStore, which enforces the exact limit, answers 413 instead of a form error.
        builder.Services.Configure<FormOptions>(o => o.MultipartBodyLengthLimit = options.MaxUploadBytes + 1024 * 1024);
        builder.Services.AddDbContext<SharingDbContext>(configureDatabase
            ?? (o => o.UseNpgsql(builder.Configuration.GetConnectionString("Sharing"))));
        builder.Services.AddSingleton(new ObjectStore(options.ObjectsPath));
        builder.Services.AddSingleton(new SharingSettings(options.PublicUrl, options.MaxUploadBytes));
        builder.Services.AddSingleton(options);
        // Only the public controllers in this assembly, whatever the entry assembly is.
        builder.Services.AddControllers().ConfigureApplicationPartManager(parts =>
        {
            parts.ApplicationParts.Clear();
            parts.ApplicationParts.Add(new AssemblyPart(typeof(SharingApp).Assembly));
        });
        return options;
    }

    public static async Task InitializeAsync(WebApplication app)
    {
        using var scope = app.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<SharingDbContext>().Database.MigrateAsync();
    }

    public static void ConfigurePipeline(WebApplication app)
    {
        var options = app.Services.GetRequiredService<SharingOptions>();
        app.Use(async (context, next) =>
        {
            if (!ManagementBoundary.IsAllowed(context, options.PublicPort, options.InternalPort, options.ManagementKey))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            await next(context);
        });
        app.MapControllers();
    }
}

public static class ManagementBoundary
{
    public static bool IsAllowed(HttpContext context, int publicPort, int internalPort, string key)
    {
        var management = context.Request.Path.StartsWithSegments("/internal");
        if (!management)
            return context.Connection.LocalPort == publicPort && context.Request.Path.StartsWithSegments("/api/share");
        if (context.Connection.LocalPort != internalPort) return false;
        var supplied = context.Request.Headers["X-Sharing-Key"].ToString();
        return CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(key)),
            SHA256.HashData(Encoding.UTF8.GetBytes(supplied)));
    }
}
