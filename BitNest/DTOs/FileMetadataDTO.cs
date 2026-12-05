namespace BitNest.DTOs;

public class FileMetadataDTO
{
    public int Id { get; set; }
    public string FileName { get; set; } = string.Empty;
    public long Size { get; set; }

    /// <summary>True when the current user uploaded the file.</summary>
    public bool IsOwner { get; set; }

    /// <summary>True when the current user may delete the file globally (uploader, or a remove right).</summary>
    public bool CanDelete { get; set; }

    /// <summary>
    /// The collections the file is in that the current user knows of. The uploader sees every one of them,
    /// even collections they cannot open.
    /// </summary>
    public List<FileCollectionDTO> Collections { get; set; } = [];
}

public class FileCollectionDTO
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;

    /// <summary>The current user may open the collection and see its other files.</summary>
    public bool CanOpen { get; set; }

    /// <summary>The current user may take this file out of the collection.</summary>
    public bool CanUnlink { get; set; }
}
