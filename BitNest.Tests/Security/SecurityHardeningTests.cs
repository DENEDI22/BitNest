using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BitNest.Data;
using BitNest.Models;
using BitNest.Services;
using BitNest.Tests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BitNest.Tests.Security;

public class SecurityHardeningTests
{
    // ─── Startup configuration ───────────────────────────────────────────────

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("too-short-key")]
    [InlineData("local-dev-signing-key-change-me-please-123456")]
    [InlineData("replace-with-a-random-private-signing-key-at-least-32-characters")]
    public void Signing_key_is_required_long_and_not_a_published_value(string? key)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Auth:SigningKey"] = key })
            .Build();

        Assert.Throws<InvalidOperationException>(() => JwtTokenService.ReadSigningKey(configuration));
    }

    [Fact]
    public void Signing_key_accepts_a_private_random_value()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Auth:SigningKey"] = ApiTestHost.SigningKey })
            .Build();

        Assert.NotNull(JwtTokenService.ReadSigningKey(configuration));
    }

    [Theory]
    [InlineData("Auth:SigningKey", "short")]
    [InlineData("UploadsPath", null)]
    [InlineData("Sharing:InternalUrl", null)]
    [InlineData("Sharing:ManagementKey", "")]
    [InlineData("Sharing:ManagementKey", "only-31-characters-long-secret!")]
    [InlineData("Storage:MaxUploadBytes", "-1")]
    [InlineData("Storage:DefaultUserQuotaBytes", "lots")]
    [InlineData("RateLimit:Auth:PermitLimit", "0")]
    public void Api_refuses_to_start_with_an_unsafe_or_incomplete_configuration(string key, string? value)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Testing",
            ContentRootPath = Path.GetTempPath()
        });
        var settings = ApiTestHost.BaseSettings(Path.GetTempPath());
        settings[key] = value;
        builder.Configuration.AddInMemoryCollection(settings);

        Assert.Throws<InvalidOperationException>(() => BitNestApp.ConfigureServices(builder, o => o.UseInMemoryDatabase("unused")));
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("0", null)]
    [InlineData("4096", 4096L)]
    public void Storage_limits_treat_empty_and_zero_as_unlimited(string raw, long? expected)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Storage:MaxUploadBytes"] = raw, ["Storage:DefaultUserQuotaBytes"] = raw })
            .Build();

        var limits = StorageLimits.FromConfiguration(configuration);

        Assert.Equal(expected, limits.MaxUploadBytes);
        Assert.Equal(expected, limits.DefaultUserQuotaBytes);
    }

    [Theory]
    [InlineData("1000", 1000L + StorageLimits.MultipartOverheadBytes, 1000L + StorageLimits.MultipartOverheadBytes)]
    [InlineData("0", null, long.MaxValue)]
    public async Task Request_body_limits_follow_the_upload_limit(string maxUploadBytes, long? kestrelLimit, long multipartLimit)
    {
        await using var host = await ApiTestHost.StartAsync(new() { ["Storage:MaxUploadBytes"] = maxUploadBytes });

        // A test server does not enforce Kestrel's limit, so check the options Kestrel would run with.
        var kestrel = host.App.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value;
        var forms = host.App.Services.GetRequiredService<IOptions<FormOptions>>().Value;
        Assert.Equal(kestrelLimit, kestrel.Limits.MaxRequestBodySize);
        Assert.Equal(multipartLimit, forms.MultipartBodyLengthLimit);
    }

    // ─── Initial admin ───────────────────────────────────────────────────────

    [Fact]
    public async Task Initial_admin_is_seeded_on_an_empty_database_with_unlimited_storage()
    {
        await using var host = await ApiTestHost.StartAsync(new()
        {
            ["BITNEST_ADMIN_USER"] = "Root",
            ["BITNEST_ADMIN_PASS"] = "seeded-password",
            ["Storage:DefaultUserQuotaBytes"] = "10"
        });

        var admin = await host.WithDbAsync(db => db.Users.SingleAsync());
        Assert.Equal(("Root", "root", true, true, (long?)null),
            (admin.Username, admin.NormalizedUsername, admin.IsAdmin, admin.IsActive, admin.StorageQuotaBytes));

        var tokens = await ApiTestHost.ReadTokensAsync(
            await host.Client.PostAsJsonAsync("/auth/login", new { username = "root", password = "seeded-password" }));
        using var client = host.ClientFor(tokens.AccessToken);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/admin/users")).StatusCode);
    }

    [Fact]
    public async Task Initial_admin_variables_are_ignored_once_any_user_exists()
    {
        await using var host = await ApiTestHost.StartAsync();
        await host.SignupAsync("first-user");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BITNEST_ADMIN_USER"] = "intruder",
            ["BITNEST_ADMIN_PASS"] = "password123"
        }).Build();

        await BitNestApp.SeedAdminAsync(host.App.Services, configuration, NullLogger.Instance);

        Assert.Equal(["first-user"], await host.WithDbAsync(db => db.Users.Select(x => x.Username).ToListAsync()));
    }

    // ─── Sign-up switch ──────────────────────────────────────────────────────

    [Theory]
    [InlineData(null, false)]
    [InlineData("false", false)]
    [InlineData("true", true)]
    public async Task Signup_is_available_only_when_enabled(string? allowSignup, bool expected)
    {
        await using var host = await ApiTestHost.StartAsync(new() { ["Auth:AllowSignup"] = allowSignup });

        var config = await host.Client.GetFromJsonAsync<JsonElement>("/auth/config");
        Assert.Equal(expected, config.GetProperty("signupEnabled").GetBoolean());

        var signup = await host.Client.PostAsJsonAsync("/auth/signup",
            new { username = "newcomer", password = "password123" });
        if (expected)
        {
            Assert.Equal(HttpStatusCode.OK, signup.StatusCode);
        }
        else
        {
            Assert.Equal(HttpStatusCode.Forbidden, signup.StatusCode);
            var body = await signup.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("signup_disabled", body.GetProperty("code").GetString());
            Assert.False(await host.WithDbAsync(db => db.Users.AnyAsync()));
        }
    }

    // ─── Rate limiting ───────────────────────────────────────────────────────

    private static async Task<HttpStatusCode> AttemptLoginAsync(ApiTestHost host, string forwardedFor, string path = "/auth/login")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(new { username = "nobody", password = "wrong-password" })
        };
        request.Headers.Add("X-Forwarded-For", forwardedFor);
        return (await host.Client.SendAsync(request)).StatusCode;
    }

    [Fact]
    public async Task Login_attempts_are_limited_per_client_ip()
    {
        await using var host = await ApiTestHost.StartAsync(new() { ["RateLimit:Auth:PermitLimit"] = "3" });

        for (var i = 0; i < 3; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, await AttemptLoginAsync(host, "203.0.113.10"));

        using var request = new HttpRequestMessage(HttpMethod.Post, "/auth/login")
        {
            Content = JsonContent.Create(new { username = "nobody", password = "wrong-password" })
        };
        request.Headers.Add("X-Forwarded-For", "203.0.113.10");
        var limited = await host.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.True(limited.Headers.Contains("Retry-After"));
        var body = await limited.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("rate_limited", body.GetProperty("code").GetString());

        // Another client is unaffected: the limit is per IP, not global.
        Assert.Equal(HttpStatusCode.Unauthorized, await AttemptLoginAsync(host, "198.51.100.20"));
    }

    [Fact]
    public async Task Signup_shares_the_credential_limit_but_refresh_is_not_limited()
    {
        await using var host = await ApiTestHost.StartAsync(new() { ["RateLimit:Auth:PermitLimit"] = "1" });

        Assert.Equal(HttpStatusCode.Unauthorized, await AttemptLoginAsync(host, "203.0.113.10"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await AttemptLoginAsync(host, "203.0.113.10", "/auth/signup"));
        Assert.Equal(HttpStatusCode.Unauthorized, await AttemptLoginAsync(host, "203.0.113.10", "/auth/refresh"));
    }

    [Fact]
    public async Task Forwarded_header_cannot_be_spoofed_past_the_trusted_proxy()
    {
        await using var host = await ApiTestHost.StartAsync(new() { ["RateLimit:Auth:PermitLimit"] = "2" });

        // Nginx appends the real peer address, so a client-supplied value is never the rightmost one.
        Assert.Equal(HttpStatusCode.Unauthorized, await AttemptLoginAsync(host, "10.0.0.1, 203.0.113.50"));
        Assert.Equal(HttpStatusCode.Unauthorized, await AttemptLoginAsync(host, "10.0.0.2, 203.0.113.50"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await AttemptLoginAsync(host, "10.0.0.3, 203.0.113.50"));
    }

    [Fact]
    public async Task Trusted_proxy_hops_setting_selects_the_client_address()
    {
        // With a TLS terminator in front of Nginx, the client is the second address from the right.
        await using var host = await ApiTestHost.StartAsync(new()
        {
            ["RateLimit:Auth:PermitLimit"] = "2",
            ["Network:TrustedProxyHops"] = "2"
        });

        Assert.Equal(HttpStatusCode.Unauthorized, await AttemptLoginAsync(host, "1.1.1.1, 203.0.113.50, 10.0.0.1"));
        Assert.Equal(HttpStatusCode.Unauthorized, await AttemptLoginAsync(host, "2.2.2.2, 203.0.113.50, 10.0.0.2"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await AttemptLoginAsync(host, "3.3.3.3, 203.0.113.50, 10.0.0.3"));
        Assert.Equal(HttpStatusCode.Unauthorized, await AttemptLoginAsync(host, "1.1.1.1, 198.51.100.7, 10.0.0.1"));
    }

    // ─── Upload size limit and quotas ────────────────────────────────────────

    [Fact]
    public async Task Upload_over_the_configured_size_limit_is_rejected()
    {
        await using var host = await ApiTestHost.StartAsync(new() { ["Storage:MaxUploadBytes"] = "4" });
        var user = await host.SignupAsync("uploader");

        var tooLarge = await host.UploadAsync(user, new byte[5]);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooLarge.StatusCode);
        var body = await tooLarge.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("file_too_large", body.GetProperty("code").GetString());
        Assert.Equal(4, body.GetProperty("maxUploadBytes").GetInt64());
        Assert.False(await host.WithDbAsync(db => db.Files.AnyAsync()));

        Assert.Equal(HttpStatusCode.OK, (await host.UploadAsync(user, new byte[4])).StatusCode);
    }

    [Fact]
    public async Task Large_file_just_over_the_limit_gets_file_too_large_not_a_binding_error()
    {
        await using var host = await ApiTestHost.StartAsync(new() { ["Storage:MaxUploadBytes"] = "1024" });
        var user = await host.SignupAsync("uploader");

        var response = await host.UploadAsync(user, new byte[64 * 1024]);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal("file_too_large", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Default_quota_is_applied_to_new_accounts_and_enforced_on_upload()
    {
        await using var host = await ApiTestHost.StartAsync(new() { ["Storage:DefaultUserQuotaBytes"] = "10" });
        var user = await host.SignupAsync("quota-user");

        Assert.Equal(HttpStatusCode.OK, (await host.UploadAsync(user, new byte[6])).StatusCode);

        var over = await host.UploadAsync(user, new byte[5]);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, over.StatusCode);
        var body = await over.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("quota_exceeded", body.GetProperty("code").GetString());
        Assert.Equal(6, body.GetProperty("usedBytes").GetInt64());
        Assert.Equal(10, body.GetProperty("quotaBytes").GetInt64());

        // Filling the quota exactly is allowed.
        Assert.Equal(HttpStatusCode.OK, (await host.UploadAsync(user, new byte[4])).StatusCode);

        using var client = host.ClientFor(user);
        var me = await client.GetFromJsonAsync<JsonElement>("/auth/me");
        Assert.Equal(10, me.GetProperty("storageQuotaBytes").GetInt64());
        Assert.Equal(10, me.GetProperty("usedBytes").GetInt64());
        Assert.Equal(2, await host.WithDbAsync(db => db.Files.CountAsync()));
    }

    [Fact]
    public async Task Rejected_quota_upload_leaves_no_file_on_disk()
    {
        var root = Path.Combine(Path.GetTempPath(), "bitnest-quota-tests", Guid.NewGuid().ToString("N"));
        try
        {
            await using var db = InMemoryContext();
            var user = new User { Username = "u", NormalizedUsername = "u", PasswordHash = "x", StorageQuotaBytes = 2 };
            db.Users.Add(user);
            await db.SaveChangesAsync();
            var storage = new StorageService(db, root, NullLogger<StorageService>.Instance);

            await Assert.ThrowsAsync<StorageQuotaExceededException>(() =>
                storage.UploadFile(FormFileOf([1, 2, 3]), "a.bin", ".bin", user.Id));

            Assert.Empty(Directory.GetFiles(root, "*", SearchOption.AllDirectories));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Deleted_files_do_not_count_against_the_quota()
    {
        var root = Path.Combine(Path.GetTempPath(), "bitnest-quota-tests", Guid.NewGuid().ToString("N"));
        try
        {
            await using var db = InMemoryContext();
            var user = new User { Username = "u", NormalizedUsername = "u", PasswordHash = "x", StorageQuotaBytes = 8 };
            db.Users.Add(user);
            await db.SaveChangesAsync();
            var storage = new StorageService(db, root, NullLogger<StorageService>.Instance);

            await storage.UploadFile(FormFileOf([1, 2, 3, 4, 5, 6]), "a.bin", ".bin", user.Id);
            await Assert.ThrowsAsync<StorageQuotaExceededException>(() =>
                storage.UploadFile(FormFileOf([9, 9, 9]), "b.bin", ".bin", user.Id));

            var first = await db.Files.SingleAsync();
            first.IsDeleted = true;
            await db.SaveChangesAsync();

            await storage.UploadFile(FormFileOf([9, 9, 9]), "b.bin", ".bin", user.Id);
            Assert.Equal(3, await storage.GetUsedBytesAsync(user.Id));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static AppDbContext InMemoryContext() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);

    private static IFormFile FormFileOf(byte[] bytes) =>
        new FormFile(new MemoryStream(bytes), 0, bytes.Length, "formFile", "file.bin");
}
