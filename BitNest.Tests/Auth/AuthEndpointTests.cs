using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using BitNest.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

namespace BitNest.Tests.Auth;

public class AuthEndpointTests
{
    private static async Task AssertErrorAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(code, body.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("message").GetString()));
    }

    // ─── Login ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Unknown_user_and_wrong_password_get_the_same_error()
    {
        await using var host = await ApiTestHost.StartAsync();
        await host.SignupAsync("existing");

        var unknown = await host.Client.PostAsJsonAsync("/auth/login", new { username = "missing-user", password = "wrong-password" });
        var wrongPassword = await host.Client.PostAsJsonAsync("/auth/login", new { username = "existing", password = "wrong-password" });

        await AssertErrorAsync(unknown, HttpStatusCode.Unauthorized, "invalid_credentials");
        await AssertErrorAsync(wrongPassword, HttpStatusCode.Unauthorized, "invalid_credentials");
        Assert.Equal(await unknown.Content.ReadAsStringAsync(), await wrongPassword.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Login_ignores_username_case_and_surrounding_spaces_and_records_sign_in()
    {
        await using var host = await ApiTestHost.StartAsync();
        var user = await host.SignupAsync("alice");

        var response = await host.Client.PostAsJsonAsync("/auth/login", new { username = "  ALICE ", password = ApiTestHost.Password });

        var tokens = await ApiTestHost.ReadTokensAsync(response);
        using var client = host.ClientFor(tokens.AccessToken);
        var me = await client.GetFromJsonAsync<JsonElement>("/auth/me");
        Assert.Equal(user.Id, me.GetProperty("id").GetInt32());
        Assert.NotNull(await host.WithDbAsync(db => db.Users.Where(x => x.Id == user.Id).Select(x => x.LastSignInAt).SingleAsync()));
    }

    [Fact]
    public async Task Disabled_user_cannot_log_in()
    {
        await using var host = await ApiTestHost.StartAsync();
        var user = await host.SignupAsync("disabled");
        await host.UpdateAsync(db => db.Users.Where(x => x.Id == user.Id), u => u.IsActive = false);

        var response = await host.Client.PostAsJsonAsync("/auth/login", new { username = "disabled", password = ApiTestHost.Password });

        await AssertErrorAsync(response, HttpStatusCode.Unauthorized, "user_disabled");
    }

    // ─── Signup ──────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("", "password123", "invalid_username")]
    [InlineData("   ", "password123", "invalid_username")]
    [InlineData("has space", "password123", "invalid_username")]
    [InlineData("bad!name", "password123", "invalid_username")]
    [InlineData("valid-name", "short", "invalid_password")]
    [InlineData("valid-name", "1234567", "invalid_password")]
    public async Task Signup_rejects_invalid_input_without_creating_a_user(string username, string password, string code)
    {
        await using var host = await ApiTestHost.StartAsync();

        var response = await host.Client.PostAsJsonAsync("/auth/signup", new { username, password });

        await AssertErrorAsync(response, HttpStatusCode.BadRequest, code);
        Assert.False(await host.WithDbAsync(db => db.Users.AnyAsync()));
    }

    [Fact]
    public async Task Signup_rejects_a_username_taken_in_another_case()
    {
        await using var host = await ApiTestHost.StartAsync();
        await host.SignupAsync("taken.name");

        var response = await host.Client.PostAsJsonAsync("/auth/signup", new { username = "Taken.Name", password = "password123" });

        await AssertErrorAsync(response, HttpStatusCode.Conflict, "username_taken");
        Assert.Equal(1, await host.WithDbAsync(db => db.Users.CountAsync()));
    }

    [Fact]
    public async Task Signup_keeps_display_case_and_stores_normalized_handle()
    {
        await using var host = await ApiTestHost.StartAsync();

        var response = await host.Client.PostAsJsonAsync("/auth/signup", new { username = " Mixed.Case ", password = "password123" });

        var tokens = await ApiTestHost.ReadTokensAsync(response);
        using var client = host.ClientFor(tokens.AccessToken);
        var me = await client.GetFromJsonAsync<JsonElement>("/auth/me");
        Assert.Equal("Mixed.Case", me.GetProperty("username").GetString());
        Assert.Equal("mixed.case", await host.WithDbAsync(db => db.Users.Select(x => x.NormalizedUsername).SingleAsync()));
    }

    [Theory]
    [InlineData(true, 30)]
    [InlineData(false, 7)]
    public async Task Remember_me_controls_refresh_session_lifetime(bool rememberMe, int days)
    {
        await using var host = await ApiTestHost.StartAsync();

        var user = await host.SignupAsync("session-user", rememberMe: rememberMe);

        var session = await host.WithDbAsync(db => db.RefreshSessions.SingleAsync(x => x.UserId == user.Id));
        Assert.Equal(rememberMe, session.RememberMe);
        Assert.InRange(session.ExpiresAt - DateTime.UtcNow, TimeSpan.FromDays(days) - TimeSpan.FromMinutes(1), TimeSpan.FromDays(days));
        Assert.DoesNotContain(user.RefreshToken, session.TokenHash);
    }

    // ─── Refresh / logout ────────────────────────────────────────────────────

    [Fact]
    public async Task Refresh_rotates_links_sessions_and_invalidates_previous_token()
    {
        await using var host = await ApiTestHost.StartAsync();
        var user = await host.SignupAsync("rotator", rememberMe: true);

        var refreshed = await ApiTestHost.ReadTokensAsync(
            await host.Client.PostAsJsonAsync("/auth/refresh", new { refreshToken = user.RefreshToken }));

        Assert.NotEqual(user.RefreshToken, refreshed.RefreshToken);
        var oldToken = await host.Client.PostAsJsonAsync("/auth/refresh", new { refreshToken = user.RefreshToken });
        await AssertErrorAsync(oldToken, HttpStatusCode.Unauthorized, "invalid_refresh");

        var sessions = await host.WithDbAsync(db => db.RefreshSessions.OrderBy(x => x.Id).ToListAsync());
        Assert.Equal(2, sessions.Count);
        Assert.NotNull(sessions[0].RevokedAt);
        Assert.Equal(sessions[1].Id, sessions[0].ReplacedBySessionId);
        Assert.True(sessions[1].IsActive);
        Assert.True(sessions[1].RememberMe); // Rotation keeps the original "remember me" choice.

        using var client = host.ClientFor(refreshed.AccessToken);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/auth/me")).StatusCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-real-token")]
    public async Task Refresh_rejects_missing_and_unknown_tokens(string refreshToken)
    {
        await using var host = await ApiTestHost.StartAsync();

        var response = await host.Client.PostAsJsonAsync("/auth/refresh", new { refreshToken });

        await AssertErrorAsync(response, HttpStatusCode.Unauthorized, "invalid_refresh");
    }

    [Fact]
    public async Task Refresh_rejects_an_expired_session()
    {
        await using var host = await ApiTestHost.StartAsync();
        var user = await host.SignupAsync("expired");
        await host.UpdateAsync(db => db.RefreshSessions, s => s.ExpiresAt = DateTime.UtcNow.AddSeconds(-1));

        var response = await host.Client.PostAsJsonAsync("/auth/refresh", new { refreshToken = user.RefreshToken });

        await AssertErrorAsync(response, HttpStatusCode.Unauthorized, "invalid_refresh");
    }

    [Fact]
    public async Task Logout_revokes_only_that_session_and_cannot_be_repeated()
    {
        await using var host = await ApiTestHost.StartAsync();
        var user = await host.SignupAsync("logout-user");
        var otherDevice = await ApiTestHost.ReadTokensAsync(
            await host.Client.PostAsJsonAsync("/auth/login", new { username = "logout-user", password = ApiTestHost.Password }));

        Assert.Equal(HttpStatusCode.OK, (await host.Client.PostAsJsonAsync("/auth/logout", new { refreshToken = user.RefreshToken })).StatusCode);

        await AssertErrorAsync(await host.Client.PostAsJsonAsync("/auth/refresh", new { refreshToken = user.RefreshToken }),
            HttpStatusCode.Unauthorized, "invalid_refresh");
        await AssertErrorAsync(await host.Client.PostAsJsonAsync("/auth/logout", new { refreshToken = user.RefreshToken }),
            HttpStatusCode.Unauthorized, "invalid_refresh");
        Assert.Equal(HttpStatusCode.OK,
            (await host.Client.PostAsJsonAsync("/auth/refresh", new { refreshToken = otherDevice.RefreshToken })).StatusCode);
    }

    // ─── Access tokens ───────────────────────────────────────────────────────

    [Fact]
    public async Task Me_returns_the_signed_in_profile_and_requires_a_token()
    {
        await using var host = await ApiTestHost.StartAsync(new() { ["Storage:MaxUploadBytes"] = "1000" });
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Client.GetAsync("/auth/me")).StatusCode);
        var user = await host.SignupAsync("reader");

        using var client = host.ClientFor(user);
        var me = await client.GetFromJsonAsync<JsonElement>("/auth/me");

        Assert.Equal(user.Id, me.GetProperty("id").GetInt32());
        Assert.Equal("reader", me.GetProperty("username").GetString());
        Assert.False(me.GetProperty("isAdmin").GetBoolean());
        Assert.True(me.GetProperty("isActive").GetBoolean());
        Assert.Equal(0, me.GetProperty("usedBytes").GetInt64());
        Assert.Equal(1000, me.GetProperty("maxUploadBytes").GetInt64());
    }

    public static TheoryData<string> ForgedTokens() => new()
    {
        "signed-with-another-key",
        "expired",
        "wrong-issuer",
        "not-a-jwt"
    };

    [Theory]
    [MemberData(nameof(ForgedTokens))]
    public async Task Forged_expired_and_malformed_access_tokens_are_rejected(string kind)
    {
        await using var host = await ApiTestHost.StartAsync();
        var user = await host.SignupAsync("victim", isAdmin: false);

        string Token(string key, string issuer, DateTime expires) => new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            issuer, "bitnest-client",
            [new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()), new Claim("admin", "true")],
            notBefore: expires.AddHours(-1), expires: expires,
            signingCredentials: new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)), SecurityAlgorithms.HmacSha256)));

        var token = kind switch
        {
            "signed-with-another-key" => Token("an-attacker-chosen-signing-key-0123456789abcdef", "bitnest", DateTime.UtcNow.AddHours(1)),
            "expired" => Token(ApiTestHost.SigningKey, "bitnest", DateTime.UtcNow.AddSeconds(-5)),
            "wrong-issuer" => Token(ApiTestHost.SigningKey, "someone-else", DateTime.UtcNow.AddHours(1)),
            _ => "garbage"
        };

        using var client = host.ClientFor(token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/admin/users")).StatusCode);
    }
}
