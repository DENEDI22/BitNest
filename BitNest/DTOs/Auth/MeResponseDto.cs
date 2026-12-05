namespace BitNest.DTOs.Auth;

public class MeResponseDto
{
    public int Id { get; set; }
    public string Username { get; set; } = string.Empty;
    public bool IsAdmin { get; set; }
    public bool IsActive { get; set; }
    public long? StorageQuotaBytes { get; set; }
    public long UsedBytes { get; set; }
    public long? MaxUploadBytes { get; set; }
}
