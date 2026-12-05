namespace BitNest.Models;

/// <summary>
/// A flat, non-hierarchical group of files (docs/collections.md). Files and collections are many-to-many:
/// adding a file links it, it never copies it or changes who uploaded it.
/// </summary>
public class Collection
{
    public const int MaxNameLength = 200;

    public int Id { get; set; }
    public string Name { get; set; } = null!;
    public int CreatedByUserId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public User CreatedBy { get; set; } = null!;
    public List<CollectionFile> Files { get; set; } = [];
    public List<CollectionPermission> Permissions { get; set; } = [];
}

public class CollectionFile
{
    public int CollectionId { get; set; }
    public int FileId { get; set; }
    public int AddedByUserId { get; set; }
    public DateTime AddedAt { get; set; } = DateTime.UtcNow;

    public Collection Collection { get; set; } = null!;
    public FileMetadata File { get; set; } = null!;
}

/// <summary>
/// Rights the collection's creator gave another registered user. The three rights are independent: CanAdd or
/// CanRemove alone do not let the user see or download anything. The creator has every right implicitly and
/// never has a row here.
/// </summary>
public class CollectionPermission
{
    public int CollectionId { get; set; }
    public int UserId { get; set; }
    public bool CanViewDownload { get; set; }
    public bool CanAdd { get; set; }
    public bool CanRemove { get; set; }

    public Collection Collection { get; set; } = null!;
    public User User { get; set; } = null!;
}

/// <summary>Collections that files received through an upload slot are put into.</summary>
public class UploadSlotCollection
{
    public int UploadSlotOwnerId { get; set; }
    public int CollectionId { get; set; }

    public Collection Collection { get; set; } = null!;
}
