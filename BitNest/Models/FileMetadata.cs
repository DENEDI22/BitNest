namespace BitNest.Models;

public class FileMetadata
{
    public int Id { get; set; }
    public string Name { get; set; } = null!;
    public string Extention { get; set; } = null!;
    public long Size { get; set; }
    public string ContentHash { get; set; } = string.Empty;
    public bool IsUploaded { get; set; } = false;
    public bool IsDeleted { get; set; } = false;
    /// <summary>The uploading user (UploadedByUserId in docs/collections.md): always has full rights on the file.
    /// For guest uploads through an upload slot this is the slot's creator.</summary>
    public int? OwnerUserId { get; set; }
    public Guid? IncomingUploadId { get; set; }
    /// <summary>When the file was stored, set by <see cref="Services.StorageService.UploadFile"/>. Null for files
    /// uploaded before the column existed: their upload time is unknown and must not be guessed.</summary>
    public DateTime? UploadedAt { get; set; }

    public List<CollectionFile> Collections { get; set; } = [];
    public User? OwnerUser { get; set; }
}
