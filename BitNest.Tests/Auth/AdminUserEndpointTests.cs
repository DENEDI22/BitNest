using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BitNest.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace BitNest.Tests.Auth;

public class AdminUserEndpointTests
{
    public static TheoryData<string, string> AdminEndpoints() => new()
    {
        { "GET", "/admin/users" },
        { "POST", "/admin/users" },
        { "POST", "/admin/users/{target}/disable" },
        { "PUT", "/admin/users/{target}/quota" }
    };

    [Theory]
    [MemberData(nameof(AdminEndpoints))]
    public async Task Members_get_403_and_change_nothing(string method, string path)
    {
        await using var host = await ApiTestHost.StartAsync();
        var member = await host.SignupAsync("member-user");
        var target = await host.SignupAsync("target-user");

        using var client = host.ClientFor(member);
        using var request = new HttpRequestMessage(new HttpMethod(method), path.Replace("{target}", target.Id.ToString()))
        {
            Content = JsonContent.Create(new { username = "sneaky", password = "password123", isAdmin = true, storageQuotaBytes = 1L })
        };
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var users = await host.WithDbAsync(db => db.Users.OrderBy(x => x.Id).ToListAsync());
        Assert.Equal(2, users.Count);
        Assert.All(users, u => Assert.True(u.IsActive));
        Assert.All(users, u => Assert.Null(u.StorageQuotaBytes));
    }

    [Fact]
    public async Task Admin_endpoints_require_authentication()
    {
        await using var host = await ApiTestHost.StartAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Client.GetAsync("/admin/users")).StatusCode);
    }

    [Fact]
    public async Task Promotion_takes_effect_only_with_a_new_access_token()
    {
        await using var host = await ApiTestHost.StartAsync();
        var user = await host.SignupAsync("soon-admin");
        await host.UpdateAsync(db => db.Users.Where(x => x.Id == user.Id), u => u.IsAdmin = true);

        using (var stale = host.ClientFor(user))
            Assert.Equal(HttpStatusCode.Forbidden, (await stale.GetAsync("/admin/users")).StatusCode);

        var refreshed = await ApiTestHost.ReadTokensAsync(
            await host.Client.PostAsJsonAsync("/auth/refresh", new { refreshToken = user.RefreshToken }));
        using var fresh = host.ClientFor(refreshed.AccessToken);
        Assert.Equal(HttpStatusCode.OK, (await fresh.GetAsync("/admin/users")).StatusCode);
    }

    [Fact]
    public async Task List_returns_every_user_with_role_status_quota_and_usage()
    {
        await using var host = await ApiTestHost.StartAsync();
        var admin = await host.SignupAsync("boss", isAdmin: true);
        var member = await host.SignupAsync("member");
        await host.UploadAsync(member, new byte[3]);
        await host.UpdateAsync(db => db.Users.Where(x => x.Id == member.Id), u => u.StorageQuotaBytes = 50);

        using var client = host.ClientFor(admin);
        var users = (await client.GetFromJsonAsync<JsonElement>("/admin/users")).EnumerateArray().ToList();

        Assert.Equal(["boss", "member"], users.Select(u => u.GetProperty("username").GetString()));
        var boss = users[0];
        Assert.True(boss.GetProperty("isAdmin").GetBoolean());
        Assert.NotEqual(JsonValueKind.Null, boss.GetProperty("lastSignInAt").ValueKind);
        var listedMember = users[1];
        Assert.Equal(member.Id, listedMember.GetProperty("id").GetInt32());
        Assert.False(listedMember.GetProperty("isAdmin").GetBoolean());
        Assert.True(listedMember.GetProperty("isActive").GetBoolean());
        Assert.Equal(50, listedMember.GetProperty("storageQuotaBytes").GetInt64());
        Assert.Equal(3, listedMember.GetProperty("usedBytes").GetInt64());
        Assert.DoesNotContain(users, u => u.TryGetProperty("passwordHash", out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Admin_created_user_can_sign_in_with_requested_role_and_default_quota(bool isAdmin)
    {
        await using var host = await ApiTestHost.StartAsync(new() { ["Storage:DefaultUserQuotaBytes"] = "1234" });
        var admin = await host.SignupAsync("boss", isAdmin: true);
        using var client = host.ClientFor(admin);

        var created = await client.PostAsJsonAsync("/admin/users", new { username = "New.Person", password = "password123", isAdmin });

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var body = await created.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("New.Person", body.GetProperty("username").GetString());
        Assert.Equal(isAdmin, body.GetProperty("isAdmin").GetBoolean());
        Assert.Equal(1234, body.GetProperty("storageQuotaBytes").GetInt64());

        var login = await ApiTestHost.ReadTokensAsync(
            await host.Client.PostAsJsonAsync("/auth/login", new { username = "new.person", password = "password123" }));
        using var newUser = host.ClientFor(login.AccessToken);
        Assert.Equal(isAdmin ? HttpStatusCode.OK : HttpStatusCode.Forbidden, (await newUser.GetAsync("/admin/users")).StatusCode);
    }

    [Theory]
    [InlineData("boss", "password123", HttpStatusCode.Conflict, "username_taken")]
    [InlineData("BOSS", "password123", HttpStatusCode.Conflict, "username_taken")]
    [InlineData("no spaces", "password123", HttpStatusCode.BadRequest, "invalid_username")]
    [InlineData("fine-name", "short", HttpStatusCode.BadRequest, "invalid_password")]
    public async Task Admin_create_reports_validation_errors(string username, string password, HttpStatusCode status, string code)
    {
        await using var host = await ApiTestHost.StartAsync();
        var admin = await host.SignupAsync("boss", isAdmin: true);
        using var client = host.ClientFor(admin);

        var response = await client.PostAsJsonAsync("/admin/users", new { username, password });

        Assert.Equal(status, response.StatusCode);
        Assert.Equal(code, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.Equal(1, await host.WithDbAsync(db => db.Users.CountAsync()));
    }

    [Fact]
    public async Task Disable_blocks_login_and_revokes_every_refresh_session()
    {
        await using var host = await ApiTestHost.StartAsync();
        var admin = await host.SignupAsync("boss", isAdmin: true);
        var target = await host.SignupAsync("target-user", rememberMe: true);
        var secondDevice = await ApiTestHost.ReadTokensAsync(
            await host.Client.PostAsJsonAsync("/auth/login", new { username = "target-user", password = ApiTestHost.Password }));
        using var client = host.ClientFor(admin);

        var response = await client.PostAsync($"/admin/users/{target.Id}/disable", content: null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(target.Id, body.GetProperty("userId").GetInt32());
        Assert.False(body.GetProperty("isActive").GetBoolean());

        var login = await host.Client.PostAsJsonAsync("/auth/login", new { username = "target-user", password = ApiTestHost.Password });
        Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);
        foreach (var refreshToken in new[] { target.RefreshToken, secondDevice.RefreshToken })
            Assert.Equal(HttpStatusCode.Unauthorized,
                (await host.Client.PostAsJsonAsync("/auth/refresh", new { refreshToken })).StatusCode);
        Assert.All(await host.WithDbAsync(db => db.RefreshSessions.Where(x => x.UserId == target.Id).ToListAsync()),
            s => Assert.NotNull(s.RevokedAt));
        // The admin's own session is untouched.
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/admin/users")).StatusCode);
    }

    [Fact]
    public async Task Disabling_an_unknown_user_returns_404()
    {
        await using var host = await ApiTestHost.StartAsync();
        var admin = await host.SignupAsync("boss", isAdmin: true);
        using var client = host.ClientFor(admin);

        var response = await client.PostAsync("/admin/users/9999/disable", content: null);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("user_not_found", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Admin_can_set_and_clear_a_user_quota_and_sees_usage()
    {
        await using var host = await ApiTestHost.StartAsync(new() { ["Storage:DefaultUserQuotaBytes"] = "100" });
        var member = await host.SignupAsync("member");
        Assert.Equal(HttpStatusCode.OK, (await host.UploadAsync(member, new byte[7])).StatusCode);
        var admin = await host.SignupAsync("boss", isAdmin: true);
        using var client = host.ClientFor(admin);

        var set = await client.PutAsJsonAsync($"/admin/users/{member.Id}/quota", new { storageQuotaBytes = 5L });
        Assert.Equal(HttpStatusCode.OK, set.StatusCode);
        var setBody = await set.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(5, setBody.GetProperty("storageQuotaBytes").GetInt64());
        Assert.Equal(7, setBody.GetProperty("usedBytes").GetInt64());

        // A quota below current usage blocks further uploads but keeps existing files.
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await host.UploadAsync(member, new byte[1])).StatusCode);

        var negative = await client.PutAsJsonAsync($"/admin/users/{member.Id}/quota", new { storageQuotaBytes = -1L });
        Assert.Equal(HttpStatusCode.BadRequest, negative.StatusCode);

        var cleared = await client.PutAsJsonAsync($"/admin/users/{member.Id}/quota", new { storageQuotaBytes = (long?)null });
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        Assert.Null(await host.WithDbAsync(db => db.Users.Where(u => u.Id == member.Id).Select(u => u.StorageQuotaBytes).SingleAsync()));
        Assert.Equal(HttpStatusCode.OK, (await host.UploadAsync(member, new byte[1000])).StatusCode);

        var missing = await client.PutAsJsonAsync("/admin/users/9999/quota", new { storageQuotaBytes = 1L });
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }
}
