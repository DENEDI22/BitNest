namespace BitNest.DTOs.Admin;

public class AdminSetQuotaRequestDto
{
    /// <summary>New quota in bytes; null removes the limit.</summary>
    public long? StorageQuotaBytes { get; set; }
}
