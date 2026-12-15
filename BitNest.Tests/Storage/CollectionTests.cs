using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using BitNest.DTOs;
using BitNest.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace BitNest.Tests.Storage;

/// <summary>Collections and the access model of docs/collections.md, through the HTTP API.</summary>
public class CollectionTests
{
    private static async Task<List<FileMetadataDTO>> ListAsync(ApiTestHost host, TestUser user, int? collectionId = null)
    {
        using var client = host.ClientFor(user);
        var response = await client.GetAsync("/Storage/1" + (collectionId is { } id ? $"?collectionId={id}" : ""));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<List<FileMetadataDTO>>())!;
    }

    private static async Task<List<JsonElement>> CollectionsOf(ApiTestHost host, TestUser user)
    {
        using var client = host.ClientFor(user);
        return (await client.GetFromJsonAsync<List<JsonElement>>("/api/collections"))!;
    }

    private static async Task<HttpStatusCode> StatusAsync(ApiTestHost host, TestUser user, HttpMethod method, string path, object? body = null)
    {
        using var client = host.ClientFor(user);
        using var request = new HttpRequestMessage(method, path) { Content = body == null ? null : JsonContent.Create(body) };
        return (await client.SendAsync(request)).StatusCode;
    }

    private static async Task<HttpResponseMessage> UploadIntoAsync(ApiTestHost host, TestUser user, string fileName, params int[] collectionIds)
    {
        using var content = new MultipartFormDataContent();
        content.Add(new ByteArrayContent(Encoding.UTF8.GetBytes("content of " + fileName)), "formFile", fileName);
        foreach (var id in collectionIds) content.Add(new StringContent(id.ToString()), "collectionIds");
        using var client = host.ClientFor(user);
        return await client.PostAsync("/Storage", content);
    }

    private static IEnumerable<string> RevocationsSent(ApiTestHost host) =>
        host.Sharing.Requests.Where(r => r.StartsWith("DELETE internal/files/"));

    [Fact]
    public async Task Creator_creates_lists_and_renames_collections_others_cannot()
    {
        await using var host = await ApiTestHost.StartAsync();
        var alice = await host.SignupAsync("alice");
        var bob = await host.SignupAsync("bob");
        var carol = await host.SignupAsync("carol");
        var id = await host.CreateCollectionAsync(alice, "Holiday");
        await host.SetMemberAsync(alice, id, bob, view: true);

        var listed = Assert.Single(await CollectionsOf(host, alice));
        Assert.Equal(("Holiday", true, "alice", 0, 1),
            (listed.GetProperty("name").GetString(), listed.GetProperty("isCreator").GetBoolean(),
             listed.GetProperty("createdBy").GetString(), listed.GetProperty("fileCount").GetInt32(),
             listed.GetProperty("memberCount").GetInt32()));
        Assert.Empty(await CollectionsOf(host, carol));

        Assert.Equal(HttpStatusCode.NoContent, await StatusAsync(host, alice, HttpMethod.Patch, $"/api/collections/{id}", new { name = " Trip 2026 " }));
        Assert.Equal("Trip 2026", Assert.Single(await CollectionsOf(host, bob)).GetProperty("name").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, await StatusAsync(host, bob, HttpMethod.Patch, $"/api/collections/{id}", new { name = "Mine" }));
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(host, carol, HttpMethod.Patch, $"/api/collections/{id}", new { name = "Mine" }));
        Assert.Equal(HttpStatusCode.BadRequest, await StatusAsync(host, alice, HttpMethod.Patch, $"/api/collections/{id}", new { name = "  " }));
        Assert.Equal(HttpStatusCode.BadRequest, await StatusAsync(host, alice, HttpMethod.Post, "/api/collections", new { name = new string('x', 201) }));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusAsync(host, bob, HttpMethod.Delete, $"/api/collections/{id}"));
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(host, carol, HttpMethod.Delete, $"/api/collections/{id}"));
    }

    [Fact]
    public async Task View_right_covers_files_added_later_and_ends_with_revocation_unless_another_collection_grants_it()
    {
        await using var host = await ApiTestHost.StartAsync();
        var alice = await host.SignupAsync("alice");
        var bob = await host.SignupAsync("bob");
        var first = await host.UploadFileAsync(alice, "first.txt");
        var later = await host.UploadFileAsync(alice, "later.txt");
        var photos = await host.CreateCollectionAsync(alice, "Photos", first);
        await host.SetMemberAsync(alice, photos, bob, view: true);

        Assert.Equal([first], (await ListAsync(host, bob)).Select(f => f.Id));
        using (var client = host.ClientFor(alice))
            await client.PostAsJsonAsync($"/api/collections/{photos}/files", new { fileIds = new[] { later } });
        var bobFiles = await ListAsync(host, bob, photos);
        Assert.Equal([first, later], bobFiles.Select(f => f.Id));
        Assert.All(bobFiles, f => Assert.False(f.IsOwner || f.CanDelete));
        Assert.Equal([(photos, "Photos", true, false)],
            bobFiles[0].Collections.Select(c => (c.Id, c.Name, c.CanOpen, c.CanUnlink)));
        using (var client = host.ClientFor(bob))
            Assert.Equal("test content", await client.GetStringAsync($"/Storage/download/{later}"));

        // A second collection keeps the first file visible after the first collection is revoked.
        var backup = await host.CreateCollectionAsync(alice, "Backup", first);
        await host.SetMemberAsync(alice, backup, bob, view: true);
        Assert.Equal(HttpStatusCode.NoContent, await StatusAsync(host, alice, HttpMethod.Delete, $"/api/collections/{photos}/members/bob"));

        Assert.Equal([first], (await ListAsync(host, bob)).Select(f => f.Id));
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(host, bob, HttpMethod.Get, $"/Storage/download/{later}"));
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(host, bob, HttpMethod.Get, $"/Storage/1?collectionId={photos}"));
        Assert.Equal(["Backup"], (await CollectionsOf(host, bob)).Select(c => c.GetProperty("name").GetString()));
    }

    [Fact]
    public async Task Add_or_remove_rights_alone_do_not_reveal_the_collection_contents()
    {
        await using var host = await ApiTestHost.StartAsync();
        var alice = await host.SignupAsync("alice");
        var bob = await host.SignupAsync("bob");
        var secret = await host.UploadFileAsync(alice, "secret.txt");
        var inbox = await host.CreateCollectionAsync(alice, "Inbox", secret);
        await host.SetMemberAsync(alice, inbox, bob, view: false, add: true, remove: true);

        Assert.Empty(await ListAsync(host, bob));
        var summary = Assert.Single(await CollectionsOf(host, bob));
        Assert.Equal(JsonValueKind.Null, summary.GetProperty("fileCount").ValueKind);
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(host, bob, HttpMethod.Get, $"/Storage/1?collectionId={inbox}"));
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(host, bob, HttpMethod.Get, $"/Storage/download/{secret}"));
        // The remove right only reaches files the user can see some other way.
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(host, bob, HttpMethod.Delete, $"/Storage/{secret}"));
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(host, bob, HttpMethod.Delete, $"/api/collections/{inbox}/files/{secret}"));
        Assert.Empty(RevocationsSent(host));

        // The add right does allow uploading into the collection, and the uploader keeps the file.
        var response = await UploadIntoAsync(host, bob, "contribution.txt", inbox);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var contribution = Assert.Single(await ListAsync(host, bob));
        Assert.True(contribution.IsOwner && contribution.CanDelete);
        Assert.Equal([(inbox, false, true)], contribution.Collections.Select(c => (c.Id, c.CanOpen, c.CanUnlink)));
        Assert.Equal(["secret.txt", "contribution.txt"], (await ListAsync(host, alice, inbox)).Select(f => f.FileName));
    }

    [Fact]
    public async Task Files_can_be_added_only_if_visible_and_only_with_the_add_right()
    {
        await using var host = await ApiTestHost.StartAsync();
        var alice = await host.SignupAsync("alice");
        var bob = await host.SignupAsync("bob");
        var aliceFile = await host.UploadFileAsync(alice, "alice.txt");
        var bobFile = await host.UploadFileAsync(bob, "bob.txt");
        var viewOnly = await host.CreateCollectionAsync(alice, "View only");
        await host.SetMemberAsync(alice, viewOnly, bob, view: true);
        var bobs = await host.CreateCollectionAsync(bob, "Bob's");

        Assert.Equal(HttpStatusCode.Forbidden, await StatusAsync(host, bob, HttpMethod.Post, $"/api/collections/{viewOnly}/files", new { fileIds = new[] { bobFile } }));
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(host, bob, HttpMethod.Post, $"/api/collections/{bobs}/files", new { fileIds = new[] { aliceFile } }));
        Assert.Equal(HttpStatusCode.BadRequest, await StatusAsync(host, bob, HttpMethod.Post, $"/api/collections/{bobs}/files", new { fileIds = Array.Empty<int>() }));
        Assert.Equal(HttpStatusCode.Forbidden, (await UploadIntoAsync(host, bob, "nope.txt", viewOnly)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await UploadIntoAsync(host, alice, "nope.txt", bobs)).StatusCode);
        Assert.False(await host.WithDbAsync(db => db.Files.AnyAsync(f => f.Name == "nope.txt")));

        // Re-sharing: a file Bob can see through Alice's collection may go into Bob's own collection.
        using (var client = host.ClientFor(alice))
            await client.PostAsJsonAsync($"/api/collections/{viewOnly}/files", new { fileIds = new[] { aliceFile } });
        Assert.Equal(HttpStatusCode.NoContent, await StatusAsync(host, bob, HttpMethod.Post, $"/api/collections/{bobs}/files", new { fileIds = new[] { aliceFile, aliceFile } }));
        Assert.Equal(HttpStatusCode.NoContent, await StatusAsync(host, bob, HttpMethod.Post, $"/api/collections/{bobs}/files", new { fileIds = new[] { aliceFile } }));
        Assert.Equal([aliceFile], (await ListAsync(host, bob, bobs)).Select(f => f.Id));
        // Alice sees that her file is in Bob's collection even though she cannot open it.
        var aliceView = Assert.Single(await ListAsync(host, alice));
        Assert.Equal([("Bob's", false, true), ("View only", true, true)],
            aliceView.Collections.Select(c => (c.Name, c.CanOpen, c.CanUnlink)));
    }

    [Fact]
    public async Task Uploader_keeps_their_file_after_losing_access_and_can_take_it_out_of_the_collection()
    {
        await using var host = await ApiTestHost.StartAsync();
        var alice = await host.SignupAsync("alice");
        var bob = await host.SignupAsync("bob");
        var aliceFile = await host.UploadFileAsync(alice, "alice.txt");
        var team = await host.CreateCollectionAsync(alice, "Team", aliceFile);
        await host.SetMemberAsync(alice, team, bob, view: true, add: true);
        Assert.Equal(HttpStatusCode.OK, (await UploadIntoAsync(host, bob, "bob.txt", team)).StatusCode);
        var bobFile = await host.WithDbAsync(db => db.Files.Where(f => f.Name == "bob.txt").Select(f => f.Id).SingleAsync());

        Assert.Equal(HttpStatusCode.NoContent, await StatusAsync(host, alice, HttpMethod.Delete, $"/api/collections/{team}/members/bob"));

        var bobView = Assert.Single(await ListAsync(host, bob));
        Assert.Equal((bobFile, true, true), (bobView.Id, bobView.IsOwner, bobView.CanDelete));
        Assert.Equal([("Team", false, true)], bobView.Collections.Select(c => (c.Name, c.CanOpen, c.CanUnlink)));
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(host, bob, HttpMethod.Get, $"/Storage/1?collectionId={team}"));
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(host, bob, HttpMethod.Delete, $"/api/collections/{team}/files/{aliceFile}"));

        Assert.Equal(HttpStatusCode.NoContent, await StatusAsync(host, bob, HttpMethod.Delete, $"/api/collections/{team}/files/{bobFile}"));
        Assert.Empty(Assert.Single(await ListAsync(host, bob)).Collections);
        Assert.Equal([aliceFile], (await ListAsync(host, alice)).Select(f => f.Id));
    }

    [Fact]
    public async Task Remove_right_takes_files_out_and_deletes_them_globally_whoever_uploaded_them()
    {
        await using var host = await ApiTestHost.StartAsync();
        var alice = await host.SignupAsync("alice");
        var bob = await host.SignupAsync("bob");
        var carol = await host.SignupAsync("carol");
        var unlinked = await host.UploadFileAsync(alice, "unlinked.txt");
        var deleted = await host.UploadFileAsync(alice, "deleted.txt");
        var shared = await host.CreateCollectionAsync(alice, "Shared", unlinked, deleted);
        await host.SetMemberAsync(alice, shared, bob, view: true, remove: true);
        await host.SetMemberAsync(alice, shared, carol, view: true);
        var other = await host.CreateCollectionAsync(alice, "Other", deleted);

        Assert.True((await ListAsync(host, bob)).All(f => f.CanDelete));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusAsync(host, carol, HttpMethod.Delete, $"/api/collections/{shared}/files/{unlinked}"));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusAsync(host, carol, HttpMethod.Delete, $"/Storage/{deleted}"));

        // Taking a file out of a collection leaves the file alone.
        Assert.Equal(HttpStatusCode.NoContent, await StatusAsync(host, bob, HttpMethod.Delete, $"/api/collections/{shared}/files/{unlinked}"));
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(host, bob, HttpMethod.Delete, $"/api/collections/{shared}/files/{unlinked}"));
        Assert.Equal([unlinked, deleted], (await ListAsync(host, alice)).Select(f => f.Id));

        // A global delete removes the file for everyone and from every collection.
        Assert.Equal(HttpStatusCode.NoContent, await StatusAsync(host, bob, HttpMethod.Delete, $"/Storage/{deleted}"));
        Assert.Equal([$"DELETE internal/files/{deleted}"], RevocationsSent(host));
        Assert.Equal([unlinked], (await ListAsync(host, alice)).Select(f => f.Id));
        Assert.Empty(await ListAsync(host, alice, other));
        Assert.False(await host.WithDbAsync(db => db.CollectionFiles.AnyAsync(x => x.FileId == deleted)));
    }

    [Fact]
    public async Task Deleting_a_non_empty_collection_needs_confirmation_and_deletes_every_file_in_it()
    {
        await using var host = await ApiTestHost.StartAsync();
        var alice = await host.SignupAsync("alice");
        var bob = await host.SignupAsync("bob");
        var aliceFile = await host.UploadFileAsync(alice, "alice.txt");
        var keep = await host.UploadFileAsync(alice, "keep.txt");
        var doomed = await host.CreateCollectionAsync(alice, "Doomed", aliceFile);
        await host.SetMemberAsync(alice, doomed, bob, view: true, add: true);
        Assert.Equal(HttpStatusCode.OK, (await UploadIntoAsync(host, bob, "bob.txt", doomed)).StatusCode);
        var bobFile = await host.WithDbAsync(db => db.Files.Where(f => f.Name == "bob.txt").Select(f => f.Id).SingleAsync());
        var elsewhere = await host.CreateCollectionAsync(alice, "Elsewhere", aliceFile, keep);
        using var client = host.ClientFor(alice);

        var refused = await client.DeleteAsync($"/api/collections/{doomed}");
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        var body = await refused.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(("confirmation_required", 2), (body.GetProperty("code").GetString(), body.GetProperty("fileCount").GetInt32()));
        Assert.Empty(RevocationsSent(host));

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/collections/{doomed}?confirm=true")).StatusCode);
        Assert.Equal([$"DELETE internal/files/{aliceFile}", $"DELETE internal/files/{bobFile}"], RevocationsSent(host).Order());
        Assert.Empty(await ListAsync(host, bob));
        Assert.Equal([keep], (await ListAsync(host, alice)).Select(f => f.Id));
        Assert.Equal(["Elsewhere"], (await CollectionsOf(host, alice)).Select(c => c.GetProperty("name").GetString()));
        Assert.False(await host.WithDbAsync(db => db.CollectionPermissions.AnyAsync(x => x.CollectionId == doomed)));

        // An empty collection goes without confirmation and touches no file.
        var empty = await host.CreateCollectionAsync(alice, "Empty");
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/collections/{empty}")).StatusCode);
        Assert.Equal(2, RevocationsSent(host).Count());
        Assert.Equal([keep], (await ListAsync(host, alice, elsewhere)).Select(f => f.Id));
    }

    [Fact]
    public async Task Deletion_impact_names_shared_collections_and_counts_public_links()
    {
        await using var host = await ApiTestHost.StartAsync();
        var alice = await host.SignupAsync("alice");
        var bob = await host.SignupAsync("bob");
        var carol = await host.SignupAsync("carol");
        var file = await host.UploadFileAsync(alice, "file.txt");
        var lonely = await host.UploadFileAsync(alice, "lonely.txt");
        await host.CreateCollectionAsync(alice, "Private", file, lonely);
        var team = await host.CreateCollectionAsync(alice, "Team", file);
        await host.SetMemberAsync(alice, team, bob, view: true, remove: true);
        var carols = await host.CreateCollectionAsync(carol, "Carol's");
        await host.SetMemberAsync(carol, carols, bob, add: true);
        using (var bobClient = host.ClientFor(bob))
            await bobClient.PostAsJsonAsync($"/api/collections/{carols}/files", new { fileIds = new[] { file } });
        var hidden = await host.CreateCollectionAsync(carol, "Hidden from Bob");
        using (var aliceClient = host.ClientFor(alice))
            await aliceClient.PostAsJsonAsync($"/api/collections/{team}/files", new { fileIds = new[] { file } });
        await host.SetMemberAsync(alice, team, carol, view: true, add: true);
        using (var carolClient = host.ClientFor(carol))
            await carolClient.PostAsJsonAsync($"/api/collections/{hidden}/files", new { fileIds = new[] { file } });
        host.Sharing.ActiveLinks[file] = 2;

        async Task<JsonElement> Impact(TestUser user, int id)
        {
            using var client = host.ClientFor(user);
            return await client.GetFromJsonAsync<JsonElement>($"/Storage/{id}/deletion-impact");
        }

        var forAlice = await Impact(alice, file);
        Assert.Equal(["Carol's", "Hidden from Bob", "Team"], forAlice.GetProperty("sharedCollections").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal((0, 2), (forAlice.GetProperty("otherSharedCollections").GetInt32(), forAlice.GetProperty("activeShareLinks").GetInt32()));
        var forBob = await Impact(bob, file);
        Assert.Equal(["Carol's", "Team"], forBob.GetProperty("sharedCollections").EnumerateArray().Select(x => x.GetString()));
        // Alice's private collection and Carol's hidden one: other people's, unknown to Bob.
        Assert.Equal(2, forBob.GetProperty("otherSharedCollections").GetInt32());
        var forLonely = await Impact(alice, lonely);
        Assert.Equal((0, 0, 0), (forLonely.GetProperty("sharedCollections").GetArrayLength(),
            forLonely.GetProperty("otherSharedCollections").GetInt32(), forLonely.GetProperty("activeShareLinks").GetInt32()));
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(host, carol, HttpMethod.Get, $"/Storage/{lonely}/deletion-impact"));
    }

    [Fact]
    public async Task Unsorted_lists_own_files_in_no_collection_the_user_can_open()
    {
        await using var host = await ApiTestHost.StartAsync();
        var alice = await host.SignupAsync("alice");
        var bob = await host.SignupAsync("bob");
        var loose = await host.UploadFileAsync(alice, "loose.txt");
        var sorted = await host.UploadFileAsync(alice, "sorted.txt");
        var inboxed = await host.UploadFileAsync(alice, "inboxed.txt");
        var shared = await host.UploadFileAsync(bob, "bobs.txt");
        await host.CreateCollectionAsync(alice, "Mine", sorted);
        // Bob's inbox: Alice may only add to it, so her file there stays in her Unsorted.
        var inbox = await host.CreateCollectionAsync(bob, "Inbox");
        await host.SetMemberAsync(bob, inbox, alice, view: false, add: true);
        Assert.Equal(HttpStatusCode.NoContent,
            await StatusAsync(host, alice, HttpMethod.Post, $"/api/collections/{inbox}/files", new { fileIds = new[] { inboxed } }));
        // Bob's file reaches Alice only through a collection, so it is never unsorted for her.
        await host.ShareAsync(bob, shared, alice);

        using var client = host.ClientFor(alice);
        var unsorted = (await client.GetFromJsonAsync<List<FileMetadataDTO>>("/Storage/1?unsorted=true"))!;
        Assert.Equal(new[] { loose, inboxed }, unsorted.Select(f => f.Id).Order());
        Assert.Equal(4, (await ListAsync(host, alice)).Count);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/Storage/1?unsorted=true&collectionId=1")).StatusCode);
    }

    [Fact]
    public async Task Collection_links_need_the_view_right_and_files_to_share()
    {
        await using var host = await ApiTestHost.StartAsync();
        var alice = await host.SignupAsync("alice");
        var bob = await host.SignupAsync("bob");
        var carol = await host.SignupAsync("carol");
        var file = await host.UploadFileAsync(alice, "a.txt");
        var full = await host.CreateCollectionAsync(alice, "Full", file);
        var empty = await host.CreateCollectionAsync(alice, "Empty");
        await host.SetMemberAsync(alice, full, bob, view: false, add: true);
        var expires = DateTime.UtcNow.AddHours(1);
        var path = "/api/sharepoint/collection-links";

        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(host, bob, HttpMethod.Post, path, new { collectionId = full, expiresAt = expires }));
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(host, carol, HttpMethod.Post, path, new { collectionId = full, expiresAt = expires }));
        Assert.Equal(HttpStatusCode.BadRequest, await StatusAsync(host, alice, HttpMethod.Post, path, new { collectionId = empty, expiresAt = expires }));
        Assert.Equal(HttpStatusCode.BadRequest, await StatusAsync(host, alice, HttpMethod.Post, path,
            new { collectionId = full, expiresAt = DateTime.UtcNow.AddMinutes(-1) }));
        Assert.DoesNotContain(host.Sharing.Requests, r => r.Contains("collection-links") || r.StartsWith("PUT internal/objects"));
    }

    [Fact]
    public async Task Members_are_managed_by_username_and_only_by_the_creator()
    {
        await using var host = await ApiTestHost.StartAsync();
        var alice = await host.SignupAsync("alice");
        var bob = await host.SignupAsync("bob");
        var id = await host.CreateCollectionAsync(alice, "Team");
        using var client = host.ClientFor(alice);

        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync($"/api/collections/{id}/members/BOB",
            new { canViewDownload = false, canAdd = true, canRemove = false })).StatusCode);
        var members = await client.GetFromJsonAsync<List<JsonElement>>($"/api/collections/{id}/members");
        Assert.Equal(("bob", false, true, false), (members![0].GetProperty("username").GetString(),
            members[0].GetProperty("canViewDownload").GetBoolean(), members[0].GetProperty("canAdd").GetBoolean(),
            members[0].GetProperty("canRemove").GetBoolean()));

        var unknown = await client.PutAsJsonAsync($"/api/collections/{id}/members/nobody", new { canViewDownload = true });
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal("unknown_user", (await unknown.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync($"/api/collections/{id}/members/alice", new { canViewDownload = true })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, await StatusAsync(host, bob, HttpMethod.Get, $"/api/collections/{id}/members"));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusAsync(host, bob, HttpMethod.Put, $"/api/collections/{id}/members/bob", new { canViewDownload = true }));

        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync($"/api/collections/{id}/members/bob",
            new { canViewDownload = false, canAdd = false, canRemove = false })).StatusCode);
        Assert.Empty((await client.GetFromJsonAsync<List<JsonElement>>($"/api/collections/{id}/members"))!);
        Assert.Empty(await CollectionsOf(host, bob));
    }

    [PostgresFact]
    public async Task Collection_flow_works_on_postgres()
    {
        await using var host = await ApiTestHost.StartAsync(postgres: true);
        var alice = await host.SignupAsync("alice");
        var bob = await host.SignupAsync("bob");
        var aliceFile = await host.UploadFileAsync(alice, "alice.txt");
        var team = await host.CreateCollectionAsync(alice, "Team", aliceFile);
        await host.SetMemberAsync(alice, team, bob, view: true, add: true, remove: true);
        Assert.Equal(HttpStatusCode.OK, (await UploadIntoAsync(host, bob, "bob.txt", team)).StatusCode);

        var bobFiles = await ListAsync(host, bob, team);
        Assert.Equal([("alice.txt", false, true), ("bob.txt", true, true)], bobFiles.Select(f => (f.FileName, f.IsOwner, f.CanDelete)));
        Assert.Equal(["Team"], bobFiles[0].Collections.Select(c => c.Name));
        Assert.Equal(2, Assert.Single(await CollectionsOf(host, bob)).GetProperty("fileCount").GetInt32());
        using (var client = host.ClientFor(bob))
            Assert.Equal(0, (await client.GetFromJsonAsync<JsonElement>($"/Storage/{aliceFile}/deletion-impact")).GetProperty("otherSharedCollections").GetInt32());

        Assert.Equal(HttpStatusCode.NoContent, await StatusAsync(host, bob, HttpMethod.Delete, $"/Storage/{aliceFile}"));
        Assert.Equal(HttpStatusCode.NoContent, await StatusAsync(host, alice, HttpMethod.Delete, $"/api/collections/{team}?confirm=true"));
        Assert.Empty(await ListAsync(host, alice));
        Assert.Empty(await ListAsync(host, bob));
    }
}
