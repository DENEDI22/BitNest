using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using BitNest.Data;
using BitNest.DTOs;
using BitNest.Models;
using BitNest.Services;
using BitNest.Sharing.Contracts;
using BitNest.Tests.Infrastructure;
using BitNest.Tests.Sharing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using static BitNest.Tests.Storage.FilesApi;

namespace BitNest.Tests.Storage;

/// <summary>
/// GET /api/files on PostgreSQL with the real migrations: ILIKE search, collation-dependent ordering, the
/// keyset cursor and the UploadedAt migration only exist there (contract §12).
/// </summary>
public class FilesApiPostgresTests
{
    private const string MigrationBeforeUploadedAt = "20261205190244_Collections";

    private static readonly string[] Sorts = ["uploaded", "name", "size", "type"];

    // ---- Access (AC-01 … AC-08) ----

    [PostgresFact]
    public async Task Every_scope_shows_only_files_the_user_may_view()
    {
        await using var host = await ApiTestHost.StartAsync(postgres: true);
        var a = await host.SignupAsync("alice");
        var b = await host.SignupAsync("bob");
        var secret = await SeedOneAsync(host, a, "secret-alice.txt");
        var shared = await SeedOneAsync(host, a, "shared-alice.pdf");
        var addOnlyFile = await SeedOneAsync(host, a, "add-only-alice.txt");
        var removeOnlyFile = await SeedOneAsync(host, a, "remove-only-alice.txt");
        var bobs = await SeedOneAsync(host, b, "bob-own.txt");
        var viewable = await host.CreateCollectionAsync(a, "viewable", shared);
        await host.SetMemberAsync(a, viewable, b);
        var addOnly = await host.CreateCollectionAsync(a, "add-only", addOnlyFile);
        await host.SetMemberAsync(a, addOnly, b, view: false, add: true);
        var removeOnly = await host.CreateCollectionAsync(a, "remove-only", removeOnlyFile);
        await host.SetMemberAsync(a, removeOnly, b, view: false, remove: true);
        using var alice = host.ClientFor(a);
        using var bob = host.ClientFor(b);

        // AC-01: never by exact name, in no scope.
        foreach (var query in new[] { "scope=unsorted", "scope=all", $"scope=collection&collectionId={viewable}" })
            Assert.Empty(await AllIdsAsync(bob, $"{query}&q=secret-alice.txt"));
        // AC-02: through the collection and all, not as unsorted.
        Assert.Equal([shared], await AllIdsAsync(bob, "scope=all&q=shared"));
        Assert.Equal([shared], await AllIdsAsync(bob, $"scope=collection&collectionId={viewable}&q=shared"));
        Assert.Empty(await AllIdsAsync(bob, "scope=unsorted&q=shared"));
        // AC-03: add or remove rights alone show nothing.
        Assert.Equal(new[] { bobs, shared }.Order(), (await AllIdsAsync(bob, "scope=all")).Order());
        foreach (var collection in new[] { addOnly, removeOnly })
            Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(bob, $"/api/files?scope=collection&collectionId={collection}")).Status);
        // The owner sees everything in all, and the shared file is no longer unsorted for her.
        Assert.Equal(new[] { secret, shared, addOnlyFile, removeOnlyFile }.Order(), (await AllIdsAsync(alice, "scope=all")).Order());
        Assert.Equal([secret], await AllIdsAsync(alice, "scope=unsorted"));

        // AC-04: losing the right, deleting the file or the collection removes it from every scope.
        await host.SetMemberAsync(a, viewable, b, view: false);
        Assert.Equal([bobs], await AllIdsAsync(bob, "scope=all"));
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(bob, $"/api/files?scope=collection&collectionId={viewable}")).Status);
        await host.SetMemberAsync(a, viewable, b);
        Assert.Equal(new[] { bobs, shared }.Order(), (await AllIdsAsync(bob, "scope=all")).Order());
        Assert.Equal(HttpStatusCode.NoContent, (await alice.DeleteAsync($"/Storage/{shared}")).StatusCode);
        Assert.Equal([bobs], await AllIdsAsync(bob, "scope=all"));
        Assert.Empty(await AllIdsAsync(bob, $"scope=collection&collectionId={viewable}"));
        var another = await SeedOneAsync(host, a, "another.txt");
        var doomed = await host.CreateCollectionAsync(a, "doomed", another);
        await host.SetMemberAsync(a, doomed, b);
        Assert.Equal(new[] { bobs, another }.Order(), (await AllIdsAsync(bob, "scope=all")).Order());
        Assert.Equal(HttpStatusCode.NoContent, (await alice.DeleteAsync($"/api/collections/{doomed}?confirm=true")).StatusCode);
        Assert.Equal([bobs], await AllIdsAsync(bob, "scope=all"));
        Assert.DoesNotContain(another, await AllIdsAsync(alice, "scope=all"));
    }

    [PostgresFact]
    public async Task Unsorted_and_all_match_the_old_listing_including_flags_and_collections()
    {
        await using var host = await ApiTestHost.StartAsync(postgres: true);
        var user = await host.SignupAsync("user");
        var other = await host.SignupAsync("other");
        var own = await SeedAsync(host, user, Enumerable.Range(0, 70).Select(i => new Seed($"own-{i}.txt", i)).ToArray());
        var others = await SeedAsync(host, other, Enumerable.Range(0, 5).Select(i => new Seed($"other-{i}.txt")).ToArray());
        // Mine in my own collection; mine and theirs in their collection I may view and remove from; mine in
        // one of theirs I may only add to (stays unsorted for me, canOpen=false); theirs in a hidden one.
        await host.CreateCollectionAsync(user, "B mine", own[0], own[1]);
        var theirs = await host.CreateCollectionAsync(other, "A theirs", others[0], others[1]);
        await host.SetMemberAsync(other, theirs, user, view: true, add: true, remove: true);
        var addOnly = await host.CreateCollectionAsync(other, "C add-only", others[2]);
        await host.SetMemberAsync(other, addOnly, user, view: false, add: true);
        using (var client = host.ClientFor(user))
        {
            Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync($"/api/collections/{theirs}/files", new { fileIds = new[] { own[1], own[2] } })).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync($"/api/collections/{addOnly}/files", new { fileIds = new[] { own[3] } })).StatusCode);
        }
        await host.CreateCollectionAsync(other, "hidden", others[3]);
        using var userClient = host.ClientFor(user);

        async Task<List<FileMetadataDTO>> OldAsync(string query)
        {
            var all = new List<FileMetadataDTO>();
            for (var page = 1; ; page++)
            {
                var items = (await userClient.GetFromJsonAsync<List<FileMetadataDTO>>($"/Storage/{page}{query}"))!;
                all.AddRange(items);
                if (items.Count < 50) return all;
            }
        }

        // AC-07
        var oldUnsorted = await OldAsync("?unsorted=true");
        Assert.Equal(67, oldUnsorted.Count);
        Assert.Equal(oldUnsorted.Select(f => f.Id).Order(), (await AllIdsAsync(userClient, "scope=unsorted")).Order());

        // AC-08: same flags and collections, field names aside.
        var oldAll = (await OldAsync("")).ToDictionary(f => f.Id);
        var items = (await AllPagesAsync(userClient, "scope=all")).SelectMany(p => p.GetProperty("items").EnumerateArray()).ToList();
        Assert.Equal(oldAll.Keys.Order(), items.Select(i => i.GetProperty("id").GetInt32()).Order());
        Assert.Equal(72, items.Count);
        foreach (var item in items)
        {
            var old = oldAll[item.GetProperty("id").GetInt32()];
            Assert.Equal(old.FileName, item.GetProperty("fileName").GetString());
            Assert.Equal(old.Size, item.GetProperty("size").GetInt64());
            Assert.Equal(old.IsOwner, item.GetProperty("isOwner").GetBoolean());
            Assert.Equal(old.CanDelete, item.GetProperty("canDelete").GetBoolean());
            Assert.Equal(old.Collections.Select(c => (c.Id, c.Name, c.CanOpen, c.CanUnlink)),
                item.GetProperty("collections").EnumerateArray().Select(c => (c.GetProperty("id").GetInt32(),
                    c.GetProperty("name").GetString()!, c.GetProperty("canOpen").GetBoolean(), c.GetProperty("canUnlink").GetBoolean())));
        }
        var mixed = items.Single(i => i.GetProperty("id").GetInt32() == own[1]).GetProperty("collections");
        Assert.Equal(["A theirs", "B mine"], mixed.EnumerateArray().Select(c => c.GetProperty("name").GetString()));
        var closed = items.Single(i => i.GetProperty("id").GetInt32() == own[3]).GetProperty("collections").EnumerateArray().Single();
        Assert.Equal((false, true), (closed.GetProperty("canOpen").GetBoolean(), closed.GetProperty("canUnlink").GetBoolean()));
        var theirsFile = items.Single(i => i.GetProperty("id").GetInt32() == others[0]);
        Assert.Equal((false, true), (theirsFile.GetProperty("isOwner").GetBoolean(), theirsFile.GetProperty("canDelete").GetBoolean()));
    }

    // ---- Search (AC-10 … AC-14) ----

    [PostgresFact]
    public async Task Search_matches_every_word_case_insensitively_and_literally()
    {
        await using var host = await ApiTestHost.StartAsync(postgres: true);
        var user = await host.SignupAsync("searcher");
        var names = new[]
        {
            "bericht.pdf", "Über.txt", "100%.txt", "a_b.txt", "ab.txt", "back\\slash.txt", "Bericht_Q4.pdf",
            "Bericht_Q3.pdf", "x.pdf", "axb.txt", "Mixed Case Name.DOCX"
        };
        var ids = (await SeedAsync(host, user, names.Select(n => new Seed(n)).ToArray()))
            .Zip(names).ToDictionary(x => x.Second, x => x.First);
        using var client = host.ClientFor(user);
        async Task<string[]> Find(string q) => (await AllIdsAsync(client, "scope=all&q=" + Uri.EscapeDataString(q)))
            .Select(id => ids.Single(x => x.Value == id).Key).Order(StringComparer.Ordinal).ToArray();

        Assert.Equal(["Bericht_Q3.pdf", "Bericht_Q4.pdf", "bericht.pdf"], await Find("BERICHT"));
        Assert.Equal(["Über.txt"], await Find("über"));
        Assert.Equal(["Über.txt"], await Find("Ü"));
        Assert.Equal(["100%.txt"], await Find("%"));
        Assert.Equal(["Bericht_Q3.pdf", "Bericht_Q4.pdf", "a_b.txt"], await Find("_"));
        Assert.Equal(["a_b.txt"], await Find("a_b"));
        Assert.Equal(["back\\slash.txt"], await Find("\\"));
        Assert.Equal(["back\\slash.txt"], await Find("k\\s"));
        Assert.Equal(["Bericht_Q4.pdf"], await Find("bericht q4"));
        Assert.Equal(["Bericht_Q4.pdf"], await Find("  q4" + (char)0xA0 + "  BERICHT "));
        Assert.Equal(["Bericht_Q3.pdf", "Bericht_Q4.pdf", "bericht.pdf", "x.pdf"], await Find("pdf"));
        Assert.Equal(["Mixed Case Name.DOCX"], await Find("case name.docx"));
        Assert.Empty(await Find("bericht q5"));
        // NFC: a decomposed query finds the composed name.
        Assert.Equal(["Über.txt"], await Find("U" + (char)0x308 + "ber"));

        var all = await AllIdsAsync(client, "scope=all");
        Assert.Equal(names.Length, all.Count);
        Assert.Equal(all, await AllIdsAsync(client, "scope=all&q="));
        Assert.Equal(all, await AllIdsAsync(client, "scope=all&q=%20%20"));
        Assert.Equal(HttpStatusCode.BadRequest, (await GetAsync(client, "/api/files?scope=all&q=" + new string('x', 201))).Status);
        Assert.Empty(await AllIdsAsync(client, "scope=all&q=" + new string('x', 200)));
    }

    // ---- Type and extension (AC-20 … AC-22) ----

    [PostgresFact]
    public async Task Type_and_extension_filters_use_the_normalized_extension()
    {
        await using var host = await ApiTestHost.StartAsync(postgres: true);
        var user = await host.SignupAsync("typist");
        var names = new[] { "Report.PDF", "notes.pdf", "scan", "photo.JPG", "clip.mp4", "archive.tar.gz", "weird.äö", "data.unknownext", "dot." };
        var ids = (await SeedAsync(host, user, names.Select(n => new Seed(n)).ToArray()))
            .Zip(names).ToDictionary(x => x.Second, x => x.First);
        using var client = host.ClientFor(user);
        async Task<string[]> Find(string query) => (await AllIdsAsync(client, "scope=all&" + query))
            .Select(id => ids.Single(x => x.Value == id).Key).Order(StringComparer.Ordinal).ToArray();

        // AC-20
        foreach (var ext in new[] { ".PDF", "pdf", "PDF", ".pdf" })
            Assert.Equal(["Report.PDF", "notes.pdf"], await Find("ext=" + ext));
        var items = (await OkAsync(client, "/api/files?scope=all&limit=100")).GetProperty("items").EnumerateArray()
            .ToDictionary(i => i.GetProperty("fileName").GetString()!, i => (i.GetProperty("extension").GetString(), i.GetProperty("type").GetString()));
        Assert.Equal(("pdf", "document"), items["Report.PDF"]);
        Assert.Equal(("jpg", "image"), items["photo.JPG"]);
        Assert.Equal(("gz", "archive"), items["archive.tar.gz"]);
        Assert.Equal(("äö", "other"), items["weird.äö"]);
        Assert.Equal(("unknownext", "other"), items["data.unknownext"]);
        // AC-21
        Assert.Equal(("", "other"), items["scan"]);
        Assert.Equal(("", "other"), items["dot."]);
        Assert.Equal(["data.unknownext", "dot.", "scan", "weird.äö"], await Find("type=other"));
        Assert.Empty(await Find("ext=scan"));
        Assert.Equal(["data.unknownext"], await Find("ext=unknownext"));
        // AC-22
        Assert.Equal(["clip.mp4", "photo.JPG"], await Find("type=image,video"));
        Assert.Equal(["clip.mp4", "photo.JPG"], await Find("type=image&type=video"));
        Assert.Equal(["Report.PDF", "clip.mp4", "notes.pdf", "photo.JPG"], await Find("type=image&type=document,video"));
        Assert.Empty(await Find("type=image&ext=pdf"));
        Assert.Equal(["Report.PDF", "archive.tar.gz", "notes.pdf"], await Find("ext=pdf,gz"));
        Assert.Equal(["archive.tar.gz", "data.unknownext", "dot.", "scan", "weird.äö"], await Find("type=archive,other"));
        Assert.Equal(["Report.PDF"], await Find("type=document&q=report"));
    }

    // ---- Upload time (AC-30 … AC-34, AC-40) ----

    [PostgresFact]
    public async Task Date_filters_are_half_open_and_skip_unknown_times()
    {
        await using var host = await ApiTestHost.StartAsync(postgres: true);
        var user = await host.SignupAsync("dates");
        var dec1 = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var ids = await SeedAsync(host, user,
            new Seed("at-dec-1", UploadedAt: dec1),
            new Seed("just-before", UploadedAt: dec1.AddTicks(-10)),
            new Seed("unknown-1"),
            new Seed("dec-2", UploadedAt: dec1.AddDays(1)),
            new Seed("unknown-2"),
            new Seed("also-dec-1", UploadedAt: dec1));
        var (atDec1, justBefore, unknown1, dec2, unknown2, alsoDec1) = (ids[0], ids[1], ids[2], ids[3], ids[4], ids[5]);
        using var client = host.ClientFor(user);

        // AC-31, AC-32
        Assert.Equal([dec2, alsoDec1, atDec1], await AllIdsAsync(client, $"uploadedFrom={Utc(2026, 12, 1)}"));
        Assert.Equal([justBefore], await AllIdsAsync(client, $"uploadedTo={Utc(2026, 12, 1)}"));
        Assert.Equal([alsoDec1, atDec1], await AllIdsAsync(client, $"uploadedFrom={Utc(2026, 12, 1)}&uploadedTo={Utc(2026, 12, 2)}"));
        Assert.Equal([justBefore], await AllIdsAsync(client, "uploadedFrom=2026-11-30T23:59:59.999999Z&uploadedTo=2026-12-01T00:00:00.000Z"));

        // AC-40: newest first, unknown times last in both directions, ordered among themselves by id.
        Assert.Equal([dec2, alsoDec1, atDec1, justBefore, unknown2, unknown1], await AllIdsAsync(client, "", 2));
        Assert.Equal([justBefore, atDec1, alsoDec1, dec2, unknown1, unknown2], await AllIdsAsync(client, "sort=uploaded&order=asc", 2));

        var first = (await OkAsync(client, "/api/files?limit=100")).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal("2026-12-02T00:00:00Z", first[0].GetProperty("uploadedAt").GetString());
        Assert.Equal("2026-11-30T23:59:59.999999Z", first[3].GetProperty("uploadedAt").GetString());
        Assert.Equal(JsonValueKind.Null, first[4].GetProperty("uploadedAt").ValueKind);
    }

    [PostgresFact]
    public async Task Uploads_through_the_api_record_their_time_to_the_microsecond()
    {
        await using var host = await ApiTestHost.StartAsync(postgres: true);
        var user = await host.SignupAsync("timer");
        var before = DateTime.UtcNow;
        var id = await host.UploadFileAsync(user, "now.txt");
        var after = DateTime.UtcNow;
        using var client = host.ClientFor(user);

        var stored = await host.WithDbAsync(db => db.Files.Where(f => f.Id == id).Select(f => f.UploadedAt).SingleAsync());
        Assert.InRange(stored!.Value, before.AddSeconds(-5), after.AddSeconds(5));
        var shown = (await OkAsync(client, "/api/files")).GetProperty("items")[0].GetProperty("uploadedAt").GetString()!;
        Assert.EndsWith("Z", shown);
        Assert.Equal(stored.Value, DateTime.Parse(shown, null, System.Globalization.DateTimeStyles.RoundtripKind));
    }

    [PostgresFact]
    public async Task Guest_uploads_get_the_import_time()
    {
        await using var fixture = new SharingFixture();
        await fixture.InitializeAsync();
        await using var db = fixture.PrivateDb();
        var owner = new User { Username = "owner", NormalizedUsername = "owner", PasswordHash = "private-secret" };
        db.Users.Add(owner);
        await db.SaveChangesAsync();
        var slot = await new SharepointLinkService(db, fixture.Storage(db), fixture.Client)
            .CreateUploadSlotAsync(owner.Id, DateTime.UtcNow.AddHours(1), null, 1, []);
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(Encoding.UTF8.GetBytes("guest upload")), "formFile", "guest.txt");
        (await fixture.Public.PostAsync($"api/share/{new Uri(slot.ShareUrl).Query["?token=".Length..]}/upload", form))
            .EnsureSuccessStatusCode();
        var incoming = Assert.Single(await fixture.Client.GetAsync<List<IncomingResponse>>("internal/incoming"));

        var before = DateTime.UtcNow;
        await using (var importDb = fixture.PrivateDb())
            await new SharingImporter(importDb, fixture.Storage(importDb), fixture.Client).ImportAsync(incoming, default);
        var after = DateTime.UtcNow;

        await using var check = fixture.PrivateDb();
        var uploadedAt = (await check.Files.SingleAsync()).UploadedAt;
        Assert.InRange(uploadedAt!.Value, before.AddSeconds(-5), after.AddSeconds(5));
    }

    [PostgresFact]
    public async Task Migration_leaves_existing_files_without_upload_time_and_rolls_back()
    {
        var database = "api_test_" + Guid.NewGuid().ToString("N");
        var connection = await PostgresTestServer.CreateDatabaseAsync(database);
        try
        {
            await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection).Options);
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(MigrationBeforeUploadedAt);
            await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO "Files" ("Name", "Extention", "Size", "ContentHash", "IsUploaded", "IsDeleted")
                VALUES ('old-1.txt', '.txt', 1, 'aa', true, false), ('old-2', '', 2, 'bb', true, false)
                """);

            await migrator.MigrateAsync();
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
            Assert.Equal(2, await Scalar(db, """SELECT COUNT(*)::int AS "Value" FROM "Files" WHERE "UploadedAt" IS NULL"""));
            Assert.Equal(1, await Scalar(db, """
                SELECT COUNT(*)::int AS "Value" FROM information_schema.columns
                WHERE table_name = 'Files' AND column_name = 'UploadedAt' AND is_nullable = 'YES'
                  AND column_default IS NULL AND data_type = 'timestamp with time zone'
                """));

            // AC-34
            await migrator.MigrateAsync(MigrationBeforeUploadedAt);
            Assert.Equal(0, await Scalar(db, """
                SELECT COUNT(*)::int AS "Value" FROM information_schema.columns
                WHERE table_name = 'Files' AND column_name = 'UploadedAt'
                """));
            Assert.Equal(2, await Scalar(db, """SELECT COUNT(*)::int AS "Value" FROM "Files" """));
            await migrator.MigrateAsync();
            Assert.Equal(2, await Scalar(db, """SELECT COUNT(*)::int AS "Value" FROM "Files" WHERE "UploadedAt" IS NULL"""));
        }
        finally
        {
            await PostgresTestServer.DropDatabaseAsync(database);
        }

        static Task<int> Scalar(AppDbContext db, string sql) => db.Database.SqlQueryRaw<int>(sql).SingleAsync();
    }

    // ---- Sorting and paging (AC-40 … AC-46) ----

    private static Seed[] Mixed(int count) => Enumerable.Range(0, count).Select(i =>
    {
        var extensions = new[] { ".png", ".PDF", ".mp4", "", ".gz", ".xyz", ".csv", ".txt" };
        // Repeated names (differing in case), sizes and times force the id tie-breaker; every 4th file has no time.
        var name = (i % 3 == 0 ? "File-" : "file-") + (i % 40).ToString("00") + extensions[i % extensions.Length];
        DateTime? uploadedAt = i % 4 == 0 ? null
            : new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(i % 30).AddTicks(i % 5 == 0 ? 1234560 : 0);
        return new Seed(name, i % 7, uploadedAt);
    }).ToArray();

    /// <summary>The expected order, straight from SQL as the contract states it.</summary>
    private static Task<List<int>> ExpectedOrderAsync(ApiTestHost host, TestUser owner, string sort, string order)
    {
        var keys = sort switch
        {
            "uploaded" => $"(\"UploadedAt\" IS NULL) ASC, \"UploadedAt\" {order}, \"Id\" {order}",
            "name" => $"lower(\"Name\") {order}, \"Id\" {order}",
            "size" => $"\"Size\" {order}, \"Id\" {order}",
            _ => $"""
                 CASE lower(ltrim("Extention", '.')) WHEN 'png' THEN 0 WHEN 'mp4' THEN 1 WHEN 'pdf' THEN 3 WHEN 'txt' THEN 3
                   WHEN 'csv' THEN 4 WHEN 'gz' THEN 6 ELSE 7 END {order},
                 lower(ltrim("Extention", '.')) {order}, lower("Name") {order}, "Id" {order}
                 """
        };
        var sql = "SELECT \"Id\" AS \"Value\" FROM \"Files\" WHERE \"OwnerUserId\" = {0} AND NOT \"IsDeleted\" ORDER BY " + keys;
        return host.WithDbAsync(db => db.Database.SqlQueryRaw<int>(sql, owner.Id).ToListAsync());
    }

    [PostgresFact]
    public async Task Every_sort_and_order_pages_through_all_files_exactly_once_in_database_order()
    {
        await using var host = await ApiTestHost.StartAsync(postgres: true);
        var user = await host.SignupAsync("pager");
        var ids = await SeedAsync(host, user, Mixed(120));
        using var client = host.ClientFor(user);

        foreach (var sort in Sorts)
        {
            var byOrder = new Dictionary<string, List<JsonElement>>();
            foreach (var order in new[] { "asc", "desc" })
            {
                var query = $"scope=all&sort={sort}&order={order}";
                var pages = await AllPagesAsync(client, query, 50);
                Assert.Equal([50, 50, 20], pages.Select(p => p.GetProperty("items").GetArrayLength()));
                Assert.All(pages.Take(2), p => Assert.True(p.GetProperty("hasMore").GetBoolean()));
                Assert.False(pages[2].GetProperty("hasMore").GetBoolean());
                Assert.Equal(JsonValueKind.Null, pages[2].GetProperty("nextCursor").ValueKind);

                var paged = pages.SelectMany(Ids).ToList();
                Assert.Equal(ids.Order(), paged.Order());
                Assert.Equal(await ExpectedOrderAsync(host, user, sort, order), paged);
                // A different limit on the same cursors gives the same sequence.
                Assert.Equal(paged, await AllIdsAsync(client, query, 100, 20));
                Assert.Equal(paged, await AllIdsAsync(client, query, 7, 100));
                byOrder[order] = pages.SelectMany(p => p.GetProperty("items").EnumerateArray()).ToList();
            }

            var asc = byOrder["asc"].Select(i => i.GetProperty("id").GetInt32()).ToList();
            var desc = byOrder["desc"].Select(i => i.GetProperty("id").GetInt32()).ToList();
            if (sort == "uploaded")
            {
                // Dated files reverse, unknown ones stay last (reversed among themselves by id).
                var dated = byOrder["asc"].TakeWhile(i => i.GetProperty("uploadedAt").ValueKind != JsonValueKind.Null).Count();
                Assert.Equal(90, dated);
                Assert.Equal(asc.Take(dated).Reverse(), desc.Take(dated));
                Assert.Equal(asc.Skip(dated).Reverse(), desc.Skip(dated));
            }
            else
            {
                // AC-41, AC-42
                Assert.Equal(asc.AsEnumerable().Reverse(), desc);
            }
            if (sort == "type")
            {
                var ranks = byOrder["asc"].Select(i => FileTypes.Categories.ToList()
                    .FindIndex(c => c.Type == i.GetProperty("type").GetString())).ToList();
                Assert.Equal(ranks.Order(), ranks);
                Assert.Equal(["image", "video", "document", "spreadsheet", "archive", "other"],
                    byOrder["asc"].Select(i => i.GetProperty("type").GetString()).Distinct());
            }
        }
    }

    [PostgresFact]
    public async Task Last_page_is_detected_without_an_extra_empty_page()
    {
        await using var host = await ApiTestHost.StartAsync(postgres: true);
        var user = await host.SignupAsync("exact");
        await SeedAsync(host, user, Mixed(50));
        using var client = host.ClientFor(user);

        foreach (var sort in Sorts)
        {
            var page = await OkAsync(client, $"/api/files?sort={sort}&limit=50");
            Assert.Equal(50, page.GetProperty("items").GetArrayLength());
            Assert.False(page.GetProperty("hasMore").GetBoolean());
            Assert.Equal(JsonValueKind.Null, page.GetProperty("nextCursor").ValueKind);
        }
        await SeedAsync(host, user, Mixed(1));
        Assert.Equal([50, 1], (await AllPagesAsync(client, "", 50)).Select(p => p.GetProperty("items").GetArrayLength()));
        Assert.Equal("""{"items":[],"nextCursor":null,"hasMore":false}""",
            (await GetAsync(client, "/api/files?q=nothing-matches")).Raw);
    }

    [PostgresFact]
    public async Task Changes_between_pages_cause_no_duplicates_or_gaps()
    {
        await using var host = await ApiTestHost.StartAsync(postgres: true);
        var user = await host.SignupAsync("stable");
        await SeedAsync(host, user, Mixed(120));
        using var client = host.ClientFor(user);

        foreach (var sort in Sorts)
        foreach (var order in new[] { "asc", "desc" })
        {
            var query = $"scope=all&sort={sort}&order={order}";
            var first = await OkAsync(client, $"/api/files?{query}&limit=50");
            var seen = Ids(first);
            var expectedRest = (await ExpectedOrderAsync(host, user, sort, order)).Skip(50).ToList();

            // Delete the anchor, another file already shown and one not yet shown; add new files.
            var deleted = new[] { seen[^1], seen[0], expectedRest[10] };
            await host.UpdateAsync(db => db.Files.Where(f => deleted.Contains(f.Id)), f => f.IsDeleted = true);
            var added = await SeedAsync(host, user, new Seed("000-new.txt", 3, DateTime.UtcNow), new Seed("zzz-new.bin", 3));

            var rest = new List<int>();
            var cursor = NextCursor(first);
            while (cursor != null)
            {
                var page = await OkAsync(client, $"/api/files?{query}&limit=30&cursor={cursor}");
                rest.AddRange(Ids(page));
                cursor = NextCursor(page);
            }

            Assert.Empty(seen.Intersect(rest));
            Assert.Equal(rest.Count, rest.Distinct().Count());
            // Every remaining file after the anchor, in order; new files only where the order puts them.
            Assert.Equal(expectedRest.Where(id => !deleted.Contains(id)), rest.Where(id => !added.Contains(id)));
            await host.UpdateAsync(db => db.Files.Where(f => deleted.Contains(f.Id)), f => f.IsDeleted = false);
            await host.UpdateAsync(db => db.Files.Where(f => added.Contains(f.Id)), f => f.IsDeleted = true);
        }
    }

    [PostgresFact]
    public async Task Cursors_only_continue_the_listing_they_came_from()
    {
        await using var host = await ApiTestHost.StartAsync(postgres: true);
        var user = await host.SignupAsync("cursor-user");
        var other = await host.SignupAsync("cursor-other");
        await SeedAsync(host, user, Mixed(10));
        var othersFiles = await SeedAsync(host, other, Mixed(10));
        using var client = host.ClientFor(user);
        using var otherClient = host.ClientFor(other);

        async Task<string> CursorOf(string query) => NextCursor(await OkAsync(client, $"/api/files?{query}&limit=2"))!;
        async Task<string?> Code(string query)
        {
            var (status, body, _) = await GetAsync(client, "/api/files?" + query);
            return status == HttpStatusCode.OK ? null : body.GetProperty("code").GetString();
        }

        var byName = await CursorOf("scope=all&sort=name");
        Assert.Equal("cursor_mismatch", await Code($"scope=all&sort=size&cursor={byName}"));
        Assert.Equal("cursor_mismatch", await Code($"scope=all&sort=name&order=desc&cursor={byName}"));
        Assert.Equal("cursor_mismatch", await Code($"scope=unsorted&sort=name&cursor={byName}"));
        Assert.Equal("cursor_mismatch", await Code($"scope=all&sort=name&type=image&cursor={byName}"));
        Assert.Null(await Code($"scope=all&sort=name&limit=7&cursor={byName}"));
        Assert.Null(await Code($"scope=all&sort=name&order=asc&cursor={byName}"));
        var searched = await CursorOf("scope=all&sort=name&q=file");
        Assert.Equal("cursor_mismatch", await Code($"scope=all&sort=name&q=fil&cursor={searched}"));
        Assert.Null(await Code($"scope=all&sort=name&q=%20file%20&cursor={searched}"));
        var dated = await CursorOf($"uploadedFrom={Utc(2026, 11, 1)}");
        Assert.Equal("cursor_mismatch", await Code($"uploadedFrom={Utc(2026, 11, 2)}&cursor={dated}"));
        Assert.Equal("invalid_cursor", await Code("cursor=garbage!"));

        // A-5: a cursor carries no rights; another user continuing it only gets their own files.
        var continued = await OkAsync(otherClient, $"/api/files?scope=all&sort=name&cursor={byName}");
        Assert.All(Ids(continued), id => Assert.Contains(id, othersFiles));
    }

    [PostgresFact]
    public async Task Collection_scope_lists_only_that_collection_for_members()
    {
        await using var host = await ApiTestHost.StartAsync(postgres: true);
        var owner = await host.SignupAsync("col-owner");
        var member = await host.SignupAsync("col-member");
        var inside = await SeedAsync(host, owner, new Seed("in-1.png"), new Seed("in-2.pdf"), new Seed("in-3.png"));
        await SeedOneAsync(host, owner, "outside.png");
        var memberOwn = await SeedOneAsync(host, member, "member.png");
        var collection = await host.CreateCollectionAsync(owner, "photos", inside.ToArray());
        await host.SetMemberAsync(owner, collection, member, view: true, add: true);
        using (var memberClient = host.ClientFor(member))
            Assert.Equal(HttpStatusCode.NoContent, (await memberClient.PostAsJsonAsync($"/api/collections/{collection}/files",
                new { fileIds = new[] { memberOwn } })).StatusCode);
        using var client = host.ClientFor(member);

        var all = await AllIdsAsync(client, $"scope=collection&collectionId={collection}&sort=name", 2);
        Assert.Equal([.. inside, memberOwn], all);
        Assert.Equal([inside[0], inside[2], memberOwn], await AllIdsAsync(client, $"scope=collection&collectionId={collection}&sort=name&type=image", 1));
        Assert.Equal([inside[0]], await AllIdsAsync(client, $"scope=collection&collectionId={collection}&q=in-1"));
        var flags = (await OkAsync(client, $"/api/files?scope=collection&collectionId={collection}&sort=name")).GetProperty("items")[0];
        Assert.Equal((false, false), (flags.GetProperty("isOwner").GetBoolean(), flags.GetProperty("canDelete").GetBoolean()));
    }
}
