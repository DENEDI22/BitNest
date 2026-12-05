namespace BitNest.Tests.Frontend;

// Collections on the main page (FrontEnd/main.js): browsing, uploading into, managing and deleting them.
public class CollectionsUiTests
{
    // Team: someone else's, view and remove. Inbox: add only, so no tab. Mine: own, shared with two people.
    private const string Collections = """
        [{ id: 3, name: 'Team', isCreator: false, createdBy: 'alice', canViewDownload: true, canAdd: false, canRemove: true, fileCount: 2, memberCount: 0 },
         { id: 4, name: 'Inbox', isCreator: false, createdBy: 'bob', canViewDownload: false, canAdd: true, canRemove: false, fileCount: null, memberCount: 0 },
         { id: 5, name: 'Mine', isCreator: true, createdBy: 'me', canViewDownload: true, canAdd: true, canRemove: true, fileCount: 2, memberCount: 2 }]
        """;

    private const string TeamFile = """
        [{ Id: 1, FileName: 'a.txt', Size: 1, IsOwner: false, CanDelete: true,
           Collections: [{ Id: 3, Name: 'Team', CanOpen: true, CanUnlink: true }, { Id: 9, Name: 'Secret', CanOpen: false, CanUnlink: true }] }]
        """;

    private static Task Run(string assertions, string files = "[]") => FrontendScript.Run("main",
        MainPageFileFlowTests.SignedIn(files, collections: Collections) + """
        const tabs = () => element('collectionBar').children;
        const openTab = async (index, files) => {
            tabs()[index].click();
            await tick();
            const request = pending[0];
            await respondTo('GET', '/Storage/1', 200, files);
            return request.search;
        };
        """ + assertions, persistedSession: true);

    [Fact]
    public Task Tabs_list_all_files_and_openable_collections_and_open_one() => Run("""
        assert.deepEqual(tabs().map(t => t.childNodes[0].textContent), ['All files', 'Team', 'Mine']);
        assert.deepEqual(tabs().map(t => t.querySelector('.collection-count')?.textContent ?? null), [null, '2', '2']);
        assert.equal(tabs()[0].getAttribute('aria-pressed'), 'true');
        assert.equal(hidden('collectionHeader'), true);

        assert.equal(await openTab(1, [{ Id: 1, FileName: 'a.txt', Size: 1, IsOwner: false, CanDelete: false, Collections: [] }]), '?collectionId=3');
        assert.equal(tabs()[1].getAttribute('aria-pressed'), 'true');
        assert.equal(hidden('collectionHeader'), false);
        assert.equal(element('collectionTitle').textContent, 'Team');
        assert.equal(element('collectionMeta').textContent, 'Created by alice. You can view and download, remove files.');
        assert.equal(hidden('membersButton') && hidden('renameCollectionButton') && hidden('deleteCollectionButton'), true);
        // No add right: nothing can be uploaded into it.
        assert.equal(hidden('dropZone'), true);

        assert.equal(await openTab(0, []), '');
        assert.equal(hidden('collectionHeader'), true);
        assert.equal(hidden('dropZone'), false);
        assert.equal(element('filesEmpty').textContent, 'No files here yet. Drop one above to upload it.');
        """);

    [Fact]
    public Task File_rows_link_openable_collections_and_offer_remove_inside_a_collection() => Run($$"""
        await openTab(1, {{TeamFile}});
        const row = element('fileList').children[0];
        const chips = row.querySelectorAll('.collection-chip');
        assert.deepEqual(chips.map(c => [c.tagName, c.textContent]), [['BUTTON', 'Team'], ['SPAN', 'Secret']]);
        assert.deepEqual(buttonLabels(row.querySelector('.file-controls')), ['Download', 'Share', 'Collections', 'Remove', 'Delete']);
        assert.equal(row.querySelector('.tag').textContent, 'Shared with you');

        button(row.querySelector('.file-controls'), 'Remove').click();
        await tick();
        await respondTo('DELETE', '/api/collections/3/files/1', 204);
        assert.equal(pending[0].search, '?collectionId=3');
        await respondTo('GET', '/Storage/1', 200, []);
        await respondTo('GET', '/api/collections', 200, {{Collections}});
        assert.equal(element('filesEmpty').textContent, 'This collection is empty.');
        assert.deepEqual(alerts, []);

        // A chip opens its collection.
        await openTab(0, {{TeamFile}});
        element('fileList').children[0].querySelectorAll('.collection-chip')[0].click();
        await tick();
        assert.equal(pending[0].search, '?collectionId=3');
        await respond(200, []);
        """);

    [Fact]
    public Task Upload_inside_a_collection_puts_the_file_into_it() => Run("""
        await openTab(2, []);
        assert.equal(hidden('dropZone'), false);
        assert.equal(element('uploadLimitHint').textContent, 'Up to 4 KB per file. Goes into Mine');
        assert.equal(element('collectionMeta').textContent, 'Shared with 2 people');
        assert.equal(hidden('membersButton') || hidden('renameCollectionButton') || hidden('deleteCollectionButton'), false);
        assert.equal(element('filesEmpty').textContent, 'This collection is empty. Drop a file above, or add one from All files.');

        element('fileInput').files = [fakeFile('notes.txt', 10)];
        element('fileInput').dispatch('change');
        await runTimers();
        assert.equal(xhrs[0].body.get('collectionIds'), '5');
        await respondXhr(200);
        assert.equal(pending[0].search, '?collectionId=5');
        await respondTo('GET', '/Storage/1', 200, []);
        await respondTo('GET', '/auth/me', 200, { id: 7, usedBytes: 10 });
        await respondTo('GET', '/api/collections', 200, {{Collections}});
        assert.equal(element('collectionTitle').textContent, 'Mine', 'still inside the collection');
        """.Replace("{{Collections}}", Collections));

    [Fact]
    public Task Deleting_a_file_others_can_reach_asks_first_and_names_what_is_affected() => Run("""
        const impact = { sharedCollections: ['Team'], otherSharedCollections: 1, activeShareLinks: 2 };
        confirmAnswer = false;
        deleteFile(1);
        await tick();
        await respondTo('GET', '/Storage/1/deletion-impact', 200, impact);
        assert.deepEqual(confirms, ['Delete "report.final.pdf" for everyone? This cannot be undone.\n\n' +
            'Other people can reach it through "Team" and 1 other collection. It will disappear from all of them.\n\n' +
            '2 active share links to it will stop working.']);
        assert.equal(pending.length, 0, 'cancelled: nothing is deleted');

        confirmAnswer = true;
        deleteFile(1);
        await tick();
        await respondTo('GET', '/Storage/1/deletion-impact', 200, { sharedCollections: [], otherSharedCollections: 0, activeShareLinks: 1 });
        assert.equal(confirms[1], 'Delete "report.final.pdf" for everyone? This cannot be undone.\n\n1 active share link to it will stop working.');
        await respondTo('DELETE', '/Storage/1', 204);
        await respondTo('GET', '/Storage/1', 200, []);
        await respondTo('GET', '/auth/me', 200, { id: 7, usedBytes: 0 });
        await respondTo('GET', '/api/collections', 200, []);
        """, files: MainPageFileFlowTests.TwoFiles);

    [Fact]
    public Task New_collection_is_created_and_opened() => Run("""
        element('newCollectionButton').click();
        assert.equal(element('collectionNameModal').style.display, 'flex');
        assert.equal(element('collectionNameTitle').textContent, 'New collection');
        element('saveCollectionNameBtn').click();
        await tick();
        assert.equal(element('collectionNameError').textContent, 'Give the collection a name.');
        assert.equal(pending.length, 0);

        element('collectionNameInput').value = '  Trips ';
        element('saveCollectionNameBtn').click();
        await tick();
        assert.deepEqual(JSON.parse(pending[0].options.body), { name: 'Trips' });
        await respondTo('POST', '/api/collections', 201, { id: 12, name: 'Trips', isCreator: true, canViewDownload: true, canAdd: true, canRemove: true, fileCount: 0, memberCount: 0 });
        assert.equal(element('collectionNameModal').style.display, 'none');
        assert.equal(pending[0].search, '?collectionId=12');
        await respondTo('GET', '/Storage/1', 200, []);
        await respondTo('GET', '/api/collections', 200, [{ id: 12, name: 'Trips', isCreator: true, canViewDownload: true, canAdd: true, canRemove: true, fileCount: 0, memberCount: 0 }]);
        assert.equal(element('collectionTitle').textContent, 'Trips');
        assert.equal(tabs()[1].getAttribute('aria-pressed'), 'true');
        """);

    [Fact]
    public Task Rename_shows_the_server_error_in_the_dialog() => Run("""
        await openTab(2, []);
        element('renameCollectionButton').click();
        assert.equal(element('collectionNameInput').value, 'Mine');
        element('collectionNameInput').value = 'Ours';
        element('saveCollectionNameBtn').click();
        await tick();
        await respondTo('PATCH', '/api/collections/5', 403, { message: 'Only the creator can rename this collection.' });
        assert.equal(element('collectionNameError').textContent, 'Only the creator can rename this collection.');
        assert.equal(element('collectionNameModal').style.display, 'flex');
        """);

    [Fact]
    public Task Deleting_a_non_empty_collection_warns_that_its_files_go_for_everyone() => Run("""
        await openTab(2, []);
        confirmAnswer = false;
        element('deleteCollectionButton').click();
        await tick();
        assert.match(confirms[0], /^Delete "Mine" and the 2 files in it\?/);
        assert.match(confirms[0], /deleted for everyone/);
        assert.equal(pending.length, 0);

        confirmAnswer = true;
        element('deleteCollectionButton').click();
        await tick();
        assert.equal(pending[0].search, '?confirm=true');
        await respondTo('DELETE', '/api/collections/5', 204);
        assert.equal(pending[0].search, '', 'back to all files');
        await respondTo('GET', '/Storage/1', 200, []);
        await respondTo('GET', '/auth/me', 200, { id: 7, usedBytes: 0 });
        await respondTo('GET', '/api/collections', 200, []);
        assert.equal(hidden('collectionHeader'), true);
        """);

    [Fact]
    public Task Members_rights_are_saved_on_change_and_unknown_users_are_reported() => Run("""
        await openTab(2, []);
        element('membersButton').click();
        await tick();
        await respondTo('GET', '/api/collections/5/members', 200, [{ username: 'bob', canViewDownload: true, canAdd: false, canRemove: false }]);
        assert.equal(element('membersModal').style.display, 'flex');
        const row = element('membersList').children[0];
        assert.equal(row.querySelector('.member-name').textContent, 'bob');
        const boxes = row.querySelectorAll('.member-right');
        assert.deepEqual(boxes.map(b => b.checked), [true, false, false]);

        boxes[1].checked = true;
        boxes[1].dispatch('change');
        await tick();
        assert.deepEqual(JSON.parse(pending[0].options.body), { canViewDownload: true, canAdd: true, canRemove: false });
        await respondTo('PUT', '/api/collections/5/members/bob', 204);
        await respondTo('GET', '/api/collections/5/members', 200, [{ username: 'bob', canViewDownload: true, canAdd: true, canRemove: false }]);
        await respondTo('GET', '/api/collections', 200, {{Collections}});

        element('memberUsernameInput').value = 'carol';
        element('addMemberBtn').click();
        await tick();
        assert.deepEqual(JSON.parse(pending[0].options.body), { canViewDownload: true, canAdd: false, canRemove: false });
        await respondTo('PUT', '/api/collections/5/members/carol', 404, { code: 'unknown_user', message: 'There is no user named carol.' });
        assert.equal(element('membersError').textContent, 'There is no user named carol.');
        assert.equal(element('memberUsernameInput').value, 'carol');
        """.Replace("{{Collections}}", Collections));

    [Fact]
    public Task File_dialog_offers_only_collections_the_user_can_add_to_that_lack_the_file() => Run("""
        button(element('fileList').children[0], 'Collections').click();
        assert.equal(element('fileCollectionsModal').style.display, 'flex');
        assert.equal(element('fileCollectionsFileName').textContent, 'mine.txt');
        assert.deepEqual(element('fileCollectionsList').querySelectorAll('span').map(s => s.textContent), ['Mine']);
        assert.deepEqual(element('addToCollectionSelect').children.map(o => o.textContent), ['Inbox']);
        assert.equal(element('addToCollectionSelect').value, '4');
        element('addToCollectionBtn').click();
        await tick();
        assert.deepEqual(JSON.parse(pending[0].options.body), { fileIds: [1] });
        await respondTo('POST', '/api/collections/4/files', 204);
        assert.equal(element('fileCollectionsModal').style.display, 'none');
        await respondTo('GET', '/Storage/1', 200, []);
        await respondTo('GET', '/api/collections', 200, []);
        """, files: "[{ Id: 1, FileName: 'mine.txt', Size: 1, IsOwner: true, CanDelete: true, Collections: [{ Id: 5, Name: 'Mine', CanOpen: true, CanUnlink: true }] }]");

    [Fact]
    public Task A_collection_that_is_gone_falls_back_to_all_files() => Run("""
        tabs()[1].click();
        await tick();
        await respondTo('GET', '/Storage/1', 404);
        assert.equal(pending[0].search, '');
        await respondTo('GET', '/Storage/1', 200, []);
        assert.equal(hidden('collectionHeader'), true);
        assert.equal(tabs()[0].getAttribute('aria-pressed'), 'true');
        """);
}
