namespace BitNest.Services;

/// <summary>
/// Storage limits read from configuration. A null value means "no limit".
/// </summary>
/// <param name="MaxUploadBytes">Largest single file accepted from a signed-in user (Storage:MaxUploadBytes).</param>
/// <param name="DefaultUserQuotaBytes">Quota given to newly created accounts (Storage:DefaultUserQuotaBytes).</param>
public sealed record StorageLimits(long? MaxUploadBytes, long? DefaultUserQuotaBytes)
{
    public static readonly StorageLimits Unlimited = new(null, null);

    /// <summary>Overhead allowed on top of the file itself for multipart boundaries and headers.</summary>
    public const long MultipartOverheadBytes = 1024 * 1024;

    public static StorageLimits FromConfiguration(IConfiguration configuration) => new(
        ReadOptionalLimit(configuration, "Storage:MaxUploadBytes"),
        ReadOptionalLimit(configuration, "Storage:DefaultUserQuotaBytes"));

    // 0 or an empty value disables the limit; negative values are a configuration mistake.
    private static long? ReadOptionalLimit(IConfiguration configuration, string key)
    {
        var raw = configuration[key];
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (!long.TryParse(raw, out var value) || value < 0)
            throw new InvalidOperationException($"{key} must be a non-negative number of bytes (0 = unlimited).");
        return value == 0 ? null : value;
    }
}

public sealed class StorageQuotaExceededException(long usedBytes, long quotaBytes, long requestedBytes)
    : InvalidOperationException(
        $"Storage quota exceeded: {usedBytes} of {quotaBytes} bytes used, {requestedBytes} more requested.")
{
    public long UsedBytes { get; } = usedBytes;
    public long QuotaBytes { get; } = quotaBytes;
    public long RequestedBytes { get; } = requestedBytes;
}
