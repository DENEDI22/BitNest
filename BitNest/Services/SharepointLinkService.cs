using System.Net;
using BitNest.Data;
using BitNest.Models;
using BitNest.Sharing.Contracts;
using Microsoft.EntityFrameworkCore;

namespace BitNest.Services;

public sealed class SharingClient(HttpClient http)
{
    public async Task<T> GetAsync<T>(string path, CancellationToken ct = default) =>
        await http.GetFromJsonAsync<T>(path, ct) ?? throw new InvalidDataException("Empty sharing response.");

    public async Task<T> PostAsync<T>(string path, object body)
    {
        using var response = await http.PostAsJsonAsync(path, body);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>() ?? throw new InvalidDataException("Empty sharing response.");
    }

    public async Task PublishObjectAsync(string hash, Stream stream)
    {
        using var content = new StreamContent(stream);
        using var response = await http.PutAsync($"internal/objects/{hash}", content);
        response.EnsureSuccessStatusCode();
    }

    public async Task<bool> DeleteAsync(string path)
    {
        using var response = await http.DeleteAsync(path);
        if (response.StatusCode == HttpStatusCode.NotFound) return false;
        response.EnsureSuccessStatusCode();
        return true;
    }

    public Task<Stream> OpenIncomingAsync(Guid id, CancellationToken ct) =>
        http.GetStreamAsync($"internal/incoming/{id}/content", ct);

    public async Task AcknowledgeAsync(Guid id, CancellationToken ct)
    {
        using var response = await http.PostAsync($"internal/incoming/{id}/ack", null, ct);
        response.EnsureSuccessStatusCode();
    }
}

public sealed class SharepointLinkService(AppDbContext context, StorageService storage, SharingClient client)
{
    public async Task<LinkResponse> CreateLinkAsync(int fileId, int userId, DateTime expiresAt)
    {
        if (!await storage.CanAccessFileAsync(fileId, userId)) throw new UnauthorizedAccessException();
        var file = await storage.GetMetadataByIdAsync(fileId);
        await using var stream = await storage.GetDownloadStreamAsync(fileId);
        await client.PublishObjectAsync(file.ContentHash, stream);
        var result = await client.PostAsync<LinkResponse>("internal/links",
            new PublishRequest(fileId, userId, file.Name, file.ContentHash, file.Size, expiresAt));
        return result;
    }

    /// <summary>
    /// A download link for the files the collection holds now: later changes to the collection do not reach it
    /// (docs/collections.md §8). Null when the collection has no files. The caller checked the view right.
    /// </summary>
    public async Task<LinkResponse?> CreateCollectionLinkAsync(int collectionId, string collectionName, int userId, DateTime expiresAt)
    {
        var files = await context.Files.Where(AccessRules.IsLive)
            .Where(x => x.Collections.Any(cf => cf.CollectionId == collectionId))
            .OrderBy(x => x.Id)
            .Select(x => new PublishedFile(x.Id, x.Name, x.ContentHash, x.Size))
            .ToListAsync();
        if (files.Count == 0) return null;
        foreach (var hash in files.Select(x => x.ContentHash).Distinct())
        {
            var fileId = files.First(x => x.ContentHash == hash).FileId;
            await using var stream = await storage.GetDownloadStreamAsync(fileId);
            await client.PublishObjectAsync(hash, stream);
        }
        return await client.PostAsync<LinkResponse>("internal/collection-links",
            new PublishCollectionRequest(userId, collectionName, files, expiresAt));
    }

    /// <param name="collectionIds">Collections the received files go into; the caller checked the add right.</param>
    public async Task<LinkResponse> CreateUploadSlotAsync(
        int userId, DateTime expiresAt, string? description, int maxFileCount, IReadOnlyCollection<int>? collectionIds = null)
    {
        var user = await context.Users.SingleAsync(x => x.Id == userId && x.IsActive);
        // Commit ownership before publishing. Even a lost public response leaves a valid import destination.
        var owner = new UploadSlotOwner { OwnerUserId = userId };
        context.UploadSlotOwners.Add(owner);
        await context.SaveChangesAsync();
        foreach (var collectionId in (collectionIds ?? []).Distinct())
            context.UploadSlotCollections.Add(new UploadSlotCollection { UploadSlotOwnerId = owner.Id, CollectionId = collectionId });
        await context.SaveChangesAsync();
        return await client.PostAsync<LinkResponse>("internal/slots",
            new SlotRequest(owner.Id, userId, user.Username, expiresAt, description, maxFileCount));
    }

    public Task<List<LinkResponse>> GetActiveLinksForUserAsync(int userId) =>
        client.GetAsync<List<LinkResponse>>($"internal/links/{userId}");

    public Task<bool> RevokeLinkAsync(int linkId, int userId) => client.DeleteAsync($"internal/links/{linkId}/{userId}");
}
