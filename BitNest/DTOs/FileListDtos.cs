namespace BitNest.DTOs;

/// <summary>A page of GET /api/files. nextCursor is null exactly when hasMore is false.</summary>
public sealed record FileListPageDto(IReadOnlyList<FileListItemDto> Items, string? NextCursor, bool HasMore);

/// <summary>
/// A file in GET /api/files. Extension is lower case without the dot ("" if none) and Type its category.
/// UploadedAt is null for files stored before upload times were recorded.
/// </summary>
public sealed record FileListItemDto(int Id, string FileName, string Extension, string Type, long Size,
    DateTime? UploadedAt, bool IsOwner, bool CanDelete, IReadOnlyList<FileCollectionDTO> Collections);

public sealed record FileTypeCategoryDto(string Type, IReadOnlyList<string> Extensions);

public sealed record FileTypesDto(IReadOnlyList<FileTypeCategoryDto> Categories);
