using BitNest.Data;
using BitNest.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Serilog;

namespace BitNest;

/// <summary>
/// The private API's service registrations, request pipeline and startup tasks. Program.cs and the
/// integration tests both build the application through this class, so tests exercise the real setup.
/// </summary>
public static class BitNestApp
{
    /// <param name="configureDatabase">Overrides the database provider (tests); defaults to PostgreSQL.</param>
    public static void ConfigureServices(WebApplicationBuilder builder,
        Action<DbContextOptionsBuilder>? configureDatabase = null)
    {
        var configuration = builder.Configuration;
        builder.Host.UseSerilog();

        // Fail at startup, before anything listens, if security-relevant settings are missing.
        var signingKey = JwtTokenService.ReadSigningKey(configuration);
        var storageLimits = StorageLimits.FromConfiguration(configuration);
        builder.Services.AddSingleton(storageLimits);

        builder.Services.AddCors(x =>
            x.AddPolicy("AllowAll", p => p.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader()));
        builder.WebHost.ConfigureKestrel(options =>
        {
            var listenHost = configuration["Private:ListenHost"] ?? "127.0.0.1";
            options.Listen(System.Net.Dns.GetHostAddresses(listenHost).First(x => x.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork),
                configuration.GetValue("Private:Port", 8080));
            // Uploads are the only large requests, so the upload limit is the global body limit.
            options.Limits.MaxRequestBodySize = storageLimits.MaxUploadBytes + StorageLimits.MultipartOverheadBytes;
            options.Limits.KeepAliveTimeout   = TimeSpan.FromHours(1);
        });

        builder.Services.AddMvc();
        // Same headroom as Kestrel: a file slightly over the limit must still reach StorageController, which
        // enforces the exact limit and answers 413 file_too_large instead of failing form binding.
        builder.Services.Configure<FormOptions>(o =>
        {
            o.MultipartBodyLengthLimit = storageLimits.MaxUploadBytes + StorageLimits.MultipartOverheadBytes ?? long.MaxValue;
        });

        // The API is reachable only through the bundled Nginx on the internal Docker network, so the
        // proxy's own address is trusted and X-Forwarded-For supplies the real client IP for rate
        // limiting. TrustedProxyHops counts proxies in front of the API: 1 = the bundled Nginx only;
        // use 2 when another reverse proxy (TLS terminator) sits in front of Nginx.
        builder.Services.Configure<ForwardedHeadersOptions>(o =>
        {
            o.ForwardedHeaders = ForwardedHeaders.XForwardedFor;
            o.ForwardLimit = configuration.GetValue("Network:TrustedProxyHops", 1);
            o.KnownIPNetworks.Clear();
            o.KnownProxies.Clear();
        });
        builder.Services.AddAuthRateLimiter(configuration);
        // Only this assembly's controllers: never the sharing service's, whatever the entry assembly is.
        builder.Services.AddControllers().ConfigureApplicationPartManager(parts =>
        {
            parts.ApplicationParts.Clear();
            parts.ApplicationParts.Add(new AssemblyPart(typeof(BitNestApp).Assembly));
        });
        builder.Services.AddDbContext<AppDbContext>(configureDatabase
            ?? (options => options.UseNpgsql(configuration.GetConnectionString("DefaultConnection"))));
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidateAudience = true,
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,
                    ValidIssuer = configuration.GetValue<string>("Auth:Issuer") ?? "bitnest",
                    ValidAudience = configuration.GetValue<string>("Auth:Audience") ?? "bitnest-client",
                    IssuerSigningKey = signingKey,
                    ClockSkew = TimeSpan.Zero
                };
                // Allow access token via ?token= query param for browser-navigated file downloads
                options.Events = new JwtBearerEvents
                {
                    OnMessageReceived = ctx =>
                    {
                        var t = ctx.Request.Query["token"].FirstOrDefault();
                        if (!string.IsNullOrEmpty(t)) ctx.Token = t;
                        return Task.CompletedTask;
                    }
                };
            });
        builder.Services.AddAuthorization();
        builder.Services.AddOpenApi();

        var uploadsPath = configuration.GetValue<string>("UploadsPath")
            ?? throw new InvalidOperationException("UploadsPath must be configured.");
        builder.Services.AddScoped<StorageService>(x =>
            new StorageService(x.GetRequiredService<AppDbContext>(), uploadsPath,
                x.GetRequiredService<ILogger<StorageService>>(), x.GetRequiredService<SharingClient>()));
        builder.Services.AddScoped<PasswordHasher>();
        builder.Services.AddScoped<JwtTokenService>();
        builder.Services.AddScoped<AuthService>();
        builder.Services.AddScoped<SharepointLinkService>();
        builder.Services.AddScoped<CollectionService>(x => new CollectionService(x.GetRequiredService<AppDbContext>(),
            x.GetRequiredService<StorageService>(), x.GetRequiredService<SharingClient>()));

        var sharingUrl = configuration["Sharing:InternalUrl"]
            ?? throw new InvalidOperationException("Sharing:InternalUrl is required.");
        var sharingKey = configuration["Sharing:ManagementKey"];
        if (string.IsNullOrWhiteSpace(sharingKey) || sharingKey.Length < 32)
            throw new InvalidOperationException("Sharing:ManagementKey must contain at least 32 characters.");
        builder.Services.AddHttpClient<SharingClient>(http =>
        {
            http.BaseAddress = new Uri(sharingUrl);
            http.DefaultRequestHeaders.Add("X-Sharing-Key", sharingKey);
            http.Timeout = TimeSpan.FromHours(1);
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        builder.Services.AddScoped<SharingImporter>();
        builder.Services.AddHostedService<SharingImportWorker>();
    }

    public static void ConfigurePipeline(WebApplication app)
    {
        if (app.Environment.IsDevelopment())
        {
            app.MapOpenApi();
        }

        app.UseForwardedHeaders();
        app.UseSerilogRequestLogging();

        app.Use(async (context, next) =>
        {
            try
            {
                await next(context);
            }
            catch (HttpRequestException) when (!context.Response.HasStarted)
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                await context.Response.WriteAsJsonAsync(new { message = "Sharing service is unavailable. Please retry." });
            }
        });

        app.UseCors("AllowAll");

        app.UseRateLimiter();
        app.UseAuthentication();
        app.UseAuthorization();

        app.MapControllers();
    }

    /// <summary>Applies migrations (relational databases only) and seeds the initial admin account.</summary>
    public static async Task InitializeAsync(WebApplication app)
    {
        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            if (db.Database.IsRelational())
                await db.Database.MigrateAsync();
        }

        await SeedAdminAsync(app.Services, app.Configuration, app.Logger);
    }

    /// <summary>
    /// Creates an admin from BITNEST_ADMIN_USER / BITNEST_ADMIN_PASS, but only while there are no users at all,
    /// so the variables cannot be used later to take over or recreate accounts.
    /// </summary>
    public static async Task SeedAdminAsync(IServiceProvider services, IConfiguration configuration, Microsoft.Extensions.Logging.ILogger logger)
    {
        var adminUser = configuration["BITNEST_ADMIN_USER"];
        var adminPass = configuration["BITNEST_ADMIN_PASS"];
        if (string.IsNullOrEmpty(adminUser) || string.IsNullOrEmpty(adminPass)) return;

        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (await db.Users.AnyAsync()) return;

        var authService = scope.ServiceProvider.GetRequiredService<AuthService>();
        var result = await authService.CreateUserAsAdminAsync(adminUser, adminPass, isAdmin: true,
            unlimitedStorage: true);
        if (result.IsSuccess)
            logger.LogInformation("Admin account '{Username}' seeded from environment variables.", adminUser);
        else
            logger.LogWarning("Failed to seed admin account: {Error}", result.ErrorMessage);
    }
}
