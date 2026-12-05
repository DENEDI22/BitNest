namespace BitNest.DTOs;

public class FileMetadataDTO
{
    public int Id { get; set; }
    public string FileName { get; set; } = string.Empty;
    public long Size { get; set; }

    /// <summary>True when the current user owns the file; only owners may delete it.</summary>
    public bool IsOwner { get; set; }
}
