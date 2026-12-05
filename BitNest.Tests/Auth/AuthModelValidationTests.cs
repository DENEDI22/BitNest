using BitNest.Models;
using BitNest.Services;

namespace BitNest.Tests.Auth;

public class AuthModelValidationTests
{
    [Theory]
    [InlineData("Alice.User", "alice.user")]
    [InlineData("  bob  ", "bob")]
    [InlineData("MIXED_case-1", "mixed_case-1")]
    public void Username_is_normalized_to_a_trimmed_lowercase_handle(string input, string expected)
    {
        Assert.Equal(expected, User.NormalizeUsername(input));
    }

    [Fact]
    public void Password_must_be_at_least_8_characters()
    {
        var hasher = new PasswordHasher();

        Assert.Throws<ArgumentException>(() => hasher.Hash("1234567"));
        Assert.True(hasher.Verify("12345678", hasher.Hash("12345678")));
    }

    [Fact]
    public void Hash_is_salted_and_verifies_only_the_original_password()
    {
        var hasher = new PasswordHasher();

        var first = hasher.Hash("long-enough-password");
        var second = hasher.Hash("long-enough-password");

        Assert.NotEqual(first, second);
        Assert.DoesNotContain("long-enough-password", first);
        Assert.True(hasher.Verify("long-enough-password", first));
        Assert.True(hasher.Verify("long-enough-password", second));
        Assert.False(hasher.Verify("long-enough-passwor", first));
        Assert.False(hasher.Verify("Long-enough-password", first));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("plain-text-password")]
    [InlineData("v2.150000.c2FsdA==.a2V5")]
    [InlineData("v1.not-a-number.c2FsdA==.a2V5")]
    [InlineData("v1.150000.***.a2V5")]
    [InlineData("v1.150000.c2FsdA==")]
    public void Malformed_or_unknown_hashes_never_verify(string storedHash)
    {
        Assert.False(new PasswordHasher().Verify("plain-text-password", storedHash));
    }

    [Fact]
    public void Verification_uses_the_iteration_count_stored_in_the_hash()
    {
        var hasher = new PasswordHasher();
        var parts = hasher.Hash("long-enough-password").Split('.');
        var key = Convert.FromBase64String(parts[3]);
        var weaker = System.Security.Cryptography.Rfc2898DeriveBytes.Pbkdf2("long-enough-password",
            Convert.FromBase64String(parts[2]), 1000, System.Security.Cryptography.HashAlgorithmName.SHA256, key.Length);

        // An older, cheaper hash must keep working after the default iteration count is raised.
        Assert.True(hasher.Verify("long-enough-password", $"v1.1000.{parts[2]}.{Convert.ToBase64String(weaker)}"));
        Assert.False(hasher.Verify("long-enough-password", $"v1.1000.{parts[2]}.{parts[3]}"));
    }

    [Fact]
    public void Dummy_hash_is_well_formed_but_matches_no_ordinary_password()
    {
        var hasher = new PasswordHasher();

        Assert.StartsWith("v1.", hasher.DummyHash);
        Assert.False(hasher.Verify("password123", hasher.DummyHash));
        Assert.False(hasher.Verify("", hasher.DummyHash));
    }

    [Fact]
    public void Refresh_session_is_active_only_while_unrevoked_and_unexpired()
    {
        var now = DateTime.UtcNow;

        Assert.True(new RefreshSession { TokenHash = "a", ExpiresAt = now.AddMinutes(5) }.IsActive);
        Assert.False(new RefreshSession { TokenHash = "b", ExpiresAt = now.AddMinutes(5), RevokedAt = now }.IsActive);
        Assert.False(new RefreshSession { TokenHash = "c", ExpiresAt = now.AddMinutes(-1) }.IsActive);
    }
}
