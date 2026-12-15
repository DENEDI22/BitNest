namespace BitNest.Sharing.Contracts;

public record PublishRequest(int FileId, int UserId, string FileName, string ContentHash, long FileSize, DateTime ExpiresAt);
public record SlotRequest(int OwnerSlotId, int UserId, string OwnerUsername, DateTime ExpiresAt, string? Description, int MaxFileCount);
/// <summary>One file of a collection link, as it was when the link was created.</summary>
public record PublishedFile(int FileId, string FileName, string ContentHash, long FileSize);
/// <summary>A download link for a fixed list of files: a snapshot of a collection. Title is the collection's name.</summary>
public record PublishCollectionRequest(int UserId, string Title, IReadOnlyList<PublishedFile> Files, DateTime ExpiresAt);
/// <param name="FileName">The file's name; for a collection link, the collection's name.</param>
/// <param name="FileCount">For a collection link, how many of its files are still shared.</param>
public record LinkResponse(int Id, int? FileId, int UserId, string? FileName, string ShareUrl,
    DateTime CreatedAt, DateTime ExpiresAt, string LinkType, string? Description, int? MaxFileCount, int UploadCount,
    int? FileCount = null);
public record IncomingResponse(Guid Id, int OwnerSlotId, string FileName, string ContentHash, long FileSize);
