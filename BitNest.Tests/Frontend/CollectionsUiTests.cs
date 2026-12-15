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
        const tabs = () => element('collectionBar').querySelectorAll('.collection-tab');
        const items = () => element('collectionBar').children;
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
        assert.deepEqual(tabs().map(t => t.querySelector('.collection-name').textContent), ['Unsorted', 'Team', 'Mine']);
        // Only the creator manages a collection, so only Mine has a menu.
        assert.deepEqual(items().map(i => i.querySelector('.menu-trigger') !== null), [false, false, true]);
        assert.deepEqual(tabs().map(t => t.querySelector('.collection-count')?.textContent ?? null), [null, '2', '2']);
        assert.equal(tabs()[0].getAttribute('aria-pressed'), 'true');
        assert.equal(hidden('collectionHeader'), true);

        assert.equal(await openTab(1, [{ Id: 1, FileName: 'a.txt', Size: 1, IsOwner: false, CanDelete: false, Collections: [] }]), '?collectionId=3');
        assert.equal(tabs()[1].getAttribute('aria-pressed'), 'true');
        assert.equal(hidden('collectionHeader'), false);
        assert.equal(element('collectionTitle').textContent, 'Team');
        assert.equal(element('collectionMeta').textContent, 'Created by alice. You can view and download, remove files.');
        assert.equal(hidden('collectionMenuButton'), true);
        // No add right: nothing can be uploaded into it.
        assert.equal(hidden('dropZone'), true);

        assert.equal(await openTab(0, []), '?unsorted=true');
        assert.equal(hidden('collectionHeader'), true);
        assert.equal(hidden('dropZone'), false);
        assert.equal(element('filesEmpty').textContent, 'No unsorted files. Drop one above to upload it.');
        """);

    [Fact]
    public Task File_rows_link_openable_collections_and_offer_remove_inside_a_collection() => Run($$"""
        await openTab(1, {{TeamFile}});
        const row = element('fileList').children[0];
        const chips = row.querySelectorAll('.collection-chip');
        assert.deepEqual(chips.map(c => [c.tagName, c.textContent]), [['BUTTON', 'Team'], ['SPAN', 'Secret']]);
        assert.deepEqual(menuLabels(row), ['Download', 'Share', 'Collections', 'Remove from collection', 'Delete']);
        assert.equal(row.querySelector('.tag').textContent, 'Shared with you');

        action(row, 'Remove from collection').click();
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
        assert.equal(hidden('collectionMenuButton'), false);
        assert.deepEqual(menuLabels(element('collectionHeader')), ['Members', 'Rename', 'Delete collection']);
        assert.equal(element('filesEmpty').textContent, 'This collection is empty. Drop a file above, or drag one here from Unsorted.');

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
        assert.equal(element('collectionDownloadLinkButton').disabled, true, 'an empty collection has nothing to share');
        """);

    [Fact]
    public Task Rename_shows_the_server_error_in_the_dialog() => Run("""
        // From the sidebar, without opening the collection first.
        action(items()[2], 'Rename').click();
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
        action(element('collectionHeader'), 'Delete collection').click();
        await tick();
        assert.match(confirms[0], /^Delete "Mine" and the 2 files in it\?/);
        assert.match(confirms[0], /deleted for everyone/);
        assert.equal(pending.length, 0);

        confirmAnswer = true;
        action(element('collectionHeader'), 'Delete collection').click();
        await tick();
        assert.equal(pending[0].search, '?confirm=true');
        await respondTo('DELETE', '/api/collections/5', 204);
        assert.equal(pending[0].search, '?unsorted=true', 'back to Unsorted');
        await respondTo('GET', '/Storage/1', 200, []);
        await respondTo('GET', '/auth/me', 200, { id: 7, usedBytes: 0 });
        await respondTo('GET', '/api/collections', 200, []);
        assert.equal(hidden('collectionHeader'), true);
        """);

    [Fact]
    public Task Deleting_a_collection_from_the_sidebar_keeps_the_open_view() => Run("""
        await openTab(1, []);
        action(items()[2], 'Delete collection').click();
        await tick();
        assert.match(confirms[0], /^Delete "Mine"/);
        await respondTo('DELETE', '/api/collections/5', 204);
        assert.equal(pending[0].search, '?collectionId=3', 'still inside Team');
        await respondTo('GET', '/Storage/1', 200, []);
        await respondTo('GET', '/auth/me', 200, { id: 7, usedBytes: 0 });
        await respondTo('GET', '/api/collections', 200, {{Collections}});
        assert.equal(element('collectionTitle').textContent, 'Team');
        """.Replace("{{Collections}}", Collections));

    [Fact]
    public Task Members_rights_are_saved_on_change_and_unknown_users_are_reported() => Run("""
        // A right click on the collection in the sidebar opens the same menu.
        items()[2].dispatch('contextmenu', { clientX: 10, clientY: 10 });
        button(element('actionMenu'), 'Members').click();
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
        action(element('fileList').children[0], 'Collections').click();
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

    // A file in Team (which the user can take it out of), in no other collection.
    private const string DraggableFile = """
        [{ Id: 1, FileName: 'a.txt', Size: 1, IsOwner: true, CanDelete: true,
           Collections: [{ Id: 3, Name: 'Team', CanOpen: true, CanUnlink: true }] }]
        """;

    [Fact]
    public Task Dragging_a_file_onto_a_collection_adds_it_there() => Run($$"""
        const row = element('fileList').children[0];
        assert.equal(row.getAttribute('draggable'), 'true');
        const transfer = dragTransfer();
        row.dispatch('dragstart', { dataTransfer: transfer });
        await runTimers();
        assert.equal(transfer.data['application/x-bitnest-file'], '1');
        // Mine takes it; Team already has it and gives no add right anyway.
        assert.deepEqual(items().map(i => i.classList.contains('drop-target')), [false, false, true]);
        assert.equal(element('dropZone').classList.contains('remove-mode'), false, 'no collection is open');

        let accepted = false;
        items()[1].dispatch('dragover', { preventDefault() { accepted = true; } });
        assert.equal(accepted, false, 'Team refuses the drop');
        items()[2].dispatch('dragover', { dataTransfer: transfer, preventDefault() { accepted = true; } });
        assert.equal(accepted, true);
        assert.equal(transfer.allows(), true, `dropEffect ${transfer.dropEffect} is not in effectAllowed ${transfer.effectAllowed}`);
        assert.equal(items()[2].classList.contains('drag-over'), true);

        items()[2].dispatch('drop');
        row.dispatch('dragend');
        assert.equal(items()[2].classList.contains('drop-target'), false);
        await tick();
        assert.deepEqual(JSON.parse(pending[0].options.body), { fileIds: [1] });
        await respondTo('POST', '/api/collections/5/files', 204);
        await respondTo('GET', '/Storage/1', 200, []);
        await respondTo('GET', '/api/collections', 200, {{Collections}});
        assert.deepEqual(alerts, []);
        """.Replace("{{Collections}}", Collections), files: DraggableFile);

    [Fact]
    public Task Inside_a_collection_the_upload_field_takes_a_dragged_file_out_of_it() => Run($$"""
        await openTab(1, {{DraggableFile}});
        assert.equal(hidden('dropZone'), true, 'no add right on Team');
        const row = element('fileList').children[0];
        row.dispatch('dragstart', { dataTransfer: dragTransfer() });
        assert.equal(hidden('dropZone'), true, 'the page does not move during dragstart');
        await runTimers();
        assert.equal(hidden('dropZone'), false);
        assert.equal(element('dropZone').classList.contains('remove-mode'), true);
        assert.equal(element('dropZoneRemoveText').textContent, 'Remove from collection');

        // Let go anywhere else: nothing happens and the field goes back to how it was.
        row.dispatch('dragend');
        assert.equal(hidden('dropZone'), true);
        assert.equal(element('dropZone').classList.contains('remove-mode'), false);
        assert.equal(pending.length, 0);

        const transfer = dragTransfer();
        row.dispatch('dragstart', { dataTransfer: transfer });
        await runTimers();
        let accepted = false;
        element('dropZone').dispatch('dragover', { dataTransfer: transfer, preventDefault() { accepted = true; } });
        assert.equal(accepted, true);
        assert.equal(transfer.allows(), true, `dropEffect ${transfer.dropEffect} is not in effectAllowed ${transfer.effectAllowed}`);
        element('dropZone').dispatch('drop', { dataTransfer: { files: [] } });
        row.dispatch('dragend');
        await tick();
        await respondTo('DELETE', '/api/collections/3/files/1', 204);
        assert.equal(pending[0].search, '?collectionId=3');
        await respondTo('GET', '/Storage/1', 200, []);
        await respondTo('GET', '/api/collections', 200, {{Collections}});
        assert.equal(hidden('dropZone'), true);
        assert.equal(xhrs.length, 0, 'nothing is uploaded');
        """.Replace("{{Collections}}", Collections));

    [Fact]
    public Task A_dot_marks_collections_with_files_added_since_they_were_last_opened() => Run($$"""
        const base = {{Collections}};
        const withCounts = (team, mine) => base.map(c => ({ ...c, fileCount: c.id === 3 ? team : c.id === 5 ? mine : c.fileCount }));
        const dots = () => items().map(i => i.querySelector('.new-dot') !== null);
        const reload = async (team, mine) => { loadCollections(); await tick(); await respondTo('GET', '/api/collections', 200, withCounts(team, mine)); };
        // Collections seen for the first time count as seen.
        assert.deepEqual(dots(), [false, false, false]);
        assert.deepEqual(JSON.parse(window.localStorage.getItem('bitnest.seen.7')), { 3: 2, 5: 2 });

        // Someone adds a file to Team: it gets a dot, which stays until Team is opened.
        await reload(3, 2);
        assert.deepEqual(dots(), [false, true, false]);
        assert.equal(items()[1].querySelector('.sr-only').textContent, 'New files');
        await reload(3, 2);
        assert.deepEqual(dots(), [false, true, false]);
        await openTab(1, []);
        assert.deepEqual(dots(), [false, false, false]);

        // A collection that shrank is remembered smaller, so a file added after that still counts.
        await openTab(0, []);
        await reload(3, 1);
        assert.deepEqual(dots(), [false, false, false]);
        await reload(3, 2);
        assert.deepEqual(dots(), [false, false, true]);
        await openTab(2, []);

        // The user's own additions are not news to them.
        await openTab(0, []);
        addFileToCollection(3, 1, message => assert.fail(message));
        await tick();
        await respondTo('POST', '/api/collections/3/files', 204);
        await respondTo('GET', '/Storage/1', 200, []);
        await respondTo('GET', '/api/collections', 200, withCounts(4, 2));
        assert.deepEqual(dots(), [false, false, false]);
        """.Replace("{{Collections}}", Collections));

    [Fact]
    public Task Upload_link_puts_guest_files_into_the_open_collection() => Run($$"""
        await openTab(1, []);
        assert.equal(hidden('collectionUploadLinkButton'), true, 'no add right on Team');
        assert.equal(hidden('collectionDownloadLinkButton'), false);
        await openTab(2, []);
        assert.equal(hidden('collectionUploadLinkButton'), false);

        element('collectionUploadLinkButton').click();
        assert.equal(element('uploadLinkModal').style.display, 'flex');
        assert.equal(element('uploadLinkCollectionName').textContent, 'Mine');
        element('createUploadLinkBtn').click();
        await tick();
        assert.equal(element('uploadLinkError').textContent, 'Choose how many files guests may upload.');
        assert.equal(pending.length, 0);

        button(element('uploadLinkCountPresets'), '5').click();
        element('uploadLinkDescription').value = ' Event photos ';
        const before = Date.now();
        element('createUploadLinkBtn').click();
        await tick();
        const sent = JSON.parse(pending[0].options.body);
        assert.deepEqual({ ...sent, expiresAt: undefined }, { expiresAt: undefined, description: 'Event photos', maxFileCount: 5, collectionIds: [5] });
        const hoursAhead = (Date.parse(sent.expiresAt) - before) / 3600000;
        assert.ok(hoursAhead > 23.9 && hoursAhead <= 24, 'defaults to 24 hours, was ' + hoursAhead);
        await respondTo('POST', '/api/sharepoint/slots', 201, { id: 9, url: 'https://public.example/upload.html?token=t' });
        assert.equal(element('uploadLinkUrl').value, 'https://public.example/upload.html?token=t');
        assert.equal(element('uploadLinkResult').style.display, 'block');
        element('copyUploadLinkBtn').click();
        assert.deepEqual(clipboard, ['https://public.example/upload.html?token=t']);
        """.Replace("{{Collections}}", Collections));

    [Fact]
    public Task Download_link_shares_the_collection_and_the_dialog_still_shares_single_files() => Run($$"""
        await openTab(2, {{TeamFile}});
        element('collectionDownloadLinkButton').click();
        assert.equal(element('shareLinkModal').style.display, 'flex');
        assert.equal(element('shareModalTitle').textContent, 'Public download link');
        assert.equal(element('shareFileName').textContent, 'Mine');
        assert.equal(hidden('shareNote'), false);
        assert.match(element('shareNote').textContent, /the 2 files in this collection now\. Files added later are not included/);
        element('createLinkBtn').click();
        await tick();
        assert.equal(JSON.parse(pending[0].options.body).collectionId, 5);
        assert.equal(JSON.parse(pending[0].options.body).fileId, undefined);
        await respondTo('POST', '/api/sharepoint/collection-links', 201, { id: 3, url: 'https://public.example/share.html?token=c', fileCount: 2 });
        assert.equal(element('generatedLinkUrl').value, 'https://public.example/share.html?token=c');

        // Sharing one file afterwards: its own title, no collection note, the file's endpoint.
        action(element('fileList').children[0], 'Share').click();
        assert.equal(element('shareModalTitle').textContent, 'Share a download link');
        assert.equal(element('shareFileName').textContent, 'a.txt');
        assert.equal(hidden('shareNote'), true);
        assert.equal(element('generatedLinkContainer').style.display, 'none');
        element('createLinkBtn').click();
        await tick();
        assert.equal(JSON.parse(pending[0].options.body).fileId, 1);
        await respondTo('POST', '/api/sharepoint/links', 201, { id: 4, url: 'https://public.example/share.html?token=f' });
        """.Replace("{{Collections}}", Collections));

    [Fact]
    public Task A_collection_that_is_gone_falls_back_to_unsorted() => Run("""
        tabs()[1].click();
        await tick();
        await respondTo('GET', '/Storage/1', 404);
        assert.equal(pending[0].search, '?unsorted=true');
        await respondTo('GET', '/Storage/1', 200, []);
        assert.equal(hidden('collectionHeader'), true);
        assert.equal(tabs()[0].getAttribute('aria-pressed'), 'true');
        """);
}
